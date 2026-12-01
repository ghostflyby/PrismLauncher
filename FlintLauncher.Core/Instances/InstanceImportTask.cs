// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2022 Sefa Eyeoglu <contact@scrumplex.net>
// SPDX-FileCopyrightText: 2022 flowln <flowlnlnln@gmail.com>
//
// This file incorporates work covered by the following copyright and
// permission notice:
//
//     Copyright 2013-2021 MultiMC Contributors
//
//     Licensed under the Apache License, Version 2.0 (the "License");
//     you may not use this file except in compliance with the License.
//     You may obtain a copy of the License at
//
//         http://www.apache.org/licenses/LICENSE-2.0
//
//     Unless required by applicable law or agreed to in writing, software
//     distributed under the License is distributed on an "AS IS" BASIS,
//     WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
//     See the License for the specific language governing permissions and
//     limitations under the License.
//
// Port of launcher/InstanceImportTask.{h,cpp}: import a modpack zip (local file or URL) by
// detecting its type from marker files and dispatching to the matching creation task:
//   modrinth.index.json      -> Modrinth (ModrinthCreationTask)
//   bin/modpack.jar          -> Technic (deferred)
//   bin/version.json
//   manifest.json            -> Flame (FlameCreationTask)
//   */instance.cfg           -> plain MultiMC folder import (NullInstance + rename)
//
// Deviations from the C++:
//  - The icon import (IconUtils/IconList application layer) is not ported; the pack icon
//    detection is skipped and the icon key is passed through unchanged.
//  - Remote downloads use MetaCache when set (APPLICATION->metacache()), otherwise a plain
//    file download into the staging folder.
//  - The Technic branch runs the TechnicPackProcessor.

using System.IO.Compression;
using System.Text.RegularExpressions;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Migration;
using FlintLauncher.Core.ModPlatform.Flame;
using FlintLauncher.Core.ModPlatform.Modrinth;
using FlintLauncher.Core.ModPlatform.Technic;
using FlintLauncher.Core.Net;
using FlintLauncher.ExternalApi.Flame;
using FlintLauncher.ExternalApi.Modrinth;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Instances;

