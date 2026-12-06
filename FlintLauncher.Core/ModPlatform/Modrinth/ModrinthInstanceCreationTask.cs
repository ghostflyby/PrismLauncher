// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2022-2026 Prism Launcher Contributors
//
// Port of modplatform/modrinth/ModrinthInstanceCreationTask.{h,cpp}: unpack a .mrpack into
// a new instance (staging) folder and download the indexed files.
//
// The exact override-dir mapping of the C++ is kept:
//   - 'overrides'        -> moved to the instance's minecraft dir (the game root)
//   - 'client-overrides' -> copied over the game root (FS::overrideFolder semantics)
//   - (server overrides are not part of the format's import path)
//   - modrinth.index.json is kept inside mrpack/ for later version changes
// The mod files land under the game root, keeping their index paths ("mods/...", ...);
// every downloaded file is checksum-verified (sha512) and mods receive their .pw.toml
// metadata through EnsureMetadataTask.
//
// Deviations (headless port):
//  - The update-existing-instance flow of executeTask() (APPLICATION->instances() lookups,
//    the askIfShouldUpdate dialog and the old-mrpack diffing) is deferred; the task
//    goes straight to createInstance().
//  - The optional-mods dialog: optional files are installed disabled (".disabled" suffix),
//    like the C++ non-dialog path.
//  - promptForUntrustedMods: without the UntrustedModsDialog the install fails listing the
//    untrusted files when TrustedSource is false (the C++ dialog defaults to rejecting).
//  - Downloads run as one unit per file through TaskWork.RunAllAsync, so the fallback-URL
//    retry can mark the file failed only after every URL was tried (the C++ chains new net
//    actions from the failed signal).

using System.Security.Cryptography;
using System.Text.Json;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Minecraft;
using FlintLauncher.Core.Minecraft.Resources;
using FlintLauncher.Core.ModPlatform.Hashing;
using FlintLauncher.Core.Tasks;
using FlintLauncher.ExternalApi;
using FlintLauncher.ExternalApi.Modrinth;
using TruePath;
using TruePath.SystemIo;
using MrPackJsonContext = FlintLauncher.ExternalApi.Modrinth.MrPackJsonContext;

namespace FlintLauncher.Core.ModPlatform.Modrinth;

public sealed class ModrinthCreationTask : InstanceTask
{
    public sealed class File
    {
        public required string Path { get; set; }

        public HashAlgorithmName HashAlgorithm { get; set; } = HashAlgorithmName.SHA512;

        /// <summary>Hex-encoded hash, as stored in modrinth.index.json.</summary>
        public required string Hash { get; set; }

        public Queue<string> Downloads { get; } = new();
        public bool Required { get; set; } = true;
    }

    public ModrinthCreationTask(AbsolutePath stagingPath,
        bool trustedSource,
        InstanceEnvironment environment,
        ModrinthClient modrinth,
        HttpClient http,
        string id = "",
        string versionId = "",
        string originalInstanceId = "")
    {
        _modrinth = modrinth;
        _http = http;
        StagingPath = stagingPath;
        TrustedSource = trustedSource;
        SetParentEnvironment(environment);
        _managedId = id;
        _managedVersionId = versionId;
        SetOverride(false, originalInstanceId);
    }

    public bool TrustedSource { get; }

    private readonly ModrinthClient _modrinth;
    private readonly HttpClient _http;

    /// <summary>the loader versions discovered from the index dependencies; null until found.</summary>
    private string? _minecraftVersion;
    private string? _fabricVersion;
    private string? _quiltVersion;
    private string? _forgeVersion;
    private string? _neoForgeVersion;
    private readonly string _managedId;
    private string? _managedVersionId;
    private string? _managedName;

    private readonly List<File> _files = [];
    private readonly Dictionary<string, Resource> _resources = new(StringComparer.Ordinal);

    private readonly string _rootPath = "minecraft";

    /// <summary>The untrusted files reported when TrustedSource is false (see header note).</summary>
    public IReadOnlyList<string> UntrustedMods { get; private set; } = [];

