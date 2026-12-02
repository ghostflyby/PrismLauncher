// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// API-level tests for the ATLauncher endpoints: the packsnew.json
// pass-through (list + per-pack versions), the staged pack install against the stub ATL CDN
// (reusing the AtlTestSupport fixture builders — the endpoint runs the same
// AtLauncherPackInstallTask the core tests drive directly) and the failure surface
// (unknown pack -> 500 creation_failed with the failure cause, validation -> 400).
//
// Every host gets its own AtLauncherClient pointed at the stub (DownloadServerUrl/
// ApiBaseUrl are per-instance state now, so no [Collection] serialization is needed).

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlintLauncher.Core.Validation;
using FlintLauncher.ExternalApi.AtLauncher;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

public class AtLauncherApiEndpointsTests : IDisposable
{
    private readonly StubAtlServer _server = new();
    private readonly AtLauncherClient _api;

    public AtLauncherApiEndpointsTests()
    {
        // both URL hooks point at the stub (note the trailing slash like the C++ defaults)
        _api = new AtLauncherClient(new AtLauncherClientOptions
        {
            DownloadServerUrl = _server.Url + "/",
            ApiBaseUrl = _server.Url + "/",
        });
    }

    public void Dispose()
    {
        _server.Dispose();
    }

    /// <summary>The two-entry packsnew.json index fixture (public + private pack).</summary>
    private static string PacksNewJson => new JsonArray(
        new JsonObject
        {
            ["id"] = 1,
            ["position"] = 10,
            ["name"] = "Public Pack",
            ["type"] = "public",
            ["system"] = false,
            ["description"] = "A public pack",
            ["versions"] = new JsonArray(
                new JsonObject { ["version"] = "1.0.0", ["minecraft"] = "1.20.1" },
                new JsonObject { ["version"] = "1.1.0", ["minecraft"] = "1.20.4" }),
        },
        new JsonObject
        {
            ["id"] = 2,
            ["position"] = 5,
            ["name"] = "Private Pack!",
            ["type"] = "private",
            ["system"] = true,
            ["description"] = "",
            ["versions"] = new JsonArray(),
        }).ToJsonString();

    // -------------------------------------------------------------------- packs

    [Fact]
    public async Task Packs_PassThrough_Index()
    {
        _server.PacksNewJson = PacksNewJson;
        await using var host = await FlintApiHost.StartAsync(atlauncher: _api);

        var response = await host.GetAsync("/api/v1/modplatform/atlauncher/packs");
        response.EnsureSuccessStatusCode();
        var packs = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(2, packs.GetArrayLength());
        Assert.Equal("Public Pack", packs[0].GetProperty("name").GetString());
        // safeName is the normalized pack *image* name (LoadIndexedPack's mapping)
        Assert.Equal("publicpack.png", packs[0].GetProperty("safeName").GetString());
        Assert.Equal("public", packs[0].GetProperty("type").GetString());
        Assert.Equal("A public pack", packs[0].GetProperty("description").GetString());
        Assert.Equal(2, packs[0].GetProperty("versions").GetArrayLength());
        Assert.Equal("1.0.0", packs[0].GetProperty("versions")[0].GetProperty("version").GetString());
        Assert.Equal("1.20.1", packs[0].GetProperty("versions")[0].GetProperty("minecraft").GetString());

        Assert.Equal("Private Pack!", packs[1].GetProperty("name").GetString());
        Assert.Equal("private", packs[1].GetProperty("type").GetString());
        Assert.Equal(0, packs[1].GetProperty("versions").GetArrayLength());
    }

    [Fact]
    public async Task Pack_Versions_FromIndex()
    {
        _server.PacksNewJson = PacksNewJson;
        await using var host = await FlintApiHost.StartAsync(atlauncher: _api);

        var response = await host.GetAsync(
            "/api/v1/modplatform/atlauncher/packs/" + Uri.EscapeDataString("Public Pack") + "/versions");
        response.EnsureSuccessStatusCode();
        var versions = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, versions.GetArrayLength());
        Assert.Equal("1.0.0", versions[0].GetProperty("version").GetString());
        Assert.Equal("1.20.4", versions[1].GetProperty("minecraft").GetString());

