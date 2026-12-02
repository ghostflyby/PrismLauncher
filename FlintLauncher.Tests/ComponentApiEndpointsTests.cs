// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the request rules of the component-stack endpoints (the VersionPage) — the patch
// body must set 'version' and/or 'important' and never an empty version, the install body's
// uid must not be blank and never an empty version, and the move delta is -1 or 1. Every
// rule failure is the invalid_request envelope grouped under the member, answered before
// the handler runs (the ghost instance ids in the failure cases show the rules fire ahead
// of the instance lookup); the last test exercises the endpoints for bodies the rules pass.

using System.Net;
using System.Text.Json;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

[Collection("LauncherJars")]
public class ComponentApiEndpointsTests
{
    [Fact]
    public async Task An_Empty_Patch_Body_Is_Refused_Under_Both_Members()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PatchAsync("/api/v1/instances/ghost/components/net.minecraft",
            new { });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", ErrorCode(response));
        var failures = Failures(response);
        Assert.NotEmpty(failures.GetProperty("version").EnumerateArray());
        Assert.NotEmpty(failures.GetProperty("important").EnumerateArray());
    }

    [Fact]
    public async Task An_Empty_Version_Fails_The_Patch_And_Install_Bodies()
    {
        await using var host = await FlintApiHost.StartAsync();

        var patch = await host.PatchAsync("/api/v1/instances/ghost/components/net.minecraft",
            new { version = "" });
        Assert.Equal(HttpStatusCode.BadRequest, patch.StatusCode);
        Assert.Equal("invalid_request", ErrorCode(patch));
        Assert.NotEmpty(Failures(patch).GetProperty("version").EnumerateArray());

        var install = await host.PostAsync("/api/v1/instances/ghost/components",
            new { uid = "org.some.mod", version = "" });
        Assert.Equal(HttpStatusCode.BadRequest, install.StatusCode);
        Assert.Equal("invalid_request", ErrorCode(install));
        Assert.NotEmpty(Failures(install).GetProperty("version").EnumerateArray());
    }

    [Fact]
    public async Task A_Blank_Uid_Fails_The_Install_Body()
    {
        await using var host = await FlintApiHost.StartAsync();

        foreach (var uid in new[] { "   ", "" })
        {
            var install = await host.PostAsync("/api/v1/instances/ghost/components", new { uid });
            Assert.Equal(HttpStatusCode.BadRequest, install.StatusCode);
            Assert.Equal("invalid_request", ErrorCode(install));
            Assert.NotEmpty(Failures(install).GetProperty("uid").EnumerateArray());
        }
    }

    [Fact]
    public async Task A_Move_Delta_Outside_The_Up_Down_Set_Fails()
    {
        await using var host = await FlintApiHost.StartAsync();

        foreach (var delta in new[] { 0, 2, -2 })
        {
            var move = await host.PostAsync("/api/v1/instances/ghost/components/net.minecraft/move",
                new { delta });
            Assert.Equal(HttpStatusCode.BadRequest, move.StatusCode);
            Assert.Equal("invalid_request", ErrorCode(move));
            Assert.NotEmpty(Failures(move).GetProperty("delta").EnumerateArray());
        }
    }

    [Fact]
    public async Task The_Endpoints_Stay_Working_For_Bodies_The_Rules_Pass()
    {
        await using var host = await FlintApiHost.StartAsync();
        var create = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "Components", mcVersion = "1.20.1" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var id = JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement
            .GetProperty("id").GetString();

        var patch = await host.PatchAsync($"/api/v1/instances/{id}/components/net.minecraft",
            new { important = false });
        Assert.Equal(HttpStatusCode.NoContent, patch.StatusCode);
        var entry = await ComponentEntryAsync(host, id, "net.minecraft");
        // the view's version member is the display cache (null until the component's version
        // file has resolved), so the patch is observed through the important flag
        Assert.False(entry.GetProperty("important").GetBoolean());

        var versionPatch = await host.PatchAsync($"/api/v1/instances/{id}/components/net.minecraft",
            new { version = "1.20.1" });
        Assert.Equal(HttpStatusCode.NoContent, versionPatch.StatusCode);

        var install = await host.PostAsync($"/api/v1/instances/{id}/components",
            new { uid = "custom.skin.layers", version = "1.0.0", important = false });
        Assert.Equal(HttpStatusCode.Created, install.StatusCode);
        Assert.Equal("custom.skin.layers",
            JsonDocument.Parse(await install.Content.ReadAsStringAsync()).RootElement
                .GetProperty("uid").GetString());

        var move = await host.PostAsync($"/api/v1/instances/{id}/components/net.minecraft/move",
            new { delta = -1 });
        Assert.Equal(HttpStatusCode.NoContent, move.StatusCode);
    }

    // ------------------------------------------------------------------- assertions

    // both helpers materialize the body string: ReadAsStream is consumable once, and the
    // tests read code and failures off the same response
    private static string ErrorCode(HttpResponseMessage response) =>
        JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement
            .GetProperty("error").GetProperty("code").GetString()!;

    private static JsonElement Failures(HttpResponseMessage response) =>
        JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement
            .GetProperty("error").GetProperty("errors");

    /// <summary>The component list entry with the given uid of the instance's stack.</summary>
    private static async Task<JsonElement> ComponentEntryAsync(FlintApiHost host, string? id, string uid)
    {
        var list = JsonDocument.Parse(
            await (await host.GetAsync($"/api/v1/instances/{id}/components")).Content
                .ReadAsStringAsync()).RootElement;
        return list.EnumerateArray().Single(e => e.GetProperty("uid").GetString() == uid);
    }
}

