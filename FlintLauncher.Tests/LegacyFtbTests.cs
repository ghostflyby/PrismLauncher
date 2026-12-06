// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests for the legacy FTB platform: the end-to-end install of a CDN archive (unzip ->
// minecraft folder, forge from pack.json, jar mods from instMods, the no-method failure).
// Each task is constructed with its CdnBaseUrl pointed at the stub (per-instance, nothing
// process-global to restore).

using System.IO.Compression;
using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.ModPlatform.LegacyFtb;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace FlintLauncher.Tests;

public class LegacyFtbTests : IClassFixture<StubFixture<StubLegacyFtbServer>>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"flint-legacy-ftb-{Guid.NewGuid():N}");
    private readonly TestGlobalSettings _global = new();
    private readonly StubLegacyFtbServer _server;
    private readonly HttpClient _http;

    public LegacyFtbTests(StubFixture<StubLegacyFtbServer> stub)
    {
        Directory.CreateDirectory(_root);
        _server = stub.Reset();
        _http = stub.Client;
    }

    public void Dispose()
    {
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

    private static List<(string? Uid, string? Version)> Components(string staging)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(staging, "mmc-pack.json")));
        return doc.RootElement.GetProperty("components").EnumerateArray()
            .Select(c => (Uid: c.GetProperty("uid").GetString(),
                Version: c.TryGetProperty("version", out var v) ? v.GetString() : null))
            .ToList();
    }

    // ----------------------------------------------------------------------- install

    /// <summary>Builds a pack archive zip with the legacy layout (minecraft/ + instMods/).</summary>
    private static string BuildArchive(string path, Action<string> populate)
    {
        var srcDir = Path.Combine(Path.GetTempPath(), $"flint-ftb-zip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(srcDir);
        populate(srcDir);
        var zipPath = path;
        ZipFile.CreateFromDirectory(srcDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
        try
        {
            Directory.Delete(srcDir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }

        return zipPath;
    }

    private static LegacyFtbModpack MakePack(string dir = "TestPack", string file = "TestPack-1_2_3.zip",
        PackType type = PackType.Public, string mcVersion = "1.7.10")
    {
        return new LegacyFtbModpack
        {
            Name = "Test Pack",
            Dir = dir,
            File = file,
            Type = type,
            McVersion = mcVersion,
            CurrentVersion = "1.2.3",
        };
    }

    [Fact]
    public async Task Install_ForgeFromPackJson_CreatesInstance()
    {
        var pack = MakePack();
        _server.Archives["modpacks/TestPack/1_2_3/TestPack-1_2_3.zip"] = BuildArchive(
            Path.Combine(_root, "forge-pack.zip"), srcDir =>
            {
                Directory.CreateDirectory(Path.Combine(srcDir, "minecraft", "config"));
                File.WriteAllText(Path.Combine(srcDir, "minecraft", "pack.json"),
                    """{"libraries":[{"name":"net.minecraftforge:forge:1.7.10-10.13.4.1614-1.7.10"}]}""");
                File.WriteAllText(Path.Combine(srcDir, "minecraft", "config", "test.cfg"), "ftb=1\n");
                Directory.CreateDirectory(Path.Combine(srcDir, "minecraft", "mods"));
            });

        var list = CreateList();
        var task = new LegacyFtbPackInstallTask(pack, "1.2.3", _http) { CdnBaseUrl = _server.Url };
        task.SetName("Legacy FTB Forge");
        var wrapped = list.WrapInstanceTask(task);
        await wrapped(TestContext.Current.CancellationToken);


        var staging = Path.Combine(_root, "instances", "Legacy FTB Forge");
        // the minecraft folder of the archive became the instance's minecraft dir
        Assert.Equal("ftb=1\n",
            await File.ReadAllTextAsync(Path.Combine(staging, "minecraft", "config", "test.cfg")));
        // the pack.json was consumed (deleted)
        Assert.False(File.Exists(Path.Combine(staging, "minecraft", "pack.json")));
        // the unzip working folder was nuked
        Assert.False(Directory.Exists(Path.Combine(staging, "unzip")));

        var components = Components(staging);
        Assert.Contains(components, c => c is { Uid: "net.minecraft", Version: "1.7.10" });
        // "1.7.10-10.13.4.1614-1.7.10" minus the mc version and dashes -> the forge build
        Assert.Contains(components, c => c is { Uid: "net.minecraftforge", Version: "10.13.4.1614" });
    }

    [Fact]
    public async Task Install_JarModsFallBack_CreatesInstance()
    {
        var pack = MakePack(file: "TestPack-2_0_0.zip");
        _server.Archives["modpacks/TestPack/2_0_0/TestPack-2_0_0.zip"] = BuildArchive(
            Path.Combine(_root, "jarmod-pack.zip"), srcDir =>
            {
                Directory.CreateDirectory(Path.Combine(srcDir, "instMods"));
                File.WriteAllBytes(Path.Combine(srcDir, "instMods", "legacycore.jar"),
                    "legacy jar mod payload"u8.ToArray());
                Directory.CreateDirectory(Path.Combine(srcDir, "minecraft", "mods"));
                File.WriteAllBytes(Path.Combine(srcDir, "minecraft", "mods", "oldmod.jar"),
                    "old mod payload"u8.ToArray());
            });

        var list = CreateList();
        var task = new LegacyFtbPackInstallTask(pack, "2.0.0", _http) { CdnBaseUrl = _server.Url };
        task.SetName("Legacy FTB JarMods");
        var wrapped = list.WrapInstanceTask(task);
        await wrapped(TestContext.Current.CancellationToken);


        var staging = Path.Combine(_root, "instances", "Legacy FTB JarMods");
        Assert.Equal("old mod payload",
            await File.ReadAllTextAsync(Path.Combine(staging, "minecraft", "mods", "oldmod.jar")));

        var components = Components(staging);
        Assert.Contains(components, c => c is { Uid: "net.minecraft", Version: "1.7.10" });
        Assert.Contains(components, c => c.Uid is not null && c.Uid.StartsWith("custom.jarmod.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Install_PrivatePack_DownloadsFromPrivatePacks()
    {
        var pack = MakePack(dir: "SecretPack", file: "SecretPack-1_0.zip", type: PackType.Private);
        _server.Archives["privatepacks/SecretPack/1_0/SecretPack-1_0.zip"] = BuildArchive(
            Path.Combine(_root, "private-pack.zip"), srcDir =>
            {
                Directory.CreateDirectory(Path.Combine(srcDir, "instMods"));
                File.WriteAllBytes(Path.Combine(srcDir, "instMods", "core.jar"), "core"u8.ToArray());
            });

        var list = CreateList();
        var task = new LegacyFtbPackInstallTask(pack, "1.0", _http) { CdnBaseUrl = _server.Url };
        task.SetName("Legacy FTB Private");
        var wrapped = list.WrapInstanceTask(task);
        await wrapped(TestContext.Current.CancellationToken);

        Assert.Equal("privatepacks/SecretPack/1_0/SecretPack-1_0.zip", _server.LastArchivePath);
    }

    [Fact]
    public async Task Install_NoInstallMethod_Fails()
    {
        var pack = MakePack(file: "TestPack-0_1.zip");
        _server.Archives["modpacks/TestPack/0_1/TestPack-0_1.zip"] = BuildArchive(
            Path.Combine(_root, "bare-pack.zip"), srcDir =>
            {
                Directory.CreateDirectory(Path.Combine(srcDir, "minecraft"));
                File.WriteAllText(Path.Combine(srcDir, "minecraft", "options.txt"), "nothing:1\n");
            });

        var list = CreateList();
        var task = new LegacyFtbPackInstallTask(pack, "0.1", _http) { CdnBaseUrl = _server.Url };
        task.SetName("Legacy FTB Bare");
        var wrapped = list.WrapInstanceTask(task);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => wrapped(TestContext.Current.CancellationToken));
        Assert.Equal("No installation method found!", ex.Message);
    }
}

/// <summary>
/// A legacy FTB CDN stub mounted with <see cref="StubLegacyFtbExtensions.UseLegacyFtbStub"/>
/// on dist.creeper.host:
///   GET /FTB2/static/modpacks.xml       -> ModpacksXml
///   GET /FTB2/static/thirdparty.xml     -> ThirdPartyXml
///   GET /FTB2/static/{code}.xml         -> PrivateXmls[code] (missing -> 404)
///   GET /FTB2/modpacks/... or /FTB2/privatepacks/... -> Archives[path] (missing -> 404)
/// </summary>
public sealed class StubLegacyFtbServer : IWebHostStub<StubLegacyFtbServer>
{
    public static void MapEndpoints(IEndpointRouteBuilder endpoints, Func<StubLegacyFtbServer> current)
    {
        var cdn = endpoints.MapGroup("/FTB2").RequireHost("dist.creeper.host");
        cdn.MapGet("/static/modpacks.xml", () => current().GetModpacksXml());
        cdn.MapGet("/static/thirdparty.xml", () => current().GetThirdPartyXml());
        cdn.MapGet("/static/{code}.xml", (string code) => current().GetPrivateXml(code));
        cdn.MapGet("/{**path}", (string path) => current().GetArchive(path));
    }
    /// <summary>The absolute base URL the stub answers on.</summary>
    public string Url => FlintConfig.Default.LegacyFtbCdnBaseUrl;

    public string ModpacksXml { get; set; } = "<modpacks></modpacks>";
    public string ThirdPartyXml { get; set; } = "<modpacks></modpacks>";
    // fixture seam for the per-code private-pack xml route; populated when a private-pack
    // flow test lands
    // ReSharper disable once CollectionNeverUpdated.Global
    public Dictionary<string, string> PrivateXmls { get; } = new(StringComparer.Ordinal);

    /// <summary>Archive path suffix (e.g. "modpacks/{dir}/{ver}/{file}") -> zip file path.</summary>
    public Dictionary<string, string> Archives { get; } = new(StringComparer.Ordinal);

    public string? LastArchivePath { get; private set; } = "";

    internal IResult GetModpacksXml() => Results.Text(ModpacksXml, "application/xml");

    internal IResult GetThirdPartyXml() => Results.Text(ThirdPartyXml, "application/xml");

    internal IResult GetPrivateXml(string code) =>
        PrivateXmls.TryGetValue(code, out var privateXml)
            ? Results.Text(privateXml, "application/xml")
            : Results.NotFound();

    internal IResult GetArchive(string path)
    {
        if (!Archives.TryGetValue(path, out var archivePath))
        {
            return Results.NotFound();
        }

        LastArchivePath = path;
        return Results.Bytes(File.ReadAllBytes(archivePath), "application/zip");
    }
}

internal static class StubLegacyFtbExtensions
{
    /// <summary>Configures the legacy FTB CDN stub on <c>dist.creeper.host</c> over
    /// <see cref="Microsoft.AspNetCore.TestHost.TestServer"/>.</summary>
    public static StubLegacyFtbServer UseLegacyFtbStub(this IWebHostBuilder builder)
    {
        var stub = new StubLegacyFtbServer();
        builder.UseStubEndpoints(endpoints => StubLegacyFtbServer.MapEndpoints(endpoints, () => stub));
        return stub;
    }
}
