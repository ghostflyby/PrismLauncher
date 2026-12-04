// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the configuration stores' validation faces (docs/VALIDATION.md sections 1 and
// 4.3) — a rule-breaking write is refused before anything persists (the snapshot, the file
// and the change faces keep their state), a loaded or reloaded rule-breaking payload is
// kept and logs exactly one warning, and the two settings endpoints surface a refused
// write as the invalid_request envelope.

using System.Net;
using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Migration;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class ConfigStoreValidationTests : IDisposable
{
    private readonly AbsolutePath _dir = Temporary.SystemTempDirectory() / $"flint-storeval-{Guid.NewGuid():N}";

    private AbsolutePath ConfigPath => _dir / "flint.json";

    private AbsolutePath LocalConfigPath => _dir / ".local" / "flint.json";

    public ConfigStoreValidationTests() => _dir.CreateDirectory();

    public void Dispose()
    {
        try
        {
            _dir.DeleteDirectoryRecursively();
        }
        catch (DirectoryNotFoundException) { }
    }

    // ------------------------------------------------------------- the user layer

    [Fact]
    public void Update_Refuses_A_Rule_Breaking_Value_And_Keeps_Snapshot_File_And_Notifications()
    {
        var sink = new TestLogSink();
        var (store, factory) = NewStore(sink);
        try
        {
            var commits = 0;
            using var subscription = store.Monitor.OnChange(_ => commits++);

            store.Set("MinMemAlloc", 2048);
            var persisted = LocalConfigPath.ReadAllText(); // the placement file the write landed in
            Assert.Equal(1, commits);

            var exception = Assert.Throws<ValidationFailedException>(() => store.Set("MinMemAlloc", 4));
            Assert.Equal(["memory.minMemAlloc"], exception.Failures.Select(static f => f.Member));

            // the snapshot, the file and the change faces keep their previous state
            Assert.Equal(2048, store.Current.Memory.MinMemAlloc);
            Assert.Equal(persisted, LocalConfigPath.ReadAllText());
            Assert.Equal(1, commits);
            Assert.Empty(Warnings(sink, typeof(FlintConfigStore).FullName!));
        }
        finally
        {
            factory.Dispose();
        }
    }

    [Fact]
    public void A_Loaded_Rule_Breaking_Payload_Is_Kept_And_Warns_Once()
    {
        var sink = new TestLogSink();
        ConfigPath.WriteAllText("""{"memory":{"minMemAlloc":4}}""");

        var factory = LoggerFactory.Create(builder => builder.AddProvider(sink));
        try
        {
            var store = new FlintConfigStore(ConfigPath, LocalConfigPath,
                StoreJsonContext.Default.FlintConfigFile,
                TestValidation.Validation, factory.CreateLogger<FlintConfigStore>());

            // the violating value stays — loads keep, they never refuse
            Assert.Equal(4, store.Current.Memory.MinMemAlloc);

            var warning = Assert.Single(Warnings(sink, typeof(FlintConfigStore).FullName!));
            Assert.Contains("memory.minMemAlloc", warning.Message);
        }
        finally
        {
            factory.Dispose();
        }
    }

    [Fact]
    public void Reload_Keeps_A_Rule_Breaking_External_Edit_And_Warns_Once()
    {
        var sink = new TestLogSink();
        var (store, factory) = NewStore(sink);
        try
        {
            store.Set("RequestTimeout", 60);

            // the violating member is a roamable one: a non-roaming member edited into the
            // roamable file is a stale copy — the fold lets the non-roaming file win
            ConfigPath.WriteAllText(
                """{"launcher":{"numberOfConcurrentTasks":0,"requestTimeout":120}}""");
            Assert.True(store.Reload());
            Assert.Equal(0, store.Current.Launcher.NumberOfConcurrentTasks);
            Assert.Equal(120, store.Current.Launcher.RequestTimeout);
            Assert.Single(Warnings(sink, typeof(FlintConfigStore).FullName!));

            // the watcher echo of the same bytes is silent: no second warning
            Assert.False(store.Reload());
            Assert.Single(Warnings(sink, typeof(FlintConfigStore).FullName!));
        }
        finally
        {
            factory.Dispose();
        }
    }

    [Fact]
    public void An_Inherited_Violation_Stays_Advisory_And_Leaves_The_Store_Writable()
    {
        var sink = new TestLogSink();
        ConfigPath.WriteAllText("""{"memory":{"minMemAlloc":4}}""");
        var factory = LoggerFactory.Create(builder => builder.AddProvider(sink));
        try
        {
            var store = new FlintConfigStore(ConfigPath, LocalConfigPath,
                StoreJsonContext.Default.FlintConfigFile,
                TestValidation.Validation, factory.CreateLogger<FlintConfigStore>());

            // a write the violation is not part of goes through, and the inherited
            // violation stays in the payload (kept at the load, docs/VALIDATION.md section 1)
            store.Set("RequestTimeout", 90);
            Assert.Equal(90, store.Current.Launcher.RequestTimeout);
            Assert.Equal(4, store.Current.Memory.MinMemAlloc);

            // the repair write clears the inherited violation
            store.Set("MinMemAlloc", 2048);
            Assert.Equal(2048, store.Current.Memory.MinMemAlloc);
        }
        finally
        {
            factory.Dispose();
        }
    }

    // ---------------------------------------- the instance layer (from the environment)

    [Fact]
    public void Instance_Update_Refuses_A_Rule_Breaking_Value_And_Keeps_The_File()
    {
        var sink = new TestLogSink();
        var root = _dir / "inst";
        root.CreateDirectory();
        var (store, factory) = NewInstanceStore(sink, root);
        try
        {
            store.Update(current => current with
            {
                Launch = current.Launch with { Memory = new InstanceMemoryConfig { MinMemAlloc = 2048 } },
            });
            var persisted = (root / "instance.json").ReadAllText();

            var exception = Assert.Throws<ValidationFailedException>(() => store.Update(current => current with
            {
                Launch = current.Launch with { Memory = new InstanceMemoryConfig { MinMemAlloc = 4 } },
            }));
            Assert.Equal(["launch.memory.minMemAlloc"], exception.Failures.Select(static f => f.Member));

            // the payload and the file keep their previous state
            Assert.Equal(2048, store.Current.Launch.Memory.MinMemAlloc);
            Assert.Equal(persisted, (root / "instance.json").ReadAllText());
        }
        finally
        {
            factory.Dispose();
        }
    }

    [Fact]
    public void Instance_Loaded_Rule_Breaking_Payload_Is_Kept_And_Warns_Once()
    {
        var sink = new TestLogSink();
        var root = _dir / "inst-loaded";
        root.CreateDirectory();
        (root / "instance.json").WriteAllText("""{"launch":{"memory":{"minMemAlloc":4}}}""");

        var (store, factory) = NewInstanceStore(sink, root);
        try
        {
            // the violating value stays — loads keep, they never refuse
            Assert.Equal(4, store.Current.Launch.Memory.MinMemAlloc);

            var warning = Assert.Single(Warnings(sink, typeof(InstanceConfigStore).FullName!));
            Assert.Contains("launch.memory.minMemAlloc", warning.Message);
            // the range failure is reported once: the pair rule does not re-run it
            Assert.Contains("breaks 1 configuration rule(s)", warning.Message);
        }
        finally
        {
            factory.Dispose();
        }
    }

    [Fact]
    public void An_Instance_Is_Not_Reported_For_The_User_Layer_s_Violation()
    {
        var sink = new TestLogSink();
        var factory = LoggerFactory.Create(builder => builder.AddProvider(sink));
        var userDir = _dir / "user";
        userDir.CreateDirectory();
        (userDir / "flint.json").WriteAllText("""{"memory":{"minMemAlloc":4}}""");
        var user = new FlintConfigStore(userDir / "flint.json", userDir / ".local" / "flint.json",
            StoreJsonContext.Default.FlintConfigFile,
            TestValidation.Validation, factory.CreateLogger<FlintConfigStore>());
        var environment = new InstanceEnvironment(user.Monitor, StoreJsonContext.Default.InstanceConfigFile,
            StoreJsonContext.Default.InstancePlaytimeFile, TestValidation.Validation, factory);

        // the user layer kept its violation: an instance that sets no memory side decides no
        // pair of its own, and one that sets a side does not re-run the member rules over the
        // inherited value — neither is reported
        var inheriting = _dir / "inst-user-violation";
        inheriting.CreateDirectory();
        _ = new InstanceConfigStore(inheriting, environment);

        var overriding = _dir / "inst-user-violation-override";
        overriding.CreateDirectory();
        (overriding / "instance.json").WriteAllText("""{"launch":{"memory":{"maxMemAlloc":2048}}}""");
        _ = new InstanceConfigStore(overriding, environment);

        Assert.Empty(Warnings(sink, typeof(InstanceConfigStore).FullName!));
        Assert.Single(Warnings(sink, typeof(FlintConfigStore).FullName!));
    }

    [Fact]
    public void Instance_Inherited_Violation_Stays_Advisory_And_Leaves_The_Store_Writable()
    {
        var sink = new TestLogSink();
        var root = _dir / "inst-inherited";
        root.CreateDirectory();
        (root / "instance.json").WriteAllText("""{"launch":{"memory":{"minMemAlloc":4}}}""");

        var (store, factory) = NewInstanceStore(sink, root);
        try
        {
            // a write the violation is not part of goes through, and the inherited
            // violation stays in the payload (kept at the load, docs/VALIDATION.md section 1)
            store.Update(current => current with { Identity = current.Identity with { Notes = "kept" } });
            Assert.Equal(4, store.Current.Launch.Memory.MinMemAlloc);
            Assert.Equal("kept", store.Current.Identity.Notes);
            Assert.Equal(4, JsonDocument.Parse((root / "instance.json").ReadAllText()).RootElement
                .GetProperty("launch").GetProperty("memory").GetProperty("minMemAlloc").GetInt32());

            // the repair write clears the inherited violation; the load warned once
            store.Update(current => current with
            {
                Launch = current.Launch with { Memory = current.Launch.Memory with { MinMemAlloc = 512 } },
            });
            Assert.Equal(512, store.Current.Launch.Memory.MinMemAlloc);
            Assert.Single(Warnings(sink, typeof(InstanceConfigStore).FullName!));
        }
        finally
        {
            factory.Dispose();
        }
    }

    [Fact]
    public void The_Cfg_Conversion_Drops_A_Value_The_Rules_Refuse_And_Reports_It()
    {
        // a parsable-but-out-of-range legacy value is not imported (docs/VALIDATION.md
        // section 6): its member stays unset, the rest of the layer lands through the
        // store, and the conversion names the value it dropped
        var root = _dir / "inst-cfg";
        root.CreateDirectory();
        File.WriteAllText((root / "instance.cfg").Value,
            "[General]\nOverrideMemory=true\nMinMemAlloc=4\nMaxMemAlloc=8192\n");
        var rejected = new List<RejectedLegacyValue>();
        Assert.True(LegacyInstanceConversion.ConvertOne(root, TestInstanceEnvironment.Default(), rejected));

        var refused = Assert.Single(rejected);
        Assert.Equal("MinMemAlloc", refused.Key);
        Assert.Equal("4", refused.Value);

        var sink = new TestLogSink();
        var (store, factory) = NewInstanceStore(sink, root);
        try
        {
            Assert.Null(store.Current.Launch.Memory.MinMemAlloc);
            Assert.Equal(8192, store.Current.Launch.Memory.MaxMemAlloc);
            Assert.Empty(Warnings(sink, typeof(InstanceConfigStore).FullName!));
        }
        finally
        {
            factory.Dispose();
        }
    }

    [Fact]
    public void Instance_Update_Refuses_A_Minimum_Above_The_Inherited_Maximum()
    {
        var root = _dir / "inst-pair";
        root.CreateDirectory();
        var store = new InstanceConfigStore(root, new TestGlobalSettings());

        // the layer decides the pair the game launches with: the maximum comes from the
        // user layer, and the pair rule names it
        var exception = Assert.Throws<ValidationFailedException>(() => store.Update(current => current with
        {
            Launch = current.Launch with { Memory = new InstanceMemoryConfig { MinMemAlloc = 6144 } },
        }));
        Assert.Equal(["launch.memory.maxMemAlloc"], exception.Failures.Select(static f => f.Member));
        Assert.False((root / "instance.json").ExistsFile());

        store.Update(current => current with
        {
            Launch = current.Launch with { Memory = new InstanceMemoryConfig { MinMemAlloc = 2048 } },
        });

        // the maximum alone would sit below the minimum: one write carrying both sides
        // lands the pair
        store.Update(current => current with
        {
            Launch = current.Launch with { Memory = new() { MinMemAlloc = 512, MaxMemAlloc = 1024 } },
        });
        Assert.Equal(512, store.Current.Launch.Memory.MinMemAlloc);
        Assert.Equal(1024, store.Current.Launch.Memory.MaxMemAlloc);
    }

    [Fact]
    public void The_Cfg_Conversion_Drops_The_Side_Of_A_Reversed_Pair_That_Clears_The_Rule()
    {
        // the maximum is the member the pair rule names, but its reset leaves the minimum
        // above the inherited maximum: the minimum is the key that clears the failure
        var root = _dir / "inst-cfg-pair";
        root.CreateDirectory();
        File.WriteAllText((root / "instance.cfg").Value,
            "[General]\nOverrideMemory=true\nMinMemAlloc=6144\nMaxMemAlloc=2048\n");
        var user = new TestGlobalSettings();
        var rejected = new List<RejectedLegacyValue>();
        Assert.True(LegacyInstanceConversion.ConvertOne(root, user, rejected));

        var refused = Assert.Single(rejected);
        Assert.Equal("MinMemAlloc", refused.Key);
        Assert.Equal("6144", refused.Value);

        var converted = new InstanceConfigStore(root, user);
        Assert.Null(converted.Current.Launch.Memory.MinMemAlloc);
        Assert.Equal(2048, converted.Current.Launch.Memory.MaxMemAlloc);
    }

    // --------------------------------------------------------------------- the fixtures

    private (FlintConfigStore Store, ILoggerFactory Factory) NewStore(TestLogSink sink)
    {
        var factory = LoggerFactory.Create(builder => builder.AddProvider(sink));
        var store = new FlintConfigStore(ConfigPath, LocalConfigPath,
            StoreJsonContext.Default.FlintConfigFile,
            TestValidation.Validation, factory.CreateLogger<FlintConfigStore>());
        return (store, factory);
    }

    private (InstanceConfigStore Store, ILoggerFactory Factory) NewInstanceStore(TestLogSink sink,
        AbsolutePath root)
    {
        var factory = LoggerFactory.Create(builder => builder.AddProvider(sink));
        var environment = new InstanceEnvironment(null, StoreJsonContext.Default.InstanceConfigFile,
            StoreJsonContext.Default.InstancePlaytimeFile, TestValidation.Validation, factory);
        return (new InstanceConfigStore(root, environment), factory);
    }

    private static List<TestLogSink.Entry> Warnings(TestLogSink sink, string category) =>
        sink.Entries.Where(entry => entry.Level == LogLevel.Warning && entry.Category == category).ToList();
}

