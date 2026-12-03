// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the /accounts/offline request rules (docs/VALIDATION.md section 5.4):
// OfflineAccountRequest's non-blank name rule on the record itself (no host), and the
// invalid_request envelope that rule and the declaration-strict binding write at the
// endpoint boundary.

using System.Net;
using System.Text.Json;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

public class OfflineAccountRequestRuleTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public OfflineAccountRequestRuleTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    [Fact]
    public void A_Blank_Name_Fails_On_The_Name_Member()
    {
        foreach (var name in new[] { "", " ", "\t" })
        {
            var outcome = Validation.Validate(new OfflineAccountRequest(name));

            Assert.False(outcome.Succeeded);
            var failure = Assert.Single(outcome.Failures);
            Assert.Equal("name", failure.Member);
            Assert.False(string.IsNullOrEmpty(failure.Message));
        }
    }

    [Fact]
    public void A_Non_Blank_Name_Passes()
    {
        Assert.True(Validation.Validate(new OfflineAccountRequest("ApiHero")).Succeeded);
    }
}

[Collection("LauncherJars")]
public class AccountApiEndpointsTests
{
    [Fact]
    public async Task A_Blank_Name_Is_An_Invalid_Request_Keyed_On_Name()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/accounts/offline", new { name = " " });

        await AssertInvalidRequestAsync(response, "name");
    }

    [Fact]
    public async Task An_Absent_Name_Is_A_Binding_Failure_Keyed_On_The_Document_Root()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/accounts/offline", new { });

        // the member is absent, so the failure keys the body object's own path (the
        // document root), like every member-without-default declaration shape
        await AssertInvalidRequestAsync(response, "$");
    }

    [Fact]
    public async Task A_Json_Null_Name_Is_A_Binding_Failure_Keyed_On_Name()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/accounts/offline",
            new { name = (string?)null });

        await AssertInvalidRequestAsync(response, "name");
    }

    private static async Task AssertInvalidRequestAsync(HttpResponseMessage response, string member)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.True(error.GetProperty("errors").TryGetProperty(member, out var messages),
            $"'{member}' is missing from the failures: {error.GetProperty("errors").GetRawText()}");
        Assert.NotEmpty(messages.EnumerateArray());
    }
}
