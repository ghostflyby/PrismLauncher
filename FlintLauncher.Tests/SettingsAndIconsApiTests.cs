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
using FlintLauncher.Core.Config;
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

/// <summary>The JSON-shaped settings keys on the wire (docs/VALIDATION.md section 5.4): a
/// settings PUT takes the native JSON shape or the legacy JSON-text string of the same
/// shape down to every element, refuses junk and elements of the wrong kind, and the
/// settings views emit the native JSON.</summary>
[Collection("LauncherJars")]
public class JsonShapedSettingsApiTests
{
    [Fact]
    public async Task Env_Takes_The_Native_Object_And_The_Legacy_Text()
    {
        await using var host = await FlintApiHost.StartAsync();
        var store = host.Services.GetRequiredService<FlintConfigStore>();

        // the dictionary keys are the environment's own (an anonymous object's members would
        // be camel-cased on the wire)
        var native = await host.PutAsync("/api/v1/settings",
            new
            {
                group = "minecraft",
                values = new Dictionary<string, object> { ["Env"] = new Dictionary<string, string> { ["JAVA_TOOL_OPTIONS"] = "-Xmx1g" } },
            });
        Assert.Equal(HttpStatusCode.NoContent, native.StatusCode);
        Assert.Equal("-Xmx1g", store.Current.MinecraftMisc.Env?["JAVA_TOOL_OPTIONS"]);

        var legacy = await host.PutAsync("/api/v1/settings",
            new { group = "minecraft", values = new Dictionary<string, object> { ["Env"] = """{"A":"B"}""" } });
        Assert.Equal(HttpStatusCode.NoContent, legacy.StatusCode);
        Assert.Equal("B", store.Current.MinecraftMisc.Env?["A"]);

        // the view emits the JSON object, not the map's type name
        var groups = JsonDocument.Parse(await (await host.GetAsync("/api/v1/settings")).Content.ReadAsStringAsync())
            .RootElement.GetProperty("groups");
        Assert.Equal("B", groups.GetProperty("minecraft").GetProperty("Env").GetProperty("A").GetString());
    }

    [Fact]
    public async Task Junk_Text_And_Other_Json_Types_Are_Refused()
    {
        await using var host = await FlintApiHost.StartAsync();
        var store = host.Services.GetRequiredService<FlintConfigStore>();

        // junk text, an array for an object, a number, a boolean, a value that is not a
        // string, a duplicated member name
        foreach (var value in new object[]
                 {
                     "not json", "[]", 42, true, """{"A":1}""", new Dictionary<string, object> { ["A"] = 1 },
                     """{"A":"x","A":"y"}""",
                 })
        {
            var put = await host.PutAsync("/api/v1/settings",
                new { group = "minecraft", values = new Dictionary<string, object> { ["Env"] = value } });
            var error = await AssertRefusedAsync(put, "Env");
            Assert.Contains("a JSON object of strings", Assert.Single(error.GetProperty("Env").EnumerateArray()).GetString());
        }

        Assert.True(store.Current.MinecraftMisc.Env is null or { Count: 0 }, "a refused value must not land");
    }

    [Fact]
    public async Task Json_Null_Resets_The_Member()
    {
        await using var host = await FlintApiHost.StartAsync();
        var store = host.Services.GetRequiredService<FlintConfigStore>();
        Assert.Equal(HttpStatusCode.NoContent, (await host.PutAsync("/api/v1/settings",
            new
            {
                group = "minecraft",
                values = new Dictionary<string, object> { ["Env"] = new Dictionary<string, string> { ["A"] = "1" } },
            })).StatusCode);

        var reset = await host.PutAsync("/api/v1/settings",
            new { group = "minecraft", values = new Dictionary<string, object?> { ["Env"] = null } });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.True(store.Current.MinecraftMisc.Env is null or { Count: 0 });

        // the view stays readable while the member is reset: it reads as the empty shape
        var view = await host.GetAsync("/api/v1/settings");
        Assert.Equal(HttpStatusCode.OK, view.StatusCode);
        var env = JsonDocument.Parse(await view.Content.ReadAsStringAsync()).RootElement
            .GetProperty("groups").GetProperty("minecraft").GetProperty("Env");
        Assert.Equal(JsonValueKind.Object, env.ValueKind);
        Assert.Empty(env.EnumerateObject());
    }

    [Fact]
    public async Task A_Fractional_Syntax_Integer_Is_Not_The_Int_Kind()
    {
        await using var host = await FlintApiHost.StartAsync();

        // the raw body keeps the token as written; a serialized number would not
        foreach (var body in new[]
                 {
                     """{"group":"proxy","values":{"ProxyPort":8080.0}}""", """{"group":"proxy","values":{"ProxyPort":808e0}}""",
                 })
        {
            var put = await host.Client.PutAsJsonAsync("/api/v1/settings", JsonDocument.Parse(body).RootElement);
            await AssertRefusedAsync(put, "ProxyPort");
        }
    }

