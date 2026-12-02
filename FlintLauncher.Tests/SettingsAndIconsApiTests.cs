// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the request rules of PUT /api/v1/settings (docs/VALIDATION.md section 5.4) —
// group names one of the settings page groups and values is a JSON object — as host-less
// rule runs over the request record, and on the wire: a rule failure is the
// invalid_request envelope with the failing member's key, answered ahead of the handler's
// environment checks (the unknown_setting whitelist keeps its code).

using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Endpoints;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

public class SettingsAndIconsApiRequestRuleTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public SettingsAndIconsApiRequestRuleTests()
    {
        var services = new ServiceCollection();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    [Fact]
    public void Group_Must_Name_A_Settings_Page_Group()
    {
        Assert.True(Validation.Validate(new GlobalSettingsPutRequest("launcher",
            JsonDocument.Parse("""{"IgnoreJavaWizard":true}""").RootElement.Clone())).Succeeded);

        var outcome = Validation.Validate(new GlobalSettingsPutRequest("not-a-group",
            JsonDocument.Parse("{}").RootElement.Clone()));
        Assert.False(outcome.Succeeded);
        Assert.Equal(["group"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void Values_Must_Be_A_Json_Object()
    {
        Assert.True(Validation.Validate(new GlobalSettingsPutRequest("language",
            JsonDocument.Parse("""{"Language":"qq"}""").RootElement.Clone())).Succeeded);

        var notAnObject = Validation.Validate(new GlobalSettingsPutRequest("language",
            JsonDocument.Parse("[]").RootElement.Clone()));
        Assert.False(notAnObject.Succeeded);
        Assert.Equal(["values"], notAnObject.Failures.Select(static f => f.Member));
        Assert.Contains("must be a JSON object", Assert.Single(notAnObject.Failures).Message);
    }

    [Fact]
    public void Every_Group_Key_Of_The_Endpoint_Table_Passes_The_Rule()
    {
        // the record's rule and the endpoint's group table must stay in step: the handler
        // looks the group up there once validation let the request through
        var values = JsonDocument.Parse("{}").RootElement.Clone();
        foreach (var group in SettingsAndIconsEndpoints.Groups.Keys)
        {
            Assert.True(Validation.Validate(new GlobalSettingsPutRequest(group, values)).Succeeded,
                $"group '{group}' is refused by the record's rule");
        }
    }

    [Fact]
    public void Every_Group_The_Rule_Accepts_Is_In_The_Endpoint_Table()
    {
        // the reverse direction: the handler looks Groups[body.Group] up by indexer once
        // validation let the request through, so a group the rule accepts but the table
        // lacks would turn every legal request for it into a 500
        var accepted = typeof(GlobalSettingsPutRequest)
            .GetProperty(nameof(GlobalSettingsPutRequest.Group))!
            .GetCustomAttributes(typeof(AllowedValuesAttribute), inherit: true)
            .Cast<AllowedValuesAttribute>()
            .SelectMany(static attribute => attribute.Values)
            .Cast<string>()
            .ToArray();
        Assert.NotEmpty(accepted);

        foreach (var group in accepted)
        {
            Assert.True(SettingsAndIconsEndpoints.Groups.ContainsKey(group),
                $"group '{group}' passes the record's rule but is missing from the endpoint's table");
        }
    }
}

[Collection("LauncherJars")]
public class SettingsAndIconsApiRuleWireTests
{
    [Fact]
    public async Task A_Rule_Failure_Is_The_Envelope_With_The_Member_Key_Ahead_Of_The_Handler()
    {
        await using var host = await FlintApiHost.StartAsync();

        var unknownGroup = await host.PutAsync("/api/v1/settings", new
        {
            group = "not-a-group",
            values = new Dictionary<string, object> { ["x"] = 1 },
        });
        await AssertInvalidRequestAsync(unknownGroup, "group");

        // the rules run ahead of the handler: a shapeless values is refused by the record,
        // and an unknown key inside a valid group is still the handler's unknown_setting
        var shapelessValues = await host.PutAsync("/api/v1/settings",
            new { group = "meta", values = 42 });
        await AssertInvalidRequestAsync(shapelessValues, "values");

        var unknownSetting = await host.PutAsync("/api/v1/settings", new
        {
            group = "meta",
            values = new Dictionary<string, object> { ["NotAMirrorKey"] = 1 },
        });
        Assert.Equal(HttpStatusCode.BadRequest, unknownSetting.StatusCode);
        Assert.Equal("unknown_setting", JsonDocument.Parse(await unknownSetting.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetProperty("code").GetString());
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
