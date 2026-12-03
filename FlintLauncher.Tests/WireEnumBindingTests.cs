// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the enum-typed request members of docs/VALIDATION.md section 5.4 — a member bound
// through CamelCaseEnumConverter reads its wire name trimmed and case-insensitively, an
// integer, an integer string, an empty string or a name outside the enum is a binding
// failure keyed by the member, the wire enums map onto their domain counterparts, and the
// hand-written wire spellings agree with the converter.

using System.Text.Json;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.ModPlatform;
using FlintLauncher.Core.ModPlatform.Helpers;
using FlintLauncher.Core.Skins;
using FlintLauncher.Web.Endpoints;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace FlintLauncher.Tests;

public sealed class WireEnumBindingTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public WireEnumBindingTests()
    {
        var services = new ServiceCollection();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    // the HTTP JSON options exactly as the API registers them, without a host: the Web
    // assembly's generated context resolves the records, and the declaration-strict
    // switches are on (ApiErrorService.AddApiValidation)
    private JsonSerializerOptions Options =>
        _provider.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;

    [Fact]
    public void Enum_Members_Read_Their_Wire_Names_Trimmed_And_Case_Insensitively()
    {
        Assert.Equal(LaunchMode.Offline, Read<LaunchRequest>("""{"mode":" offline "}""").Mode);
        Assert.Equal(LaunchMode.Demo, Read<LaunchRequest>("""{"mode":"DEMO"}""").Mode);
        Assert.Equal(LaunchMode.Normal, Read<LaunchRequest>("{}").Mode);

        Assert.Equal(ResourceProvider.Flame,
            Read<ModInstallSelection>("""{"provider":" Flame ","projectId":"p"}""").Provider);

        Assert.Equal([ReleaseChannel.Beta, ReleaseChannel.Release],
            Read<ModsUpdateRequest>("""{"releaseTypes":["BETA"," release "]}""").ReleaseTypes);

        Assert.Equal(ExportFormat.Modrinth, Read<ExportRequest>("""{"format":" MODRINTH "}""").Format);
        Assert.Equal(ModListRendering.Csv,
            Read<ExportRequest>("""{"format":"modlist","format2":" CSV "}""").Format2);
        Assert.Null(Read<ExportRequest>("""{"format":"modlist"}""").Format2);

        Assert.Equal(SettingsGroup.Minecraft,
            Read<GlobalSettingsPutRequest>("""{"group":" Minecraft ","values":{}}""").Group);

        Assert.Equal(SkinModelKind.Slim, Read<SkinApplyRequest>("""{"profileId":"p","model":" SLIM "}""").Model);
        Assert.Null(Read<SkinApplyRequest>("""{"profileId":"p","model":null}""").Model);
        Assert.Null(Read<SkinApplyRequest>("""{"profileId":"p"}""").Model);

        Assert.Equal(ImportMethod.Move,
            Read<PrismImportRequest>("""{"source":"/x","dryRun":false,"mode":" MOVE "}""").Mode);
        Assert.Equal(ImportMethod.Cow, Read<PrismImportRequest>("""{"source":"/x","dryRun":false,"mode":"COW"}""").Mode);
        Assert.Equal(ImportMethod.Cow, Read<PrismImportRequest>("""{"source":"/x","dryRun":false}""").Mode);
    }

    [Fact]
    public void A_Refused_Value_Is_A_Binding_Failure_Keyed_By_Its_Path()
    {
        foreach (var (type, json, path) in RefusedCases)
        {
            var exception = Assert.IsType<JsonException>(Bind(type, json));
            Assert.True(path == exception.Path, $"{json}: failed at '{exception.Path}', expected '{path}'");
        }
    }

    [Fact]
    public void An_Enum_Member_Writes_Back_As_Its_Wire_Name()
    {
        Assert.Equal("offline", Written(new LaunchRequest(Mode: LaunchMode.Offline)).GetProperty("mode").GetString());
        Assert.Equal("flame",
            Written(new ModInstallSelection(ResourceProvider.Flame, "p")).GetProperty("provider").GetString());
        Assert.Equal("cow",
            Written(new PrismImportRequest("/x", false)).GetProperty("mode").GetString());
        Assert.Equal("proxy", Written(new GlobalSettingsPutRequest(SettingsGroup.Proxy,
            JsonDocument.Parse("{}").RootElement.Clone())).GetProperty("group").GetString());
    }

    [Fact]
    public void The_Wire_Enums_Map_Onto_Their_Domain_Counterparts()
    {
        Assert.Equal(ModListFormat.Plaintxt, ModListRendering.Plain.ToModListFormat());
        Assert.Equal("txt", ModListExportTask.ExtensionOf(ModListFormat.Plaintxt));
        Assert.Equal(ModListFormat.Html, ModListRendering.Html.ToModListFormat());
        Assert.Equal("md", ModListExportTask.ExtensionOf(ModListFormat.Markdown));

        Assert.Equal(new IndexedVersionType(IndexedVersionTypeValue.Alpha), ReleaseChannel.Alpha.ToIndexedVersionType());
        Assert.Equal(new IndexedVersionType(IndexedVersionTypeValue.Release), ReleaseChannel.Release.ToIndexedVersionType());

        Assert.Equal(ImportMode.CopyOnWrite, ImportMethod.Cow.ToImportMode());
        Assert.Equal(ImportMode.Move, ImportMethod.Move.ToImportMode());
        Assert.Equal(ImportMode.Copy, ImportMethod.Copy.ToImportMode());

        // every settings page group has a key table, and the table names no other group
        Assert.Equal(Enum.GetValues<SettingsGroup>().Order(), SettingsAndIconsEndpoints.Groups.Keys.Order());
    }

    [Fact]
    public void The_Hand_Written_Wire_Spellings_Are_The_Converter_s()
    {
        // the settings view keys its groups by hand, and the task views spell the provider
        // by hand: both must write what the converter writes
        foreach (var group in Enum.GetValues<SettingsGroup>())
        {
            Assert.Equal(group.WireName(), Written(group).GetString());
        }

        foreach (var provider in Enum.GetValues<ResourceProvider>())
        {
            Assert.Equal(ModPlatformTasks.ProviderKey(provider), Written(provider).GetString());
        }
    }

    // every shape an enum member refuses: a name outside the enum, an integer, an integer
    // string, another token kind, an empty string, a JSON null on a non-nullable member or
    // as a list element, a required member that is absent — keyed by JSON path
    private static readonly (Type Type, string Json, string Path)[] RefusedCases =
    [
        (typeof(LaunchRequest), """{"mode":"survival"}""", "$.mode"),
        (typeof(LaunchRequest), """{"mode":1}""", "$.mode"),
        (typeof(LaunchRequest), """{"mode":"1"}""", "$.mode"),
        (typeof(LaunchRequest), """{"mode":true}""", "$.mode"),
        (typeof(LaunchRequest), """{"mode":""}""", "$.mode"),
        (typeof(LaunchRequest), """{"mode":null}""", "$.mode"),
        (typeof(ModInstallSelection), """{"provider":"ftb","projectId":"p"}""", "$.provider"),
        (typeof(ModInstallSelection), """{"provider":null,"projectId":"p"}""", "$.provider"),
        (typeof(ModInstallSelection), """{"projectId":"p"}""", "$"),
        (typeof(ModsUpdateRequest), """{"releaseTypes":["gamma"]}""", "$.releaseTypes[0]"),
        (typeof(ModsUpdateRequest), """{"releaseTypes":["release",2]}""", "$.releaseTypes[1]"),
        (typeof(ModsUpdateRequest), """{"releaseTypes":["release",null]}""", "$.releaseTypes[1]"),
        (typeof(ExportRequest), """{"format":"curseforge"}""", "$.format"),
        (typeof(ExportRequest), """{"format":null}""", "$.format"),
        (typeof(ExportRequest), "{}", "$"),
        (typeof(ExportRequest), """{"format":"modlist","format2":"yaml"}""", "$.format2"),
        (typeof(ExportRequest), """{"format":"modlist","format2":""}""", "$.format2"),
        (typeof(GlobalSettingsPutRequest), """{"group":"not-a-group","values":{}}""", "$.group"),
        (typeof(GlobalSettingsPutRequest), """{"group":null,"values":{}}""", "$.group"),
        (typeof(GlobalSettingsPutRequest), """{"values":{}}""", "$"),
        (typeof(SkinApplyRequest), """{"profileId":"p","model":"wide"}""", "$.model"),
        (typeof(SkinApplyRequest), """{"profileId":"p","model":""}""", "$.model"),
        (typeof(PrismImportRequest), """{"source":"/x","dryRun":false,"mode":"zip"}""", "$.mode"),
        (typeof(PrismImportRequest), """{"source":"/x","dryRun":false,"mode":1}""", "$.mode"),
        (typeof(PrismImportRequest), """{"source":"/x","dryRun":false,"mode":""}""", "$.mode"),
    ];

    private T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;

    private JsonElement Written<T>(T value) =>
        JsonDocument.Parse(JsonSerializer.Serialize(value, Options)).RootElement;

    /// <summary>The binding failure of a body, or null when it bound.</summary>
    private JsonException? Bind(Type type, string json)
    {
        try
        {
            JsonSerializer.Deserialize(json, type, Options);
            return null;
        }
        catch (JsonException e)
        {
            return e;
        }
    }
}

