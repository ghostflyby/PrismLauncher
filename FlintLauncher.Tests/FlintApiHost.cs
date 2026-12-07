// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Text;
using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Auth;
using FlintLauncher.ExternalApi.AtLauncher;
using FlintLauncher.ExternalApi.Flame;
using FlintLauncher.ExternalApi.Ftb;
using FlintLauncher.ExternalApi.Modrinth;
using FlintLauncher.ExternalApi.Technic;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using TruePath;
using Xunit;
using WebHostBuilder = FlintLauncher.Web.WebHostBuilder;

namespace FlintLauncher.Tests;

/// <summary>In-process integration host for <c>FlintLauncher.Web</c> over
/// <see cref="TestServer"/>. Owns the application lifetime, in-memory client, and optional
/// temporary home directory.</summary>
internal sealed class FlintApiHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _previousCwd;
    private readonly bool _deleteHomeOnDispose;

    private FlintApiHost(WebApplication app, HttpClient client, string homeDir, string dataDir,
        string previousCwd, string token, bool deleteHomeOnDispose)
    {
        _app = app;
        Client = client;
        HomeDir = homeDir;
        DataDir = dataDir;
        Token = token;
        _previousCwd = previousCwd;
        _deleteHomeOnDispose = deleteHomeOnDispose;
    }

    public HttpClient Client { get; }

    /// <summary>The host's service provider for asserting against registered singletons.</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>The home root passed as <c>--home-dir</c>.</summary>
    public string HomeDir { get; }

    /// <summary>The data root (<c>&lt;home&gt;/data</c>) where instances and accounts live.</summary>
    public string DataDir { get; }

    public string Token { get; }

    public string GameRootOf(string folder) =>
        Path.Combine(DataDir, "instances", folder, "minecraft");

    public static async Task<FlintApiHost> StartAsync(
        ModrinthClient? modrinth = null,
        FlameClient? flame = null,
        TechnicClient? technic = null,
        AtLauncherClient? atlauncher = null,
        FtbClient? ftb = null,
        AuthEndpointsOptions? auth = null,
        IReadOnlyList<AbsolutePath>? migrationSourceParents = null,
        HttpMessageHandler? transport = null,
        FlintPaths? paths = null,
        string? homeDir = null,
        IReadOnlyDictionary<string, string>? seed = null,
        bool noAuth = false,
        bool deleteHomeOnDispose = true)
    {
        var resolvedHome = homeDir ?? Path.Combine(Path.GetTempPath(), $"flint-api-{Guid.NewGuid():N}");
        Directory.CreateDirectory(resolvedHome);
        var dataDir = Path.Combine(resolvedHome, "data");
        Directory.CreateDirectory(dataDir);

        if (seed is not null)
        {
            foreach (var (name, content) in seed)
            {
                await File.WriteAllTextAsync(Path.Combine(dataDir, name), content);
            }
        }

        var previousCwd = Environment.CurrentDirectory;
        var token = noAuth ? "" : Guid.NewGuid().ToString("N");
        string[] args = noAuth
            ? ["--home-dir", resolvedHome, "--no-auth", "--log-level", "Warning"]
            : ["--home-dir", resolvedHome, "--api-token", token, "--log-level", "Warning"];

        var app = await WebHostBuilder.BuildWebApplicationAsync(
            args,
            modrinth: modrinth,
            flame: flame,
            technic: technic,
            atlauncher: atlauncher,
            ftb: ftb,
            auth: auth,
            paths: paths,
            migrationSourceParents: migrationSourceParents,
            transport: transport,
            configureWebHost: webHost => webHost.UseTestServer());
        await app.StartAsync();

        var client = app.GetTestClient();
        if (!noAuth)
        {
            client.DefaultRequestHeaders.Add("X-Api-Token", token);
        }

        return new FlintApiHost(app, client, resolvedHome, dataDir, previousCwd, token, deleteHomeOnDispose);
    }

    /// <summary>Creates a client without credentials for auth-rejection assertions.</summary>
    public HttpClient CreateUnauthorizedClient() => _app.GetTestClient();

    public Task<HttpResponseMessage> GetAsync(string path) => Client.GetAsync(path);

    public Task<HttpResponseMessage> PostAsync<T>(string path, T body) => Client.PostAsJsonAsync(path, body);

    public Task<HttpResponseMessage> PutAsync<T>(string path, T body) => Client.PutAsJsonAsync(path, body);

    public Task<HttpResponseMessage> PatchAsync<T>(string path, T body)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        return Client.SendAsync(request);
    }

    public Task<HttpResponseMessage> DeleteAsync(string path) => Client.DeleteAsync(path);

    /// <summary>Polls <c>GET /api/v1/tasks/{id}</c> until the task reaches
    /// <paramref name="expected"/>.</summary>
    public async Task<JsonElement> WaitForTaskStateAsync(string taskId, string expected, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        JsonElement task = default;
        while (DateTime.UtcNow < deadline)
        {
            var response = await GetAsync($"/api/v1/tasks/{taskId}");
            response.EnsureSuccessStatusCode();
            task = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
            if (task.GetProperty("state").GetString() == expected)
            {
                return task;
            }

            await Task.Delay(50);
        }

        throw new Exception($"task {taskId} never reached '{expected}', last state: {task.GetRawText()}");
    }

    /// <summary>Polls <c>GET /api/v1/tasks/{id}</c> until a terminal state and asserts success.</summary>
    public async Task<JsonElement> WaitForTaskAsync(string taskId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        JsonElement task = default;
        while (DateTime.UtcNow < deadline)
        {
            var response = await GetAsync($"/api/v1/tasks/{taskId}");
            response.EnsureSuccessStatusCode();
            task = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
            var state = task.GetProperty("state").GetString();
            if (state is "succeeded" or "failed" or "aborted")
            {
                Assert.Equal("succeeded", state);
                return task;
            }

            await Task.Delay(50);
        }

        throw new Exception($"task {taskId} never finished, last: {task.GetRawText()}");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        try
        {
            await _app.StopAsync();
        }
        finally
        {
            await _app.DisposeAsync();
            var restoreTo = Directory.Exists(_previousCwd) ? _previousCwd : Path.GetTempPath();
            Environment.CurrentDirectory = restoreTo;
            if (_deleteHomeOnDispose)
            {
                try
                {
                    Directory.Delete(HomeDir, recursive: true);
                }
                catch (DirectoryNotFoundException) { }
            }
        }
    }
}
