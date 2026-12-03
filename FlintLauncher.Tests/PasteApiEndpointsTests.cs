// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: POST /api/v1/paste request rules. The body names exactly one paste source —
// content or taskId — so both-set and neither-set fail under the two members, a blank
// taskId counts as absent, and content the body carries is never empty. A failure is the
// invalid_request envelope keyed on the members; the unknown task stays the handler's
// environment check (task_not_found).

using System.Net;
using System.Text;
using System.Text.Json;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

/// <summary>The record's rules, host-free (docs/VALIDATION.md section 8).</summary>
public sealed class PasteRequestRuleTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public PasteRequestRuleTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    [Fact]
    public void A_Body_Naming_Both_Sources_Fails_Under_Both_Members()
    {
        var members = Validation.Validate(new PasteRequest("inline text", "task-1"))
            .Failures.Select(static failure => failure.Member).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["content", "taskId"], members);
    }

    [Fact]
    public void A_Body_Naming_Neither_Source_Fails_Under_Both_Members()
    {
        var members = Validation.Validate(new PasteRequest())
            .Failures.Select(static failure => failure.Member).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["content", "taskId"], members);
    }

    [Fact]
    public void A_Blank_TaskId_Is_Absent()
    {
        // the blank selection takes the content leg, like the handler's own read of it
        Assert.True(Validation.Validate(new PasteRequest("inline text", "  ")).Succeeded);
    }

    [Fact]
    public void Content_The_Body_Carries_Is_Never_Empty()
    {
        // the member rule fails first, so the exactly-one rule does not run beside it
        var failure = Assert.Single(
            Validation.Validate(new PasteRequest("", "task-1")).Failures);
        Assert.Equal("content", failure.Member);

        failure = Assert.Single(Validation.Validate(new PasteRequest("")).Failures);
        Assert.Equal("content", failure.Member);
    }

    [Fact]
    public void The_Accepted_Shapes_Pass()
    {
        Assert.True(Validation.Validate(new PasteRequest("inline text")).Succeeded);
        // a whitespace-only content is a real one (its length is what rules, not its content)
        Assert.True(Validation.Validate(new PasteRequest(" ")).Succeeded);
        Assert.True(Validation.Validate(new PasteRequest(null, "task-1")).Succeeded);
    }
}

[Collection("LauncherJars")]
public sealed class PasteApiEndpointsTests
{
    [Fact]
    public async Task A_Body_Naming_Neither_Source_Is_Invalid_Request_Under_Both_Members()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/paste", new { });

        var error = await AssertInvalidRequestAsync(response);
        Assert.True(error.GetProperty("errors").TryGetProperty("content", out _));
        Assert.True(error.GetProperty("errors").TryGetProperty("taskId", out _));
    }

    [Fact]
    public async Task A_Body_Naming_Both_Sources_Is_Invalid_Request_Under_Both_Members()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/paste",
            new { content = "inline text", taskId = "ghost-task" });

        var error = await AssertInvalidRequestAsync(response);
        Assert.True(error.GetProperty("errors").TryGetProperty("content", out _));
        Assert.True(error.GetProperty("errors").TryGetProperty("taskId", out _));
    }

    [Fact]
    public async Task An_Empty_Content_Fails_On_The_Content_Member()
    {
        // an explicitly supplied empty content is a second shape next to the taskId, not an
        // absent one — and an empty one on its own too
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/paste", new { content = "", taskId = "ghost-task" });

        var error = await AssertInvalidRequestAsync(response);
        Assert.True(error.GetProperty("errors").TryGetProperty("content", out _));
    }

    [Fact]
    public async Task An_Unknown_Task_Stays_Not_Found()
    {
        // the registry lookup is an environment check in the handler and keeps its code
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/paste", new { taskId = "ghost-task" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("task_not_found", (await ErrorAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_Missing_Or_Null_Body_Is_A_Bare_Bad_Request()
    {
        // the non-nullable body declaration refuses an absent or JSON-null body by binding;
        // docs/VALIDATION.md section 3: it never reaches the engine or the error service,
        // so the answer is a bare 400 without an error envelope
        await using var host = await FlintApiHost.StartAsync();

        var nullBody = await host.Client.PostAsync("/api/v1/paste",
            new StringContent("null", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, nullBody.StatusCode);

        var absent = await host.Client.PostAsync("/api/v1/paste", null);
        Assert.Equal(HttpStatusCode.BadRequest, absent.StatusCode);
    }

    // ----------------------------------------------------------------------- assertions

    private static async Task<JsonElement> AssertInvalidRequestAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await ErrorAsync(response);
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        return error;
    }

    private static async Task<JsonElement> ErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error").Clone();
}
