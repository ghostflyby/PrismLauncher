// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the launch request's rules (docs/VALIDATION.md sections 5.4 and 8) — the
// LaunchRequest graph rules itself without a host, and the endpoint answers a rule
// failure with the invalid_request envelope before the instance lookup.

using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

public class LaunchRequestRuleTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public LaunchRequestRuleTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    [Fact]
    public void A_Launch_Request_Without_A_Join_Target_Passes_Every_Rule()
    {
        Assert.True(Validation.Validate(new LaunchRequest()).Succeeded);
        Assert.True(Validation.Validate(new LaunchRequest(
            Mode: "offline", OfflineName: "Player", AccountProfileId: "profile")).Succeeded);
    }

    [Fact]
    public void The_Launch_Mode_Matches_Case_Insensitively()
    {
        // the matching the endpoint's parse kept: any casing of the three modes parses
        Assert.True(Validation.Validate(new LaunchRequest(Mode: "Normal")).Succeeded);
        Assert.True(Validation.Validate(new LaunchRequest(Mode: "OFFLINE")).Succeeded);
        Assert.True(Validation.Validate(new LaunchRequest(Mode: "Demo")).Succeeded);
    }

    [Fact]
    public void An_Unknown_Launch_Mode_Fails_On_The_Mode_Member()
    {
        var outcome = Validation.Validate(new LaunchRequest(Mode: "survival"));

        Assert.False(outcome.Succeeded);
        Assert.Equal(["mode"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void Server_And_World_Join_Targets_Are_Mutually_Exclusive()
    {
        var outcome = Validation.Validate(new LaunchRequest(
            Server: new LaunchJoinServer("server.example"), World: "Some World"));

        Assert.False(outcome.Succeeded);
        Assert.Equal(["server", "world"], outcome.Failures.Select(static f => f.Member).Order());
        Assert.All(outcome.Failures, static failure => Assert.Equal(
            "'server' and 'world' are mutually exclusive join targets.", failure.Message));
    }

    [Fact]
    public void Either_Join_Target_Alone_Passes()
    {
        Assert.True(Validation.Validate(
            new LaunchRequest(Server: new LaunchJoinServer("server.example", 25565))).Succeeded);
        Assert.True(Validation.Validate(new LaunchRequest(World: "Some World")).Succeeded);
        // a whitespace-only world counts as unset next to a server, like the handler's branch
        Assert.True(Validation.Validate(new LaunchRequest(
            Server: new LaunchJoinServer("server.example"), World: "  ")).Succeeded);
    }

    [Fact]
    public void A_Blank_Server_Address_Fails_On_The_Address_Member()
    {
        Assert.Equal(["server.address"], JoinTargetMembers(new LaunchJoinServer("")));
        Assert.Equal(["server.address"], JoinTargetMembers(new LaunchJoinServer("  ")));
    }

    [Fact]
    public void A_Server_Port_Outside_0_To_65535_Fails_On_The_Port_Member()
    {
        Assert.Equal(["server.port"], JoinTargetMembers(new LaunchJoinServer("server.example", 70000)));
        Assert.Equal(["server.port"], JoinTargetMembers(new LaunchJoinServer("server.example", -1)));
    }

    [Fact]
    public void The_Port_Boundaries_Pass()
    {
        Assert.True(Validation.Validate(
            new LaunchRequest(Server: new LaunchJoinServer("server.example", 0))).Succeeded);
        Assert.True(Validation.Validate(
            new LaunchRequest(Server: new LaunchJoinServer("server.example", 65535))).Succeeded);
    }

    /// <summary>Validates a launch request carrying only the given join target and returns
    /// the members the failures landed on.</summary>
    private string[] JoinTargetMembers(LaunchJoinServer server) =>
        Validation.Validate(new LaunchRequest(Server: server))
            .Failures.Select(static f => f.Member).Order().ToArray();
}

[Collection("LauncherJars")]
public class LaunchEndpointsEnvelopeTests
{
    [Fact]
    public async Task An_Unknown_Mode_Is_An_Invalid_Request_Keyed_On_The_Mode_Member()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/instances/ghost/launch",
            new { mode = "survival" });

        // the rule failure is the envelope with the member key, not a per-rule code
        await WaveEnvelope.AssertInvalidRequestAsync(response, "mode");
    }
}
