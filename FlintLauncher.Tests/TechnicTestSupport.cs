// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.IO.Compression;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace FlintLauncher.Tests;

/// <summary>
/// A Technic Platform + Solder stub mounted with <see cref="StubTechnicExtensions.UseTechnicStub"/>
/// on api.technicpack.net:
///   GET /trending?build=...            -> SearchListJson
///   GET /search?build=...&amp;q=...        -> SearchListJson
///   GET /modpack/{slug}?build=...      -> PackMetaJson[slug] (Platform metadata)
///   GET /modpack/{slug}                -> SolderPackJson[slug] (Solder build listing)
///   GET /modpack/{slug}/{build}        -> SolderBuildJson["{slug}/{build}"]
///   GET /&lt;anything else&gt;               -> Downloads[last path segment]
/// </summary>
public sealed class StubTechnicServer : IWebHostStub<StubTechnicServer>
{
    public const string BaseUrl = "https://api.technicpack.net/";

    public static void MapEndpoints(IEndpointRouteBuilder endpoints, Func<StubTechnicServer> current)
    {
        var api = endpoints.MapGroup("").RequireHost("api.technicpack.net");
        api.MapGet("/trending", (HttpContext ctx) => current().Search(ctx));
        api.MapGet("/search", (HttpContext ctx) => current().Search(ctx));
        api.MapGet("/modpack/{slug}", (HttpContext ctx, string slug) => current().Pack(ctx, slug));
        api.MapGet("/modpack/{slug}/{build}", (HttpContext ctx, string slug, string build) => current().Build(ctx, slug, build));
        api.MapGet("/{**path}", (HttpContext ctx, string path) => current().Download(ctx, path));
    }

    private readonly Lock _recordLock = new();

    /// <summary>The absolute base URL the stub answers on; payload builders use it for download links.</summary>
    public string Url => BaseUrl;

    public string SearchListJson { get; set; } = """{"modpacks":[]}""";

    /// <summary>Platform pack metadata, keyed by slug (answered when a ?build= query is present).</summary>
    public Dictionary<string, string> PackMetaJson { get; } = new(StringComparer.Ordinal);

    /// <summary>Solder build listing (recommended/latest/builds), keyed by slug.</summary>
    public Dictionary<string, string> SolderPackJson { get; } = new(StringComparer.Ordinal);

    /// <summary>Solder build (minecraft + mods), keyed by "{slug}/{build}".</summary>
    public Dictionary<string, string> SolderBuildJson { get; } = new(StringComparer.Ordinal);

    /// <summary>Payloads served per path segment name, e.g. Downloads["moda.zip"].</summary>
    public Dictionary<string, byte[]> Downloads { get; } = new(StringComparer.Ordinal);

    // last request info
    public string? LastPath { get; private set; } = "";
    public Dictionary<string, string> LastQuery { get; } = new(StringComparer.Ordinal);

    internal IResult Search(HttpContext ctx)
    {
        Record(ctx);
        return Results.Text(SearchListJson, "application/json");
    }

    internal IResult Pack(HttpContext ctx, string slug)
    {
        Record(ctx);
        if (ctx.Request.Query.ContainsKey("build"))
        {
            return PackMetaJson.TryGetValue(slug, out var metaJson)
                ? Results.Text(metaJson, "application/json")
                : Results.NotFound();
        }

        return SolderPackJson.TryGetValue(slug, out var packJson)
            ? Results.Text(packJson, "application/json")
            : Results.NotFound();
    }

    internal IResult Build(HttpContext ctx, string slug, string build)
    {
        Record(ctx);
        return SolderBuildJson.TryGetValue($"{slug}/{build}", out var buildJson)
            ? Results.Text(buildJson, "application/json")
            : Results.NotFound();
    }

    internal IResult Download(HttpContext ctx, string path)
    {
        Record(ctx);
        var name = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return Downloads.TryGetValue(name, out var payload)
            ? Results.Bytes(payload)
            : Results.NotFound();
    }

    private void Record(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value + ctx.Request.QueryString.Value;
        var query = TestHttp.Query(ctx.Request);
        lock (_recordLock)
        {
            LastPath = path;
            LastQuery.Clear();
            foreach (var (key, value) in query)
            {
                LastQuery[key] = value;
            }
        }
    }
}

