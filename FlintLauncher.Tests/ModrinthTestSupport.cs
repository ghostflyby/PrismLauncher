// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FlintLauncher.Tests;

/// <summary>
/// A Modrinth API stub mounted with <see cref="StubModrinthExtensions.UseModrinthStub"/> on
/// api.modrinth.com:
///   POST /v2/version_files          -> {hash: version} for the registered hashes
///   POST /v2/version_files/update   -> same map (update check)
///   GET  /v2/version_file/{hash}    -> single version (VersionFiles[hash]; unknown -> 404)
///   GET  /v2/version/{id}           -> VersionsById[id] (pinned-version dependency lookup)
///   GET  /v2/project/{id}/version   -> ProjectVersions[id] (dependency version list)
///   GET  /v2/project/{id}/description -> DescriptionText
///   GET  /v2/project/{id}           -> Projects[id] (unknown -> 404)
///   GET  /v2/tag/category           -> CategoriesJson
///   GET  /v2/search                 -> {"hits":[]}
///   GET  /v2/&lt;name&gt;                -> Downloads[name] (e.g. mod.bin; unknown -> 404)
/// </summary>
public sealed class StubModrinthServer : IWebHostStub<StubModrinthServer>
{
    public const string BaseUrl = "https://api.modrinth.com/v2";

    public static void MapEndpoints(IEndpointRouteBuilder endpoints, Func<StubModrinthServer> current)
    {
        var api = endpoints.MapGroup("/v2").RequireHost("api.modrinth.com");
        api.MapPost("/version_files", (HttpRequest req) => current().VersionFilesAsync(req));
        api.MapPost("/version_files/update", (HttpRequest req) => current().VersionFilesAsync(req));
        api.MapGet("/version_file/{hash}", (HttpRequest req, string hash) => current().VersionFileAsync(req, hash));
        api.MapGet("/version/{id}", (HttpRequest req, string id) => current().VersionByIdAsync(req, id));
        api.MapGet("/project/{id}/version", (HttpRequest req, string id) => current().ProjectVersionsAsync(req, id));
        api.MapGet("/project/{id}/description", (HttpRequest req, string id) => current().DescriptionAsync(req, id));
        api.MapGet("/project/{id}", (HttpRequest req, string id) => current().ProjectAsync(req, id));
        api.MapGet("/tag/category", (HttpRequest req) => current().CategoriesAsync(req));
        api.MapGet("/search", (HttpRequest req) => current().SearchAsync(req));
        api.MapGet("/{name}", (HttpRequest req, string name) => current().DownloadAsync(req, name));
    }

    private readonly Lock _recordLock = new();
    private readonly Dictionary<string, string> _versionFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _projects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _projectVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _versionsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _downloads = new(StringComparer.Ordinal);

    /// <summary>The absolute base URL the stub answers on; payload builders use it for download links.</summary>
    public string Url => BaseUrl;

    public Dictionary<string, string> VersionFiles => _versionFiles;

    public Dictionary<string, string> Projects => _projects;

    /// <summary>Per-project version lists (GET /project/{id}/version), e.g. for dependency lookups.</summary>
    public Dictionary<string, string> ProjectVersions => _projectVersions;

    /// <summary>Single pinned versions (GET /version/{id}).</summary>
    public Dictionary<string, string> VersionsById => _versionsById;

    /// <summary>Payloads served per path suffix, e.g. Downloads["mod.bin"] (missing -> 404).</summary>
    public Dictionary<string, byte[]> Downloads => _downloads;

    public string CategoriesJson { get; set; } = "[]";

    public string? DescriptionText { get; set; } = "";

    /// <summary>"METHOD path" of every request, in order (for endpoint-hit assertions).</summary>
    public List<string> Requests { get; } = [];

