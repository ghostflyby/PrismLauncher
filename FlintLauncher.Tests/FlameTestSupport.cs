// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.IO.Compression;
using System.Text.Json.Nodes;
using FlintLauncher.Core.ModPlatform.Hashing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace FlintLauncher.Tests;

/// <summary>
/// A CurseForge API stub mounted with <see cref="StubFlameExtensions.UseFlameStub"/> on
/// api.curseforge.com:
///   POST /v1/fingerprints                     -> FingerprintJson
///   POST /v1/mods/files                       -> FilesJson (batch file fetch)
///   POST /v1/mods                             -> ProjectsJson (batch project fetch)
///   GET  /v1/mods/search                      -> SearchJson
///   GET  /v1/categories                       -> CategoriesJson
///   GET  /v1/mods/{a}/files/{f:long}/changelog -> ChangelogJson
///   GET  /v1/mods/{id}/description            -> DescriptionJson
///   GET  /v1/mods/{a}/files                   -> FilesJson (version list for update checks)
///   GET  /v1/mods/{a}/files/{f:long}          -> FileJson
///   GET  /v1/mods/{id}                        -> ProjectJson (single project: {"data":{...}})
///   GET  /v1/&lt;name&gt;                          -> Downloads[name] (e.g. mod.bin; missing -> 404)
/// </summary>
public sealed class StubFlameServer : IWebHostStub<StubFlameServer>
{
    public const string BaseUrl = "https://api.curseforge.com/v1";

    public static void MapEndpoints(IEndpointRouteBuilder endpoints, Func<StubFlameServer> current)
    {
        var api = endpoints.MapGroup("/v1").RequireHost("api.curseforge.com");
        api.MapPost("/fingerprints", (HttpRequest req) =>
        {
            var stub = current();
            return stub.JsonAsync(req, stub.FingerprintJson);
        });
        api.MapPost("/mods/files", (HttpRequest req) =>
        {
            var stub = current();
            return stub.JsonAsync(req, stub.FilesJson);
        });
        api.MapPost("/mods", (HttpRequest req) =>
        {
            var stub = current();
            return stub.JsonAsync(req, stub.ProjectsJson);
        });
        api.MapGet("/mods/search", (HttpRequest req) =>
        {
            var stub = current();
            return stub.JsonAsync(req, stub.SearchJson);
        });
        api.MapGet("/categories", (HttpRequest req) =>
        {
            var stub = current();
            return stub.JsonAsync(req, stub.CategoriesJson);
        });
        api.MapGet("/mods/{addonId}/files/{fileId:long}/changelog", (HttpRequest req) =>
        {
            var stub = current();
            return stub.JsonAsync(req, stub.ChangelogJson);
        });
        api.MapGet("/mods/{id}/description", (HttpRequest req) =>
        {
            var stub = current();
            return stub.JsonAsync(req, stub.DescriptionJson);
        });
        api.MapGet("/mods/{addonId}/files/{fileId:long}", (HttpRequest req) =>
        {
            var stub = current();
            return stub.JsonAsync(req, stub.FileJson);
        });
        api.MapGet("/mods/{addonId}/files", (HttpRequest req) =>
        {
            var stub = current();
            return stub.JsonAsync(req, stub.FilesJson);
        });
        api.MapGet("/mods/{id}", (HttpRequest req) =>
        {
            var stub = current();
            return stub.JsonAsync(req, stub.ProjectJson);
        });
        api.MapGet("/{name}", (HttpRequest req, string name) => current().DownloadAsync(req, name));
    }

    private readonly Lock _recordLock = new();

    /// <summary>The absolute base URL the stub answers on; payload builders use it for download links.</summary>
    public string Url => BaseUrl;

    public string FingerprintJson { get; set; } = """{"data":{"exactMatches":[]}}""";
    public string FilesJson { get; set; } = """{"data":[]}""";
    public string ProjectsJson { get; set; } = """{"data":[]}""";
    public string ProjectJson { get; set; } = """{"data":{}}""";
    public string SearchJson { get; set; } = """{"data":[]}""";
    public string CategoriesJson { get; set; } = """{"data":[]}""";
    public string ChangelogJson { get; set; } = """{"data":"changelog text"}""";
    public string DescriptionJson { get; set; } = """{"data":"description text"}""";
    public string FileJson { get; set; } = "{}";