    [Fact]
    public async Task An_Instance_List_And_Environment_Take_The_Native_Shape()
    {
        await using var host = await FlintApiHost.StartAsync();
        var path = $"/api/v1/instances/{Uri.EscapeDataString(await CreateInstanceAsync(host))}/settings";

        // the keys are unset so far: their declared shape decides, whatever kind the
        // registered default has
        var loaders = await host.PutAsync(path,
            new { overrides = new Dictionary<string, object> { ["ModDownloadLoaders"] = new[] { "fabric", "forge" } } });
        Assert.Equal(HttpStatusCode.NoContent, loaders.StatusCode);
        var env = await host.PutAsync(path,
            new { overrides = new Dictionary<string, object> { ["Env"] = new Dictionary<string, string> { ["A"] = "1" } } });
        Assert.Equal(HttpStatusCode.NoContent, env.StatusCode);
        var links = await host.PutAsync(path,
            new { overrides = new Dictionary<string, object> { ["linkedInstances"] = new[] { "uuid-a" } } });
        Assert.Equal(HttpStatusCode.NoContent, links.StatusCode);
        // the shortcut's path must exist for the stored converter to keep the entry
        var shortcuts = await host.PutAsync(path,
            new
            {
                overrides = new Dictionary<string, object>
                {
                    ["shortcuts"] = new[] { new { name = "Game", filePath = host.HomeDir, target = 0 } },
                },
            });
        Assert.Equal(HttpStatusCode.NoContent, shortcuts.StatusCode);

        var settings = JsonDocument.Parse(await (await host.GetAsync(path)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["fabric", "forge"],
            settings.GetProperty("ModDownloadLoaders").EnumerateArray().Select(static entry => entry.GetString()));
        Assert.Equal("1", settings.GetProperty("Env").GetProperty("A").GetString());
        Assert.Equal(["uuid-a"],
            settings.GetProperty("linkedInstances").EnumerateArray().Select(static entry => entry.GetString()));
        var shortcut = Assert.Single(settings.GetProperty("shortcuts").EnumerateArray());
        Assert.Equal("Game", shortcut.GetProperty("name").GetString());
        Assert.Equal(host.HomeDir, shortcut.GetProperty("filePath").GetString());
        Assert.Equal(0, shortcut.GetProperty("target").GetInt32());

        // an element of the wrong kind is refused — in the native shape and in the JSON-text
        // form alike, a duplicated or extra member included — so nothing is dropped on the
        // way in
        foreach (var (key, value) in new (string, object)[]
                 {
                     ("ModDownloadLoaders", "not json"), ("ModDownloadLoaders", "{}"), ("Env", "not json"), ("Env", 7),
                     ("ModDownloadLoaders", new object[] { "fabric", 42 }),
                     ("linkedInstances", new object[] { "uuid-a", 42 }), ("linkedInstances", """["uuid-a",42]"""),
                     ("Env", new Dictionary<string, object?> { ["A"] = 1 }), ("Env", """{"A":1}"""),
                     ("Env", """{"A":"x","A":"y"}"""),
                     ("shortcuts", new[] { new { name = "a", filePath = "b" } }),
                     ("shortcuts", """[{"name":"a","name":5,"filePath":"b","target":0}]"""),
                     ("shortcuts", """[{"name":"a","filePath":"b","target":1.0}]"""),
                     ("shortcuts", """[{"name":"a","filePath":"b","target":1e0}]"""),
                     ("shortcuts", """[{"name":"a","filePath":"b","target":0,"extra":1}]"""),
                 })
        {
            var put = await host.PutAsync(path,
                new { overrides = new Dictionary<string, object> { [key] = value } });
            await AssertRefusedAsync(put, key);
        }

        // the refusal names what a shortcut entry must be
        var outOfRange = await host.PutAsync(path,
            new { overrides = new Dictionary<string, object> { ["shortcuts"] = """[{"name":"a","filePath":"b","target":3}]""" } });
        var refusal = await AssertRefusedAsync(outOfRange, "shortcuts");
        Assert.Contains("a target from 0 to 2",
            Assert.Single(refusal.GetProperty("shortcuts").EnumerateArray()).GetString());

        // the refused writes changed nothing
        settings = JsonDocument.Parse(await (await host.GetAsync(path)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, settings.GetProperty("ModDownloadLoaders").GetArrayLength());
        Assert.Equal("1", settings.GetProperty("Env").GetProperty("A").GetString());
        Assert.Single(settings.GetProperty("linkedInstances").EnumerateArray());
        Assert.Single(settings.GetProperty("shortcuts").EnumerateArray());
    }

    private static async Task<string> CreateInstanceAsync(FlintApiHost host)
    {
        var create = await host.PostAsync("/api/v1/instances/vanilla", new { name = "JsonShapes", mcVersion = "1.20.1" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        return JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> AssertRefusedAsync(HttpResponseMessage put, string member)
    {
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        var error = JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement.GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        var errors = error.GetProperty("errors");
        Assert.True(errors.TryGetProperty(member, out _), $"'{member}' is missing from the failures: {errors.GetRawText()}");
        return errors.Clone();
    }
}