    /// <summary>
    /// Headless stand-in for the OptionalModDialog selection: keys are the manifest
    /// file paths ("mods/..."), values the selected flag. Selected optional files install
    /// enabled (like the C++ dialog's "required" upgrade), everything else keeps the
    /// non-dialog behavior (".disabled" suffix). Flagged Core addition: the C++ gets this
    /// from the dialog, so the property does not exist upstream.
    /// </summary>
    public IReadOnlyDictionary<string, bool> OptionalModsSelection { get; set; } =
        new Dictionary<string, bool>();

    internal override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        // (upstream checks for an existing instance to update here — deferred, see header)
        await CreateInstanceAsync(cancellationToken);
    }

    // https://docs.modrinth.com/docs/modpacks/format_definition/
    private async Task CreateInstanceAsync(CancellationToken cancellationToken)
    {
        var parentFolder = StagingPath / "mrpack";

        var indexPath = StagingPath / "modrinth.index.json";
        if (_files.Count == 0 && !ParseManifest(indexPath, _files, setInternalData: true))
        {
            return;
        }

        // Keep index file in case we need it some other time (like when changing versions)
        var newIndexPlace = parentFolder / "modrinth.index.json";
        FileOps.EnsureFilePathExists(newIndexPlace);
        FileOps.Move(indexPath, newIndexPlace);

        var mcPath = StagingPath / _rootPath;

        var overridePath = StagingPath / "overrides";
        if (overridePath.Exists())
        {
            // Create a list of overrides in "overrides.txt" inside mrpack/
            OverrideUtils.CreateOverrides("overrides", parentFolder, overridePath);

            // Apply the overrides
            if (!FileOps.Move(overridePath, mcPath))
            {
                throw new InvalidOperationException("Could not rename the overrides folder:\n" + "overrides");
            }
        }

        // Do client overrides
        var clientOverridePath = StagingPath / "client-overrides";
        if (clientOverridePath.Exists())
        {
            // Create a list of overrides in "client-overrides.txt" inside mrpack/
            OverrideUtils.CreateOverrides("client-overrides", parentFolder, clientOverridePath);

            // Apply the overrides
            if (!OverrideUtils.OverrideFolder(mcPath, clientOverridePath))
            {
                throw new InvalidOperationException("Could not rename the client overrides folder:\n" + "client overrides");
            }
        }

        if (!PromptForUntrustedMods())
        {
            throw new InvalidOperationException("The pack contains files from untrusted sources:\n" + string.Join("\n", UntrustedMods));
        }

        // the staged instance is Flint format from birth (typed settings adapter)
        var newInstance = new MinecraftInstance(
            await InstanceJsonSettingsObject.CreateAsync(StagingPath, Environment ??
                                                        throw new InvalidOperationException(
                                                            "InstanceTask requires SetParentEnvironment before execution.")),
            StagingPath);
        await newInstance.InitializeAsync();

        var components = newInstance.GetPackProfile();
        components.BuildingFromScratch();
        await components.SetComponentVersion("net.minecraft", _minecraftVersion ?? "", important: true, cancellationToken);

        string loader = "";
        if (_fabricVersion is { Length: > 0 } fabricVersion)
        {
            await components.SetComponentVersion("net.fabricmc.fabric-loader", fabricVersion, important: false, cancellationToken);
            loader = ModIndex.GetModLoaderAsString(ModLoaderType.Fabric);
        }

        if (_quiltVersion is { Length: > 0 } quiltVersion)
        {
            await components.SetComponentVersion("org.quiltmc.quilt-loader", quiltVersion, important: false, cancellationToken);
            loader = ModIndex.GetModLoaderAsString(ModLoaderType.Quilt);
        }

        if (_forgeVersion is { Length: > 0 } forgeVersion)
        {
            await components.SetComponentVersion("net.minecraftforge", forgeVersion, important: false, cancellationToken);
            loader = ModIndex.GetModLoaderAsString(ModLoaderType.Forge);
        }

        if (_neoForgeVersion is { Length: > 0 } neoForgeVersion)
        {
            await components.SetComponentVersion("net.neoforged", neoForgeVersion, important: false, cancellationToken);
            loader = ModIndex.GetModLoaderAsString(ModLoaderType.NeoForge);
        }

        if (Icon != "default")
        {
            await newInstance.SetIconKeyAsync(Icon ?? "");
        }
        else if (_managedId.Length != 0)
        {
            await newInstance.SetIconKeyAsync("modrinth");
        }

        await SetManagedPackAsync(newInstance);

        await newInstance.SetNameAsync(Name());
        newInstance.SaveNow();

        // ---------------------------------------------------------- download mods
        var rootModpackPath = StagingPath / _rootPath;

        var downloads = new List<ModDownloadTask>();

        foreach (var file in _files)
        {
            var fileName = FileNaming.RemoveInvalidPathChars(file.Path);
            var filePath = rootModpackPath / fileName;
            if (!IsParentOf(rootModpackPath, filePath))
            {
                // This means we somehow got out of the root folder, so abort here to prevent exploits
                throw new InvalidOperationException(
                    $"One of the files has a path that leads to an arbitrary location ({fileName}). This is a security risk and isn't allowed.");
            }

            if (fileName.StartsWith("mods/", StringComparison.Ordinal))
            {
                var mod = new Mod(filePath);
                var d = new ModDetails
                {
                    ModId = filePath.Value,
                };
                mod.SetDetails(d);
                _resources[file.Hash] = mod;
            }

            if (file.Downloads.Count == 0)
            {
                throw new InvalidOperationException($"The file '{fileName}' is missing a download link. This is invalid in the pack format.");
            }

            var meta = new ModrinthDownloadMeta(Reason: "modpack", GameVersion: _minecraftVersion ?? "", Loader: loader,
                DependentOn: _managedId.Length != 0 ? _managedVersionId ?? "" : "");

            downloads.Add(new ModDownloadTask(file, filePath, meta, _modrinth, _http));
        }

        EmitStatus("Downloading mods...");
        await TaskWork.RunAllAsync(downloads,
                (download, token) => download.RunAsync(token), maxConcurrent: 6, cancellationToken)
            .ConfigureAwait(false);

        await EnsureMetaLoop(cancellationToken, newInstance);
    }

    /// <summary>
    /// Port of ModrinthCreationTask::parseManifest: read modrinth.index.json. Returns false
    /// (after a failed emit) when the index could not be understood.
    /// </summary>
    internal bool ParseManifest(AbsolutePath indexPath, List<File> files, bool setInternalData = true,
        bool showOptionalDialog = false)
    {
        try
        {
            MrPackIndex? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize(indexPath.ReadAllText(),
                    MrPackJsonContext.Default.MrPackIndex);
            }
            catch (JsonException e)
            {
                throw new JsonException("modrinth.index.json: Error parsing JSON: " + e.Message);
            }

            var obj = parsed
                      ?? throw new JsonException("modrinth.index.json: Error parsing JSON: document is null");
            var formatVersion = obj.FormatVersion
                                ?? throw new JsonException("modrinth.index.json is not an integer");
            if (formatVersion == 1)
            {
                var game = obj.Game ?? throw new JsonException("modrinth.index.json is not a string");
                if (game != "minecraft")
                {
                    throw new JsonException("Unknown game: " + game);
                }

                if (setInternalData)
                {
                    _managedVersionId ??= obj.VersionId;
                    _managedName = obj.Name;
                }

                var jsonFiles = obj.Files ?? throw new JsonException("'files' is not an array");
                var optionalFiles = new List<File>();
                foreach (var modInfo in jsonFiles)
                {
                    var file = new File
                    {
                        Path = ModrinthRequire.String(modInfo.Path, "path").Replace("\\", "/"),
                        Hash = "",
                    };

                    // 'env' field is optional (an object with no members behaves like an absent one)
                    if (modInfo.Env is { } env && (env.Client is not null || env.Server is not null))
                    {
                        var support = env.Client ?? "unsupported";
                        if (support == "unsupported")
                        {
                            continue;
                        }

                        if (support == "optional")
                        {
                            file.Required = false;
                        }
                    }

                    var hashes = ModrinthRequire.Object(modInfo.Hashes, "hashes");
                    file.Hash = hashes.TryGetValue("sha512", out var sha512)
                        ? sha512
                        : throw new JsonException("'sha512' is not a string");
                    file.HashAlgorithm = HashAlgorithmName.SHA512;

                    // Do not use a strict URL parser (the C++ uses QUrl's default TolerantMode,
                    // as Modrinth seems to incorrectly handle spaces)
                    if (modInfo.Downloads is { } downloadList)
                    {
                        for (var i = 0; i < downloadList.Count; i++)
                        {
                            var isLast = i == downloadList.Count - 1;

                            var downloadUrl = downloadList[i];
                            if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var url))
                            {
                                if (isLast && file.Downloads.Count == 0)
                                {
                                    throw new JsonException($"Download URL for {file.Path} is not a correctly formatted URL");
                                }
                            }
                            else
                            {
                                file.Downloads.Enqueue(url.ToString());
                            }
                        }
                    }

                    (file.Required ? files : optionalFiles).Add(file);
                }

                if (optionalFiles.Count != 0)
                {
                    if (showOptionalDialog)
                    {
                        // (the C++ opens the OptionalModDialog here — headless port installs
                        //  optional files disabled instead, see the header note)
                        throw new OperationCanceledException("Aborted");
                    }

                    foreach (var file in optionalFiles)
                    {
                        if (OptionalModsSelection.TryGetValue(file.Path, out var selected) && selected)
                        {
                            // the OptionalModDialog's selection: selected optional files are
                            // upgraded to required (installed under their real path)
                            file.Required = true;
                        }
                        else
                        {
                            file.Path += ".disabled";
                        }

                        files.Add(file);
                    }
                }

                if (setInternalData)
                {
                    var dependencies = obj.Dependencies
                                       ?? throw new JsonException("'dependencies' is not an object");
                    foreach (var (name, dependency) in dependencies)
                    {
                        if (name == "minecraft")
                        {
                            _minecraftVersion = dependency
                                                ?? throw new JsonException("Minecraft version is not a string");
                        }
                        else if (name == "fabric-loader")
                        {
                            _fabricVersion = dependency
                                             ?? throw new JsonException("Fabric Loader version is not a string");
                        }
                        else if (name == "quilt-loader")
                        {
                            _quiltVersion = dependency
                                            ?? throw new JsonException("Quilt Loader version is not a string");
                        }
                        else if (name == "forge")
                        {
                            _forgeVersion = dependency
                                            ?? throw new JsonException("Forge version is not a string");
                        }
                        else if (name == "neoforge")
                        {
                            _neoForgeVersion = dependency
                                               ?? throw new JsonException("NeoForge version is not a string");
                        }
                        else
                        {
                            throw new JsonException("Unknown dependency type: " + name);
                        }
                    }
                }
            }
            else
            {
                throw new JsonException($"Unknown format version: {formatVersion}");
            }
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("Could not understand pack index:\n" + e.Message);
        }

        return true;
    }

    private async Task EnsureMetaLoop(CancellationToken cancellationToken, MinecraftInstance newInstance)
    {
        var folder = newInstance.ModsRoot / ".index";
        var ensureMetadataTask = new EnsureMetadataTask(_resources, folder, ResourceProvider.Modrinth,
            _modrinth, _http)
        {
            // setUpdateLock(true): updates for mods coming from an installed modpack are locked
            LockUpdate = true,
        };
        EmitStatus("Generating metadata for mods...");
        var failures = await ensureMetadataTask.RunAsync(cancellationToken).ConfigureAwait(false);

        // the per-resource failures do not fail the install, but they are worth reporting
        foreach (var (_, reason) in failures)
        {
            EmitStatus(reason);
        }

        await FinishInstallAsync(newInstance);
    }

    /// <summary>
    /// Port of ModrinthCreationTask::promptForUntrustedMods: gather mods whose download
    /// URLs are not https+cdn or that exist as plain files in the pack. The C++ dialog
    /// becomes a reported failure (see the header note).
    /// </summary>
    private bool PromptForUntrustedMods()
    {
        if (TrustedSource)
        {
            return true;
        }

        var untrustedMods = new List<string>();

        foreach (var file in _files)
        {
            foreach (var url in file.Downloads)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != "https"
                                                                          || parsed.Host != _modrinth.DownloadHost)
                {
                    untrustedMods.Add(file.Path);
                    break;
                }
            }
        }

        var mcDir = StagingPath / _rootPath;
        var modsPath = mcDir / "mods";
        if (modsPath.ExistsDirectory())
        {
            foreach (var iter in modsPath.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                untrustedMods.Add(Path.GetRelativePath(mcDir.Value, iter.Value).Replace('\\', '/'));
            }
        }

        if (untrustedMods.Count == 0)
        {
            return true;
        }

        UntrustedMods = untrustedMods;
        return false;
    }

    private async Task SetManagedPackAsync(MinecraftInstance instance)
    {
        // Don't add managed info to packs without an ID (most likely imported from ZIP)
        if (_managedId.Length != 0)
        {
            await instance.SetManagedPackAsync("modrinth", _managedId, _managedName ?? "", _managedVersionId ?? "", Version());
        }
        else
        {
            await instance.SetManagedPackAsync("modrinth", "", Name(), "", "");
        }
    }

    private async Task FinishInstallAsync(MinecraftInstance newInstance)
    {
        // (upstream updates the old instance's name/managed info here — the update flow is
        //  deferred, see the header note)

        if (ShouldOverride)
        {
            var deleteFailed = false;

            EmitStatus("Removing old conflicting files...");

            foreach (var path in FilesToRemove)
            {
                if (!path.Exists())
                {
                    continue;
                }

                if (!FileOps.DeletePath(path))
                {
                    deleteFailed = true;
                }
            }

            if (deleteFailed)
            {
                throw new InvalidOperationException("Failed to remove old conflicting files.");
            }
        }

        _ = newInstance;
        // (upstream calls downloadFiles(m_newInstance.get()) here — the update pipeline;
        //  like VanillaCreationTask, creation succeeds without fetching game files)
    }

    /// <summary>QUrl::fromLocalFile(...).isParentOf(...) equivalent for local paths.</summary>
    private static bool IsParentOf(AbsolutePath parent, AbsolutePath child)
    {
        var parentFull = Path.GetFullPath(parent.Value);
        var childFull = Path.GetFullPath(child.Value);
        if (!childFull.StartsWith(parentFull, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return false;
        }

        return childFull.Length == parentFull.Length
               || childFull[parentFull.Length] == Path.DirectorySeparatorChar
               || childFull[parentFull.Length] == '/';
    }

    /// <summary>
    /// One indexed file: try every download URL in order, checksum-verified (the per-file
    /// slice of the C++ download NetJob with its failed -> next-URL fallback chain).
    /// </summary>
    private sealed class ModDownloadTask(
        File file,
        AbsolutePath filePath,
        ModrinthDownloadMeta meta,
        ModrinthClient modrinth,
        HttpClient http)
    {
        /// <summary>Downloads the file, trying every URL in order. Returning is success; any
        /// other exception is a failure whose message is the reason.</summary>
        public async Task RunAsync(CancellationToken cancellationToken)
        {
            FileOps.EnsureFilePathExists(filePath);
            // md4 degrades to md5 (no managed MD4 in .NET); the adapter maps it back.
            // A missing name (default HashAlgorithmName) degrades to "" -> unchecked download
            var hashAlgorithm = file.HashAlgorithm == HashAlgorithmName.MD5
                ? "md4"
                : (file.HashAlgorithm.Name ?? "").ToLowerInvariant();

            while (file.Downloads.Count > 0)
            {
                var url = file.Downloads.Dequeue();
                try
                {
                    await modrinth.Downloads.File(url, meta, HashUtils.VerifiedChecksum(hashAlgorithm, file.Hash))
                        .SendTo(http, HttpCompletionOption.ResponseHeadersRead, filePath.Value, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception e) when (e is ModrinthApiException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // else: try the next URL
                }
            }

            throw new InvalidOperationException($"Failed to download {file.Path}: {file.Hash}");
        }
    }
}
