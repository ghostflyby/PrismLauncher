// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FlintLauncher.Tests;

/// <summary>
/// An FTB App API stub mounted with <see cref="StubFtbExtensions.UseFtbStub"/> on
/// api.feed-the-beast.com:
///   GET /v1/modpacks/public/modpack/all             -> ModpacksIndexJson
///   GET /v1/modpacks/public/modpack/{id}            -> Modpacks[id] (missing -> 404)
///   GET /v1/modpacks/public/modpack/{id}/{version}  -> Versions["{id}/{version}"] (missing -> 404)
///   GET /v1/modpacks/public/&lt;anything else&gt;         -> Downloads[last path segment] (missing -> 404)
/// </summary>
public sealed class StubFtbServer : IWebHostStub<StubFtbServer>
{
    public const string BaseUrl = "https://api.feed-the-beast.com/v1/modpacks/public";

    public static void MapEndpoints(IEndpointRouteBuilder endpoints, Func<StubFtbServer> current)
    {
        var api = endpoints.MapGroup("/v1/modpacks/public").RequireHost("api.feed-the-beast.com");
        api.MapGet("/modpack/all", () => current().Index());
        api.MapGet("/modpack/{id}", (string id) => current().Modpack(id));
        api.MapGet("/modpack/{id}/{version}", (string id, string version) => current().Version(id, version));
        api.MapGet("/{**path}", (string path) => current().Download(path));
    }

    /// <summary>The absolute base URL the stub answers on; payload builders use it for download links.</summary>
    public string Url => BaseUrl;

    public string ModpacksIndexJson { get; set; } = """{"packs":[]}""";

    /// <summary>Keyed by pack id.</summary>
    public Dictionary<string, string> Modpacks { get; } = new(StringComparer.Ordinal);

    /// <summary>Keyed by "{packId}/{versionId}".</summary>
    public Dictionary<string, string> Versions { get; } = new(StringComparer.Ordinal);

    /// <summary>Payloads served per path segment name, e.g. Downloads["testmod.jar"].</summary>
    public Dictionary<string, byte[]> Downloads { get; } = new(StringComparer.Ordinal);

    internal IResult Index() => Results.Text(ModpacksIndexJson, "application/json");

    internal IResult Modpack(string id) =>
        Modpacks.TryGetValue(id, out var modpackJson)
            ? Results.Text(modpackJson, "application/json")
            : Results.NotFound();

    internal IResult Version(string id, string version) =>
        Versions.TryGetValue($"{id}/{version}", out var versionJson)
            ? Results.Text(versionJson, "application/json")
            : Results.NotFound();

    internal IResult Download(string path)
    {
        var name = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return Downloads.TryGetValue(name, out var payload)
            ? Results.Bytes(payload)
            : Results.NotFound();
    }
}

internal static class StubFtbExtensions
{
    /// <summary>Configures the FTB App API stub on <c>api.feed-the-beast.com</c> over
    /// <see cref="Microsoft.AspNetCore.TestHost.TestServer"/>.</summary>
    public static StubFtbServer UseFtbStub(this IWebHostBuilder builder)
    {
        var stub = new StubFtbServer();
        builder.UseStubEndpoints(endpoints => StubFtbServer.MapEndpoints(endpoints, () => stub));
        return stub;
    }
}

/// <summary>
/// Builds a synthetic FTB App API pack (/modpack/{id} description + /modpack/{id}/{version}
/// payload) with real sha1 checksums and a direct-download mod, a config file, a
/// CurseForge-only file (resolved through the Flame layer) and a server-only file.
/// </summary>
internal sealed class FtbPackFixture
{
    public const int PackId = 42;
    public const int VersionId = 4242;

    public string PackName { get; set; } = "Test FTB Pack";
    public string VersionName { get; set; } = "1.0.0";
    public string Minecraft { get; set; } = "1.18.2";
    public string ForgeVersion { get; set; } = "40.1.0";

    public byte[] ModBytes { get; set; } = "ftb direct mod payload 0123456789"u8.ToArray();
    public byte[] ConfigBytes { get; set; } = "ftbtest=1\n"u8.ToArray();
    public byte[] ServerOnlyBytes { get; set; } = "ftb server-only payload"u8.ToArray();

    public string? ModSha1 { get; private set; } = "";
    public string ConfigSha1 { get; private set; } = "";
    public string ServerOnlySha1 { get; private set; } = "";

    public string? PackJson { get; private set; } = "";
    public string? VersionJson { get; private set; } = "";