    /// <summary>Payloads served per path suffix, e.g. Downloads["mod.bin"] (missing -> 404).</summary>
    public Dictionary<string, byte[]> Downloads { get; } = new(StringComparer.Ordinal);

    /// <summary>"METHOD path" of every request, in order (for endpoint-hit assertions).</summary>
    public List<string> Requests { get; } = [];

    // last request info (single-request tests only)
    public string? LastPath { get; private set; } = "";
    public Dictionary<string, string> LastQuery { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> LastHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[]? LastBody { get; private set; }

    internal async Task<IResult> JsonAsync(HttpRequest request, string json)
    {
        await RecordAsync(request);
        return Results.Text(json, "application/json");
    }

    internal async Task<IResult> DownloadAsync(HttpRequest request, string name)
    {
        await RecordAsync(request);
        return Downloads.TryGetValue(name, out var payload)
            ? Results.Bytes(payload)
            : Results.NotFound();
    }

    private async Task RecordAsync(HttpRequest request)
    {
        var encodedUrl = request.GetEncodedUrl();
        var requestLine = $"{request.Method} {request.Path.Value}{request.QueryString.Value}";
        var headers = TestHttp.Headers(request);
        var query = TestHttp.Query(request);
        var body = await TestHttp.ReadBodyAsync(request);

        lock (_recordLock)
        {
            LastPath = encodedUrl;
            Requests.Add(requestLine);

            LastHeaders.Clear();
            foreach (var (key, value) in headers)
            {
                LastHeaders[key] = value;
            }

            LastQuery.Clear();
            foreach (var (key, value) in query)
            {
                LastQuery[key] = value;
            }

            LastBody = body.Length == 0 ? null : body;
        }
    }
}

internal static class StubFlameExtensions
{
    /// <summary>Configures the CurseForge API stub on <c>api.curseforge.com</c> over
    /// <see cref="Microsoft.AspNetCore.TestHost.TestServer"/>.</summary>
    public static StubFlameServer UseFlameStub(this IWebHostBuilder builder)
    {
        var stub = new StubFlameServer();
        builder.UseStubEndpoints(endpoints => StubFlameServer.MapEndpoints(endpoints, () => stub));
        return stub;
    }
}

/// <summary>Shared JSON templates for CurseForge file/project/fingerprint payloads.</summary>
internal static class FlamePayloads
{
    /// <summary>A CurseForge "file" object (the shape of loadIndexedPackVersion's input).</summary>
    public static string FileJson(string baseUrl,
        long modId = 123,
        long fileId = 456,
        string displayName = "Test Mod 1.0",
        string fileName = "test.jar",
        string fileDate = "2023-01-01T00:00:00Z",
        int releaseType = 1,
        string? downloadUrlPath = "mod.bin",
        string? gameVersions = null,
        string? sha1 = null,
        string? dependencies = null,
        long? fileFingerprint = null,
        bool isAvailable = true)
    {
        var versions = new JsonArray();
        var versionNodes = JsonNode.Parse(gameVersions ?? """["1.18.2", "forge"]""")?.AsArray();
        Assert.NotNull(versionNodes);
        foreach (var v in versionNodes)
        {
            versions.Add(v?.DeepClone());
        }

        var hashes = new JsonArray();
        if (sha1 is not null)
        {
            hashes.Add((JsonNode?)new JsonObject { ["value"] = sha1, ["algo"] = 1 });
        }

        var obj = new JsonObject
        {
            ["id"] = fileId,
            ["modId"] = modId,
            ["displayName"] = displayName,
            ["fileName"] = fileName,
            ["fileDate"] = fileDate,
            ["releaseType"] = releaseType,
            ["gameVersions"] = versions,
            ["downloadUrl"] = downloadUrlPath is null ? null : $"{baseUrl}/{downloadUrlPath}",
            ["hashes"] = hashes,
            ["dependencies"] = JsonNode.Parse(dependencies ?? "[]")?.DeepClone(),
            ["fileFingerprint"] = fileFingerprint ?? fileId,
            ["isAvailable"] = isAvailable,
        };
        return obj.ToJsonString();
    }