    // last request info (single-request tests only)
    public string? LastPath { get; private set; } = "";
    public Dictionary<string, string> LastQuery { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> LastHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> LastDownloadHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[]? LastBody { get; private set; }

    internal async Task<IResult> VersionFilesAsync(HttpRequest request)
    {
        await RecordAsync(request);
        return Results.Bytes(VersionFilesMap(), "application/json");
    }

    internal async Task<IResult> VersionFileAsync(HttpRequest request, string hash)
    {
        await RecordAsync(request);
        return _versionFiles.TryGetValue(hash, out var version)
            ? Results.Text(version, "application/json")
            : Results.NotFound();
    }

    internal async Task<IResult> VersionByIdAsync(HttpRequest request, string id)
    {
        await RecordAsync(request);
        return _versionsById.TryGetValue(id, out var pinned)
            ? Results.Text(pinned, "application/json")
            : Results.NotFound();
    }

    internal async Task<IResult> ProjectVersionsAsync(HttpRequest request, string id)
    {
        await RecordAsync(request);
        return Results.Text(_projectVersions.GetValueOrDefault(id, "[]"), "application/json");
    }

    internal async Task<IResult> DescriptionAsync(HttpRequest request, string id)
    {
        _ = id;
        await RecordAsync(request);
        return Results.Text(DescriptionText ?? "", "text/plain");
    }

    internal async Task<IResult> ProjectAsync(HttpRequest request, string id)
    {
        await RecordAsync(request);
        return _projects.TryGetValue(id, out var project)
            ? Results.Text(project, "application/json")
            : Results.NotFound();
    }

    internal async Task<IResult> CategoriesAsync(HttpRequest request)
    {
        await RecordAsync(request);
        return Results.Text(CategoriesJson, "application/json");
    }

    internal async Task<IResult> SearchAsync(HttpRequest request)
    {
        await RecordAsync(request);
        return Results.Text("""{"hits":[]}""", "application/json");
    }

    internal async Task<IResult> DownloadAsync(HttpRequest request, string name)
    {
        await RecordAsync(request, recordDownloadHeaders: true);
        return _downloads.TryGetValue(name, out var payload)
            ? Results.Bytes(payload)
            : Results.NotFound();
    }

    private async Task RecordAsync(HttpRequest request, bool recordDownloadHeaders = false)
    {
        var path = request.Path.Value + request.QueryString.Value;
        var headers = TestHttp.Headers(request);
        var query = TestHttp.Query(request);
        var body = await TestHttp.ReadBodyAsync(request);

        lock (_recordLock)
        {
            LastPath = path;
            Requests.Add($"{request.Method} {path}");

            LastHeaders.Clear();
            foreach (var (key, value) in headers)
            {
                LastHeaders[key] = value;
            }

            if (recordDownloadHeaders)
            {
                LastDownloadHeaders.Clear();
                foreach (var (key, value) in headers)
                {
                    LastDownloadHeaders[key] = value;
                }
            }

            LastQuery.Clear();
            foreach (var (key, value) in query)
            {
                LastQuery[key] = value;
            }

            LastBody = body.Length == 0 ? null : body;
        }
    }

    private byte[] VersionFilesMap()
    {
        var obj = new JsonObject();
        foreach (var (hash, version) in _versionFiles)
        {
            obj[hash] = JsonNode.Parse(version);
        }

        return Encoding.UTF8.GetBytes(obj.ToJsonString());
    }
}

internal static class StubModrinthExtensions
{
    /// <summary>Configures the Modrinth API stub on <c>api.modrinth.com</c> over
    /// <see cref="Microsoft.AspNetCore.TestHost.TestServer"/>.</summary>
    public static StubModrinthServer UseModrinthStub(this IWebHostBuilder builder)
    {
        var stub = new StubModrinthServer();
        builder.UseStubEndpoints(endpoints => StubModrinthServer.MapEndpoints(endpoints, () => stub));
        return stub;
    }
}

/// <summary>
/// Builds a synthetic (formatVersion 1) .mrpack: modrinth.index.json + overrides/options.txt
/// + mods/test.jar, with real sha1/sha512 hashes of the mod content.
/// </summary>
internal sealed class MrPackBuilder
{
    public byte[] ModBytes { get; set; } = "test mod jar content 0123456789"u8.ToArray();
    public string? ModSha1 { get; private set; } = "";
    public string? ModSha512 { get; private set; } = "";
    public byte[]? OptionalBytes { get; private set; }
    public string OptionsTxt { get; } = "soundCategory:music=0\n";
    public string? IndexJson { get; private set; } = "";

