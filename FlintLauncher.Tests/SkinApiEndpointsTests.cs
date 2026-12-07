// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlintLauncher.Core.Auth;
using FlintLauncher.Core.Validation;
using FlintLauncher.ExternalApi.Mojang;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

public class SkinApiEndpointsTests : IClassFixture<StubFixture<AuthStubServer>>
{
    private readonly StubFixture<AuthStubServer> _stub;
    private readonly AuthStubServer _server;
    private readonly AuthEndpointsOptions _auth;

    public SkinApiEndpointsTests(StubFixture<AuthStubServer> stub)
    {
        _stub = stub;
        _server = stub.Reset();
        _auth = new AuthEndpointsOptions { Http = stub.Client };
    }

    /// <summary>An MSA-shaped account with profile skin + cape data and a stub token; the
    /// profile id is fixed so tests can address it.</summary>
    public const string ProfileId = "b50ad385829d3141a2167e7d7539ba7f";

    public static string AccountsJson => new JsonObject
    {
        ["formatVersion"] = 3,
        ["accounts"] = new JsonArray(
            new JsonObject
            {
                ["type"] = "MSA",
                ["ygg"] = new JsonObject
                {
                    ["token"] = "SKIN_TOKEN_STUB",
                },
                ["profile"] = new JsonObject
                {
                    ["id"] = ProfileId,
                    ["name"] = "SkinTester",
                    ["skin"] = new JsonObject
                    {
                        ["id"] = "skin-id",
                        // the stored texture URL carries the http scheme the loader rewrites
                        ["url"] = "http://textures.minecraft.net/texture/abc",
                        ["variant"] = "CLASSIC",
                    },
                    ["capes"] = new JsonArray(
                        new JsonObject
                        {
                            ["id"] = "cape-id",
                            ["url"] = "https://textures.minecraft.net/cape.png",
                            ["alias"] = "Migrator",
                        }),
                    ["cape"] = "cape-id",
                },
            }),
    }.ToJsonString();

    private Task<FlintApiHost> SeededHost() => FlintApiHost.StartAsync(
        seed: new Dictionary<string, string> { ["accounts.json"] = AccountsJson }, auth: _auth,
        transport: _stub.Handler);

