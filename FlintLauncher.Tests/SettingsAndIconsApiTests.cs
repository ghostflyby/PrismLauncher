// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: PUT /api/v1/settings (docs/VALIDATION.md section 5.4) — group is an enum the body
// binds and values is a JSON object, ruled host-free on the request record, and on the wire
// a failure is the invalid_request envelope with the failing member's key, answered ahead
// of the handler's environment checks (the unknown_setting whitelist keeps its code).

using System.Net;
using System.Text.Json;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
    public void Values_Must_Be_A_Json_Object()
    {
        Assert.True(Validation.Validate(new GlobalSettingsPutRequest(SettingsGroup.Language,
            JsonDocument.Parse("""{"Language":"qq"}""").RootElement.Clone())).Succeeded);

        var notAnObject = Validation.Validate(new GlobalSettingsPutRequest(SettingsGroup.Language,
            JsonDocument.Parse("[]").RootElement.Clone()));
        Assert.False(notAnObject.Succeeded);
        Assert.Equal(["values"], notAnObject.Failures.Select(static f => f.Member));
        Assert.Contains("must be a JSON object", Assert.Single(notAnObject.Failures).Message);
    }
}

[Collection("LauncherJars")]
public class SettingsAndIconsApiRuleWireTests
{
    [Fact]
    public async Task A_Failure_Is_The_Envelope_With_The_Member_Key_Ahead_Of_The_Handler()
    {
        await using var host = await FlintApiHost.StartAsync();

        // a name outside the group enum fails the body's binding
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

    [Fact]
    public async Task AutomaticJava_Is_Retired_From_The_Java_Group()
    {
        await using var host = await FlintApiHost.StartAsync();

        // the instance-level flag serves from the instance settings endpoints; the
        // launcher view carries only the global switches (docs/reform/LAYERING.md
        // section 3)
        var groups = JsonDocument.Parse(await (await host.GetAsync("/api/v1/settings")).Content
            .ReadAsStringAsync()).RootElement.GetProperty("groups");
        Assert.False(groups.GetProperty("java").TryGetProperty("AutomaticJava", out _));
        Assert.True(groups.GetProperty("java").TryGetProperty("AutomaticJavaSwitch", out _));

        // and a PUT naming it refuses the whole group as unknown
        var put = await host.PutAsync("/api/v1/settings", new
        {
            group = "java",
            values = new Dictionary<string, object> { ["AutomaticJava"] = false },
        });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Equal("unknown_setting", JsonDocument.Parse(await put.Content.ReadAsStringAsync())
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

/// <summary>The split launcher config on the wire: a group PUT whose members straddle the
/// two files commits once and lands in both; the GET view resolves across them.</summary>
[Collection("LauncherJars")]
public class SettingsPlacementApiTests
{
    [Fact]
    public async Task A_Group_Put_Spanning_Both_Placements_Lands_In_Both_Files()
    {
        await using var host = await FlintApiHost.StartAsync();
        var store = host.Services.GetRequiredService<FlintConfigStore>();
        var commits = 0;
        using var subscription = store.Monitor.OnChange(_ => commits++);

        var put = await host.PutAsync("/api/v1/settings", new
        {
            group = "minecraft",
            values = new Dictionary<string, object>
            {
                // non-roaming (memory/commands/env) and roamable (window/game time/fixes)
                ["MinMemAlloc"] = 1024,
                ["MaxMemAlloc"] = 2048,
                ["PreLaunchCommand"] = "echo go",
                ["Env"] = new Dictionary<string, string> { ["FLINT_TEST"] = "1" },
                ["LaunchMaximized"] = true,
                ["ShowGameTime"] = false,
                ["OnlineFixes"] = true,
            },
        });
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        Assert.Equal(2, commits); // one update per file

        // each file carries exactly its placement set (parsed shape, not byte offsets)
        var roamable = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(host.HomeDir, "config", "flint.json"))).RootElement;
        var local = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(host.HomeDir, "data", ".local", "flint.json"))).RootElement;
        Assert.Equal(1024, local.GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
        Assert.Equal(2048, local.GetProperty("memory").GetProperty("maxMemAlloc").GetInt32());
        Assert.Equal("echo go", local.GetProperty("commands").GetProperty("preLaunchCommand").GetString());
        Assert.Equal("1", local.GetProperty("minecraftMisc").GetProperty("env").GetProperty("FLINT_TEST").GetString());
        // the other placement's domain serializes empty (WhenWritingNull drops its null
        // members) — parsed shape, not byte offsets
        Assert.False(local.GetProperty("window").EnumerateObject().Any());
        Assert.True(roamable.GetProperty("window").GetProperty("launchMaximized").GetBoolean());
        Assert.False(roamable.GetProperty("gameTime").GetProperty("showGameTime").GetBoolean());
        Assert.True(roamable.GetProperty("minecraftMisc").GetProperty("onlineFixes").GetBoolean());
        Assert.False(roamable.GetProperty("memory").EnumerateObject().Any());

        // the GET view resolves across the two files
        var groups = JsonDocument.Parse(await (await host.GetAsync("/api/v1/settings")).Content
            .ReadAsStringAsync()).RootElement.GetProperty("groups");
        var minecraft = groups.GetProperty("minecraft");
        Assert.Equal(1024, minecraft.GetProperty("MinMemAlloc").GetInt32());
        Assert.Equal(2048, minecraft.GetProperty("MaxMemAlloc").GetInt32());
        Assert.Equal("echo go", minecraft.GetProperty("PreLaunchCommand").GetString());
        Assert.Equal("1", minecraft.GetProperty("Env").GetProperty("FLINT_TEST").GetString());
        Assert.True(minecraft.GetProperty("LaunchMaximized").GetBoolean());
        Assert.False(minecraft.GetProperty("ShowGameTime").GetBoolean());
        Assert.True(minecraft.GetProperty("OnlineFixes").GetBoolean());
    }
}