    public static FtbPackFixture Create()
    {
        var fixture = new FtbPackFixture();
        fixture.ModSha1 = Sha1(fixture.ModBytes);
        fixture.ConfigSha1 = Sha1(fixture.ConfigBytes);
        fixture.ServerOnlySha1 = Sha1(fixture.ServerOnlyBytes);

        fixture.PackJson = new JsonObject
        {
            ["id"] = PackId,
            ["name"] = fixture.PackName,
            ["synopsis"] = "a synthetic pack",
            ["description"] = "a synthetic pack description",
            ["type"] = "public",
            ["featured"] = true,
            ["installs"] = 100,
            ["plays"] = 200,
            ["updated"] = 1600000000,
            ["refreshed"] = 1600000001,
            ["art"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = 1,
                    ["url"] = "https://example.invalid/logo.png",
                    ["type"] = "square",
                    ["width"] = 100,
                    ["height"] = 100,
                    ["compressed"] = false,
                    ["sha1"] = "0123456789012345678901234567890123456789",
                    ["size"] = 1234,
                    ["updated"] = 1600000000,
                }),
            ["authors"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = 7,
                    ["name"] = "tester",
                    ["type"] = "owner",
                    ["website"] = "https://example.invalid/~tester",
                    ["updated"] = 1600000000,
                }),
            ["versions"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = VersionId,
                    ["name"] = fixture.VersionName,
                    ["type"] = "Release",
                    ["updated"] = 1600000000,
                    ["specs"] = new JsonObject
                    {
                        ["id"] = 1,
                        ["minimum"] = 2048,
                        ["recommended"] = 4096,
                    },
                },
                new JsonObject
                {
                    ["id"] = VersionId + 1,
                    ["name"] = "1.1.0",
                    ["type"] = "Beta",
                    ["updated"] = 1600000100,
                    ["specs"] = new JsonObject
                    {
                        ["id"] = 1,
                        ["minimum"] = 2048,
                        ["recommended"] = 4096,
                    },
                }),
            ["tags"] = new JsonArray(
                new JsonObject { ["id"] = 3, ["name"] = "magic" }),
        }.ToJsonString();
        return fixture;
    }

    /// <summary>Build the version payload (direct-download URLs pointing at the stub) and
    /// register everything.</summary>
    public void Register(StubFtbServer server)
    {
        VersionJson = new JsonObject
        {
            ["id"] = VersionId,
            ["parent"] = PackId,
            ["name"] = VersionName,
            ["type"] = "Release",
            ["installs"] = 10,
            ["plays"] = 20,
            ["updated"] = 1600000000,
            ["refreshed"] = 1600000001,
            ["specs"] = new JsonObject
            {
                ["id"] = 1,
                ["minimum"] = 2048,
                ["recommended"] = 4096,
            },
            ["targets"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = 1,
                    ["type"] = "game",
                    ["name"] = "minecraft",
                    ["version"] = Minecraft,
                    ["updated"] = 1600000000,
                },
                new JsonObject
                {
                    ["id"] = 2,
                    ["type"] = "modloader",
                    ["name"] = "forge",
                    ["version"] = ForgeVersion,
                    ["updated"] = 1600000000,
                }),
            ["files"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = 1001,
                    ["type"] = "mod",
                    ["path"] = "mods",
                    ["name"] = "testmod.jar",
                    ["version"] = "1.0",
                    ["url"] = $"{server.Url}/testmod.jar",
                    ["sha1"] = ModSha1,
                    ["size"] = ModBytes.Length,
                    ["clientonly"] = true,
                    ["serveronly"] = false,
                    ["optional"] = false,
                    ["updated"] = 1600000000,
                },
                new JsonObject
                {
                    ["id"] = 1002,
                    ["type"] = "config",
                    ["path"] = "config",
                    ["name"] = "test.cfg",
                    ["version"] = "1.0",
                    ["url"] = $"{server.Url}/test.cfg",
                    ["sha1"] = ConfigSha1,
                    ["size"] = ConfigBytes.Length,
                    ["clientonly"] = true,
                    ["serveronly"] = false,
                    ["optional"] = false,
                    ["updated"] = 1600000000,
                },
                // no url + a CurseForge pair: resolved through the Flame layer
                new JsonObject
                {
                    ["id"] = 1003,
                    ["type"] = "mod",
                    ["path"] = "mods",
                    ["name"] = "cfmod.jar",
                    ["version"] = "2.0",
                    ["sha1"] = "",
                    ["size"] = 0,
                    ["clientonly"] = true,
                    ["serveronly"] = false,
                    ["optional"] = false,
                    ["updated"] = 1600000000,
                    ["curseforge"] = new JsonObject
                    {
                        ["project"] = 123,
                        ["file"] = 456,
                    },
                },
                // server-only files are skipped entirely
                new JsonObject
                {
                    ["id"] = 1004,
                    ["type"] = "mod",
                    ["path"] = "mods",
                    ["name"] = "servermod.jar",
                    ["version"] = "3.0",
                    ["sha1"] = ServerOnlySha1,
                    ["size"] = ServerOnlyBytes.Length,
                    ["clientonly"] = false,
                    ["serveronly"] = true,
                    ["optional"] = false,
                    ["updated"] = 1600000000,
                }),
        }.ToJsonString();

        server.ModpacksIndexJson = new JsonObject { ["packs"] = new JsonArray(PackId) }.ToJsonString();
        server.Modpacks[PackId.ToString()] = PackJson ?? "";
        server.Versions[$"{PackId}/{VersionId}"] = VersionJson ?? "";
        server.Downloads["testmod.jar"] = ModBytes;
        server.Downloads["test.cfg"] = ConfigBytes;
    }

    public static string Sha1(byte[] data) =>
        Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();
}