// --------------------------------------------------------------- the endpoint surfaces

[Collection("LauncherJars")]
public class SettingsWriteRefusalApiTests
{
    [Fact]
    public async Task A_Rule_Breaking_Group_Write_Is_Refused_As_The_Envelope()
    {
        await using var host = await FlintApiHost.StartAsync();
        var store = host.Services.GetRequiredService<FlintConfigStore>();
        store.Set("ProxyPort", 8080);
        // the proxy tuple is non-roaming: the write landed in the .local file
        var configPath = Path.Combine(host.HomeDir, "data", ".local", "flint.json");
        var persisted = await File.ReadAllTextAsync(configPath);

        var put = await host.PutAsync("/api/v1/settings", new
        {
            group = "proxy",
            values = new Dictionary<string, object> { ["ProxyPort"] = 70000, ["ProxyUser"] = "corpus" },
        });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        var error = JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.True(error.GetProperty("errors").TryGetProperty("proxy.proxyPort", out var messages),
            $"'proxy.proxyPort' is missing from the failures: {error.GetProperty("errors").GetRawText()}");
        Assert.NotEmpty(messages.EnumerateArray());

        // the store refused the candidate: the file keeps its previous content
        Assert.Equal(persisted, await File.ReadAllTextAsync(configPath));
    }

