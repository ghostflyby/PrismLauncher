// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FlintLauncher.Tests;

/// <summary>Contract for an in-process HTTP stub whose endpoints resolve the active stub
/// instance per request so an xUnit fixture can reset state between tests without restarting
/// the <see cref="TestServer"/>.</summary>
public interface IWebHostStub<in TSelf> where TSelf : class, IWebHostStub<TSelf>, new()
{
    static abstract void MapEndpoints(IEndpointRouteBuilder endpoints, Func<TSelf> current);
}

/// <summary>Shared xUnit <see cref="IAsyncLifetime"/> base for in-process
/// <see cref="TestServer"/> stub fixtures.</summary>
public abstract class StubFixtureBase : IAsyncLifetime
{
    private WebApplication _app = null!;

    public HttpClient Client { get; private set; } = null!;

    public HttpMessageHandler Handler => _app.GetTestServer().CreateHandler();

    public async ValueTask InitializeAsync()
    {
        _app = await TestStubBuilderExtensions.StartStubAppAsync(MapEndpoints);
        Client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    protected abstract void MapEndpoints(IEndpointRouteBuilder endpoints);
}

/// <summary>xUnit class/collection fixture hosting a single <typeparamref name="TStub"/> on
/// an in-process <see cref="TestServer"/>.</summary>
public sealed class StubFixture<TStub> : StubFixtureBase
    where TStub : class, IWebHostStub<TStub>, new()
{
    private TStub _current = new();

    /// <summary>Replaces the active stub state with a fresh instance for the next test.</summary>
    public TStub Reset() => _current = new TStub();

    protected override void MapEndpoints(IEndpointRouteBuilder endpoints) =>
        TStub.MapEndpoints(endpoints, () => _current);
}

/// <summary>xUnit class/collection fixture hosting two domain stubs on one shared
/// <see cref="TestServer"/>.</summary>
public sealed class StubFixture<TFirst, TSecond> : StubFixtureBase
    where TFirst : class, IWebHostStub<TFirst>, new()
    where TSecond : class, IWebHostStub<TSecond>, new()
{
    private TFirst _first = new();
    private TSecond _second = new();

    /// <summary>Replaces both active stub states with fresh instances for the next test.</summary>
    public (TFirst First, TSecond Second) Reset()
    {
        _first = new TFirst();
        _second = new TSecond();
        return (_first, _second);
    }

    protected override void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        TFirst.MapEndpoints(endpoints, () => _first);
        TSecond.MapEndpoints(endpoints, () => _second);
    }
}

/// <summary>Configures in-process <see cref="TestServer"/> stubs on an
/// <see cref="IWebHostBuilder"/> in a single call. Multiple <c>Use*Stub</c> calls on the same
/// builder share one <see cref="EndpointRoutingApplicationBuilderExtensions.UseRouting"/> /
/// <see cref="EndpointRoutingApplicationBuilderExtensions.UseEndpoints"/> pass.</summary>
internal static class TestStubBuilderExtensions
{
    public const string DefaultBaseUrl = "http://localhost";