    public static MrPackBuilder Create(string baseUrl, bool withOptionalMod = false,
        string modPath = "mods/test.jar", string? dependencies = null)
    {
        var pack = new MrPackBuilder();
        pack.ModSha1 = Convert.ToHexString(SHA1.HashData(pack.ModBytes)).ToLowerInvariant();
        pack.ModSha512 = Convert.ToHexString(SHA512.HashData(pack.ModBytes)).ToLowerInvariant();

        var files = new JsonArray();

        var mainFile = new JsonObject
        {
            ["path"] = modPath,
            ["hashes"] = new JsonObject
            {
                ["sha1"] = pack.ModSha1,
                ["sha512"] = pack.ModSha512,
            },
            ["env"] = new JsonObject
            {
                ["client"] = "required",
                ["server"] = "required",
            },
            ["downloads"] = new JsonArray(JsonValue.Create($"{baseUrl}/mod.bin")),
            ["fileSize"] = pack.ModBytes.Length,
        };
        files.Add((JsonNode?)mainFile);

        if (withOptionalMod)
        {
            pack.OptionalBytes = "optional mod content"u8.ToArray();
            files.Add((JsonNode?)new JsonObject
            {
                ["path"] = "mods/optional.jar",
                ["hashes"] = new JsonObject
                {
                    ["sha1"] = Convert.ToHexString(SHA1.HashData(pack.OptionalBytes)).ToLowerInvariant(),
                    ["sha512"] = Convert.ToHexString(SHA512.HashData(pack.OptionalBytes)).ToLowerInvariant(),
                },
                ["env"] = new JsonObject
                {
                    ["client"] = "optional",
                    ["server"] = "unsupported",
                },
                ["downloads"] = new JsonArray(JsonValue.Create($"{baseUrl}/optional.bin")),
                ["fileSize"] = pack.OptionalBytes.Length,
            });
        }

        var index = new JsonObject
        {
            ["formatVersion"] = 1,
            ["game"] = "minecraft",
            ["name"] = "Test Pack",
            ["versionId"] = "1.0.0",
            ["summary"] = "A synthetic test pack",
            ["files"] = files,
            ["dependencies"] = JsonNode.Parse(dependencies ?? """{"minecraft":"1.20.1","fabric-loader":"0.14.21"}"""),
        };
        pack.IndexJson = index.ToJsonString();
        return pack;
    }

    /// <summary>The version JSON the API stub answers with for the mod's sha512.</summary>
    public static string VersionJson(string baseUrl, MrPackBuilder pack, string versionNumber = "1.0.0",
        string versionId = "verId1")
    {
        return new JsonObject
        {
            ["id"] = versionId,
            ["project_id"] = "projId1",
            ["date_published"] = "2023-01-01T00:00:00Z",
            ["game_versions"] = new JsonArray("1.20.1"),
            ["loaders"] = new JsonArray("fabric"),
            ["name"] = $"Test Mod {versionNumber}",
            ["version_number"] = versionNumber,
            ["version_type"] = "release",
            ["files"] = new JsonArray(
                new JsonObject
                {
                    ["url"] = $"{baseUrl}/mod.bin",
                    ["filename"] = "test.jar",
                    ["primary"] = true,
                    ["size"] = pack.ModBytes.Length,
                    ["hashes"] = new JsonObject
                    {
                        ["sha1"] = pack.ModSha1,
                        ["sha512"] = pack.ModSha512,
                    },
                }),
            ["dependencies"] = new JsonArray(),
        }.ToJsonString();
    }

    /// <summary>The project JSON the API stub answers with for projId1.</summary>
    public static string ProjectJson()
    {
        return new JsonObject
        {
            ["id"] = "projId1",
            ["slug"] = "test-mod",
            ["title"] = "Test Mod",
            ["description"] = "A synthetic mod",
            ["body"] = "A synthetic mod body",
            ["status"] = "approved",
            ["project_type"] = "mod",
            ["client_side"] = "required",
            ["server_side"] = "required",
            ["icon_url"] = "",
        }.ToJsonString();
    }

    /// <summary>Write the .mrpack zip (index at the root, overrides/ and mods/ content).</summary>
    public bool WriteZip(string path)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-mrpack-src-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "overrides"));
            Directory.CreateDirectory(Path.Combine(dir, "mods"));
            File.WriteAllText(Path.Combine(dir, "modrinth.index.json"), IndexJson);
            File.WriteAllText(Path.Combine(dir, "overrides", "options.txt"), OptionsTxt);
            File.WriteAllBytes(Path.Combine(dir, "mods", "test.jar"), ModBytes);
            if (OptionalBytes is { } optionalBytes)
            {
                File.WriteAllBytes(Path.Combine(dir, "mods", "optional.jar"), optionalBytes);
            }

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
