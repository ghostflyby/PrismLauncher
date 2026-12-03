// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: POST /instances/{id}/export on the wire. format and format2 are enums the body
// binds (docs/VALIDATION.md section 5.4): a value outside them is the section 5.3
// invalid_request envelope keyed on the member, their names keep their trimmed,
// case-insensitive matching, and an omitted format2 renders the html default. The binding
// itself has its own host-free tests (WireEnumBindingTests); the instance lookup stays an
// environment check in the handler.

using System.Net;
using System.Text.Json;
using Xunit;

namespace FlintLauncher.Tests;

[Collection("LauncherJars")]
public sealed class ExportApiEndpointsTests
{
    [Fact]
    public async Task An_Unknown_Format_Is_Invalid_Request_On_The_Format_Member()
    {
        await using var host = await FlintApiHost.StartAsync();
        var id = await CreateVanillaInstanceAsync(host, "Export Format");

        var response = await host.PostAsync($"/api/v1/instances/{Uri.EscapeDataString(id)}/export",
            new { format = "curseforge" });

        await AssertInvalidRequestAsync(response, "format");
    }

    [Fact]
    public async Task A_Missing_Format_Is_A_Binding_Failure_At_The_Document_Root()
    {
        // format is mandatory by its declaration: an absent member fails at the end of the
        // object, so the failure keys the document root
        await using var host = await FlintApiHost.StartAsync();
        var id = await CreateVanillaInstanceAsync(host, "Export Absent Format");

        var response = await host.PostAsync($"/api/v1/instances/{Uri.EscapeDataString(id)}/export",
            new { name = "x" });

        await AssertInvalidRequestAsync(response, "$");
    }

    [Fact]
    public async Task A_Json_Null_Format_Is_A_Binding_Failure_On_The_Member()
    {
        await using var host = await FlintApiHost.StartAsync();
        var id = await CreateVanillaInstanceAsync(host, "Export Null Format");

        var response = await host.PostAsync($"/api/v1/instances/{Uri.EscapeDataString(id)}/export",
            new { format = (string?)null });

        await AssertInvalidRequestAsync(response, "format");
    }

    [Fact]
    public async Task An_Unknown_Format2_Is_Invalid_Request_On_The_Format2_Member()
    {
        await using var host = await FlintApiHost.StartAsync();
        var id = await CreateVanillaInstanceAsync(host, "Export Format2");

        var response = await host.PostAsync($"/api/v1/instances/{Uri.EscapeDataString(id)}/export",
            new { format = "modlist", format2 = "yaml" });

        await AssertInvalidRequestAsync(response, "format2");
    }

    [Fact]
    public async Task The_Format_Keeps_Its_Trimmed_Case_Insensitive_Matching()
    {
        await using var host = await FlintApiHost.StartAsync();
        var id = await CreateVanillaInstanceAsync(host, "Export Casing");

        await AcceptedTaskAsync(await host.PostAsync(
            $"/api/v1/instances/{Uri.EscapeDataString(id)}/export", new { format = " MODRINTH " }));
    }

    [Fact]
    public async Task An_Unknown_Format2_Is_Refused_Off_The_Modlist_Leg()
    {
        // the enum binds on every leg: a rendering the leg would not read is still refused
        // at the body, where it used to be ignored off the modlist leg
        await using var host = await FlintApiHost.StartAsync();
        var id = await CreateVanillaInstanceAsync(host, "Export Off Leg");

        var response = await host.PostAsync(
            $"/api/v1/instances/{Uri.EscapeDataString(id)}/export",
            new { format = "flame", format2 = "yaml" });

        await AssertInvalidRequestAsync(response, "format2");
    }

    [Fact]
    public async Task A_Known_Format2_Is_Accepted_Off_The_Modlist_Leg()
    {
        // only the modlist leg reads the rendering: a valid one binds on any other leg too,
        // and the request is accepted there
        await using var host = await FlintApiHost.StartAsync();
        var id = await CreateVanillaInstanceAsync(host, "Export Off Leg Valid");

        await AcceptedTaskAsync(await host.PostAsync(
            $"/api/v1/instances/{Uri.EscapeDataString(id)}/export", new { format = "flame", format2 = "html" }));
    }

    [Fact]
    public async Task An_Omitted_Format2_Renders_The_Modlist_In_The_Html_Default()
    {
        await using var host = await FlintApiHost.StartAsync();
        var id = await CreateVanillaInstanceAsync(host, "Export Html Default");

        var accepted = await host.PostAsync($"/api/v1/instances/{Uri.EscapeDataString(id)}/export",
            new { format = "modlist" });
        var task = await SucceededExportTaskAsync(host, accepted);

        Assert.EndsWith("-mods.html", TaskOutputPath(task));
    }

    [Fact]
    public async Task The_Format2_Matching_Keeps_Trim_And_Case()
    {
        await using var host = await FlintApiHost.StartAsync();
        var id = await CreateVanillaInstanceAsync(host, "Export Csv Casing");

        var accepted = await host.PostAsync($"/api/v1/instances/{Uri.EscapeDataString(id)}/export",
            new { format = "modlist", format2 = " CSV " });
        var task = await SucceededExportTaskAsync(host, accepted);

        Assert.EndsWith("-mods.csv", TaskOutputPath(task));
    }

    // ----------------------------------------------------------------------- assertions

    private static async Task<string> CreateVanillaInstanceAsync(FlintApiHost host, string name)
    {
        var create = await host.PostAsync("/api/v1/instances/vanilla",
            new { name, mcVersion = "1.20.1" });
        create.EnsureSuccessStatusCode();
        var id = JsonDocument.Parse(await create.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetString();
        Assert.NotNull(id);
        return id;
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

    private static async Task<JsonElement> AcceptedTaskAsync(HttpResponseMessage accepted)
    {
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var body = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync()).RootElement;
        var taskId = body.GetProperty("taskId").GetString();
        Assert.False(string.IsNullOrEmpty(taskId));
        return body;
    }

    private static async Task<JsonElement> SucceededExportTaskAsync(FlintApiHost host,
        HttpResponseMessage accepted)
    {
        var taskId = (await AcceptedTaskAsync(accepted)).GetProperty("taskId").GetString()!;
        return await host.WaitForTaskStateAsync(taskId, "succeeded", TimeSpan.FromSeconds(20));
    }

    private static string TaskOutputPath(JsonElement task) =>
        task.GetProperty("result").GetProperty("outputPath").GetString()!;
}