    [Fact]
    public async Task A_Refused_Group_Writes_No_Secret_Either()
    {
        await using var host = await FlintApiHost.StartAsync();

        var put = await host.PutAsync("/api/v1/settings", new
        {
            group = "proxy",
            values = new Dictionary<string, object>
            {
                ["ProxyPass"] = "hunter2",
                ["ProxyPort"] = 70000,
            },
        });

        // the secret application waits for the config commit: a refused group persists
        // nothing — the stored secret included
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        var secretsPath = Path.Combine(host.HomeDir, "data", "secrets.json");
        Assert.False(File.Exists(secretsPath) && (await File.ReadAllTextAsync(secretsPath)).Contains("hunter2"),
            "the refused group must not persist the secret");

        var groups = JsonDocument.Parse(await (await host.GetAsync("/api/v1/settings")).Content
            .ReadAsStringAsync()).RootElement.GetProperty("groups");
        Assert.Equal("", groups.GetProperty("proxy").GetProperty("ProxyPass").GetString());
    }

    [Fact]
    public async Task A_Rule_Breaking_Instance_Setting_Is_Refused_As_The_Envelope()
    {
        await using var host = await FlintApiHost.StartAsync();
        var create = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "Refusal", mcVersion = "1.20.1" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var id = JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement
            .GetProperty("id").GetString();

        var put = await host.PutAsync($"/api/v1/instances/{Uri.EscapeDataString(id!)}/settings",
            new { overrides = new Dictionary<string, object> { ["MinMemAlloc"] = 4 } });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        var error = JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.True(
            error.GetProperty("errors").TryGetProperty("launch.memory.minMemAlloc", out var messages),
            $"'launch.memory.minMemAlloc' is missing from the failures: {error.GetProperty("errors").GetRawText()}");
        Assert.NotEmpty(messages.EnumerateArray());
    }

