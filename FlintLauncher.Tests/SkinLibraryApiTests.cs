// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// API tests for the local skin library: the GET/POST/DELETE /skins
// surface over the SkinsDir setting (default "skins" under the home layout's data root)
// and the apply endpoint's guard rails (unknown account / missing skin / missing texture).
// The happy-path apply is covered by the SkinApiEndpointsTests stub machinery shape — here
// the local CRUD and the composable guards are exercised without a Minecraft-services stub.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

public class SkinLibraryApiTests : IAsyncDisposable
{
    private readonly string _homeDir = Path.Combine(Path.GetTempPath(), $"flint-skinlib-{Guid.NewGuid():N}");
    private WebApplication? _app;
    private HttpClient? _client;

    private string DataDir => Path.Combine(_homeDir, "data");
    private string SkinsDir => Path.Combine(DataDir, "skins");

    private async Task<HttpClient> StartAsync()
    {
        Directory.CreateDirectory(_homeDir);
        Directory.CreateDirectory(DataDir);
        var token = Guid.NewGuid().ToString("N");
        _app = WebHostBuilder.BuildWebApplication(
        [
            "--home-dir", _homeDir,
            "--api-token", token,
            "--urls", "http://127.0.0.1:0",
        ]);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
        _client.DefaultRequestHeaders.Add("X-Api-Token", token);
        return _client;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        _client?.Dispose();
        try
        {
            Directory.Delete(_homeDir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private static readonly byte[] PngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, // PNG magic; the library does not
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, // decode the texture (QImage not
        0x00, 0x00, 0x00, 0x40, 0x00, 0x00, 0x00, 0x40, // ported) — bytes just get stored
    ];

    private static MultipartFormDataContent StoreForm(string name, string model)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(PngBytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "skin.png");
        form.Add(new StringContent(name), "name");
        form.Add(new StringContent(model), "model");
        return form;
    }

    [Fact]
    public async Task Store_List_Delete_RoundTrip()
    {
        var httpClient = await StartAsync();

        // empty library
        var empty = await httpClient.GetAsync("/api/v1/skins");
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.Equal(0, JsonDocument.Parse(await empty.Content.ReadAsStringAsync())
            .RootElement.GetArrayLength());

        // store (name + model from the form)
        var stored = await httpClient.PostAsync("/api/v1/skins", StoreForm("Test Skin", "slim"));
        Assert.Equal(HttpStatusCode.Created, stored.StatusCode);
        var storedView = JsonDocument.Parse(await stored.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Test Skin", storedView.GetProperty("name").GetString());

        // the texture landed in the SkinsDir (the setting's default, data-root-relative)
        Assert.True(File.Exists(Path.Combine(SkinsDir, "Test Skin.png")));
        Assert.True(File.Exists(Path.Combine(SkinsDir, "index.json")));

        // listed with the stored variant + file presence
        var list = JsonDocument.Parse(await httpClient.GetStringAsync("/api/v1/skins")).RootElement;
        var entry = list.EnumerateArray().Single();
        Assert.Equal("Test Skin", entry.GetProperty("name").GetString());
        Assert.Equal("SLIM", entry.GetProperty("model").GetString());
        Assert.True(entry.GetProperty("fileExists").GetBoolean());

        // single-skin read agrees
        var one = JsonDocument.Parse(await httpClient.GetStringAsync("/api/v1/skins/Test%20Skin"))
            .RootElement;
        Assert.Equal("Test Skin", one.GetProperty("name").GetString());

        // duplicate name is a conflict (no overwrite; delete first to replace)
        var duplicate = await httpClient.PostAsync("/api/v1/skins", StoreForm("Test Skin", "classic"));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("SLIM", JsonDocument.Parse(await httpClient.GetStringAsync("/api/v1/skins"))
            .RootElement.EnumerateArray().Single().GetProperty("model").GetString());

        // delete removes entry + texture
        Assert.Equal(HttpStatusCode.NoContent,
            (await httpClient.DeleteAsync("/api/v1/skins/Test%20Skin")).StatusCode);
        Assert.False(File.Exists(Path.Combine(SkinsDir, "Test Skin.png")));
        Assert.Equal(HttpStatusCode.NotFound,
            (await httpClient.GetAsync("/api/v1/skins/Test%20Skin")).StatusCode);

        // deleting a missing skin is a 404
        Assert.Equal(HttpStatusCode.NotFound,
            (await httpClient.DeleteAsync("/api/v1/skins/Test%20Skin")).StatusCode);
    }

    [Fact]
    public async Task Store_Failures_Are_Invalid_Request_Grouped_By_Member()
    {
        var httpClient = await StartAsync();

        // no file part at all: the body shape itself fails, so there is no member to key
        using (var noFile = new MultipartFormDataContent())
        {
            noFile.Add(new StringContent("classic"), "model");
            var missingFile = await httpClient.PostAsync("/api/v1/skins", noFile);
            Assert.Equal(HttpStatusCode.BadRequest, missingFile.StatusCode);
            var missingFileError = JsonDocument.Parse(await missingFile.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error");
            Assert.Equal("invalid_request", missingFileError.GetProperty("code").GetString());
            Assert.False(missingFileError.TryGetProperty("errors", out _));
        }

        // blank name fails under its member (the file's name is extension-only, so the
        // file-name fallback cannot rescue it)
        using (var blankName = new MultipartFormDataContent())
        {
            var png = new ByteArrayContent(PngBytes);
            png.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            blankName.Add(png, "file", ".png");
            var blank = await httpClient.PostAsync("/api/v1/skins", blankName);
            Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
            var blankError = JsonDocument.Parse(await blank.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error");
            Assert.Equal("invalid_request", blankError.GetProperty("code").GetString());
            Assert.Equal(["name"], blankError.GetProperty("errors")
                .EnumerateObject().Select(static key => key.Name).ToArray());
        }

        // an unknown model value fails under its member
        using (var badModel = new MultipartFormDataContent())
        {
            var png = new ByteArrayContent(PngBytes);
            png.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            badModel.Add(png, "file", "skin.png");
            badModel.Add(new StringContent("wide"), "model");
            var invalidModel = await httpClient.PostAsync("/api/v1/skins", badModel);
            Assert.Equal(HttpStatusCode.BadRequest, invalidModel.StatusCode);
            var invalidModelError = JsonDocument.Parse(await invalidModel.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error");
            Assert.Equal("invalid_request", invalidModelError.GetProperty("code").GetString());
            Assert.Equal(["model"], invalidModelError.GetProperty("errors")
                .EnumerateObject().Select(static key => key.Name).ToArray());
        }
    }

    [Fact]
    public async Task Apply_Guards_And_Composition()
    {
        var httpClient = await StartAsync();

        // unknown skin
        var missingSkin = await httpClient.PostAsJsonAsync("/api/v1/skins/nope/apply",
            new { profileId = "abc" });
        Assert.Equal(HttpStatusCode.NotFound, missingSkin.StatusCode);

        // store one, remove the texture behind the library's back
        await httpClient.PostAsync("/api/v1/skins", StoreForm("Ghost", "classic"));
        File.Delete(Path.Combine(SkinsDir, "Ghost.png"));
        var missingTexture = await httpClient.PostAsJsonAsync("/api/v1/skins/Ghost/apply",
            new { profileId = "abc" });
        Assert.Equal(HttpStatusCode.Conflict, missingTexture.StatusCode);
        Assert.Equal("skin_texture_missing", JsonDocument.Parse(
                await missingTexture.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error").GetProperty("code").GetString());

        // a stored texture + unknown account
        await httpClient.PostAsync("/api/v1/skins", StoreForm("Real", "classic"));
        var unknownAccount = await httpClient.PostAsJsonAsync("/api/v1/skins/Real/apply",
            new { profileId = "no-such-profile" });
        Assert.Equal(HttpStatusCode.BadRequest, unknownAccount.StatusCode);
        Assert.Equal("unknown_account", JsonDocument.Parse(
                await unknownAccount.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error").GetProperty("code").GetString());

        // a whitespace profileId fails the body rule under its member key (the rule runs
        // ahead of the endpoint, so it also wins over the account lookup)
        var blankProfile = await httpClient.PostAsJsonAsync("/api/v1/skins/Real/apply",
            new { profileId = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, blankProfile.StatusCode);
        var blankProfileError = JsonDocument.Parse(await blankProfile.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error");
        Assert.Equal("invalid_request", blankProfileError.GetProperty("code").GetString());
        Assert.Equal(["profileId"], blankProfileError.GetProperty("errors")
            .EnumerateObject().Select(static key => key.Name).ToArray());

        // an unknown model override fails the body rule instead of silently wearing the
        // stored variant
        var unknownModel = await httpClient.PostAsJsonAsync("/api/v1/skins/Real/apply",
            new { profileId = "no-such-profile", model = "wide" });
        Assert.Equal(HttpStatusCode.BadRequest, unknownModel.StatusCode);
        var unknownModelError = JsonDocument.Parse(await unknownModel.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error");
        Assert.Equal("invalid_request", unknownModelError.GetProperty("code").GetString());
        Assert.Equal(["model"], unknownModelError.GetProperty("errors")
            .EnumerateObject().Select(static key => key.Name).ToArray());

        // an absent profileId is a binding failure
        var absentProfile = await httpClient.PostAsJsonAsync("/api/v1/skins/Real/apply",
            new { model = "slim" });
        Assert.Equal(HttpStatusCode.BadRequest, absentProfile.StatusCode);
        Assert.Equal("invalid_request", JsonDocument.Parse(
                await absentProfile.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error").GetProperty("code").GetString());

        // a null body is refused by binding as a bare 400 — docs/VALIDATION.md section 3:
        // an absent or null body never reaches the engine or the error service
        var noBody = await httpClient.PostAsync("/api/v1/skins/Real/apply",
            new StringContent("null", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, noBody.StatusCode);
    }
}

/// <summary>The apply request record's rules without a host (docs/VALIDATION.md section
/// 8): the profileId is never blank, and the model override is the classic/slim pair
/// matched trimmed and case-insensitively (empty counts as unset).</summary>
public sealed class SkinApplyRequestRulesTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public SkinApplyRequestRulesTests()
    {
        var services = new ServiceCollection();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    [Fact]
    public void The_Profile_Id_Is_Never_Blank()
    {
        Assert.True(Validation.Validate(new SkinApplyRequest("profile-id")).Succeeded);

        foreach (var profileId in new[] { "", "   " })
        {
            var blank = Validation.Validate(new SkinApplyRequest(profileId));
            Assert.False(blank.Succeeded);
            Assert.Equal(["profileId"], blank.Failures.Select(static failure => failure.Member));
        }
    }

    [Fact]
    public void The_Model_Override_Is_The_Classic_Slim_Pair()
    {
        // empty counts as unset; matching is trimmed and case-insensitive
        Assert.True(Validation.Validate(new SkinApplyRequest("p", null)).Succeeded);
        Assert.True(Validation.Validate(new SkinApplyRequest("p", "")).Succeeded);
        Assert.True(Validation.Validate(new SkinApplyRequest("p", " SLIM ")).Succeeded);
        Assert.True(Validation.Validate(new SkinApplyRequest("p", "Classic")).Succeeded);

        var unknown = Validation.Validate(new SkinApplyRequest("p", "wide"));
        Assert.False(unknown.Succeeded);
        Assert.Equal(["model"], unknown.Failures.Select(static failure => failure.Member));
    }
}
