// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Net;
using System.Text.Json;
using FlintLauncher.ExternalApi.Modrinth;
using Xunit;

namespace FlintLauncher.Tests;

[Collection("ModrinthApi")]
public class ImportOptionalModsApiTests : IClassFixture<StubFixture<StubModrinthServer>>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"flint-import-api-{Guid.NewGuid():N}");
    private readonly StubModrinthServer _server;
    private readonly HttpMessageHandler _transport;
    private readonly ModrinthClient _modrinth;

    public ImportOptionalModsApiTests(StubFixture<StubModrinthServer> stub)
    {
        Directory.CreateDirectory(_root);
        _server = stub.Reset();
        _transport = stub.Handler;
        _modrinth = new ModrinthClient { DownloadHost = new Uri(_server.Url).Host };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>A synthetic .mrpack with a required + an optional mod, with the API stub
    /// answering the metadata lookups; returns the mrpack's file URL.</summary>
    private string WriteMrpack()
    {
        var pack = MrPackBuilder.Create(_server.Url, withOptionalMod: true);
        _server.Downloads["mod.bin"] = pack.ModBytes;
        var optionalBytes = pack.OptionalBytes;
        Assert.NotNull(optionalBytes);
        _server.Downloads["optional.bin"] = optionalBytes;
        _server.VersionFiles[pack.ModSha512!] = MrPackBuilder.VersionJson(_server.Url, pack);
        _server.Projects["projId1"] = MrPackBuilder.ProjectJson();

        var path = Path.Combine(_root, $"pack-{Guid.NewGuid():N}.mrpack");
        Assert.True(pack.WriteZip(path));
        return new Uri(path).ToString();
    }

    private async Task<string> ImportAndAwait(FlintApiHost host, string url,
        string name, Dictionary<string, bool>? optionalMods)
    {
        var post = await host.PostAsync("/api/v1/instances/import",
            new { url, name, optionalMods });
        Assert.Equal(HttpStatusCode.Accepted, post.StatusCode);
        var taskId = JsonDocument.Parse(await post.Content.ReadAsStringAsync())
            .RootElement.GetProperty("taskId").GetString();
        Assert.NotNull(taskId);
        await host.WaitForTaskStateAsync(taskId, "succeeded", TimeSpan.FromSeconds(30));
        return Path.Combine(host.DataDir, "instances", name);
    }

    [Fact]
    public async Task Unselected_Optional_Installs_Disabled()
    {
        var url = WriteMrpack();
        await using var host = await FlintApiHost.StartAsync(_modrinth,
            transport: _transport);

        var instanceDir = await ImportAndAwait(host, url, "Opt Disabled",
            new Dictionary<string, bool> { ["mods/optional.jar"] = false });

        Assert.True(File.Exists(Path.Combine(instanceDir, "minecraft", "mods", "test.jar")));
        // the optional file kept the non-dialog behavior
        Assert.True(File.Exists(Path.Combine(instanceDir, "minecraft", "mods", "optional.jar.disabled")));
        Assert.False(File.Exists(Path.Combine(instanceDir, "minecraft", "mods", "optional.jar")));
    }

    [Fact]
    public async Task Selected_Optional_Installs_Enabled()
    {
        var url = WriteMrpack();
        await using var host = await FlintApiHost.StartAsync(_modrinth,
            transport: _transport);

        var instanceDir = await ImportAndAwait(host, url, "Opt Selected",
            new Dictionary<string, bool> { ["mods/optional.jar"] = true });

        Assert.True(File.Exists(Path.Combine(instanceDir, "minecraft", "mods", "test.jar")));
        // the dialog's selection: the optional file installed under its real path
        Assert.True(File.Exists(Path.Combine(instanceDir, "minecraft", "mods", "optional.jar")));
        Assert.False(File.Exists(Path.Combine(instanceDir, "minecraft", "mods", "optional.jar.disabled")));
    }

    [Fact]
    public async Task Absent_Selection_Keeps_The_Default_Disabled_Install()
    {
        var url = WriteMrpack();
        await using var host = await FlintApiHost.StartAsync(_modrinth,
            transport: _transport);

        // no optionalMods in the body: unchanged behavior for old callers
        var instanceDir = await ImportAndAwait(host, url, "Opt Absent", null);

        Assert.True(File.Exists(Path.Combine(instanceDir, "minecraft", "mods", "optional.jar.disabled")));
        Assert.False(File.Exists(Path.Combine(instanceDir, "minecraft", "mods", "optional.jar")));
    }
}