    /// <summary>Configures <see cref="TestServer"/>, routing, logging, and registers
    /// <paramref name="mapEndpoints"/> into the host's shared stub routing table.</summary>
    public static IWebHostBuilder UseStubEndpoints(
        this IWebHostBuilder builder, Action<IEndpointRouteBuilder> mapEndpoints)
    {
        builder.UseTestServer();
        builder.ConfigureServices(services =>
        {
            services.AddRouting();
            services.AddLogging();
            services.AddSingleton(new StubEndpointRegistration(mapEndpoints));
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IStartupFilter, StubEndpointsStartupFilter>());
        });
        return builder;
    }

    /// <summary>Configures an in-process <see cref="TestServer"/> answering every HTTP method
    /// and path with <paramref name="handler"/>.</summary>
    public static IWebHostBuilder UseHttpStub(
        this IWebHostBuilder builder, RequestDelegate handler) =>
        builder.UseStubEndpoints(endpoints => endpoints.Map("/{**path}", handler));

    /// <summary>Builds and starts an in-process <see cref="TestServer"/> application with the
    /// mapped endpoints.</summary>
    public static async Task<WebApplication> StartStubAppAsync(Action<IEndpointRouteBuilder> mapEndpoints)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseStubEndpoints(mapEndpoints);
        var app = builder.Build();
        await app.StartAsync();
        return app;
    }

    /// <summary>Builds and starts an in-process <see cref="TestServer"/> application answering
    /// every HTTP method and path with <paramref name="handler"/>.</summary>
    public static Task<WebApplication> StartHttpStubAsync(RequestDelegate handler) =>
        StartStubAppAsync(endpoints => endpoints.Map("/{**path}", handler));

    private sealed record StubEndpointRegistration(Action<IEndpointRouteBuilder> Map);

    private sealed class StubEndpointsStartupFilter(
        IEnumerable<StubEndpointRegistration> registrations) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                foreach (var registration in registrations)
                {
                    registration.Map(endpoints);
                }
            });
            next(app);
        };
    }
}

/// <summary>Request and response helpers shared by in-process test stubs.</summary>
internal static class TestHttp
{
    /// <summary>Reads the full request body as raw bytes.</summary>
    public static async Task<byte[]> ReadBodyAsync(HttpRequest request)
    {
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    /// <summary>Writes a fixed response body with a custom status and optional HTTP reason phrase.</summary>
    public static async Task WriteAsync(HttpResponse response, int status, byte[] body,
        string? contentType = null, string? reason = null)
    {
        response.StatusCode = status;
        if (reason is not null)
        {
            response.HttpContext.Features.Get<IHttpResponseFeature>()!.ReasonPhrase = reason;
        }

        if (contentType is not null)
        {
            response.ContentType = contentType;
        }

        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body);
    }

    public static Task WriteAsync(HttpResponse response, int status, string body,
        string? contentType = null, string? reason = null) =>
        WriteAsync(response, status, Encoding.UTF8.GetBytes(body), contentType, reason);

    /// <summary>Returns <c>200 application/json</c> for a mapped key, or <c>404</c>.</summary>
    public static IResult JsonOrNotFound(IReadOnlyDictionary<string, string> entries, string key) =>
        entries.TryGetValue(key, out var json)
            ? Results.Text(json, "application/json")
            : Results.NotFound();

    /// <summary>Returns <c>200</c> bytes for a mapped key, or <c>404</c>.</summary>
    public static IResult BytesOrNotFound(
        IReadOnlyDictionary<string, byte[]> entries, string key, string? contentType = null) =>
        entries.TryGetValue(key, out var payload)
            ? Results.Bytes(payload, contentType)
            : Results.NotFound();

    /// <summary>Serves a payload keyed by the last non-empty segment of <paramref name="path"/>, or <c>404</c>.</summary>
    public static IResult DownloadByLastSegment(IReadOnlyDictionary<string, byte[]> downloads, string path) =>
        BytesOrNotFound(downloads, path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "");

    /// <summary>Copies the request query parameters into <paramref name="destination"/>.</summary>
    public static void CopyQuery(HttpRequest request, Dictionary<string, string> destination)
    {
        destination.Clear();
        foreach (var (key, value) in request.Query)
        {
            destination[key] = value.ToString();
        }
    }

    /// <summary>Copies the request headers into <paramref name="destination"/>.</summary>
    public static void CopyHeaders(HttpRequest request, Dictionary<string, string> destination)
    {
        destination.Clear();
        foreach (var (key, value) in request.Headers)
        {
            destination[key] = value.ToString();
        }
    }

    /// <summary>Copies the request query parameters into a dictionary.</summary>
    public static Dictionary<string, string> Query(HttpRequest request)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        CopyQuery(request, values);
        return values;
    }

    /// <summary>Copies the request headers into a case-insensitive dictionary.</summary>
    public static Dictionary<string, string> Headers(HttpRequest request)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CopyHeaders(request, values);
        return values;
    }
}
