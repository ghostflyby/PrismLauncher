// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FlintLauncher.ExternalApi.AtLauncher;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FlintLauncher.Tests;

/// <summary>
/// An ATLauncher CDN/API stub mounted with <see cref="StubAtlExtensions.UseAtlStub"/> on
/// api.atlauncher.com and download.nodecdn.net:
///   GET /v1/share-codes/{code}                               -> ShareCodes[code] (missing -> 404)
///   GET /containers/atl/launcher/json/packsnew.json          -> PacksNewJson
///   GET /containers/atl/packs/{safe}/versions/{version}/Configs.json -> ConfigsJson["{safe}/{version}"]
///   GET /containers/atl/packs/{safe}/versions/{version}/Configs.zip  -> ConfigsZip["{safe}/{version}"]
///   GET /containers/atl/&lt;anything else&gt;                       -> Downloads[last path segment]
/// </summary>
public sealed class StubAtlServer : IWebHostStub<StubAtlServer>
{
    public const string BaseUrl = "https://download.nodecdn.net/containers/atl/";

    public static void MapEndpoints(IEndpointRouteBuilder endpoints, Func<StubAtlServer> current)
    {
        endpoints.MapGet("/v1/share-codes/{code}", (string code) => current().ShareCode(code))
            .RequireHost("api.atlauncher.com");

        var cdn = endpoints.MapGroup("/containers/atl").RequireHost("download.nodecdn.net");
        cdn.MapGet("/launcher/json/packsnew.json", () => current().PacksNew());
        cdn.MapGet("/packs/{safe}/versions/{version}/Configs.json",
            (string safe, string version) => current().GetConfigsJson(safe, version));
        cdn.MapGet("/packs/{safe}/versions/{version}/Configs.zip",
            (string safe, string version) => current().GetConfigsZip(safe, version));
        cdn.MapGet("/{**path}", (string path) => current().Download(path));
    }

    /// <summary>The absolute base URL the stub answers on; payload builders use it for download links.</summary>
    public string Url => BaseUrl;

    public string PacksNewJson { get; set; } = "[]";

    /// <summary>Keyed by "{safeName}/{versionName}".</summary>
    public Dictionary<string, string> ConfigsJson { get; } = new(StringComparer.Ordinal);

    /// <summary>Keyed by "{safeName}/{versionName}".</summary>
    public Dictionary<string, byte[]> ConfigsZip { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> ShareCodes { get; } = new(StringComparer.Ordinal);

    /// <summary>Payloads served per path segment name, e.g. Downloads["required.jar"].</summary>
    public Dictionary<string, byte[]> Downloads { get; } = new(StringComparer.Ordinal);

    internal IResult PacksNew() => Results.Text(PacksNewJson, "application/json");

    internal IResult ShareCode(string code) =>
        ShareCodes.TryGetValue(code, out var shareCode)
            ? Results.Text(shareCode, "application/json")
            : Results.NotFound();

    internal IResult GetConfigsJson(string safe, string version) =>
        ConfigsJson.TryGetValue($"{safe}/{version}", out var configsJson)
            ? Results.Text(configsJson, "application/json")
            : Results.NotFound();

    internal IResult GetConfigsZip(string safe, string version) =>
        ConfigsZip.TryGetValue($"{safe}/{version}", out var configsZip)
            ? Results.Bytes(configsZip, "application/zip")
            : Results.NotFound();

    internal IResult Download(string path)
    {
        var name = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return Downloads.TryGetValue(name, out var payload)
            ? Results.Bytes(payload)
            : Results.NotFound();
    }
}

internal static class StubAtlExtensions
{
    /// <summary>Configures the ATLauncher CDN and API stub on the official hosts over
    /// <see cref="Microsoft.AspNetCore.TestHost.TestServer"/>.</summary>
    public static StubAtlServer UseAtlStub(this IWebHostBuilder builder)
    {
        var stub = new StubAtlServer();
        builder.UseStubEndpoints(endpoints => StubAtlServer.MapEndpoints(endpoints, () => stub));
        return stub;
    }
}

/// <summary>
/// Builds a synthetic ATLauncher pack version: Configs.json (loader/mods/configs) with real
/// checksums, a Configs.zip holding config/test.cfg and the mod payloads it references.
/// </summary>
internal sealed class AtlPackFixture
{
    public string PackName { get; set; } = "Test Pack";
    public string SafeName => AtLauncherPackIndex.SafePackName(PackName);
    public string VersionName { get; set; } = "1.0.0";
    public string Minecraft { get; set; } = "1.20.1";

    /// <summary>The loader JSON injected verbatim into Configs.json ("" = none).</summary>
    public string LoaderJson { get; set; } = "";

    public byte[] RequiredModBytes { get; set; } = "atl required mod payload 0123456789"u8.ToArray();
    public byte[] OptionalSelectedBytes { get; set; } = "atl optional selected payload"u8.ToArray();
    public byte[] OptionalUnselectedBytes { get; set; } = "atl optional unselected payload"u8.ToArray();
    public byte[] JarModBytes { get; set; } = "atl legacy jar mod payload"u8.ToArray();
    public string ConfigTxt { get; set; } = "atlastest=1\n";

