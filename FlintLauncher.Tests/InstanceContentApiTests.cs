// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Instance-content API tests: host the real web app in-process (same pattern as
// ApiIntegrationTests) and drive the new instance-content surface — instances search/group
// filters + /instances/groups, the copy flow (202 task), worlds CRUD/rename/install,
// servers.dat CRUD + the status ping against a local TCP stub, resources/{type}
// enable/disable/delete, screenshots listing/upload/delete and the options.txt surface.
//
// Every class joins "LauncherJars": the hosts chdir into a temp data dir
// (Environment.CurrentDirectory is process-global) and must not interleave with the other
// API-host suites. The host-free request-rule class at the bottom is exempt (no host).

using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FlintLauncher.Core.Minecraft.Worlds;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using NbtSharp;
using TruePath;
using Xunit;

namespace FlintLauncher.Tests;

// --------------------------------------------------------------------------- host fixture

/// <summary>Like FlintApiHost, but the temp home's data root is created (and seeded) by the
/// caller BEFORE the host starts — the instance list loads once during core assembly.
/// The caller passes the home root; instances live under &lt;home&gt;/data/instances (the
/// home layout).</summary>
internal sealed class WaveApiHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _previousCwd;

    private WaveApiHost(WebApplication app, HttpClient client, string homeDir, string dataDir,
        string previousCwd)
    {
        _app = app;
        Client = client;
        HomeDir = homeDir;
        DataDir = dataDir;
        _previousCwd = previousCwd;
    }

    public HttpClient Client { get; }

    /// <summary>The temp home root (passed as --home-dir; cleaned up on dispose).</summary>
    public string HomeDir { get; }

    /// <summary>The data root (home layout: &lt;home&gt;/data) — where instances live.</summary>
    public string DataDir { get; }

    public string GameRootOf(string folder) =>
        Path.Combine(DataDir, "instances", folder, "minecraft");

    public static async Task<WaveApiHost> StartAsync(string homeDir)
    {
        Directory.CreateDirectory(homeDir);
        var dataDir = Path.Combine(homeDir, "data");
        Directory.CreateDirectory(dataDir);
        var previousCwd = Environment.CurrentDirectory;
        // the token is host-injected (--api-token) — no token file exists to read
        var token = Guid.NewGuid().ToString("N");
        var app = await WebHostBuilder.BuildWebApplicationAsync(
        [
            "--home-dir", homeDir,
            "--api-token", token,
            "--urls", "http://127.0.0.1:0",
        ]);
        await app.StartAsync();
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        client.DefaultRequestHeaders.Add("X-Api-Token", token);
        return new WaveApiHost(app, client, homeDir, dataDir, previousCwd);
    }

    public async Task<HttpResponseMessage> PostAsync<T>(string path, T body) =>
        await Client.PostAsJsonAsync(path, body);

    public async Task<HttpResponseMessage> PutAsync<T>(string path, T body) =>
        await Client.PutAsJsonAsync(path, body);

    /// <summary>Poll GET /api/v1/tasks/{id} until the given state (or a terminal failure).</summary>
    public async Task<JsonElement> WaitForTaskAsync(string taskId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        JsonElement task = default;
        while (DateTime.UtcNow < deadline)
        {
            var response = await Client.GetAsync($"/api/v1/tasks/{taskId}");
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
            try
            {
                Directory.Delete(HomeDir, recursive: true);
            }
            catch (DirectoryNotFoundException) { }
        }
    }
}

// --------------------------------------------------------------------------- seed helpers

internal static class WaveSeed
{
    /// <summary>The data root's instances dir for a home root (the home layout).</summary>
    public static string InstancesDir(string homeDir) =>
        Path.Combine(homeDir, "data", "instances");

    /// <summary>A minimal OneSix instance on disk (patches + mmc-pack like the launch e2e);
    /// must run before the host starts. <paramref name="homeDir"/> is the temp home root.</summary>
    public static async Task<string> InstanceAsync(string homeDir, string folder, string name)
    {
        var instanceRoot = Path.Combine(InstancesDir(homeDir), folder);
        Directory.CreateDirectory(instanceRoot);
        await File.WriteAllTextAsync(Path.Combine(instanceRoot, "instance.cfg"), $"name={name}\n");
        Directory.CreateDirectory(Path.Combine(instanceRoot, "patches"));
        await File.WriteAllTextAsync(Path.Combine(instanceRoot, "patches", "net.minecraft.json"),
            LaunchFixture.DefaultPatchJson);
        await File.WriteAllTextAsync(Path.Combine(instanceRoot, "mmc-pack.json"),
            """{"formatVersion":1,"components":[{"important":true,"uid":"net.minecraft"}]}""");
        // the migration pass a cfg-only directory goes through before the host lists it
        await TestLegacyConversion.ConvertAsync(new AbsolutePath(InstancesDir(homeDir)));
        return instanceRoot;
    }

