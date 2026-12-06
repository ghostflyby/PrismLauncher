// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the Web validation pipeline (docs/VALIDATION.md section 5.2/5.3) — the error
// envelope a validation failure is written through (the shape the engine's own
// HttpValidationProblemDetails carries), the member-key normalization, the framework's
// default writer for every other problem details, the request records' metadata, and the
// auth-before-rules order of the /api/v1 gate.

using System.Net;
using System.Text;
using System.Text.Json;
using FlintLauncher.Core.ModPlatform;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Endpoints;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

public class ApiErrorServiceTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public ApiErrorServiceTests()
    {
        var services = new ServiceCollection();
        // the Results.Json executor resolves logging off the request services
        services.AddLogging();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private IProblemDetailsService Service => _provider.GetRequiredService<IProblemDetailsService>();

    private async Task<(HttpResponse Response, JsonElement Body)> WriteAsync(ProblemDetails problemDetails)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await Service.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = problemDetails,
        });
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        return (context.Response, (await JsonDocument.ParseAsync(context.Response.Body)).RootElement.Clone());
    }

    [Fact]
    public async Task A_Validation_Problem_Becomes_The_Envelope_With_CamelCase_Member_Paths()
    {
        // the exact problem shape the validation filter and the JSON binding failure produce
        var (response, body) = await WriteAsync(new HttpValidationProblemDetails(
                new Dictionary<string, string[]>
                {
                    ["$.name"] = ["The JSON value could not be converted to System.String."],
                    ["Server.Port"] = ["The field Port must be between 0 and 65535."],
                    ["Items[0].Kind"] = ["The field Kind must be one of: 'Release', 'Beta'."],
                })
        { Status = StatusCodes.Status400BadRequest });

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("application/json", response.ContentType);
        var error = body.GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.Equal(ApiErrorService.DefaultTitle, error.GetProperty("message").GetString());

        // the keys are camelCase paths: the JSON root marker is gone, every dotted segment
        // lower-cases its first letter
        var errors = error.GetProperty("errors");
        Assert.Equal(["items[0].kind", "name", "server.port"],
            errors.EnumerateObject().Select(static key => key.Name).Order().ToArray());
        Assert.Single(errors.GetProperty("name").EnumerateArray());
    }

    [Fact]
    public async Task The_Problem_Title_Becomes_The_Message_With_The_Default_As_Fallback()
    {
        var (response, body) = await WriteAsync(new HttpValidationProblemDetails(
            new Dictionary<string, string[]> { ["mode"] = ["'mode' must be one of: 'normal', 'offline', 'demo'."] })
        {
            Status = StatusCodes.Status400BadRequest,
            Title = "The launch request is invalid.",
        });

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("The launch request is invalid.", body.GetProperty("error").GetProperty("message").GetString());

        var (_, untitled) = await WriteAsync(new HttpValidationProblemDetails(
            new Dictionary<string, string[]> { ["mode"] = ["fail"] })
        {
            Status = StatusCodes.Status400BadRequest,
            Title = null,
        });

        Assert.Equal(ApiErrorService.DefaultTitle, untitled.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Any_Other_Problem_Goes_To_The_Framework_Default_Writer()
    {
        var (response, body) = await WriteAsync(new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Title = "paused",
        });

        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal(503, response.StatusCode);
        Assert.Equal("paused", body.GetProperty("title").GetString());
        Assert.Equal(503, body.GetProperty("status").GetInt32());
        // the default writer decorates with the trace id the way the framework does
        Assert.True(body.TryGetProperty("traceId", out _));
    }

    [Fact]
    public async Task The_Failures_Overload_Writes_The_Grouped_Envelope()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.RequestServices = _provider;
        await ApiJson.Error(
        [
            new ValidationFailure("proxy.proxyPort", "The field ProxyPort must be between 0 and 65535."),
            new ValidationFailure("proxy.proxyPort", "Port is not usable."),
        ]).ExecuteAsync(context);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = (await JsonDocument.ParseAsync(context.Response.Body)).RootElement;
        Assert.Equal(400, context.Response.StatusCode);
        var error = body.GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.Equal(ApiErrorService.DefaultTitle, error.GetProperty("message").GetString());
        var messages = error.GetProperty("errors").GetProperty("proxy.proxyPort");
        Assert.Equal(2, messages.GetArrayLength());
    }

    [Fact]
    public async Task A_Started_Response_Is_Left_Alone()
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(new StartedHttpResponseFeature());
        context.Response.Body = new MemoryStream();

        await Service.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new HttpValidationProblemDetails(
                    new Dictionary<string, string[]> { ["name"] = ["fail"] })
            { Status = StatusCodes.Status400BadRequest },
        });

        // nothing was thrown, and the response is untouched
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Null(context.Response.ContentType);
        Assert.Equal(0, context.Response.Body.Length);
    }

    /// <summary>A response that has already started: the service must decline the write
    /// instead of setting the status line over it (the setter throws once started).</summary>
    private sealed class StartedHttpResponseFeature : IHttpResponseFeature
    {
        public int StatusCode { get; set; } = StatusCodes.Status200OK;

        public string? ReasonPhrase { get; set; }

        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

        public Stream Body { get; set; } = new MemoryStream();

        public bool HasStarted => true;

        public void OnStarting(Func<object, Task> callback, object state) { }

        public void OnCompleted(Func<object, Task> callback, object state) { }
    }

    [Fact]
    public void Request_Records_Of_The_Web_Assembly_Carry_Validation_Metadata()
    {
        // section 8's gate: a type without metadata is refused, so resolving every request
        // record the endpoints take proves the two registrations cover them all
        var validation = _provider.GetRequiredService<FlintValidation>();

        Assert.True(validation.Validate(new VanillaCreateRequest("x", "1.21.4")).Succeeded);
        Assert.True(validation.Validate(new ImportRequest("https://example.com/pack.mrpack")).Succeeded);
        Assert.True(validation.Validate(new PatchInstanceRequest()).Succeeded);
        Assert.True(validation.Validate(new SettingsPutRequest(
            JsonDocument.Parse("""{"notes":"typed"}""").RootElement.Clone())).Succeeded);
        Assert.True(validation.Validate(new LaunchRequest()).Succeeded);
        Assert.True(validation.Validate(new LaunchJoinServer("addr")).Succeeded);
        Assert.True(validation.Validate(new OfflineAccountRequest("n")).Succeeded);
        Assert.True(validation.Validate(new ModsUpdateRequest()).Succeeded);
        Assert.True(validation.Validate(new ModInstallSelection(ResourceProvider.Modrinth, "p")).Succeeded);
        Assert.True(validation.Validate(new CopyInstanceRequest("n")).Succeeded);
        Assert.True(validation.Validate(new WorldRenameRequest("n")).Succeeded);
        Assert.True(validation.Validate(new WorldCopyRequest("n")).Succeeded);
        Assert.True(validation.Validate(new ServerAddRequest("n", "a")).Succeeded);
        Assert.True(validation.Validate(new ScreenshotUploadRequest(["a.png"])).Succeeded);
        Assert.True(validation.Validate(new GameOptionsPutRequest(
            [new GameOptionView("difficulty", "hard")])).Succeeded);
        Assert.True(validation.Validate(new ComponentPatchRequest("1.21.4")).Succeeded);
        Assert.True(validation.Validate(new ComponentInstallRequest("u")).Succeeded);
        Assert.True(validation.Validate(new ComponentMoveRequest(1)).Succeeded);
        Assert.True(validation.Validate(new ExportRequest(ExportFormat.Modrinth)).Succeeded);
        Assert.True(validation.Validate(new GlobalSettingsPutRequest(SettingsGroup.Launcher,
            JsonDocument.Parse("{}").RootElement.Clone())).Succeeded);
        Assert.True(validation.Validate(new PasteRequest("paste body")).Succeeded);
        Assert.True(validation.Validate(new AtLauncherInstallRequest("n", "v")).Succeeded);
        Assert.True(validation.Validate(new FtbInstallRequest(1)).Succeeded);
        Assert.True(validation.Validate(
            new TechnicInstallRequest(Url: "https://example.com/pack.zip")).Succeeded);
        Assert.True(validation.Validate(new SkinApplyRequest("p")).Succeeded);
        // the form-derived skin records the handlers construct and validate
        Assert.True(validation.Validate(new SkinUploadRequest(
            new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "file", "skin.png"), "slim")).Succeeded);
        Assert.True(validation.Validate(new CapeChangeRequest("1234-abcd")).Succeeded);
        // a fully qualified path named like a known launcher directory: the accepted source
        // shape of the migration records
        Assert.True(validation.Validate(
            new PrismImportRequest(Path.Combine(Path.GetTempPath(), "PrismLauncher"), false)).Succeeded);
        Assert.True(validation.Validate(
            new PrismDeclineRequest(Path.Combine(Path.GetTempPath(), "PrismLauncher"))).Succeeded);
    }
}