    private static MultipartFormDataContent Multipart(params (string Name, string Content)[] fields)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, content) in fields)
        {
            form.Add(new StringContent(content), name);
        }

        return form;
    }

    // ------------------------------------------------------------------- skin read

    [Fact]
    public async Task Get_Skin_Returns_The_Profile_Skin_Data()
    {
        await using var host = await SeededHost();

        var response = await host.GetAsync($"/api/v1/accounts/{ProfileId}/skin");
        response.EnsureSuccessStatusCode();
        var skin = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        // the stored http texture URL is rewritten to https by the account layer
        Assert.Equal("https://textures.minecraft.net/texture/abc", skin.GetProperty("url").GetString());
        Assert.Equal("CLASSIC", skin.GetProperty("variant").GetString());
    }

    [Fact]
    public async Task Get_Skin_Unknown_Account_Is_NotFound()
    {
        await using var host = await SeededHost();

        var response = await host.GetAsync("/api/v1/accounts/ghost/skin");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("account_not_found", JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    // ----------------------------------------------------------------- skin upload

    [Fact]
    public async Task Put_Skin_Runs_The_Core_Upload_With_The_Multipart_Shape()
    {
        await using var host = await SeededHost();

        using var form = Multipart(("model", "slim"));
        var png = "PNGDATA-0123456789-abcdef"u8.ToArray();
        var fileContent = new ByteArrayContent(png);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "file", "skin.png");

        var response = await host.Client.PutAsync($"/api/v1/accounts/{ProfileId}/skin", form);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // the core SkinUpload ran: the stub saw the single multipart POST with the token and
        // the two fields
        var recorded = _server.Request("POST", "/minecraft/profile/skins");
        Assert.NotNull(recorded);
        Assert.StartsWith("Bearer SKIN_TOKEN_STUB", recorded.Headers["Authorization"]);
        var boundary = MultipartAssertions.BoundaryFromContentType(recorded.Headers["Content-Type"]);
        var parts = MultipartAssertions.SplitParts(Encoding.Latin1.GetBytes(recorded.Body), boundary);
        Assert.Equal(2, parts.Count);
        Assert.Equal(png, MultipartAssertions.Field(parts, "file")!);
        Assert.Equal("slim", Encoding.UTF8.GetString(MultipartAssertions.Field(parts, "variant")!));
    }

    [Fact]
    public async Task Put_Skin_Defaults_The_Model_To_Classic()
    {
        await using var host = await SeededHost();

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent([1, 2, 3]);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "file", "skin.png");

        var response = await host.Client.PutAsync($"/api/v1/accounts/{ProfileId}/skin", form);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var recorded = _server.Request("POST", "/minecraft/profile/skins");
        Assert.NotNull(recorded);
        var boundary = MultipartAssertions.BoundaryFromContentType(recorded.Headers["Content-Type"]);
        var parts = MultipartAssertions.SplitParts(Encoding.Latin1.GetBytes(recorded.Body), boundary);
        Assert.Equal("classic", Encoding.UTF8.GetString(MultipartAssertions.Field(parts, "variant")!));
    }

    [Fact]
    public async Task Put_Skin_Matches_The_Model_Trimmed_And_Case_Insensitively()
    {
        await using var host = await SeededHost();

        using var form = Multipart(("model", " SLIM "));
        var fileContent = new ByteArrayContent([1, 2, 3]);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "file", "skin.png");

        var response = await host.Client.PutAsync($"/api/v1/accounts/{ProfileId}/skin", form);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var recorded = _server.Request("POST", "/minecraft/profile/skins");
        Assert.NotNull(recorded);
        var boundary = MultipartAssertions.BoundaryFromContentType(recorded.Headers["Content-Type"]);
        var parts = MultipartAssertions.SplitParts(Encoding.Latin1.GetBytes(recorded.Body), boundary);
        Assert.Equal("slim", Encoding.UTF8.GetString(MultipartAssertions.Field(parts, "variant")!));
    }

    [Fact]
    public async Task Put_Skin_Validation_Errors()
    {
        await using var host = await SeededHost();

        // missing file part: the rule failure under the file member of the invalid_request
        // envelope
        using (var noFile = Multipart(("model", "classic")))
        {
            var missing = await host.Client.PutAsync($"/api/v1/accounts/{ProfileId}/skin", noFile);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            var missingBody = JsonDocument.Parse(await missing.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("invalid_request", missingBody.GetProperty("error").GetProperty("code").GetString());
            Assert.NotEmpty(missingBody.GetProperty("error").GetProperty("errors")
                .GetProperty("file").EnumerateArray());
        }

        // unknown model: the failure under the model member
        using (var badModel = Multipart(("model", "round")))
        {
            var fileContent = new ByteArrayContent([1, 2, 3]);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            badModel.Add(fileContent, "file", "skin.png");
            var invalid = await host.Client.PutAsync($"/api/v1/accounts/{ProfileId}/skin", badModel);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            var invalidBody = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("invalid_request", invalidBody.GetProperty("error").GetProperty("code").GetString());
            Assert.NotEmpty(invalidBody.GetProperty("error").GetProperty("errors")
                .GetProperty("model").EnumerateArray());
        }

        // a zero-length file part is no file either
        using (var emptyFile = new MultipartFormDataContent())
        {
            emptyFile.Add(new ByteArrayContent([]), "file", "skin.png");
            var empty = await host.Client.PutAsync($"/api/v1/accounts/{ProfileId}/skin", emptyFile);
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            var emptyBody = JsonDocument.Parse(await empty.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("invalid_request", emptyBody.GetProperty("error").GetProperty("code").GetString());
            Assert.NotEmpty(emptyBody.GetProperty("error").GetProperty("errors")
                .GetProperty("file").EnumerateArray());
        }

        // unknown account wins over the body validation
        var notFound = await host.Client.PutAsync("/api/v1/accounts/ghost/skin", Multipart());
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
    }

    [Fact]
    public async Task Put_Skin_Server_Failure_Surfaces_The_FailReason()
    {
        // point the Minecraft services hook at a dead path (the stub 404s there)
        var dead = new AuthEndpointsOptions
        {
            Http = _stub.Client,
            Mojang = new MojangClient(new MojangClientOptions { MinecraftServices = "https://api.minecraftservices.com/nowhere" }),
        };
        await using var host = await FlintApiHost.StartAsync(
            seed: new Dictionary<string, string> { ["accounts.json"] = AccountsJson }, auth: dead,
            transport: _stub.Handler);

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent([1, 2, 3]);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "file", "skin.png");

        var response = await host.Client.PutAsync($"/api/v1/accounts/{ProfileId}/skin", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error");
        Assert.Equal("skin_upload_failed", error.GetProperty("code").GetString());
        Assert.Contains("404", error.GetProperty("message").GetString());
    }

    // ---------------------------------------------------------- skin library apply

    [Fact]
    public async Task Apply_Stored_Skin_Uploads_The_Override_Or_Else_The_Stored_Variant()
    {
        // the library's apply composes the account upload: the body's model override is
        // the upload's variant, and a null one (sent here, or omitted — both bind the
        // same) is the variant the skin was stored with
        await using var host = await SeededHost();

        foreach (var (name, stored) in new[] { ("Classic Skin", "classic"), ("Slim Skin", "slim") })
        {
            using var form = Multipart(("name", name), ("model", stored));
            var fileContent = new ByteArrayContent([1, 2, 3]);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(fileContent, "file", "skin.png");
            var storedResponse = await host.Client.PostAsync("/api/v1/skins", form);
            Assert.Equal(HttpStatusCode.Created, storedResponse.StatusCode);
        }

        foreach (var (name, model, expected) in new[]
                 {
                     ("Classic Skin", null, "classic"),
                     ("Slim Skin", null, "slim"),
                     ("Classic Skin", "slim", "slim"),
                     ("Slim Skin", "classic", "classic"),
                 })
        {
            var applied = await host.Client.PostAsJsonAsync(
                $"/api/v1/skins/{Uri.EscapeDataString(name)}/apply",
                new { profileId = ProfileId, model });
            Assert.Equal(HttpStatusCode.NoContent, applied.StatusCode);
            Assert.Equal(expected, RecordedVariant());
        }
    }

    /// <summary>The variant field of the last skin upload the stub received.</summary>
    private string RecordedVariant()
    {
        var recorded = _server.Request("POST", "/minecraft/profile/skins");
        Assert.NotNull(recorded);
        var boundary = MultipartAssertions.BoundaryFromContentType(recorded.Headers["Content-Type"]);
        var parts = MultipartAssertions.SplitParts(Encoding.Latin1.GetBytes(recorded.Body), boundary);
        return Encoding.UTF8.GetString(MultipartAssertions.Field(parts, "variant")!);
    }

    // ----------------------------------------------------------------- skin delete

    [Fact]
    public async Task Delete_Skin_Calls_The_Active_Skin_Endpoint()
    {
        await using var host = await SeededHost();

        var response = await host.DeleteAsync($"/api/v1/accounts/{ProfileId}/skin");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var recorded = _server.Request("DELETE", "/minecraft/profile/skins/active");
        Assert.NotNull(recorded);
        Assert.Equal("Bearer SKIN_TOKEN_STUB", recorded.Headers["Authorization"]);
    }

    // ------------------------------------------------------------------ cape equip

    [Fact]
    public async Task Put_Cape_Equips_By_Id()
    {
        await using var host = await SeededHost();

        using var form = Multipart(("capeId", "1234-abcd"));
        var response = await host.Client.PutAsync($"/api/v1/accounts/{ProfileId}/cape", form);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var recorded = _server.Request("PUT", "/minecraft/profile/capes/active");
        Assert.NotNull(recorded);
        Assert.Equal("Bearer SKIN_TOKEN_STUB", recorded.Headers["Authorization"]);
        Assert.Equal("""{"capeId":"1234-abcd"}""", recorded.Body);
    }

    [Fact]
    public async Task Put_Cape_File_Only_Is_Rejected()
    {
        await using var host = await SeededHost();

        // the Minecraft services API (and the ported CapeChange) only equips by id; a
        // file-only body cannot be turned into a request
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent([1, 2, 3]);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "file", "cape.png");

        var response = await host.Client.PutAsync($"/api/v1/accounts/{ProfileId}/cape", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_request", body.GetProperty("error").GetProperty("code").GetString());
        Assert.NotEmpty(body.GetProperty("error").GetProperty("errors")
            .GetProperty("capeId").EnumerateArray());
        Assert.Null(_server.Request("PUT", "/minecraft/profile/capes/active"));
    }

    [Fact]
    public async Task Put_Cape_Blank_Id_Is_Rejected()
    {
        await using var host = await SeededHost();

        // a blank capeId is the removal's shape, never a valid equip body
        using var blank = Multipart(("capeId", "   "));
        var response = await host.Client.PutAsync($"/api/v1/accounts/{ProfileId}/cape", blank);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_request", body.GetProperty("error").GetProperty("code").GetString());
        Assert.NotEmpty(body.GetProperty("error").GetProperty("errors")
            .GetProperty("capeId").EnumerateArray());
        Assert.Null(_server.Request("PUT", "/minecraft/profile/capes/active"));
    }

    // ------------------------------------------------------------------ cape remove

    [Fact]
    public async Task Delete_Cape_Turns_Into_The_Delete_Request()
    {
        await using var host = await SeededHost();

        // CapeChange's delete semantics: the empty cape id becomes a bare DELETE
        var response = await host.DeleteAsync($"/api/v1/accounts/{ProfileId}/cape");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var recorded = _server.Request("DELETE", "/minecraft/profile/capes/active");
        Assert.NotNull(recorded);
        Assert.Equal("Bearer SKIN_TOKEN_STUB", recorded.Headers["Authorization"]);
        Assert.Null(_server.Request("PUT", "/minecraft/profile/capes/active"));
    }

    [Fact]
    public async Task Skin_Routes_Unknown_Account_Are_NotFound()
    {
        await using var host = await SeededHost();

        Assert.Equal(HttpStatusCode.NotFound,
            (await host.DeleteAsync("/api/v1/accounts/ghost/skin")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await host.DeleteAsync("/api/v1/accounts/ghost/cape")).StatusCode);
        using var form = Multipart(("capeId", "x"));
        Assert.Equal(HttpStatusCode.NotFound,
            (await host.Client.PutAsync("/api/v1/accounts/ghost/cape", form)).StatusCode);
    }
}

// ------------------------------------------------------------------------- request rules

/// <summary>The no-host rule tests of the form-derived skin request records (docs/VALIDATION.md
/// section 8): the rules the endpoints surface as invalid_request envelopes, run straight
/// through the container's <see cref="FlintValidation"/>.</summary>
public class SkinRequestRuleTests
{
    private readonly FlintValidation _validation;

    public SkinRequestRuleTests()
    {
        var services = new ServiceCollection();
        services.AddApiValidation();
        _validation = services.BuildServiceProvider().GetRequiredService<FlintValidation>();
    }

    /// <summary>A skin image part with content, the shape an accepted upload carries.</summary>
    private static IFormFile SkinFile() =>
        new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "file", "skin.png");

    [Fact]
    public void SkinUpload_Fails_On_A_File_Part_Without_Content()
    {
        var missing = _validation.Validate(new SkinUploadRequest(null, "classic"));
        Assert.False(missing.Succeeded);
        Assert.Equal(["file"], missing.Failures.Select(static failure => failure.Member).Order().ToArray());

        var empty = _validation.Validate(new SkinUploadRequest(
            new FormFile(new MemoryStream([]), 0, 0, "file", "skin.png"), "classic"));
        Assert.False(empty.Succeeded);
        Assert.Equal(["file"], empty.Failures.Select(static failure => failure.Member).Order().ToArray());
    }

    [Fact]
    public void SkinUpload_Fails_On_A_Model_Outside_The_Classic_Slim_Pair()
    {
        var outcome = _validation.Validate(new SkinUploadRequest(SkinFile(), "round"));
        Assert.False(outcome.Succeeded);
        Assert.Equal(["model"], outcome.Failures.Select(static failure => failure.Member).Order().ToArray());
    }

    [Fact]
    public void SkinUpload_Reports_The_Model_Rule_Before_The_File_Rule()
    {
        // the member rule runs first; the record's own rule surfaces once it passed
        var outcome = _validation.Validate(new SkinUploadRequest(null, "round"));
        Assert.False(outcome.Succeeded);
        Assert.Equal(["model"], outcome.Failures.Select(static failure => failure.Member).Order().ToArray());
    }

    [Fact]
    public void SkinUpload_Accepts_A_Real_File_And_The_Model_Pair_Trimmed_And_Case_Insensitively()
    {
        Assert.True(_validation.Validate(new SkinUploadRequest(SkinFile())).Succeeded);
        Assert.True(_validation.Validate(new SkinUploadRequest(SkinFile(), "")).Succeeded);
        Assert.True(_validation.Validate(new SkinUploadRequest(SkinFile(), "classic")).Succeeded);
        Assert.True(_validation.Validate(new SkinUploadRequest(SkinFile(), " SLIM ")).Succeeded);
    }

    [Fact]
    public void CapeChange_Fails_On_A_Blank_Cape_Id()
    {
        foreach (var capeId in new[] { "", "   " })
        {
            var outcome = _validation.Validate(new CapeChangeRequest(capeId));
            Assert.False(outcome.Succeeded);
            Assert.Equal(["capeId"], outcome.Failures.Select(static failure => failure.Member).Order().ToArray());
        }
    }

    [Fact]
    public void CapeChange_Accepts_The_Id_Of_The_Cape_To_Equip()
    {
        Assert.True(_validation.Validate(new CapeChangeRequest("1234-abcd")).Succeeded);
        Assert.True(_validation.Validate(new CapeChangeRequest(" 1234-abcd ")).Succeeded);
    }
}
