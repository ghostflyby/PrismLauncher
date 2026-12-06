// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests for the InstanceImportTask dispatch: modpack type detection by marker file
// (modrinth.index.json -> Modrinth, manifest.json -> Flame (FlameCreationTask),
// bin/modpack.jar -> Technic (TechnicPackProcessor), instance.cfg -> plain folder
// import, unknown -> error), plus the download-from-URL path through the meta cache.

using System.IO.Compression;
using System.Text.Json;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.Net;
using FlintLauncher.ExternalApi.Modrinth;
using TruePath;
using Xunit;

namespace FlintLauncher.Tests;

[Collection("ModrinthApi")]
public class InstanceImportTaskTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"flint-import-{Guid.NewGuid():N}");
    private readonly TestGlobalSettings _global = new();
    private readonly StubModrinthServer _server = new();

    private readonly ModrinthClient _modrinth;
    private readonly HttpClient _http;

    public InstanceImportTaskTests()
    {
        Directory.CreateDirectory(_root);
        (_modrinth, _http) = TestModrinthApi.At(_server.Url);
        _modrinth.DownloadHost = "127.0.0.1";
    }

    public void Dispose()
    {
        _server.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private InstanceList CreateList()
    {
        var instancesDir = Path.Combine(_root, "instances");
        Directory.CreateDirectory(instancesDir);
        return _global.BareInstanceList(instancesDir);
    }

    /// <summary>Runs the import and returns the reason it failed, or null when it succeeded.</summary>
    private async Task<(InstanceImportTask Task, string? Failure)> RunImport(Uri source,
        IReadOnlyDictionary<string, string>? extraInfo = null, HttpMetaCache? metaCache = null)
    {
        var list = CreateList();
        var task = new InstanceImportTask(source, trustedSource: true, _modrinth, _http, extraInfo)
        {
            MetaCache = metaCache,
        };
        task.SetName("Imported");
        var wrapped = list.WrapInstanceTask(task);
        try
        {
            await wrapped(TestContext.Current.CancellationToken);
            return (task, null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (task, e.Message);
        }
    }

    private string WriteMrpack()
    {
        var pack = MrPackBuilder.Create(_server.Url);
        _server.Downloads["mod.bin"] = pack.ModBytes;
        _server.VersionFiles[pack.ModSha512!] = MrPackBuilder.VersionJson(_server.Url, pack);
        _server.Projects["projId1"] = MrPackBuilder.ProjectJson();

        var path = Path.Combine(_root, "pack.mrpack");
        Assert.True(pack.WriteZip(path));
        return path;
    }

    [Fact]
    public async Task MrpackZip_DispatchesToModrinthCreation()
    {
        var mrpackPath = WriteMrpack();

        await RunImport(new Uri(mrpackPath));

        // the instance was created from the Modrinth pack
        var instanceDir = Path.Combine(_root, "instances", "Imported");
        Assert.True(Directory.Exists(instanceDir));
        Assert.True(File.Exists(Path.Combine(instanceDir, "minecraft", "mods", "test.jar")));
        Assert.True(File.Exists(Path.Combine(instanceDir, "mrpack", "modrinth.index.json")));
        Assert.True(File.Exists(Path.Combine(instanceDir, "mmc-pack.json")));
        // the net.minecraft component came from the pack's dependencies
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(instanceDir, "mmc-pack.json")));
        var components = doc.RootElement.GetProperty("components").EnumerateArray().ToList();
        Assert.Contains(components, c => c.GetProperty("uid").GetString() == "net.minecraft"
                                         && c.GetProperty("version").GetString() == "1.20.1");
    }

    [Fact]
    public async Task MultiMcZip_PlainFolderImport()
    {
        var zipPath = Path.Combine(_root, "multimc.zip");
        var dir = Path.Combine(_root, "pack-src");
        var packDir = Path.Combine(dir, "MyModpack");
        Directory.CreateDirectory(Path.Combine(packDir, ".minecraft"));
        await File.WriteAllTextAsync(Path.Combine(packDir, "instance.cfg"),
            """
            InstanceType=OneSix
            name=Original Name
            iconKey=custom-pack-icon
            notes=pack notes
            OverrideMemory=true
            MaxMemAlloc=2048
            """);
        await File.WriteAllTextAsync(Path.Combine(packDir, ".minecraft", "options.txt"), "keepMe=1\n");
        await ZipFile.CreateFromDirectoryAsync(packDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);

        await RunImport(new Uri(zipPath));

        // the extracted pack folder landed in the staging instance dir and was renamed; the
        // staging conversion carried the cfg payload into the Flint files and the import
        // fixups (fresh uuid, new name, playtime reset) wrote over them
        var instanceDir = Path.Combine(_root, "instances", "Imported");
        Assert.True(Directory.Exists(instanceDir));
        var json = await File.ReadAllTextAsync(Path.Combine(instanceDir, "instance.json"));
        Assert.Contains("Imported", json);
        // the pack's payload survived the conversion (icon — no user override —, notes, and
        // the gate-true memory override in its placement's settings file)
        Assert.Contains("custom-pack-icon", json);
        Assert.Contains("pack notes", json);
        Assert.Contains("2048",
            await File.ReadAllTextAsync(Path.Combine(instanceDir, ".local", "settings.json")));
        Assert.DoesNotContain("Original Name", json);
        // the game directory settled by a rename as the staging folder converted into
        // Flint's layout (docs/reform/LAYERING.md section 8): the zip's .minecraft is now
        // minecraft, and the game files moved with it
        Assert.False(Directory.Exists(Path.Combine(instanceDir, ".minecraft")));
        Assert.True(File.Exists(Path.Combine(instanceDir, "minecraft", "options.txt")));
        // the cfg itself rides along untouched
        Assert.Contains("custom-pack-icon",
            await File.ReadAllTextAsync(Path.Combine(instanceDir, "instance.cfg")));
    }

    [Fact]
    public async Task FlameZip_DispatchesToFlameCreation()
    {
        // the Flame branch now dispatches to FlameCreationTask; this pack has no files, so
        // the full flow runs without network and creates a vanilla-components instance
        var zipPath = Path.Combine(_root, "flame.zip");
        var dir = Path.Combine(_root, "flame-src");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "manifest.json"),
            """{"manifestType":"minecraftModpack","manifestVersion":1,"minecraft":{"version":"1.20.1"},"files":[],"overrides":"overrides"}""");
        await ZipFile.CreateFromDirectoryAsync(dir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);

        await RunImport(new Uri(zipPath));

        var instanceDir = Path.Combine(_root, "instances", "Imported");
        Assert.True(Directory.Exists(instanceDir));
        Assert.True(File.Exists(Path.Combine(instanceDir, "flame", "manifest.json")));
        Assert.True(File.Exists(Path.Combine(instanceDir, "mmc-pack.json")));
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(instanceDir, "mmc-pack.json")));
        Assert.Contains(doc.RootElement.GetProperty("components").EnumerateArray(),
            c => c.GetProperty("uid").GetString() == "net.minecraft"
                 && c.GetProperty("version").GetString() == "1.20.1");
    }

    [Fact]
    public async Task TechnicZip_DispatchesToTechnicPackProcessor()
    {
        // the Technic branch now runs the TechnicPackProcessor; a bin/version.json marker
        // makes this the plain modded flavor, so the flow is fully offline
        var zipPath = Path.Combine(_root, "technic.zip");
        var dir = Path.Combine(_root, "technic-src");
        Directory.CreateDirectory(Path.Combine(dir, "bin"));
        Directory.CreateDirectory(Path.Combine(dir, "modpack"));
        await File.WriteAllTextAsync(Path.Combine(dir, "bin", "version.json"),
            """{"inheritsFrom":"1.20.1","id":"technic-test","libraries":[]}""");
        await File.WriteAllTextAsync(Path.Combine(dir, "modpack", "options.txt"), "keepMe=1\n");
        await ZipFile.CreateFromDirectoryAsync(dir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);

        await RunImport(new Uri(zipPath));

        var instanceDir = Path.Combine(_root, "instances", "Imported");
        Assert.True(Directory.Exists(instanceDir));
        // the pack contents landed in minecraft/, the version.json flavor set the component,
        // and the identity landed in instance.json
        Assert.True(File.Exists(Path.Combine(instanceDir, "minecraft", "modpack", "options.txt")));
        Assert.Contains("Imported", await File.ReadAllTextAsync(Path.Combine(instanceDir, "instance.json")));
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(instanceDir, "mmc-pack.json")));
        Assert.Contains(doc.RootElement.GetProperty("components").EnumerateArray(),
            c => c.GetProperty("uid").GetString() == "net.minecraft"
                 && c.GetProperty("version").GetString() == "1.20.1");
    }

    [Fact]
    public async Task TechnicZip_WithCorruptModpackJar_Fails()
    {
        // a bin/modpack.jar marker that is not a zip fails the pack processor
        var zipPath = Path.Combine(_root, "technic-bad.zip");
        using (var zip = await ZipFile.OpenAsync(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("bin/modpack.jar");
            using var writer = await entry.OpenAsync();
            var bytes = "jar bytes"u8.ToArray();
            writer.Write(bytes);
        }

        var (_, failure) = await RunImport(new Uri(zipPath));

        Assert.Contains("bin/modpack.jar", failure);
    }

    [Fact]
    public async Task UnknownZip_FailsWithClearMessage()
    {
        var zipPath = Path.Combine(_root, "unknown.zip");
        var dir = Path.Combine(_root, "unknown-src");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "readme.txt"), "nothing in here");
        await ZipFile.CreateFromDirectoryAsync(dir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);

        var (_, failure) = await RunImport(new Uri(zipPath));

        Assert.Contains("does not contain a recognized modpack type", failure);
    }

    [Fact]
    public async Task UrlImport_DownloadsThroughMetaCache()
    {
        var mrpackPath = WriteMrpack();

        var cacheDir = Path.Combine(_root, "cache");
        var cache = new HttpMetaCache(new AbsolutePath(Path.Combine(_root, "metacache")));
        cache.AddBase("general", new AbsolutePath(cacheDir));

        // the C++ import URL shape (modrinth data/<id>/versions/<id>/...) — the pack id is
        // derived from it when no extra info is given
        var packId = "qvIfYCYJ";
        var source = new Uri($"{_server.Url}/data/{packId}/versions/1.0.0/pack.mrpack");
        _server.Downloads["pack.mrpack"] = await File.ReadAllBytesAsync(mrpackPath);

        await RunImport(source, metaCache: cache);

        var instanceDir = Path.Combine(_root, "instances", "Imported");
        Assert.True(File.Exists(Path.Combine(instanceDir, "minecraft", "mods", "test.jar")));
        // the download went through the cache ("general" base)
        Assert.True(Directory.GetFiles(cacheDir, "*", SearchOption.AllDirectories).Any(),
            "the pack should have been cached");
    }

    [Fact]
    public async Task UnreadableZip_Fails()
    {
        var badPath = Path.Combine(_root, "bad.zip");
        await File.WriteAllBytesAsync(badPath, "this is not a zip file"u8.ToArray());

        var (_, failure) = await RunImport(new Uri(badPath));

        Assert.Contains("Unable to open supplied modpack zip file", failure);
    }
}