[Collection("LauncherJars")]
public class ApiValidationPipelineTests
{
    [Fact]
    public async Task A_Json_Binding_Failure_Is_The_Envelope_With_The_Normalized_Key()
    {
        await using var host = await FlintApiHost.StartAsync();
        var response = await host.Client.PostAsync("/api/v1/instances/vanilla",
            new StringContent("""{"name":"x","mcVersion":123}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var error = body.GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(error.GetProperty("message").GetString()));
        // the JSON path "$.mcVersion" lands as the camelCase member key
        var messages = error.GetProperty("errors").GetProperty("mcVersion");
        Assert.NotEmpty(messages.EnumerateArray());
    }

    [Fact]
    public async Task A_Request_Without_A_Token_Is_401_Before_Any_Binding_Or_Rule()
    {
        await using var host = await FlintApiHost.StartAsync();
        using var client = host.CreateUnauthorizedClient();
        var response = await client.PostAsync("/api/v1/instances/vanilla",
            new StringContent("""{"name":123}""", Encoding.UTF8, "application/json"));

        // the token gate is middleware ahead of the endpoints: an invalid body cannot turn
        // the answer into a 400
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("unauthorized", body.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_Unmapped_Api_Path_Keeps_Its_404_And_The_Mapped_One_Is_Still_Gated()
    {
        await using var host = await FlintApiHost.StartAsync();
        using var unauthenticated = host.CreateUnauthorizedClient();

        // the gate covers matched endpoints only, like the group filter it replaces
        Assert.Equal(HttpStatusCode.NotFound,
            (await unauthenticated.GetAsync("/api/v1/definitely-unmapped")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await host.GetAsync("/api/v1/definitely-unmapped")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await unauthenticated.GetAsync("/api/v1/instances")).StatusCode);
    }

    [Fact]
    public async Task An_Envelope_Without_Failures_Carries_No_Errors_Member()
    {
        await using var host = await FlintApiHost.StartAsync();
        var response = await host.GetAsync("/api/v1/instances/definitely-missing");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("instance_not_found", body.GetProperty("error").GetProperty("code").GetString());
        Assert.False(body.GetProperty("error").TryGetProperty("errors", out _));
    }
}
