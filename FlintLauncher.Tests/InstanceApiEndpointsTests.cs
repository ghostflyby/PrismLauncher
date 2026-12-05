// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the request rules of the instance endpoints (docs/VALIDATION.md section 5.4) —
// POST /instances/vanilla (blank name/mcVersion), POST /instances/import (absolute
// http/https/file URL), POST /instances/{ref}/copy (blank name) and PUT
// /instances/{ref}/settings (the overrides object shape) — as host-less rule runs over the
// request records, and on the wire: a rule failure is the invalid_request envelope with the
// failing member's key, answered ahead of the handler's environment checks.

using System.Net;
using System.Text.Json;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

public class InstanceApiRequestRuleTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public InstanceApiRequestRuleTests()
    {
        var services = new ServiceCollection();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    [Fact]
    public void Vanilla_Name_And_McVersion_Must_Not_Be_Blank()
    {
        Assert.True(Validation.Validate(new VanillaCreateRequest("New Instance", "1.20.1"))
            .Succeeded);

        var name = Validation.Validate(new VanillaCreateRequest("   ", "1.20.1"));
        Assert.False(name.Succeeded);
        Assert.Equal(["name"], name.Failures.Select(static f => f.Member));
        Assert.Contains("must not be blank", Assert.Single(name.Failures).Message);

        var mcVersion = Validation.Validate(new VanillaCreateRequest("New Instance", " "));
        Assert.False(mcVersion.Succeeded);
        Assert.Equal(["mcVersion"], mcVersion.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void Import_Url_Must_Be_An_Absolute_Http_S_Or_File_Url()
    {
        Assert.True(Validation.Validate(new ImportRequest("https://example.com/pack.mrpack")).Succeeded);
        Assert.True(Validation.Validate(new ImportRequest("http://example.com/pack.zip")).Succeeded);
        Assert.True(Validation.Validate(new ImportRequest("file:///tmp/pack.zip")).Succeeded);

        var unparsable = Validation.Validate(new ImportRequest("not-a-url"));
        Assert.False(unparsable.Succeeded);
        Assert.Equal(["url"], unparsable.Failures.Select(static f => f.Member));
        Assert.Contains("must be an absolute http/https/file URL",
            Assert.Single(unparsable.Failures).Message);

        // absolute, but of a scheme the import task does not fetch
        var wrongScheme = Validation.Validate(new ImportRequest("ftp://example.com/pack.zip"));
        Assert.False(wrongScheme.Succeeded);
        Assert.Equal(["url"], wrongScheme.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void Copy_Name_Must_Not_Be_Blank()
    {
        Assert.True(Validation.Validate(new CopyInstanceRequest("Copied")).Succeeded);

        var outcome = Validation.Validate(new CopyInstanceRequest(""));
        Assert.False(outcome.Succeeded);
        Assert.Equal(["name"], outcome.Failures.Select(static f => f.Member));
        Assert.Contains("must not be blank", Assert.Single(outcome.Failures).Message);
    }

    [Fact]
    public void SettingsPut_Overrides_Must_Be_A_Json_Object()
    {
        Assert.True(Validation.Validate(new SettingsPutRequest(
            JsonDocument.Parse("""{"notes":"typed"}""").RootElement.Clone())).Succeeded);

        var notAnObject = Validation.Validate(new SettingsPutRequest(
            JsonDocument.Parse("[]").RootElement.Clone()));
        Assert.False(notAnObject.Succeeded);
        Assert.Equal(["overrides"], notAnObject.Failures.Select(static f => f.Member));
        Assert.Contains("must be a JSON object", Assert.Single(notAnObject.Failures).Message);
    }
}

[Collection("LauncherJars")]
public class InstanceApiRuleWireTests
{
    [Fact]
    public async Task A_Rule_Failure_Is_The_Envelope_With_The_Member_Key_Ahead_Of_The_Handler()
    {
        await using var host = await FlintApiHost.StartAsync();

        // blank name / mcVersion on the vanilla create
        var blankName = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "   ", mcVersion = "1.20.1" });
        await AssertInvalidRequestAsync(blankName, "name");

        var blankMcVersion = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "New Instance", mcVersion = " " });
        await AssertInvalidRequestAsync(blankMcVersion, "mcVersion");

        // import: absolute URL of a scheme the import task does not fetch
        var wrongScheme = await host.PostAsync("/api/v1/instances/import",
            new { url = "ftp://example.com/pack.zip" });
        await AssertInvalidRequestAsync(wrongScheme, "url");

        // the rules run before the handler: a ghost ref gets the envelope, not the
        // instance lookup's 404
        var blankCopy = await host.PostAsync("/api/v1/instances/ghost/copy", new { name = "" });
        await AssertInvalidRequestAsync(blankCopy, "name");

        var shapelessOverrides = await host.PutAsync("/api/v1/instances/ghost/settings",
            new { overrides = 42 });
        await AssertInvalidRequestAsync(shapelessOverrides, "overrides");
    }

    [Fact]
    public async Task Instance_Settings_AutomaticJava_Keeps_Working_Through_The_Instance_Registry()
    {
        // the flag is an instance key (docs/reform/LAYERING.md section 3): it retired from
        // the launcher java group, the instance settings PUT/GET is its home and unaffected
        await using var host = await FlintApiHost.StartAsync();
        var create = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "Auto Java", mcVersion = "1.20.1" });
        create.EnsureSuccessStatusCode();
        var id = JsonDocument.Parse(await create.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetString();
        Assert.NotNull(id);
        var path = $"/api/v1/instances/{Uri.EscapeDataString(id)}/settings";

        var put = await host.PutAsync(path,
            new { overrides = new Dictionary<string, object> { ["AutomaticJava"] = true } });
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);

        var settings = JsonDocument.Parse(await (await host.GetAsync(path)).Content
            .ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.True, settings.GetProperty("AutomaticJava").ValueKind);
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