public sealed partial class InstanceImportTask(
    Uri sourceUrl,
    bool trustedSource,
    ModrinthClient modrinth,
    HttpClient http,
    IReadOnlyDictionary<string, string>? extraInfo = null,
    FlameClient? flame = null)
    : InstanceTask
{
    private enum ModpackType : byte
    {
        Unknown,
        MultiMc,
        Technic,
        Flame,
        Modrinth,
    }

    private readonly FlameClient _flame = flame ?? new FlameClient();
    private readonly IReadOnlyDictionary<string, string> _extraInfo = extraInfo ?? new Dictionary<string, string>();
    private AbsolutePath _archivePath;
    private ModpackType _modpackType = ModpackType.Unknown;

    /// <summary>APPLICATION->metacache() hook; used for the download-from-URL path.</summary>
    public HttpMetaCache? MetaCache { get; set; }

    /// <summary>
    /// The optional-mods selection handed to the Modrinth/Flame creation tasks
    /// (Modrinth: manifest paths, Flame: relative target paths; see the tasks' property
    /// notes). Unselected/unknown optional files keep the ".disabled" install behavior.
    /// </summary>
    public IReadOnlyDictionary<string, bool> OptionalModsSelection { get; set; } =
        new Dictionary<string, bool>();

    internal override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (sourceUrl.IsFile)
        {
            _archivePath = new AbsolutePath(sourceUrl.LocalPath);
            await ProcessZipPack(cancellationToken);
        }
        else
        {
            EmitStatus("Downloading modpack:\n" + sourceUrl);
            await DownloadFromUrl(cancellationToken);
        }
    }

    private async Task DownloadFromUrl(CancellationToken cancellationToken)
    {
        if (MetaCache is not null)
        {
            var path = sourceUrl.Host + '/' + sourceUrl.AbsolutePath.TrimStart('/');

            var entry = MetaCache.ResolveEntry("general", path);
            entry.IsStale = true;
            _archivePath = new AbsolutePath(entry.GetFullPath());

            var request = HttpDownloadTask.Cached(MetaCache, sourceUrl, entry);
            await request.DownloadAsync(null, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // headless fallback: plain download into the staging folder
            string a1 = Path.GetFileName(sourceUrl.AbsolutePath);
            _archivePath = StagingPath / a1;
            FileOps.EnsureFilePathExists(_archivePath);
            var request = HttpDownloadTask.ToFile(sourceUrl, _archivePath, http);
            await request.DownloadAsync(null, cancellationToken).ConfigureAwait(false);
        }

        await ProcessZipPack(cancellationToken);
    }

    private async Task ProcessZipPack(CancellationToken cancellationToken)
    {
        EmitStatus("Attempting to determine instance type");
        var extractDir = StagingPath;

        // open the zip and find relevant files in it
        // NOTE: Prioritize modpack platforms that aren't searched for recursively.
        // Especially Flame has a very common filename for its manifest, which may appear
        // inside overrides for example
        // https://docs.modrinth.com/docs/modpacks/format_definition/#storage
        var root = "";
        try
        {
            await using var packZip = await ZipFile.OpenReadAsync(_archivePath.Value, cancellationToken);
            foreach (var entry in packZip.Entries)
            {
                var fileName = entry.FullName.Replace('\\', '/');

                if (fileName == "modrinth.index.json")
                {
                    // process as Modrinth pack
                    _modpackType = ModpackType.Modrinth;
                    break;
                }

                if (fileName is "bin/modpack.jar" or "bin/version.json")
                {
                    // process as Technic pack
                    (extractDir / "minecraft").CreateDirectory();
                    extractDir /= "minecraft";
                    _modpackType = ModpackType.Technic;
                    break;
                }

                if (fileName == "manifest.json")
                {
                    _modpackType = ModpackType.Flame;
                    break;
                }

                if (Path.GetFileName(fileName) == "instance.cfg")
                {
                    _modpackType = ModpackType.MultiMc;
                    root = CleanPath(Path.GetDirectoryName(fileName)?.Replace('\\', '/') ?? "");
                    break;
                }
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException("Unable to open supplied modpack zip file.");
        }

        if (_modpackType == ModpackType.Unknown)
        {
            throw new InvalidOperationException("Archive does not contain a recognized modpack type.");
        }

        EmitStatus("Extracting modpack");

        // make sure we extract just the pack
        if (!ExtractZipSubDir(_archivePath.Value, root, extractDir.Value))
        {
            throw new InvalidOperationException("Failed to extract the modpack zip.");
        }

        await ExtractFinished(cancellationToken);
    }

    private async Task ExtractFinished(CancellationToken cancellationToken)
    {
        switch (_modpackType)
        {
            case ModpackType.MultiMc:
                ProcessMultiMc();
                return;
            case ModpackType.Technic:
                await ProcessTechnic(cancellationToken);
                return;
            case ModpackType.Flame:
                await ProcessFlame(cancellationToken);
                return;
            case ModpackType.Modrinth:
                await ProcessModrinth(cancellationToken);
                return;
            case ModpackType.Unknown:
                throw new InvalidOperationException("Archive does not contain a recognized modpack type.");
        }
    }

    private async Task ProcessFlame(CancellationToken cancellationToken)
    {
        string packId = "";
        string packVersionId = "";
        if (_extraInfo.Count != 0)
        {
            packId = _extraInfo.GetValueOrDefault("pack_id", "");
            packVersionId = _extraInfo.GetValueOrDefault("pack_version_id", "");
        }

        var instCreationTask = new FlameCreationTask(StagingPath, trustedSource,
            Environment ?? throw new InvalidOperationException(
                "InstanceTask requires SetParentEnvironment before execution."),
            modrinth, http, packId, packVersionId, flame: _flame)
        {
            OptionalModsSelection = OptionalModsSelection,
        };

        instCreationTask.SetName(ModifiedName());
        instCreationTask.SetOriginalName(OriginalName(), Version());
        // (the icon import from the pack is not ported — see the header note)
        instCreationTask.Icon = Icon;
        instCreationTask.Group = Group;
        instCreationTask.SetConfirmUpdate(ShouldConfirmUpdate());

        await instCreationTask.ExecuteAsync(cancellationToken);
        SetOverride(instCreationTask.ShouldOverride, instCreationTask.OriginalInstanceId);
    }

    private async Task ProcessTechnic(CancellationToken cancellationToken)
    {
        // Port of InstanceImportTask::processTechnic: the marker-detected Technic zip has no
        // separate minecraft version (that only the Solder/zip install tasks know), so the
        // pack processor runs with an empty version — a modpack.jar without version.json
        // therefore fails like upstream.
        var failure = await TechnicPackProcessor.RunAsync(
            Environment ?? throw new InvalidOperationException(
                "InstanceTask requires SetParentEnvironment before execution."),
            Name(), Icon, StagingPath, cancellationToken: cancellationToken);
        if (failure is not null)
        {
            throw new InvalidOperationException(failure);
        }
    }

    private void ProcessMultiMc()
    {
        var environment = Environment ?? throw new InvalidOperationException(
            "InstanceTask requires SetParentEnvironment before execution.");

        // the zip's instance.cfg becomes instance.json FIRST — the fixups below then write
        // over the converted payload (iconKey, notes, gated overrides survive); the cfg
        // itself stays untouched
        LegacyInstanceConversion.ConvertOne(StagingPath, environment.ConfigInfo, environment.StateInfo);

        var instance = new NullInstance(
            new InstanceJsonSettingsObject(StagingPath, environment), StagingPath);

        // reset time played on import... because packs.
        instance.ResetTimePlayed();

        // UUID is carried over on export, but this is a distinct instance, so give it its own
        instance.RegenerateUuid();

        // set a new nice name
        instance.SetName(Name());

        // if the icon was specified by user, use that; otherwise keep the pack's icon key
        // (the C++ gate is !m_instIcon.isEmpty() — an unspecified icon is the empty string,
        // and treating it as a choice would clobber the converted payload's icon)
        // (the icon file import itself needs the icon list layer and is not ported)
        if (Icon.Length != 0)
        {
            instance.SetIconKey(Icon);
        }
    }

    private async Task ProcessModrinth(CancellationToken cancellationToken)
    {
        string packId = "";
        string packVersionId = "";
        if (_extraInfo.Count != 0)
        {
            packId = _extraInfo.GetValueOrDefault("pack_id", "");
            packVersionId = _extraInfo.GetValueOrDefault("pack_version_id", "");
        }
        else
        {
            // FIXME: Find a way to get the ID in directly imported ZIPs
            var match = SourceUrlPackIdRegex().Match(sourceUrl.ToString());
            if (match.Success)
            {
                packId = match.Groups[1].Value;
            }
        }

        var instCreationTask = new ModrinthCreationTask(StagingPath, trustedSource,
            Environment ?? throw new InvalidOperationException(
                "InstanceTask requires SetParentEnvironment before execution."),
            modrinth, http, packId, packVersionId)
        {
            OptionalModsSelection = OptionalModsSelection,
        };

        instCreationTask.SetName(ModifiedName());
        instCreationTask.SetOriginalName(OriginalName(), Version());
        // (the icon import from the pack is not ported — see the header note)
        instCreationTask.Icon = Icon;
        instCreationTask.Group = Group;
        instCreationTask.SetConfirmUpdate(ShouldConfirmUpdate());

        await instCreationTask.ExecuteAsync(cancellationToken);
        SetOverride(instCreationTask.ShouldOverride, instCreationTask.OriginalInstanceId);
    }

    /// <summary>Port of the cleanPath helper ('.' and './' prefixes are removed).</summary>
    private static string CleanPath(string path)
    {
        if (path == ".")
        {
            return "";
        }

        var result = path;
        if (result.StartsWith("./", StringComparison.Ordinal))
        {
            result = result[2..];
        }

        return result;
    }

    /// <summary>Extracts one top-level subtree of a zip into <paramref name="target"/>.</summary>
    private static bool ExtractZipSubDir(string zipPath, string subdir, string target)
    {
        try
        {
            var prefix = subdir.Replace('\\', '/').TrimStart('/');
            if (prefix.Length == 0)
            {
                ZipFile.ExtractToDirectory(zipPath, target, overwriteFiles: true);
                return true;
            }

            if (!prefix.EndsWith('/'))
            {
                prefix += '/';
            }

            var targetRoot = Path.GetFullPath(target);
            Directory.CreateDirectory(targetRoot);
            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (!name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var relative = name[prefix.Length..];
                if (relative.Length == 0)
                {
                    continue;
                }

                var destination = Path.GetFullPath(Path.Combine(targetRoot, relative));
                var within = Path.GetRelativePath(targetRoot, destination);
                if (Path.IsPathRooted(within) || within == ".." ||
                    within.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                    within.StartsWith("../", StringComparison.Ordinal))
                {
                    return false;
                }

                if (relative.EndsWith('/'))
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                var parent = Path.GetDirectoryName(destination);
                if (parent is not null)
                {
                    Directory.CreateDirectory(parent);
                }

                entry.ExtractToFile(destination, overwrite: true);
            }

            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"data\/([^\/]*)\/versions")]
    private static partial Regex SourceUrlPackIdRegex();
}