    public string? RequiredModMd5 { get; private set; } = "";
    public string? OptionalSelectedMd5 { get; private set; } = "";
    public string? OptionalUnselectedMd5 { get; private set; } = "";
    public string? JarModMd5 { get; private set; } = "";
    public string? ConfigsSha1 { get; private set; } = "";
    public byte[] ConfigsZipBytes { get; private set; } = [];

    public string? ConfigsJson { get; set; } = "";

    public static AtlPackFixture Create(string? loaderJson = null)
    {
        var fixture = new AtlPackFixture();
        fixture.RequiredModMd5 = Md5(fixture.RequiredModBytes);
        fixture.OptionalSelectedMd5 = Md5(fixture.OptionalSelectedBytes);
        fixture.OptionalUnselectedMd5 = Md5(fixture.OptionalUnselectedBytes);
        fixture.JarModMd5 = Md5(fixture.JarModBytes);

        // build Configs.zip (config/test.cfg)
        var srcDir = Path.Combine(Path.GetTempPath(), $"flint-atl-src-{Guid.NewGuid():N}");
        var zipPath = Path.Combine(Path.GetTempPath(), $"flint-atl-configs-{Guid.NewGuid():N}.zip");
        try
        {
            Directory.CreateDirectory(Path.Combine(srcDir, "config"));
            File.WriteAllText(Path.Combine(srcDir, "config", "test.cfg"), fixture.ConfigTxt);
            ZipFile.CreateFromDirectory(srcDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
            fixture.ConfigsZipBytes = File.ReadAllBytes(zipPath);
        }
        finally
        {
            try
            {
                Directory.Delete(srcDir, recursive: true);
            }
            catch (DirectoryNotFoundException) { }

            try
            {
                File.Delete(zipPath);
            }
            catch (DirectoryNotFoundException) { }
        }

        fixture.ConfigsSha1 = Convert.ToHexString(SHA1.HashData(fixture.ConfigsZipBytes)).ToLowerInvariant();

        var mods = new JsonArray(
            new JsonObject
            {
                ["name"] = "Required Mod",
                ["version"] = "1.0",
                ["url"] = "mods/required.jar",
                ["file"] = "required.jar",
                ["md5"] = fixture.RequiredModMd5,
                ["download"] = "server",
                ["type"] = "mods",
                ["client"] = true,
                ["optional"] = false,
                ["description"] = "A required mod",
            },
            new JsonObject
            {
                ["name"] = "Optional Selected",
                ["version"] = "1.0",
                ["url"] = "mods/optsel.jar",
                ["file"] = "optsel.jar",
                ["md5"] = fixture.OptionalSelectedMd5,
                ["download"] = "server",
                ["type"] = "mods",
                ["client"] = true,
                ["optional"] = true,
                ["selected"] = false,
                ["description"] = "An optional mod the user picks",
            },
            new JsonObject
            {
                ["name"] = "Optional Unselected",
                ["version"] = "1.0",
                ["url"] = "mods/optunsel.jar",
                ["file"] = "optunsel.jar",
                ["md5"] = fixture.OptionalUnselectedMd5,
                ["download"] = "server",
                ["type"] = "mods",
                ["client"] = true,
                ["optional"] = true,
                ["selected"] = false,
            },
            new JsonObject
            {
                ["name"] = "Legacy Jar Mod",
                ["version"] = "1.0",
                ["url"] = "jarmods/legacy.jar",
                ["file"] = "legacy.jar",
                ["md5"] = fixture.JarModMd5,
                ["download"] = "server",
                ["type"] = "jar",
                ["client"] = true,
                ["optional"] = false,
            });

        var configsObj = new JsonObject
        {
            ["version"] = fixture.VersionName,
            ["minecraft"] = fixture.Minecraft,
            ["noConfigs"] = false,
            ["mods"] = mods,
            ["configs"] = new JsonObject
            {
                ["filesize"] = fixture.ConfigsZipBytes.Length,
                ["sha1"] = fixture.ConfigsSha1,
            },
        };
        if (loaderJson is not null)
        {
            configsObj["loader"] = JsonNode.Parse(loaderJson);
        }

        fixture.ConfigsJson = configsObj.ToJsonString();
        return fixture;
    }

    public void Register(StubAtlServer server)
    {
        server.ConfigsJson[$"{SafeName}/{VersionName}"] = ConfigsJson ?? "";
        server.ConfigsZip[$"{SafeName}/{VersionName}"] = ConfigsZipBytes;
        server.Downloads["required.jar"] = RequiredModBytes;
        server.Downloads["optsel.jar"] = OptionalSelectedBytes;
        server.Downloads["optunsel.jar"] = OptionalUnselectedBytes;
        server.Downloads["legacy.jar"] = JarModBytes;
    }

    public static string Md5(byte[] data) =>
        Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant();
}
