// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Assembly-sequence diagnostics ("logger early, every later step
// diagnosable"): a core-assembly crash must reach the state-root file sink — the
// rolling file provider opens its writer in its own constructor, BEFORE the core
// assembly, so the WebHostBuilder catch can write the failure into Flint-0.log before
// rethrowing (fail-fast preserved, but the last words are on disk). The start evolution
// rides the same sequence: it turns a pre-layering flint.json into the raw pair before
// anything reads the config further, and its failure is a warning, never an assembly
// failure.

using System.Text.Json;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.Settings;
using FlintLauncher.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

public class WebHostAssemblyTests
{
    [Fact]
    public async Task Runtime_Assembly_Crash_Is_Diagnosable_In_The_File_Log()
    {
        var home = Path.Combine(Path.GetTempPath(), $"flint-crash-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "data"));

            // a FILE occupying the instances-directory anchor makes the assembly's
            // materialization fail (EnsureFolderPathExists yields null) — the crash must be
            // written to the file sink before the exception re-emerges
            await File.WriteAllTextAsync(Path.Combine(home, "data", "instances"), "occupied by a file");

            var crash = await Record.ExceptionAsync(async () =>
                await WebHostBuilder.BuildWebApplicationAsync(["--home-dir", home]));

            Assert.NotNull(crash); // fail-fast preserved: no half-assembled host, no silent start
            // the crash-path provider is never disposed, so its writer holds the file —
            // the read must opt into the writer's sharing or windows refuses the open
            using var logStream = new FileStream(Path.Combine(home, "state", "logs", "Flint-0.log"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var logReader = new StreamReader(logStream);
            var log = await logReader.ReadToEndAsync();
            Assert.Contains("runtime assembly failed", log);
            Assert.Contains("NullReferenceException", log);
        }
        finally
        {
            DeleteHome(home);
        }
    }

    [Fact]
    public async Task The_Start_Evolution_Turns_A_Resolved_FlintJson_Into_The_Raw_Pair()
    {
        var home = Path.Combine(Path.GetTempPath(), $"flint-evolve-host-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "config"));
            Directory.CreateDirectory(Path.Combine(home, "data"));
            // the pre-layering layout: one resolved flint.json (materialized defaults plus
            // the explicit overlays), no non-roaming file yet
            await File.WriteAllTextAsync(Path.Combine(home, "config", "flint.json"),
                """{"launcher":{"requestTimeout":120},"memory":{"minMemAlloc":2048},"console":{"showConsole":true}}""");

            using var app = await WebHostBuilder.BuildWebApplicationAsync(
                ["--home-dir", home, "--urls", "http://127.0.0.1:0"]);

            // the first start produces the raw pair: the explicit roamable members stay,
            // the explicit non-roaming members moved to their placement, nothing
            // materialized
            var roamable = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(home, "config", "flint.json"))).RootElement;
            Assert.Equal(120, roamable.GetProperty("launcher").GetProperty("requestTimeout").GetInt32());
            Assert.True(roamable.GetProperty("console").GetProperty("showConsole").GetBoolean());
            Assert.False(roamable.GetProperty("window").EnumerateObject().Any());
            var local = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(home, "data", ".local", "flint.json"))).RootElement;
            Assert.Equal(2048, local.GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
            Assert.False(local.GetProperty("memory").TryGetProperty("maxMemAlloc", out _));
            // the seal stands (the INI projection's unlock condition)
            Assert.True(File.Exists(Path.Combine(home, "state", "migration", "flint-layering.json")));
        }
        finally
        {
            DeleteHome(home);
        }
    }

    [Fact]
    public async Task The_Start_Evolution_Moves_The_Instance_Directories_Before_LoadList()
    {
        var home = Path.Combine(Path.GetTempPath(), $"flint-inst-evolve-host-{Guid.NewGuid():N}");
        try
        {
            // the pre-layering instance: an unversioned descriptor carrying config members,
            // the runtime trio in the legacy state file, the game directory under its old name
            var instance = Path.Combine(home, "data", "instances", "legacy");
            Directory.CreateDirectory(Path.Combine(instance, ".minecraft"));
            await File.WriteAllTextAsync(Path.Combine(instance, ".minecraft", "options.txt"), "keepMe=1");
            await File.WriteAllTextAsync(Path.Combine(instance, "instance.json"),
                """{"identity":{"uuid":"0123456789abcdef0123456789abcdef","name":"Legacy"},"launch":{"window":{"launchMaximized":true},"memory":{"minMemAlloc":1024}},"misc":{"closeAfterLaunch":true}}""");
            await File.WriteAllTextAsync(Path.Combine(instance, "instance-state.json"),
                """{"stateVersion":1,"lastLaunchTime":1700000000000,"lastTimePlayed":120,"totalTimePlayed":3600}""");

            using var app = await WebHostBuilder.BuildWebApplicationAsync(
                ["--home-dir", home, "--urls", "http://127.0.0.1:0"]);

            // the directory moved to the current layout, and the legacy file stayed in place
            Assert.True(File.Exists(Path.Combine(instance, "settings.json")));
            Assert.True(File.Exists(Path.Combine(instance, ".local", "settings.json")));
            Assert.True(File.Exists(Path.Combine(instance, "playtime.json")));
            Assert.Contains("formatVersion", await File.ReadAllTextAsync(Path.Combine(instance, "instance.json")));
            Assert.True(File.Exists(Path.Combine(instance, "minecraft", "options.txt")));
            Assert.False(Directory.Exists(Path.Combine(instance, ".minecraft")));
            Assert.True(File.Exists(Path.Combine(instance, "instance-state.json")));

            // the adapters LoadList built after the evolution read the evolved files — a
            // keep-and-soft-reload pass never rebuilds them, so the order is what keeps
            // their snapshots true
            var instances = app.Services.GetRequiredService<InstanceList>();
            var inst = Assert.IsType<MinecraftInstance>(instances.GetInstanceById("legacy"));
            Assert.True(Variant.AsBool(inst.Settings.Get("LaunchMaximized")));
            Assert.Equal(1024, Variant.AsInt(inst.Settings.Get("MinMemAlloc")));
            Assert.Equal(3600, inst.TotalTimePlayed());

            // the launcher-wide total migrated from the real absorbed trio, not zeros
            using var state = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(home, "state", "launcher-state.json")));
            Assert.Equal(3600, state.RootElement.GetProperty("playtime").GetProperty("total").GetInt64());
            Assert.True(state.RootElement.GetProperty("playtime").GetProperty("migrated").GetBoolean());
        }
        finally
        {
            DeleteHome(home);
        }
    }

    [Fact]
    public async Task A_Failed_Start_Evolution_Is_A_Warning_The_Host_Still_Starts_And_The_Next_Start_Retries()
    {
        var home = Path.Combine(Path.GetTempPath(), $"flint-evolve-fail-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "config"));
            Directory.CreateDirectory(Path.Combine(home, "data", ".local"));
            await File.WriteAllTextAsync(Path.Combine(home, "config", "flint.json"),
                """{"memory":{"minMemAlloc":2048}}""");
            // a directory occupies the non-roaming file's path: the evolution's local
            // save (the first save of the commit) throws — the transient IO shape
            Directory.CreateDirectory(Path.Combine(home, "data", ".local", "flint.json"));

            // the host still starts: the evolution failure is a logged warning, never an
            // assembly failure — the pre-layering layout runs fine
            using (await WebHostBuilder.BuildWebApplicationAsync(
                ["--home-dir", home, "--urls", "http://127.0.0.1:0"]))
            using (var logStream = new FileStream(Path.Combine(home, "state", "logs", "Flint-0.log"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var logReader = new StreamReader(logStream))
            {
                Assert.Contains("did not evolve", await logReader.ReadToEndAsync());
            }

            // the layout is untouched and unsealed — the next start retries
            Assert.Equal("""{"memory":{"minMemAlloc":2048}}""",
                await File.ReadAllTextAsync(Path.Combine(home, "config", "flint.json")));
            Assert.False(File.Exists(Path.Combine(home, "state", "migration", "flint-layering.json")));

            // the two runs do not overlap, and the host goes before the directory it
            // watches: the config store watches .local/ recursively, and on Windows the
            // name of a watched directory stays taken until the watcher's handle closes
            Directory.Delete(Path.Combine(home, "data", ".local", "flint.json"));
            using (await WebHostBuilder.BuildWebApplicationAsync(
                ["--home-dir", home, "--urls", "http://127.0.0.1:0"]))
            {
                Assert.Equal(2048, JsonDocument.Parse(
                        await File.ReadAllTextAsync(Path.Combine(home, "data", ".local", "flint.json"))).RootElement
                    .GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
                Assert.True(File.Exists(Path.Combine(home, "state", "migration", "flint-layering.json")));
            }
        }
        finally
        {
            DeleteHome(home);
        }
    }

    // the cleanup retries: on Windows a file that an atomic save just renamed can refuse
    // a delete for a moment through a handle of another process — by then this process
    // holds none, the hosts and their watchers being disposed
    private static void DeleteHome(string home)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(home, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 200)
            {
                Thread.Sleep(50);
            }
        }
    }
}