    /// <summary>Worlds/&lt;World&gt;.h compatible level.dat: Data.LevelName/LastPlayed/GameType.</summary>
    public static void World(string worldDir, string name, long lastPlayed = 1700000000000,
        int gameType = 1)
    {
        Directory.CreateDirectory(worldDir);
        var data = new NbtCompound
        {
            ["LevelName"] = name,
            ["LastPlayed"] = lastPlayed,
            ["GameType"] = gameType,
        };
        var root = new LevelDatDocument { Data = data };
        File.WriteAllBytes(Path.Combine(worldDir, "level.dat"),
            NbtFile.WriteGzip(root, WorldsNbtContext.Default.LevelDatDocument));
    }

    /// <summary>A zip with a single level.dat at its root (the world-upload payload).</summary>
    public static string WorldZip(string path, string name)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = zip.CreateEntry("level.dat");
        var data = new NbtCompound
        {
            ["LevelName"] = name,
            ["LastPlayed"] = 1700000000000L,
        };
        var root = new LevelDatDocument { Data = data };
        using var stream = entry.Open();
        var bytes = NbtFile.WriteGzip(root, WorldsNbtContext.Default.LevelDatDocument);
        stream.Write(bytes, 0, bytes.Length);
        return path;
    }
}

/// <summary>Assertions for a migrated body rule: a 400 carrying invalid_request whose
/// errors group the messages under the failed member.</summary>
internal static class WaveEnvelope
{
    public static async Task AssertInvalidRequestAsync(HttpResponseMessage response, string member)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var error = body.GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.NotEmpty(error.GetProperty("errors").GetProperty(member).EnumerateArray());
    }
}

// ------------------------------------------------------------------------------- tests

[Collection("LauncherJars")]
public class InstanceQueryApiTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"flint-wave-{Guid.NewGuid():N}");
    private WaveApiHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task Instances_Search_And_Group_Filters()
    {
        await WaveSeed.InstanceAsync(_dataDir, "alpha", "Alpha One");
        await WaveSeed.InstanceAsync(_dataDir, "beta", "Beta Two");
        await WaveSeed.InstanceAsync(_dataDir, "gamma", "Gamma Three");
        _host = await WaveApiHost.StartAsync(_dataDir);

        // groups are assigned through the existing PATCH endpoint
        await PatchGroup("alpha", "Packs");
        await PatchGroup("beta", "Packs");

        // name-contains filter (case-insensitive) -----------------------------------
        var list = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances?search=beta")).RootElement;
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal("Beta Two", list[0].GetProperty("name").GetString());

        // group-equals filter ---------------------------------------------------------
        list = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances?group=Packs")).RootElement;
        Assert.Equal(2, list.GetArrayLength());
        Assert.DoesNotContain(list.EnumerateArray(),
            e => e.GetProperty("name").GetString() == "Gamma Three");

        // combined filters narrow further ----------------------------------------------
        list = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances?search=alpha&group=Packs")).RootElement;
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal("Alpha One", list[0].GetProperty("name").GetString());

        // no hit: empty array, not an error ------------------------------------------
        list = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances?search=zzz")).RootElement;
        Assert.Equal(0, list.GetArrayLength());
    }

    private async Task PatchGroup(string id, string group)
    {
        Assert.NotNull(_host);
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/instances/{id}")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { group }), Encoding.UTF8, "application/json"),
        };
        var response = await _host.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Instances_Groups_Index()
    {
        await WaveSeed.InstanceAsync(_dataDir, "one", "One");
        await WaveSeed.InstanceAsync(_dataDir, "two", "Two");
        await WaveSeed.InstanceAsync(_dataDir, "loose", "Loose");
        _host = await WaveApiHost.StartAsync(_dataDir);

        // assign groups through the PATCH endpoint (the group definitions live in the
        // groups file, members as uuid references)
        await PatchGroup("one", "Packs");
        await PatchGroup("two", "Packs");

        var groups = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/groups")).RootElement;
        Assert.Equal(1, groups.GetArrayLength());
        Assert.Equal("Packs", groups[0].GetProperty("name").GetString());
        // the members are uuid references (the persistent form)
        var uuidOf = await _host.Client.GetStringAsync("/api/v1/instances");
        var uuids = JsonDocument.Parse(uuidOf).RootElement.EnumerateArray()
            .Where(e => new[] { "one", "two" }.Contains(e.GetProperty("id").GetString()))
            .Select(e => e.GetProperty("uuid").GetString())
            .OrderBy(u => u, StringComparer.Ordinal)
            .ToList();
        var ids = groups[0].GetProperty("instanceIds").EnumerateArray()
            .Select(i => i.GetString()).OrderBy(u => u, StringComparer.Ordinal).ToList();
        Assert.Equal(uuids, ids);
    }
}