/// <summary>The three component request records' rules without a host (docs/VALIDATION.md
/// section 8): the patch body's set-something pair rule and the never-empty version, the
/// install body's non-blank uid, and the move delta's -1/1 set.</summary>
public sealed class ComponentRequestRulesTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public ComponentRequestRulesTests()
    {
        var services = new ServiceCollection();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    [Fact]
    public void A_Patch_Body_Must_Set_Version_Or_Important_And_Never_An_Empty_Version()
    {
        Assert.True(Validation.Validate(new ComponentPatchRequest("1.21.4", null)).Succeeded);
        Assert.True(Validation.Validate(new ComponentPatchRequest(null, true)).Succeeded);
        Assert.True(Validation.Validate(new ComponentPatchRequest("1.21.4", false)).Succeeded);

        var empty = Validation.Validate(new ComponentPatchRequest(null, null));
        Assert.False(empty.Succeeded);
        Assert.Equal(["important", "version"],
            empty.Failures.Select(static failure => failure.Member).Order());

        var blankVersion = Validation.Validate(new ComponentPatchRequest("", true));
        Assert.False(blankVersion.Succeeded);
        Assert.Equal(["version"], blankVersion.Failures.Select(static failure => failure.Member));
    }

    [Fact]
    public void An_Install_Uid_Must_Not_Be_Blank_And_A_Version_Never_Empty()
    {
        Assert.True(Validation.Validate(new ComponentInstallRequest("org.some.mod")).Succeeded);
        Assert.True(Validation.Validate(new ComponentInstallRequest("org.some.mod", "1.0.0", null)).Succeeded);

        foreach (var uid in new[] { "   ", "" })
        {
            var blank = Validation.Validate(new ComponentInstallRequest(uid));
            Assert.False(blank.Succeeded);
            Assert.Equal(["uid"], blank.Failures.Select(static failure => failure.Member));
        }

        var emptyVersion = Validation.Validate(new ComponentInstallRequest("org.some.mod", ""));
        Assert.False(emptyVersion.Succeeded);
        Assert.Equal(["version"], emptyVersion.Failures.Select(static failure => failure.Member));
    }

    [Fact]
    public void The_Move_Delta_Is_Up_Or_Down()
    {
        Assert.True(Validation.Validate(new ComponentMoveRequest(-1)).Succeeded);
        Assert.True(Validation.Validate(new ComponentMoveRequest(1)).Succeeded);

        foreach (var delta in new[] { 0, 2, -2 })
        {
            var move = Validation.Validate(new ComponentMoveRequest(delta));
            Assert.False(move.Succeeded);
            Assert.Equal(["delta"], move.Failures.Select(static failure => failure.Member));
        }
    }
}