[Collection("LauncherJars")]
public sealed class WireEnumOpenApiTests
{
    [Fact]
    public async Task The_OpenAPI_Document_Lists_The_Accepted_Names_Of_Every_Enum_Member()
    {
        // the enum is the contract a client reads: the schema of each typed member names
        // its accepted spellings, and a defaulted member's default is one of them
        await using var host = await FlintApiHost.StartAsync();
        var schemas = JsonDocument.Parse(
                await (await host.GetAsync("/openapi/v1.json")).Content.ReadAsStringAsync())
            .RootElement.GetProperty("components").GetProperty("schemas");

        Assert.Equal(["normal", "offline", "demo"], Names(schemas, "LaunchMode"));
        Assert.Equal("normal", schemas.GetProperty("LaunchMode").GetProperty("default").GetString());
        Assert.Equal(["modrinth", "flame"], Names(schemas, "ResourceProvider"));
        Assert.Equal(["classic", "slim", null], Names(schemas, "SkinModelKind"));
        Assert.Equal(["cow", "move", "copy"], Names(schemas, "ImportMethod"));
        Assert.Equal("cow", schemas.GetProperty("ImportMethod").GetProperty("default").GetString());
        Assert.Equal(["modrinth", "flame", "modlist"], Names(schemas, "ExportFormat"));
        Assert.Equal(["html", "markdown", "plain", "json", "csv", null], Names(schemas, "ModListRendering"));
        Assert.Equal(
            ["launcher", "minecraft", "java", "dirs", "language", "meta", "proxy", "api", "tools"],
            Names(schemas, "SettingsGroup"));
        Assert.Equal(["release", "beta", "alpha"], Names(schemas, "ReleaseChannel"));
    }

    private static string?[] Names(JsonElement schemas, string name) =>
        [.. schemas.GetProperty(name).GetProperty("enum").EnumerateArray().Select(static value => value.GetString())];
}