    /// <summary>The /fingerprints response for a set of (fingerprint -> file json) matches
    /// (each match wrapped in the {"id", "file"} object of the real response).</summary>
    public static string FingerprintJson(IReadOnlyDictionary<string, string> matches)
    {
        var arr = new JsonArray();
        foreach (var (fingerprint, fileJson) in matches)
        {
            arr.Add((JsonNode?)new JsonObject
            {
                ["id"] = long.TryParse(fingerprint, out var fp) ? fp : 0,
                ["file"] = JsonNode.Parse(fileJson),
            });
        }

        return new JsonObject
        {
            ["data"] = new JsonObject { ["exactMatches"] = arr },
        }.ToJsonString();
    }

    /// <summary>A CurseForge "project" object (the shape of loadIndexedPack's input).</summary>
    public static string ProjectJson(long id = 123,
        string name = "Test Mod",
        string slug = "test-mod",
        string websiteUrl = "https://www.curseforge.com/projects/test-mod",
        long classId = 6,
        string authors = """[{ "name": "alice", "url": "https://www.curseforge.com/members/alice" }]""")
    {
        var obj = new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["slug"] = slug,
            ["summary"] = "A synthetic mod",
            ["classId"] = classId,
            ["links"] = new JsonObject { ["websiteUrl"] = websiteUrl },
            ["authors"] = JsonNode.Parse(authors)?.DeepClone(),
            ["logo"] = new JsonObject { ["title"] = "logo", ["thumbnailUrl"] = "", ["url"] = "" },
        };
        return obj.ToJsonString();
    }

    /// <summary>The murmur2 fingerprint of some content, as a decimal string.</summary>
    public static string Murmur(byte[] bytes) => HashUtils.Hash(bytes, Algorithm.Murmur2);
}

/// <summary>
/// Builds a synthetic CurseForge manifest.zip payload: manifest.json + overrides/ content.
/// </summary>
internal sealed class FlamePackBuilder
{
    public byte[] ModBytes { get; set; } = "test flame mod jar content 0123456789"u8.ToArray();
    public string OptionsTxt { get; } = "flameOption:1\n";
    public string ConfigTxt { get; } = "key=value\n";
    public string? ManifestJson { get; private set; } = "";

    public static FlamePackBuilder Create(long projectId = 123, long fileId = 456,
        string mcVersion = "1.18.2", string loader = "forge-40.1.0", int? recommendedRam = null)
    {
        var pack = new FlamePackBuilder();
        var manifest = new JsonObject
        {
            ["manifestType"] = "minecraftModpack",
            ["manifestVersion"] = 1,
            ["name"] = "Test Flame Pack",
            ["version"] = "1.0.0",
            ["author"] = "tester",
            ["minecraft"] = new JsonObject
            {
                ["version"] = mcVersion,
                ["modLoaders"] = new JsonArray(new JsonObject
                {
                    ["id"] = loader,
                    ["primary"] = true,
                }),
                ["recommendedRam"] = recommendedRam,
            },
            ["files"] = new JsonArray(new JsonObject
            {
                ["projectID"] = projectId,
                ["fileID"] = fileId,
                ["required"] = true,
            }),
            ["overrides"] = "overrides",
        };
        pack.ManifestJson = manifest.ToJsonString();
        return pack;
    }

    /// <summary>Write the manifest.zip (manifest.json at the root + overrides/ content).</summary>
    public bool WriteZip(string path)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-flame-src-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "overrides", "config"));
            Directory.CreateDirectory(Path.Combine(dir, "overrides", "mods"));
            File.WriteAllText(Path.Combine(dir, "manifest.json"), ManifestJson);
            File.WriteAllText(Path.Combine(dir, "overrides", "options.txt"), OptionsTxt);
            File.WriteAllText(Path.Combine(dir, "overrides", "config", "settings.txt"), ConfigTxt);
            File.WriteAllBytes(Path.Combine(dir, "overrides", "mods", "override.jar"), ModBytes);
            ZipFile.CreateFromDirectory(dir, path, CompressionLevel.Optimal, includeBaseDirectory: false);
            return true;
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (DirectoryNotFoundException) { }
        }
    }
}