        var missing = await host.GetAsync("/api/v1/modplatform/atlauncher/packs/Nope/versions");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("pack_not_found", JsonDocument.Parse(await missing.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    // ------------------------------------------------------------------ install

    [Fact]
    public async Task Install_EndToEnd_CommitsInstanceWithPackLayout()
    {
        var fixture = AtlPackFixture.Create();
        fixture.Register(_server);
        await using var host = await FlintApiHost.StartAsync(atlauncher: _api);

        var post = await host.PostAsync("/api/v1/modplatform/atlauncher/install", new
        {
            name = fixture.PackName, // "Test Pack"
            version = fixture.VersionName,
            group = "ATL",
            iconKey = "flint",
            optionalMods = new Dictionary<string, bool>
            {
                ["Optional Selected"] = true,
                ["Optional Unselected"] = false,
            },
            serverUrl = _server.Url + "/",
        });
        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
        var created = JsonDocument.Parse(await post.Content.ReadAsStringAsync()).RootElement;
        var id = created.GetProperty("id").GetString();
        Assert.NotNull(id);
        Assert.False(string.IsNullOrEmpty(id));
        Assert.Equal("Test Pack", created.GetProperty("name").GetString());

        // the committed instance carries the pack layout: configs zip (sha1-verified) +
        // md5-verified mod downloads through the request's serverUrl override
        var staging = Path.Combine(host.DataDir, "instances", id);
        Assert.Equal(fixture.ConfigTxt,
            await File.ReadAllTextAsync(Path.Combine(staging, "minecraft", "config", "test.cfg")));
        Assert.Equal(fixture.RequiredModBytes,
            await File.ReadAllBytesAsync(Path.Combine(staging, "minecraft", "mods", "required.jar")));
        // the optional-mod selection was honored
        Assert.Equal(fixture.OptionalSelectedBytes,
            await File.ReadAllBytesAsync(Path.Combine(staging, "minecraft", "mods", "optsel.jar")));
        Assert.False(File.Exists(Path.Combine(staging, "minecraft", "mods", "optunsel.jar")));

        // instance.json metadata (name + icon key) and the discovered instance surface
        var cfg = await File.ReadAllTextAsync(Path.Combine(staging, "instance.json"));
        Assert.Contains("Test Pack", cfg);
        Assert.Contains("flint", cfg);
        var list = JsonDocument.Parse(
            await (await host.GetAsync("/api/v1/instances")).Content.ReadAsStringAsync()).RootElement;
        var entry = list.EnumerateArray().Single(e => e.GetProperty("id").GetString() == id);
        Assert.Equal("ATL", entry.GetProperty("group").GetString());
        Assert.Equal("flint", entry.GetProperty("iconKey").GetString());
    }

    [Fact]
    public async Task Install_ChooseLoaderVersion_AppliesLoaderComponent()
    {
        var fixture = AtlPackFixture.Create(
            """{"type":"fabric","choose":true,"metadata":{"loader":"","latest":false,"recommended":false}}""");
        fixture.Register(_server);
        await using var host = await FlintApiHost.StartAsync(atlauncher: _api);

        var post = await host.PostAsync("/api/v1/modplatform/atlauncher/install", new
        {
            name = fixture.PackName,
            version = fixture.VersionName,
            chooseLoaderVersion = "0.14.21",
            serverUrl = _server.Url + "/",
        });
        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
        var id = JsonDocument.Parse(await post.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetString();
        Assert.NotNull(id);

        using var doc = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(host.DataDir, "instances", id, "mmc-pack.json")));
        Assert.Contains(doc.RootElement.GetProperty("components").EnumerateArray(),
            c => c.GetProperty("uid").GetString() == "net.fabricmc.fabric-loader"
                 && c.GetProperty("version").GetString() == "0.14.21");
    }

    [Fact]
    public async Task Install_ServerUrlOverride_IsHonored_WithoutTouchingTheClient()
    {
        var fixture = AtlPackFixture.Create();
        fixture.Register(_server);
        // a dead base on the injected client forces the request's serverUrl override to be
        // the only working route
        var api = new AtLauncherClient(new AtLauncherClientOptions { DownloadServerUrl = "http://127.0.0.1:9/" });
        await using var host = await FlintApiHost.StartAsync(atlauncher: api);

        var post = await host.PostAsync("/api/v1/modplatform/atlauncher/install", new
        {
            name = fixture.PackName,
            version = fixture.VersionName,
            serverUrl = _server.Url + "/",
        });
        Assert.Equal(HttpStatusCode.Created, post.StatusCode);

        // the override is a per-request derived client: the injected client's base is untouched
        Assert.Equal("http://127.0.0.1:9/", api.Options.DownloadServerUrl);
        Assert.True(File.Exists(Path.Combine(host.DataDir, "instances", fixture.PackName,
            "minecraft", "mods", "required.jar")));
    }

    [Fact]
    public async Task Install_UnknownPack_ReturnsCreationFailed_WithTaskMessage()
    {
        await using var host = await FlintApiHost.StartAsync(atlauncher: _api);

        var post = await host.PostAsync("/api/v1/modplatform/atlauncher/install", new
        {
            name = "Missing Pack",
            version = "9.9.9",
            serverUrl = _server.Url + "/", // the stub 404s the Configs.json fetch
        });
        Assert.Equal(HttpStatusCode.InternalServerError, post.StatusCode);
        var error = JsonDocument.Parse(await post.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error");
        Assert.Equal("creation_failed", error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));

        // nothing was committed
        Assert.False(Directory.Exists(Path.Combine(host.DataDir, "instances", "Missing Pack")));
    }

    [Fact]
    public async Task Install_Validation_Errors()
    {
        await using var host = await FlintApiHost.StartAsync(atlauncher: _api);

        // version is mandatory by its declaration: the absent member is a binding failure,
        // refused before the handler runs (an absent member keys the document root, the
        // shape the contract tests pin for the pipeline)
        var missingVersion = await host.PostAsync("/api/v1/modplatform/atlauncher/install",
            new { name = "Test Pack" });
        Assert.Equal(HttpStatusCode.BadRequest, missingVersion.StatusCode);
        var missingVersionError = JsonDocument.Parse(await missingVersion.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error");
        Assert.Equal("invalid_request", missingVersionError.GetProperty("code").GetString());
        Assert.NotEmpty(missingVersionError.GetProperty("errors").GetProperty("$").EnumerateArray());

        // name and version carry the blank-string rule on the record: whitespace-only
        // values are invalid_request, grouped under their member
        var blankName = await host.PostAsync("/api/v1/modplatform/atlauncher/install",
            new { name = "   ", version = "1.0.0" });
        Assert.Equal(HttpStatusCode.BadRequest, blankName.StatusCode);
        var blankNameError = JsonDocument.Parse(await blankName.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error");
        Assert.Equal("invalid_request", blankNameError.GetProperty("code").GetString());
        Assert.NotEmpty(blankNameError.GetProperty("errors").GetProperty("name").EnumerateArray());

        var blankVersion = await host.PostAsync("/api/v1/modplatform/atlauncher/install",
            new { name = "Test Pack", version = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, blankVersion.StatusCode);
        var blankVersionError = JsonDocument.Parse(await blankVersion.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error");
        Assert.Equal("invalid_request", blankVersionError.GetProperty("code").GetString());
        Assert.NotEmpty(blankVersionError.GetProperty("errors").GetProperty("version").EnumerateArray());

        // serverUrl carries the record's URL rule: a non-blank override must be an
        // absolute http(s) URL
        var badServer = await host.PostAsync("/api/v1/modplatform/atlauncher/install",
            new { name = "Test Pack", version = "1.0.0", serverUrl = "not a url" });
        Assert.Equal(HttpStatusCode.BadRequest, badServer.StatusCode);
        var badServerError = JsonDocument.Parse(await badServer.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error");
        Assert.Equal("invalid_request", badServerError.GetProperty("code").GetString());
        Assert.NotEmpty(badServerError.GetProperty("errors").GetProperty("serverUrl").EnumerateArray());
    }
}

/// <summary>The install request record's rules without a host (docs/VALIDATION.md section
/// 8): the blank-string rule on name/version and the serverUrl override's URL rule.</summary>
public class AtLauncherInstallRequestValidationTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public AtLauncherInstallRequestValidationTests()
    {
        var services = new ServiceCollection();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    [Fact]
    public void A_Set_ServerUrl_Must_Be_An_Absolute_Http_Url()
    {
        Assert.True(Validation.Validate(
            new AtLauncherInstallRequest("Test Pack", "1.0.0", ServerUrl: "https://mirror.invalid/"))
            .Succeeded);
        // a blank override passes as "no override": the endpoint keeps its shared client
        Assert.True(Validation.Validate(
            new AtLauncherInstallRequest("Test Pack", "1.0.0", ServerUrl: "  ")).Succeeded);

        var notUrl = Validation.Validate(
            new AtLauncherInstallRequest("Test Pack", "1.0.0", ServerUrl: "not a url"));
        Assert.False(notUrl.Succeeded);
        Assert.Equal(["serverUrl"], notUrl.Failures.Select(static failure => failure.Member).Order());

        var wrongScheme = Validation.Validate(
            new AtLauncherInstallRequest("Test Pack", "1.0.0", ServerUrl: "ftp://mirror.invalid/"));
        Assert.False(wrongScheme.Succeeded);
        Assert.Equal(["serverUrl"], wrongScheme.Failures.Select(static failure => failure.Member).Order());
    }

    [Fact]
    public void Name_And_Version_Must_Not_Be_Blank()
    {
        var blankName = Validation.Validate(new AtLauncherInstallRequest("   ", "1.0.0"));
        Assert.False(blankName.Succeeded);
        Assert.Equal(["name"], blankName.Failures.Select(static failure => failure.Member).Order());

        var blankVersion = Validation.Validate(new AtLauncherInstallRequest("Test Pack", "  "));
        Assert.False(blankVersion.Succeeded);
        Assert.Equal(["version"], blankVersion.Failures.Select(static failure => failure.Member).Order());
    }
}