[Collection("LauncherJars")]
public class InstanceCopyApiTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"flint-wave-{Guid.NewGuid():N}");
    private WaveApiHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task Copy_With_Prefs_Filters_Selected_Content()
    {
        // seed through the vanilla flow so instance.cfg is fully formed, then add content
        _host = await WaveApiHost.StartAsync(_dataDir);
        var create = await _host.PostAsync("/api/v1/instances/vanilla",
            new { name = "Copy Src", mcVersion = "1.20.1" });
        create.EnsureSuccessStatusCode();
        var srcId = JsonDocument.Parse(await create.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetString();
        Assert.NotNull(srcId);

        var gameRoot = _host.GameRootOf(srcId);
        Directory.CreateDirectory(Path.Combine(gameRoot, "mods"));
        await File.WriteAllTextAsync(Path.Combine(gameRoot, "mods", "kept.jar"), "mod");
        Directory.CreateDirectory(Path.Combine(gameRoot, "saves", "World"));
        await File.WriteAllTextAsync(Path.Combine(gameRoot, "saves", "World", "level.dat"), "level");
        await File.WriteAllTextAsync(Path.Combine(gameRoot, "options.txt"), "difficulty=hard");

        // copy without saves/mods, resetting playtime, into its own group
        var copy = await _host.PostAsync($"/api/v1/instances/{Uri.EscapeDataString(srcId)}/copy",
            new
            {
                name = "Copy Tgt",
                group = "Copies",
                copySaves = false,
                copyMods = false,
                keepPlaytime = false,
            });
        Assert.Equal(HttpStatusCode.Accepted, copy.StatusCode);
        var taskId = JsonDocument.Parse(await copy.Content.ReadAsStringAsync())
            .RootElement.GetProperty("taskId").GetString();
        Assert.NotNull(taskId);
        await _host.WaitForTaskAsync(taskId, TimeSpan.FromSeconds(20));

        // the copy is discoverable (the finished task refreshed the list) and named
        var list = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances?search=Copy%20Tgt")).RootElement;
        Assert.Equal(1, list.GetArrayLength());
        var copyId = list[0].GetProperty("id").GetString();
        Assert.NotNull(copyId);
        Assert.NotEqual(srcId, copyId);
        Assert.Equal("Copies", list[0].GetProperty("group").GetString());

        // the prefs filters: options.txt kept, saves/ + mods/ excluded
        var copyRoot = Path.Combine(WaveSeed.InstancesDir(_dataDir), copyId, "minecraft");
        Assert.True(File.Exists(Path.Combine(copyRoot, "options.txt")));
        Assert.False(Directory.Exists(Path.Combine(copyRoot, "saves")));
        Assert.False(Directory.Exists(Path.Combine(copyRoot, "mods")));

        // the source is untouched
        Assert.True(Directory.Exists(Path.Combine(gameRoot, "saves")));

        // invalid body: missing name -> 400
        var invalid = await _host.PostAsync($"/api/v1/instances/{Uri.EscapeDataString(srcId)}/copy",
            new { name = "" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }
}

[Collection("LauncherJars")]
public class WorldApiTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"flint-wave-{Guid.NewGuid():N}");
    private WaveApiHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private async Task<WaveApiHost> StartHostWithInstance()
    {
        await WaveSeed.InstanceAsync(_dataDir, "worlds-inst", "Worlds Inst");
        WaveSeed.World(Path.Combine(WaveSeed.InstancesDir(_dataDir), "worlds-inst", "minecraft", "saves",
            "world_one"), "World One");
        return await WaveApiHost.StartAsync(_dataDir);
    }

    [Fact]
    public async Task Worlds_List_Rename_Delete_RoundTrip()
    {
        _host = await StartHostWithInstance();

        // list: metadata parsed from the seeded level.dat -----------------------------
        var worlds = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/worlds-inst/worlds")).RootElement;
        Assert.Equal(1, worlds.GetArrayLength());
        var world = worlds[0];
        Assert.Equal("World One", world.GetProperty("name").GetString());
        Assert.Equal("world_one", world.GetProperty("folderName").GetString());
        Assert.Equal(1700000000000, world.GetProperty("lastPlayed").GetInt64());
        Assert.Equal("Creative", world.GetProperty("gameType").GetString());
        Assert.True(world.GetProperty("sizeBytes").GetInt64() > 0);
        Assert.EndsWith("world_one", world.GetProperty("containerPath").GetString());

        // rename: level.dat LevelName rewritten + folder renamed ----------------------
        var rename = await _host.PostAsync(
            "/api/v1/instances/worlds-inst/worlds/world_one/rename", new { newName = "Renamed One" });
        Assert.Equal(HttpStatusCode.NoContent, rename.StatusCode);
        Assert.True(Directory.Exists(Path.Combine(
            _host.GameRootOf("worlds-inst"), "saves", "Renamed One")));
        worlds = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/worlds-inst/worlds")).RootElement;
        Assert.Equal("Renamed One", worlds[0].GetProperty("name").GetString());
        Assert.Equal("Renamed One", worlds[0].GetProperty("folderName").GetString());

        // delete -----------------------------------------------------------------------
        var delete = await _host.Client.DeleteAsync(
            "/api/v1/instances/worlds-inst/worlds/Renamed%20One");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(
            _host.GameRootOf("worlds-inst"), "saves", "Renamed One")));

        // errors: unknown world 404, missing instance 404 ------------------------------
        var missing = await _host.Client.DeleteAsync(
            "/api/v1/instances/worlds-inst/worlds/Ghost");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("world_not_found", JsonDocument.Parse(await missing.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetProperty("code").GetString());
        var noInst = await _host.Client.GetAsync("/api/v1/instances/ghost/worlds");
        Assert.Equal(HttpStatusCode.NotFound, noInst.StatusCode);
    }

    [Fact]
    public async Task World_Copy_And_Rename_Refuse_A_Blank_Name()
    {
        _host = await StartHostWithInstance();

        var rename = await _host.PostAsync(
            "/api/v1/instances/worlds-inst/worlds/world_one/rename", new { newName = "   " });
        await WaveEnvelope.AssertInvalidRequestAsync(rename, "newName");

        var copy = await _host.PostAsync(
            "/api/v1/instances/worlds-inst/worlds/world_one/copy", new { name = "" });
        await WaveEnvelope.AssertInvalidRequestAsync(copy, "name");
    }

    [Fact]
    public async Task Worlds_Install_From_Multipart_Zip()
    {
        _host = await StartHostWithInstance();

        var zipPath = WaveSeed.WorldZip(Path.Combine(Path.GetTempPath(),
            $"flint-wave-zip-{Guid.NewGuid():N}.zip"), "Uploaded World");
        try
        {
            using var form = new MultipartFormDataContent();
            var zipBytes = await File.ReadAllBytesAsync(zipPath);
            var content = new ByteArrayContent(zipBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            form.Add(content, "file", "uploaded.zip");

            var install = await _host.Client.PostAsync(
                "/api/v1/instances/worlds-inst/worlds/install", form);
            Assert.Equal(HttpStatusCode.Created, install.StatusCode);
            var created = JsonDocument.Parse(await install.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("Uploaded World", created.GetProperty("name").GetString());
            Assert.True(Directory.Exists(Path.Combine(
                _host.GameRootOf("worlds-inst"), "saves", "Uploaded World")));

            // and it shows up in the listing
            var worlds = JsonDocument.Parse(await _host.Client.GetStringAsync(
                "/api/v1/instances/worlds-inst/worlds")).RootElement;
            Assert.Contains(worlds.EnumerateArray(),
                w => w.GetProperty("name").GetString() == "Uploaded World");
        }
        finally
        {
            File.Delete(zipPath);
        }

        // non-world payload -> 400 -----------------------------------------------------
        using var badForm = new MultipartFormDataContent();
        var junk = new ByteArrayContent([0x00, 0x01, 0x02]);
        badForm.Add(junk, "file", "not-a-world.zip");
        var bad = await _host.Client.PostAsync("/api/v1/instances/worlds-inst/worlds/install", badForm);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("world_install_failed", JsonDocument.Parse(await bad.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetProperty("code").GetString());

        // a missing file part is the body-shape check: 400 invalid_request, bare (no member
        // errors — the multipart form binds no validated record). A part without a file
        // name parses as a form field, not a file part.
        using var emptyForm = new MultipartFormDataContent();
        emptyForm.Add(new StringContent("ignore"), "notAFile");
        var missing = await _host.Client.PostAsync(
            "/api/v1/instances/worlds-inst/worlds/install", emptyForm);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        var missingError = JsonDocument.Parse(await missing.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error");
        Assert.Equal("invalid_request", missingError.GetProperty("code").GetString());
        Assert.False(missingError.TryGetProperty("errors", out _));
    }
}

[Collection("LauncherJars")]
public class ServerApiTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"flint-wave-{Guid.NewGuid():N}");
    private WaveApiHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private async Task<WaveApiHost> StartHostWithInstance()
    {
        await WaveSeed.InstanceAsync(_dataDir, "servers-inst", "Servers Inst");
        return await WaveApiHost.StartAsync(_dataDir);
    }

    [Fact]
    public async Task Servers_Crud_And_Persistence()
    {
        _host = await StartHostWithInstance();

        // missing servers.dat -> empty list --------------------------------------------
        var list = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/servers-inst/servers")).RootElement;
        Assert.Equal(0, list.GetArrayLength());

        // add two servers (201 + views) -------------------------------------------------
        var add = await _host.PostAsync("/api/v1/instances/servers-inst/servers",
            new { name = "Hypixel", address = "mc.hypixel.net" });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var first = JsonDocument.Parse(await add.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(0, first.GetProperty("index").GetInt32());
        Assert.Equal("Hypixel", first.GetProperty("name").GetString());
        Assert.Equal("ask", first.GetProperty("acceptsTextures").GetString());
        Assert.False(first.GetProperty("hasIcon").GetBoolean());

        await _host.PostAsync("/api/v1/instances/servers-inst/servers",
            new { name = "Local", address = "127.0.0.1:25565" });

        // persistence: the list round-trips through the servers.dat file on disk
        var serversPath = Path.Combine(_host.GameRootOf("servers-inst"), "servers.dat");
        Assert.True(File.Exists(serversPath));
        var persisted = ServersDat.Load(new AbsolutePath(serversPath));
        Assert.Equal(2, persisted.Count);
        Assert.Equal("mc.hypixel.net", persisted[0].Address);

        // delete by index: the second entry shifts -------------------------------------
        var delete = await _host.Client.DeleteAsync("/api/v1/instances/servers-inst/servers/0");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        list = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/servers-inst/servers")).RootElement;
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal("Local", list[0].GetProperty("name").GetString());
        Assert.Equal(0, list[0].GetProperty("index").GetInt32());

        // errors: bad index 404, an absent or blank address 400 ------------------------
        var badIndex = await _host.Client.DeleteAsync("/api/v1/instances/servers-inst/servers/9");
        Assert.Equal(HttpStatusCode.NotFound, badIndex.StatusCode);
        var noAddress = await _host.PostAsync("/api/v1/instances/servers-inst/servers",
            new { name = "No Address" });
        Assert.Equal(HttpStatusCode.BadRequest, noAddress.StatusCode);
        await WaveEnvelope.AssertInvalidRequestAsync(
            await _host.PostAsync("/api/v1/instances/servers-inst/servers",
                new { name = "Blank Address", address = "   " }), "address");
    }

    [Fact]
    public async Task Server_Ping_Status_Handshake_Against_Local_Stub()
    {
        // a raw TCP stub speaking the wiki.vg status protocol (the handshake is answered
        // with a varInt-framed status JSON, like a real server)
        var statusJson = """{"version":{"name":"1.20.1"},"players":{"online":3,"max":20},"description":"A test server"}""";
        using var stub = new PingStubServer(BuildStatusReply(statusJson));

        _host = await StartHostWithInstance();
        await _host.PostAsync("/api/v1/instances/servers-inst/servers",
            new { name = "Stub", address = $"127.0.0.1:{stub.Port}" });

        var response = await _host.Client.PostAsync(
            "/api/v1/instances/servers-inst/servers/0/ping", content: null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ping = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal($"127.0.0.1:{stub.Port}", ping.GetProperty("host").GetString());
        Assert.Equal("127.0.0.1", ping.GetProperty("resolvedIp").GetString());
        Assert.Equal(stub.Port, ping.GetProperty("resolvedPort").GetInt32());
        Assert.Equal(3, ping.GetProperty("onlinePlayers").GetInt32());
        Assert.Equal(20, ping.GetProperty("maxPlayers").GetInt32());
        Assert.Equal("1.20.1", ping.GetProperty("version").GetString());
        Assert.Equal("A test server", ping.GetProperty("motd").GetString());
        Assert.True(ping.GetProperty("latencyMs").GetInt64() >= 0);
        Assert.True(stub.ReceivedHandshake);
    }

    [Fact]
    public async Task Server_Ping_Tolerates_Reply_Without_Version()
    {
        // 1.20+ clients may omit the version object; the reply stays a successful ping
        var statusJson = """{"players":{"online":0,"max":0},"description":"Old server"}""";
        using var stub = new PingStubServer(BuildStatusReply(statusJson));

        _host = await StartHostWithInstance();
        await _host.PostAsync("/api/v1/instances/servers-inst/servers",
            new { name = "Old", address = $"127.0.0.1:{stub.Port}" });

        var response = await _host.Client.PostAsync(
            "/api/v1/instances/servers-inst/servers/0/ping", content: null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ping = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(0, ping.GetProperty("onlinePlayers").GetInt32());
        Assert.Equal("Old server", ping.GetProperty("motd").GetString());
        Assert.True(!ping.TryGetProperty("version", out var version) || version.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Server_Ping_Failures()
    {
        _host = await StartHostWithInstance();

        // nothing to ping -> 404 -------------------------------------------------------
        var missing = await _host.Client.PostAsync(
            "/api/v1/instances/servers-inst/servers/0/ping", content: null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // a closed port -> 502 with the uniform error envelope -------------------------
        await _host.PostAsync("/api/v1/instances/servers-inst/servers",
            new { name = "Dead", address = "127.0.0.1:1" });
        var dead = await _host.Client.PostAsync(
            "/api/v1/instances/servers-inst/servers/0/ping", content: null);
        Assert.Equal(HttpStatusCode.BadGateway, dead.StatusCode);
        Assert.Equal("ping_failed", JsonDocument.Parse(await dead.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>varInt(0x00) + varInt(len) + utf8 json, framed by varInt(packetLength).</summary>
    private static byte[] BuildStatusReply(string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var packet = new MemoryStream();
        WriteVarInt(packet, 0x00);
        WriteVarInt(packet, payload.Length);
        packet.Write(payload);
        var frame = new MemoryStream();
        WriteVarInt(frame, (int)packet.Length);
        frame.Write(packet.ToArray());
        return frame.ToArray();
    }

    internal static void WriteVarInt(MemoryStream stream, int value)
    {
        while ((value & ~0x7F) != 0)
        {
            stream.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        stream.WriteByte((byte)value);
    }

    /// <summary>Accepts one connection at a time, drains the request bytes and replies with
    /// the prebuilt status frame (a second write is served from the same reply).</summary>
    private sealed class PingStubServer : IDisposable
    {
        private readonly TcpListener _listener;
        private bool _disposed;

        public PingStubServer(byte[] reply)
        {
            Reply = reply;
            // take over the allocator's already-listening socket: the port is never
            // released and rebound, so the old probe-then-rebind window is gone entirely
            using var lease = PortAllocator.Reserve();
            _listener = lease.TakeListener();
            Port = lease.Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public byte[] Reply { get; }

        public volatile bool ReceivedHandshake;

        private async Task AcceptLoopAsync()
        {
            while (!_disposed)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch (Exception) when (_disposed)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var buffer = new byte[256];
                        await using var stream = client.GetStream();
                        // drain the handshake + status request frames
                        int received;
                        try
                        {
                            do
                            {
                                received = await stream.ReadAsync(buffer);
                            } while (received > 0 && stream.DataAvailable);
                        }
                        catch (IOException) { }

                        ReceivedHandshake = true;
                        await stream.WriteAsync(Reply);
                        await stream.FlushAsync();
                    }
                });
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _listener.Stop();
            }
            catch (ObjectDisposedException) { }
        }
    }
}

[Collection("LauncherJars")]
public class ResourceApiTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"flint-wave-{Guid.NewGuid():N}");
    private WaveApiHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private async Task<WaveApiHost> StartHostWithInstance()
    {
        await WaveSeed.InstanceAsync(_dataDir, "res-inst", "Res Inst");
        return await WaveApiHost.StartAsync(_dataDir);
    }

    [Fact]
    public async Task Resources_List_Enable_Disable_Delete()
    {
        _host = await StartHostWithInstance();
        var gameRoot = _host.GameRootOf("res-inst");

        // seed mods (one disabled via the .disabled suffix) + a resource pack
        Directory.CreateDirectory(Path.Combine(gameRoot, "mods"));
        await File.WriteAllTextAsync(Path.Combine(gameRoot, "mods", "alpha.jar"), "a");
        await File.WriteAllTextAsync(Path.Combine(gameRoot, "mods", "beta.jar.disabled"), "b");
        Directory.CreateDirectory(Path.Combine(gameRoot, "resourcepacks"));
        await File.WriteAllTextAsync(Path.Combine(gameRoot, "resourcepacks", "pack.zip"), "p");
        Directory.CreateDirectory(Path.Combine(gameRoot, "datapacks"));

        // the merge decision: type=mods on the resources family is rejected in favor of the
        // metadata-rich /mods surface
        var rejected = await _host.Client.GetAsync(
            "/api/v1/instances/res-inst/resources/mods");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        var mods = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/res-inst/mods")).RootElement;
        Assert.Equal(2, mods.GetArrayLength());
        var alpha = mods.EnumerateArray().Single(m => m.GetProperty("fileName").GetString() == "alpha.jar");
        Assert.True(alpha.GetProperty("enabled").GetBoolean());
        var beta = mods.EnumerateArray().Single(m => m.GetProperty("fileName").GetString() == "beta.jar.disabled");
        Assert.False(beta.GetProperty("enabled").GetBoolean());

        // resourcepacks + datapacks types resolve to their folders --------------------
        var packs = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/res-inst/resources/resourcepacks")).RootElement;
        Assert.Equal(1, packs.GetArrayLength());
        Assert.Equal("pack.zip", packs[0].GetProperty("fileName").GetString());
        var datapacks = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/res-inst/resources/datapacks")).RootElement;
        Assert.Equal(0, datapacks.GetArrayLength());

        // disable: the file gains the .disabled suffix ---------------------------------
        var disable = await _host.PostAsync(
            "/api/v1/instances/res-inst/mods/alpha.jar/disable", new { });
        Assert.Equal(HttpStatusCode.NoContent, disable.StatusCode);
        Assert.True(File.Exists(Path.Combine(gameRoot, "mods", "alpha.jar.disabled")));
        Assert.False(File.Exists(Path.Combine(gameRoot, "mods", "alpha.jar")));

        // enable (by bare name): the suffix is removed ---------------------------------
        var enable = await _host.PostAsync(
            "/api/v1/instances/res-inst/mods/beta.jar/enable", new { });
        Assert.Equal(HttpStatusCode.NoContent, enable.StatusCode);
        Assert.True(File.Exists(Path.Combine(gameRoot, "mods", "beta.jar")));

        // toggling an already-enabled resource conflicts (409, no change) --------------
        var again = await _host.PostAsync(
            "/api/v1/instances/res-inst/mods/beta.jar/enable", new { });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("no_change", JsonDocument.Parse(await again.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetProperty("code").GetString());

        // delete by bare name ------------------------------------------------------------
        var delete = await _host.Client.DeleteAsync(
            "/api/v1/instances/res-inst/mods/alpha.jar");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.False(File.Exists(Path.Combine(gameRoot, "mods", "alpha.jar.disabled")));

        // errors: unknown resource 404, unknown type 400 --------------------------------
        var missing = await _host.PostAsync(
            "/api/v1/instances/res-inst/mods/ghost.jar/disable", new { });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var unknownType = await _host.Client.GetAsync("/api/v1/instances/res-inst/resources/whatnot");
        Assert.Equal(HttpStatusCode.BadRequest, unknownType.StatusCode);
        Assert.Equal("unknown_type", JsonDocument.Parse(await unknownType.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetProperty("code").GetString());
    }
}

[Collection("LauncherJars")]
public class ScreenshotApiTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"flint-wave-{Guid.NewGuid():N}");
    private WaveApiHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private async Task<WaveApiHost> StartHostWithScreenshots()
    {
        var root = await WaveSeed.InstanceAsync(_dataDir, "shots-inst", "Shots Inst");
        var dir = Path.Combine(root, "minecraft", "screenshots");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "a.png"), [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, "b.png"), [0x89, 0x50, 0x4E, 0x47, 4, 5]);
        await File.WriteAllTextAsync(Path.Combine(dir, "notes.txt"), "not an image");
        return await WaveApiHost.StartAsync(_dataDir);
    }

    [Fact]
    public async Task Screenshots_List_And_Delete()
    {
        _host = await StartHostWithScreenshots();

        var shots = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/shots-inst/screenshots")).RootElement;
        Assert.Equal(2, shots.GetArrayLength()); // notes.txt filtered out
        Assert.Equal("a.png", shots[0].GetProperty("name").GetString());
        Assert.Equal(7, shots[0].GetProperty("sizeBytes").GetInt64());
        Assert.True(shots[0].GetProperty("modifiedAt").GetInt64() > 0);

        // delete + 404 on the second attempt -------------------------------------------
        var delete = await _host.Client.DeleteAsync("/api/v1/instances/shots-inst/screenshots/a.png");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        var again = await _host.Client.DeleteAsync("/api/v1/instances/shots-inst/screenshots/a.png");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);

        // path traversal is refused ------------------------------------------------------
        var escape = await _host.Client.DeleteAsync(
            "/api/v1/instances/shots-inst/screenshots/..%2Finstance.cfg");
        Assert.Equal(HttpStatusCode.NotFound, escape.StatusCode);
        Assert.True(File.Exists(Path.Combine(WaveSeed.InstancesDir(_dataDir), "shots-inst", "instance.cfg")));
    }

    [Fact]
    public async Task Screenshots_Upload_Runs_Imgur_Task_Against_Stub()
    {
        string? capturedContentType = null;
        var capturedPaths = new List<string>();
        var capturedBodies = new List<string>();
        var server = new ApiStubServer(async ctx =>
        {
            capturedContentType = ctx.Request.ContentType;
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.Latin1);
            capturedBodies.Add(await reader.ReadToEndAsync());
            var requestUrl = ctx.Request.Url ?? throw new InvalidOperationException("the HTTP request has no URL");
            capturedPaths.Add(requestUrl.AbsolutePath);
            var body = """{"success":true,"data":{"id":"img1","link":"https://imgur.test/img1","deletehash":"hash1"}}""";
            var bytes = Encoding.UTF8.GetBytes(body);
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        });
        var previousBase = Environment.GetEnvironmentVariable("FLINT_IMGUR_BASE_URL");
        var previousClient = Environment.GetEnvironmentVariable("FLINT_IMGUR_CLIENT_ID");
        Environment.SetEnvironmentVariable("FLINT_IMGUR_BASE_URL", server.Url + "/");
        Environment.SetEnvironmentVariable("FLINT_IMGUR_CLIENT_ID", "wave-client");
        try
        {
            _host = await StartHostWithScreenshots();

            // one screenshot: a single image upload, no album request
            var upload = await _host.PostAsync("/api/v1/instances/shots-inst/screenshots/upload",
                new { names = new[] { "b.png" } });
            Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
            var taskId = JsonDocument.Parse(await upload.Content.ReadAsStringAsync())
                .RootElement.GetProperty("taskId").GetString();
            Assert.NotNull(taskId);
            await _host.WaitForTaskAsync(taskId, TimeSpan.FromSeconds(20));

            Assert.Single(capturedBodies);
            Assert.Equal("/image", capturedPaths[0]);
            Assert.Contains("multipart/form-data", capturedContentType);
            Assert.Contains("image/png", capturedBodies[0]);
            Assert.Contains("b.png", capturedBodies[0]);

            // unknown names are validated before any task runs --------------------------
            var multi = await _host.PostAsync("/api/v1/instances/shots-inst/screenshots/upload",
                new { names = new[] { "a.png", "b.png", "missing.png" } });
            Assert.Equal(HttpStatusCode.NotFound, multi.StatusCode);
            Assert.Single(capturedBodies); // nothing uploaded

            // two screenshots: 2 image uploads + the album creation call ----------------
            var ok = await _host.PostAsync("/api/v1/instances/shots-inst/screenshots/upload",
                new { names = new[] { "a.png", "b.png" } });
            ok.EnsureSuccessStatusCode();
            var multiTaskId = JsonDocument.Parse(await ok.Content.ReadAsStringAsync())
                .RootElement.GetProperty("taskId").GetString();
            Assert.NotNull(multiTaskId);
            await _host.WaitForTaskAsync(multiTaskId, TimeSpan.FromSeconds(20));
            Assert.Equal(4, capturedBodies.Count); // 1 + 2 images + 1 album
            Assert.Equal(3, capturedPaths.Count(path => path == "/image"));
            Assert.Equal(1, capturedPaths.Count(path => path == "/album"));
            Assert.Contains("deletehashes=", capturedBodies[^1]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FLINT_IMGUR_BASE_URL", previousBase);
            Environment.SetEnvironmentVariable("FLINT_IMGUR_CLIENT_ID", previousClient);
            server.Dispose();
        }
    }

    [Fact]
    public async Task Screenshot_Upload_Refuses_An_Empty_Names_List()
    {
        _host = await StartHostWithScreenshots();

        var empty = await _host.PostAsync("/api/v1/instances/shots-inst/screenshots/upload",
            new { names = Array.Empty<string>() });
        await WaveEnvelope.AssertInvalidRequestAsync(empty, "names");
    }
}

[Collection("LauncherJars")]
public class GameOptionsApiTests : IAsyncDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"flint-wave-{Guid.NewGuid():N}");
    private WaveApiHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task GameOptions_Put_Get_RoundTrip()
    {
        await WaveSeed.InstanceAsync(_dataDir, "opts-inst", "Opts Inst");
        _host = await WaveApiHost.StartAsync(_dataDir);

        var put = await _host.PutAsync("/api/v1/instances/opts-inst/gameoptions",
            new
            {
                options = new[]
                {
                    new { key = "difficulty", value = "hard" },
                    new { key = "renderDistance", value = "12" },
                },
            });
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);

        // the file itself is the options.txt of the game root
        var text = await File.ReadAllTextAsync(
            Path.Combine(_host.GameRootOf("opts-inst"), "options.txt"));
        Assert.Contains("difficulty:hard", text);
        Assert.Contains("renderDistance:12", text);

        // GET reads the parsed map
        var options = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/opts-inst/gameoptions")).RootElement;
        Assert.Equal(2, options.GetArrayLength());
        Assert.Equal("difficulty", options[0].GetProperty("key").GetString());
        Assert.Equal("hard", options[0].GetProperty("value").GetString());

        // a second PUT updates an existing key in place
        put = await _host.PutAsync("/api/v1/instances/opts-inst/gameoptions",
            new { options = new[] { new { key = "difficulty", value = "peaceful" } } });
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        options = JsonDocument.Parse(await _host.Client.GetStringAsync(
            "/api/v1/instances/opts-inst/gameoptions")).RootElement;
        Assert.Equal(2, options.GetArrayLength());
        Assert.Contains(options.EnumerateArray(),
            o => o.GetProperty("key").GetString() == "difficulty" &&
                 o.GetProperty("value").GetString() == "peaceful");

        // validation: empty options + unknown instance --------------------------------
        var bad = await _host.PutAsync("/api/v1/instances/opts-inst/gameoptions",
            new { options = Array.Empty<object>() });
        await WaveEnvelope.AssertInvalidRequestAsync(bad, "options");
        var missing = await _host.Client.GetAsync("/api/v1/instances/ghost/gameoptions");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}

// ----------------------------------------------------------------------- request rules

/// <summary>The instance-content request records' rules without a host: which value fails
/// which rule, and the member key the error envelope groups the failure under.</summary>
public sealed class InstanceContentRequestRulesTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public InstanceContentRequestRulesTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    [Fact]
    public async Task Blank_Name_Members_Fail_And_Real_Ones_Pass()
    {
        Assert.True(Validation.Validate(new WorldCopyRequest("Copied World")).Succeeded);
        var copy = Validation.Validate(new WorldCopyRequest("   "));
        Assert.False(copy.Succeeded);
        Assert.Equal(["name"], copy.Failures.Select(static failure => failure.Member));

        Assert.True(Validation.Validate(new WorldRenameRequest("Renamed World")).Succeeded);
        var rename = Validation.Validate(new WorldRenameRequest(""));
        Assert.False(rename.Succeeded);
        Assert.Equal(["newName"], rename.Failures.Select(static failure => failure.Member));
    }

    [Fact]
    public async Task A_Blank_Address_Fails_The_Server_Add_Request()
    {
        Assert.True(Validation.Validate(new ServerAddRequest("Local", "127.0.0.1:25565")).Succeeded);

        var outcome = Validation.Validate(new ServerAddRequest("Blank", "  "));
        Assert.False(outcome.Succeeded);
        Assert.Equal(["address"], outcome.Failures.Select(static failure => failure.Member));
    }

    [Fact]
    public async Task An_Empty_Collection_Fails_The_List_Bodies()
    {
        var screenshots = Validation.Validate(new ScreenshotUploadRequest([]));
        Assert.False(screenshots.Succeeded);
        Assert.Equal(["names"], screenshots.Failures.Select(static failure => failure.Member));
        Assert.True(Validation.Validate(new ScreenshotUploadRequest(["a.png"])).Succeeded);

        var options = Validation.Validate(new GameOptionsPutRequest([]));
        Assert.False(options.Succeeded);
        Assert.Equal(["options"], options.Failures.Select(static failure => failure.Member));
        Assert.True(Validation.Validate(new GameOptionsPutRequest(
            [new GameOptionView("difficulty", "hard")])).Succeeded);
    }

    [Fact]
    public async Task A_Null_Element_Fails_The_List_Bodies()
    {
        // the binder and the engine let a null element through; the record's own rule
        // refuses it before the handler dereferences it
        var screenshots = Validation.Validate(new ScreenshotUploadRequest(["a.png", null!]));
        Assert.Equal(["names"], screenshots.Failures.Select(static failure => failure.Member));

        var options = Validation.Validate(new GameOptionsPutRequest(
            [new GameOptionView("difficulty", "hard"), null!]));
        Assert.Equal(["options"], options.Failures.Select(static failure => failure.Member));
    }
}
