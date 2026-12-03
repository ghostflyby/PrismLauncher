// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The modlist leg of POST /instances/{id}/export: render the
// instance's mods through the ported ExportToModList helpers and write the result file into
// the instance directory. Runs as a registered task (202 + taskId) like the mrpack/Flame
// export legs so the endpoint shape stays uniform; the work is local and quick.
//
// C++ analogue: ExportToModListDialog (exportToModList over the ModFolderModel contents,
// user picks the format + target file — here the format comes from the request body and the
// target is always "<name>-mods.<ext>" inside the instance directory, exposed through the
// task view's OutputPath result).

using System.Security;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.ModPlatform.Helpers;
using TruePath;

namespace FlintLauncher.Web.Services;

public static class ModListExportTask
{
    /// <summary>The file extension of a mod-list format ("html", "md", "txt", "json",
    /// "csv"). Custom is rendered through the line-template overload and has no file
    /// form.</summary>
    public static string ExtensionOf(ModListFormat format) => format switch
    {
        ModListFormat.Html => "html",
        ModListFormat.Markdown => "md",
        ModListFormat.Plaintxt => "txt",
        ModListFormat.Json => "json",
        ModListFormat.Csv => "csv",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>Writes the mod list to <paramref name="outputPath"/>. Returning is success; any
    /// other exception is a failure whose message is the reason. The list is written in one
    /// pass, so the token has nothing to observe.</summary>
    public static Task ExportAsync(MinecraftInstance instance, AbsolutePath? outputPath,
        ModListFormat format, OptionalData extraData, CancellationToken cancellationToken)
    {
        _ = cancellationToken;

        // the same mod list the /instances/{id}/mods endpoint serves (metadata-aware)
        var folder = instance.LoaderModList();
        folder.Update();
        var mods = new List<ModListMod>();
        foreach (var mod in folder.Mods)
        {
            if (mod.Fileinfo.Name.StartsWith('.'))
            {
                continue; // hidden/scratch files, like the mods listing
            }

            var metadata = folder.GetMetadata(mod);
            mods.Add(new ModListMod
            {
                Name = metadata is { Name.Length: > 0 } ? metadata.Name : mod.Name,
                ModId = mod.ModId(),
                Url = mod.Homepage(),
                Version = mod.Version,
                MetadataVersion = metadata?.VersionNumber ?? "",
                Authors = mod.Authors(),
                FileName = mod.Fileinfo.Name,
            });
        }

        if (outputPath is not { } target)
        {
            throw new InvalidOperationException("No output path was provided for the mod list export");
        }

        try
        {
            File.WriteAllText(target.Value, ExportToModList.ExportModsToString(mods, format, extraData));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException
                                      or SecurityException)
        {
            throw new InvalidOperationException("Could not write the mod list: " + e.Message, e);
        }

        return Task.CompletedTask;
    }
}