internal static class StubTechnicExtensions
{
    /// <summary>Configures the Technic Platform and Solder stub on <c>api.technicpack.net</c>
    /// over <see cref="Microsoft.AspNetCore.TestHost.TestServer"/>.</summary>
    public static StubTechnicServer UseTechnicStub(this IWebHostBuilder builder)
    {
        var stub = new StubTechnicServer();
        builder.UseStubEndpoints(endpoints => StubTechnicServer.MapEndpoints(endpoints, () => stub));
        return stub;
    }
}

/// <summary>Builds synthetic Technic zip modpacks with the three processor "flavors".</summary>
internal sealed class TechnicZipPackBuilder
{
    /// <summary>version.json content for the bin/version.json flavor (or inside modpack.jar).</summary>
    public string VersionJson { get; init; } =
        """{"inheritsFrom":"1.20.1","id":"technic-test","libraries":[{"name":"net.minecraftforge:forge:1.20.1-42.0.0"}]}""";

    /// <summary>fmlversion.properties content ("" = omit the file).</summary>
    public string? FmlVersionProperties { get; init; } = "";

    /// <summary>forgeversion.properties content ("" = omit the file; jar flavor without version.json).</summary>
    public string? ForgeVersionProperties { get; init; } = "";

    /// <summary>Whether the pack carries bin/modpack.jar (instead of bin/version.json).</summary>
    public bool WithModpackJar { get; init; }

    /// <summary>Whether the pack carries bin/version.json (false + no jar = the "vanilla" flavor).</summary>
    public bool WithVersionJson { get; init; } = true;

    /// <summary>Whether modpack.jar embeds its own version.json.</summary>
    public bool JarEmbedsVersionJson { get; init; }

    public string OptionsTxt { get; set; } = "technic=1\n";

    /// <summary>Writes the pack zip; returns false on compression failure.</summary>
    public bool WriteZip(string path)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-technic-src-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "modpack"));
            File.WriteAllText(Path.Combine(dir, "modpack", "options.txt"), OptionsTxt);

            if (WithModpackJar)
            {
                Directory.CreateDirectory(Path.Combine(dir, "bin"));
                var jarPath = Path.Combine(dir, "bin", "modpack.jar");
                WriteModpackJar(jarPath);
            }
            else if (WithVersionJson)
            {
                Directory.CreateDirectory(Path.Combine(dir, "bin"));
                File.WriteAllText(Path.Combine(dir, "bin", "version.json"), VersionJson);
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

    private void WriteModpackJar(string jarPath)
    {
        using var stream = new FileStream(jarPath, FileMode.Create);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        if (JarEmbedsVersionJson)
        {
            var entry = zip.CreateEntry("version.json");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(VersionJson);
        }

        if (FmlVersionProperties is { Length: > 0 } fmlProperties)
        {
            var entry = zip.CreateEntry("fmlversion.properties");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(fmlProperties);
        }

        if (ForgeVersionProperties is { Length: > 0 } forgeProperties)
        {
            var entry = zip.CreateEntry("forgeversion.properties");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(forgeProperties);
        }
    }

    /// <summary>A small "Solder mod" zip with content under mods/.</summary>
    public static byte[] BuildSolderModZip(string innerPath, byte[] content)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-solder-mod-{Guid.NewGuid():N}");
        var zipPath = Path.Combine(Path.GetTempPath(), $"flint-solder-mod-zip-{Guid.NewGuid():N}.zip");
        try
        {
            var inner = Path.Combine(dir, innerPath.Replace('/', Path.DirectorySeparatorChar));
            var innerDir = Path.GetDirectoryName(inner);
            Assert.NotNull(innerDir);
            Directory.CreateDirectory(innerDir);
            File.WriteAllBytes(inner, content);
            ZipFile.CreateFromDirectory(dir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
            return File.ReadAllBytes(zipPath);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (DirectoryNotFoundException) { }

            try
            {
                File.Delete(zipPath);
            }
            catch (DirectoryNotFoundException) { }
        }
    }
}