    [Fact]
    public async Task A_Wrong_Typed_Key_Refuses_The_Whole_Instance_Batch()
    {
        await using var host = await FlintApiHost.StartAsync();
        var create = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "BatchRefusal", mcVersion = "1.20.1" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var id = JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement
            .GetProperty("id").GetString();

        // the batch is shape-checked up-front: the valid key before the bad one stays
        // unwritten too
        var put = await host.PutAsync($"/api/v1/instances/{Uri.EscapeDataString(id!)}/settings",
            new { overrides = new Dictionary<string, object> { ["notes"] = "kept", ["MinMemAlloc"] = "wrong" } });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        var error = JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.NotEmpty(error.GetProperty("errors").GetProperty("MinMemAlloc").EnumerateArray());

        var settings = JsonDocument.Parse(await (await host.GetAsync(
                $"/api/v1/instances/{Uri.EscapeDataString(id!)}/settings")).Content.ReadAsStringAsync())
            .RootElement;
        // nothing of the batch landed: the map carries only set keys, and notes is absent
        Assert.False(settings.TryGetProperty("notes", out _), "notes must stay unset");
    }

    [Fact]
    public async Task A_Rule_Breaking_Key_Refuses_The_Whole_Batch()
    {
        await using var host = await FlintApiHost.StartAsync();
        var create = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "WholeBatch", mcVersion = "1.20.1" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var id = JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement
            .GetProperty("id").GetString();

        // the batch commits as one store write: the refused key names itself in the
        // envelope, and the valid write before it lands nothing
        var put = await host.PutAsync($"/api/v1/instances/{Uri.EscapeDataString(id!)}/settings",
            new { overrides = new Dictionary<string, object> { ["notes"] = "kept", ["MinMemAlloc"] = 4 } });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        var error = JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.NotEmpty(error.GetProperty("errors").GetProperty("launch.memory.minMemAlloc").EnumerateArray());

        var settings = JsonDocument.Parse(await (await host.GetAsync(
                $"/api/v1/instances/{Uri.EscapeDataString(id!)}/settings")).Content.ReadAsStringAsync())
            .RootElement;
        Assert.False(settings.TryGetProperty("notes", out _), "notes must stay unset");

        // the same batch with a value the rule accepts lands whole
        var accepted = await host.PutAsync($"/api/v1/instances/{Uri.EscapeDataString(id!)}/settings",
            new { overrides = new Dictionary<string, object> { ["notes"] = "kept", ["MinMemAlloc"] = 512 } });
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        Assert.Equal("kept", JsonDocument.Parse(await (await host.GetAsync(
                $"/api/v1/instances/{Uri.EscapeDataString(id!)}/settings")).Content.ReadAsStringAsync())
            .RootElement.GetProperty("notes").GetString());
    }

    [Fact]
    public async Task A_Reversed_Memory_Pair_Refuses_The_Whole_Instance_Batch()
    {
        await using var host = await FlintApiHost.StartAsync();
        var create = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "PairRefusal", mcVersion = "1.20.1" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var path = $"/api/v1/instances/{Uri.EscapeDataString(
            JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!)}/settings";

        // the new instance inherits the user layer's maximum: a minimum above it is a
        // reversed pair, and the valid write beside it lands nothing
        var put = await host.PutAsync(path,
            new { overrides = new Dictionary<string, object> { ["notes"] = "kept", ["MinMemAlloc"] = 6144 } });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        var error = JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.True(
            error.GetProperty("errors").TryGetProperty("launch.memory.maxMemAlloc", out var messages),
            $"'launch.memory.maxMemAlloc' is missing from the failures: {error.GetProperty("errors").GetRawText()}");
        Assert.NotEmpty(messages.EnumerateArray());

        // both sides of one batch are judged as a pair: the maximum alone would pass
        var both = await host.PutAsync(path,
            new { overrides = new Dictionary<string, object> { ["MaxMemAlloc"] = 2048, ["MinMemAlloc"] = 6144 } });
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);

        var settings = JsonDocument.Parse(await (await host.GetAsync(path)).Content.ReadAsStringAsync())
            .RootElement;
        Assert.False(settings.TryGetProperty("notes", out _), "notes must stay unset");
        Assert.False(settings.TryGetProperty("MaxMemAlloc", out _), "the refused batch must not land its maximum");

        // a rule-conforming pair lands as one write
        var accepted = await host.PutAsync(path,
            new { overrides = new Dictionary<string, object> { ["MinMemAlloc"] = 1024, ["MaxMemAlloc"] = 2048 } });
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        settings = JsonDocument.Parse(await (await host.GetAsync(path)).Content.ReadAsStringAsync())
            .RootElement;
        Assert.Equal(1024, settings.GetProperty("MinMemAlloc").GetInt32());
        Assert.Equal(2048, settings.GetProperty("MaxMemAlloc").GetInt32());
    }

    [Fact]
    public async Task A_Setting_Without_A_Value_Or_Default_Takes_The_Kind_Its_Key_Stores()
    {
        await using var host = await FlintApiHost.StartAsync();
        var create = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "UndeclaredKind", mcVersion = "1.20.1" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var path = $"/api/v1/instances/{Uri.EscapeDataString(
            JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!)}/settings";

        // ExportRecommendedRAM is registered without a default, and its key stores an int
        var number = await host.PutAsync(path,
            new { overrides = new Dictionary<string, object> { ["ExportRecommendedRAM"] = 4096 } });
        Assert.Equal(HttpStatusCode.NoContent, number.StatusCode);

        // a number the kind cannot hold, or a value of another kind, is refused
        foreach (var value in new object[] { 7000000000L, "4096", true })
        {
            var put = await host.PutAsync(path,
                new { overrides = new Dictionary<string, object> { ["ExportRecommendedRAM"] = value } });
            Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
            var error = JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement
                .GetProperty("error");
            Assert.Equal("invalid_request", error.GetProperty("code").GetString());
            Assert.NotEmpty(error.GetProperty("errors").GetProperty("ExportRecommendedRAM").EnumerateArray());
        }

        var settings = JsonDocument.Parse(await (await host.GetAsync(path)).Content.ReadAsStringAsync())
            .RootElement;
        Assert.Equal(4096, settings.GetProperty("ExportRecommendedRAM").GetInt32());
    }

    [Fact]
    public async Task A_Global_Value_Outside_Its_Kind_Is_Refused_Not_A_Server_Fault()
    {
        await using var host = await FlintApiHost.StartAsync();
        var store = host.Services.GetRequiredService<FlintConfigStore>();

        // an int outside the 32-bit range, a string for an int, a number for a string, a
        // boolean for a string
        foreach (var (key, value) in new (string, object)[]
                 {
                     ("ProxyPort", 7000000000L), ("ProxyPort", "8080"), ("ProxyUser", 42), ("ProxyType", true),
                 })
        {
            var put = await host.PutAsync("/api/v1/settings",
                new { group = "proxy", values = new Dictionary<string, object> { [key] = value } });
            Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
            var error = JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement
                .GetProperty("error");
            Assert.Equal("invalid_request", error.GetProperty("code").GetString());
            Assert.True(error.GetProperty("errors").TryGetProperty(key, out _),
                $"'{key}' is missing from the failures: {error.GetProperty("errors").GetRawText()}");
        }

        Assert.Equal(8080, store.Current.Proxy.ProxyPort);
        Assert.Equal("", store.Current.Proxy.ProxyUser);
        Assert.Equal("None", store.Current.Proxy.ProxyType);
    }

    [Fact]
    public void Every_Global_Key_Declares_Its_Kind()
    {
        // the settings PUT converts by the key's default: a key without one would refuse
        // every write
        Assert.All(FlintConfigKeys.All, entry => Assert.NotNull(entry.Default));
    }
}
