// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests for the instance settings store over settings.json + .local/settings.json: the
// per-key placement routing (docs/reform/LAYERING.md section 3), the override family as
// the unit of placement (section 1 — every member a gate covers sits in ONE file), and
// the raw-layer write behavior (an unset member stays absent; a file of one placement is
// not created until a value of that placement lands).

using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class InstanceSettingsStoreTests : IDisposable
{
    private readonly AbsolutePath _root =
        new(Path.Combine(Path.GetTempPath(), $"flint-instsettings-{Guid.NewGuid():N}"));

    public InstanceSettingsStoreTests() => _root.CreateDirectory();

    public void Dispose()
    {
        try
        {
            _root.DeleteDirectoryRecursively();
        }
        catch (DirectoryNotFoundException) { }
    }

    private InstanceSettingsStore NewStore(FlintConfigStore? user = null) =>
        // the fixture's synchronous gateway: the files are read when the store is returned
        InstanceSettingsStore.CreateAsync(_root, new InstanceEnvironment(user?.Monitor, TestValidation.Validation,
                NullLoggerFactory.Instance))
            .GetAwaiter().GetResult();

    private static InstanceSettingsFile FileOf(AbsolutePath path) =>
        JsonSerializer.Deserialize(path.ReadAllText(), StoreJsonContext.Default.InstanceSettingsFile)
        ?? throw new InvalidOperationException($"'{path.Value}' did not parse");

    // ------------------------------------------------------------- the placement routing

    [Fact]
    public async Task Memory_Lands_In_The_Local_File_Window_In_The_Roamable_File()
    {
        var store = NewStore();

        await store.UpdateAsync(InstancePlacement.Local, local => local with
        {
            Launch = local.Launch with { Memory = new InstanceMemoryConfig { MaxMemAlloc = 4096 } },
        });

        Assert.True(store.LocalFilePath.ExistsFile());
        Assert.False(store.FilePath.ExistsFile());
        Assert.Equal(4096, FileOf(store.LocalFilePath).Launch.Memory.MaxMemAlloc);

        await store.UpdateAsync(InstancePlacement.Roamable, roamable => roamable with
        {
            Launch = roamable.Launch with { Window = new InstanceWindowConfig { MinecraftWinWidth = 1280 } },
        });

        Assert.Equal(1280, FileOf(store.FilePath).Launch.Window.MinecraftWinWidth);
        // the merged view carries both placements
        Assert.Equal(4096, store.Current.Launch.Memory.MaxMemAlloc);
        Assert.Equal(1280, store.Current.Launch.Window.MinecraftWinWidth);
    }

    [Fact]
    public async Task GlobalDataPacksPath_Lands_In_The_Local_File_While_Its_Sibling_Roams()
    {
        // the one instance-only key pair split across the two files (docs/reform/
        // LAYERING.md section 3): the path is machine-local, the enable flag roams
        var store = NewStore();
        await store.UpdateAsync(InstancePlacement.Roamable, roamable => roamable with { GlobalDataPacksEnabled = true });
        await store.UpdateAsync(InstancePlacement.Local, local => local with { GlobalDataPacksPath = "/srv/packs" });

        Assert.Equal(true, FileOf(store.FilePath).GlobalDataPacksEnabled);
        Assert.Equal("/srv/packs", FileOf(store.LocalFilePath).GlobalDataPacksPath);
        Assert.Equal("/srv/packs", store.Current.GlobalDataPacksPath);
    }

    [Fact]
    public async Task Profiler_Lands_In_The_Roamable_File()
    {
        // the profiler is config that roamed inside the export record until the split;
        // the descriptor keeps the export metadata only
        var store = NewStore();
        await store.UpdateAsync(InstancePlacement.Roamable, roamable => roamable with { Profiler = "jprofiler" });

        Assert.Equal("jprofiler", FileOf(store.FilePath).Profiler);
        Assert.Equal("jprofiler", store.Current.Profiler);
    }

    [Fact]
    public async Task Descriptor_Keys_Land_In_InstanceJson_Only()
    {
        var settings = NewStore();
        await settings.UpdateAsync(InstancePlacement.Roamable, roamable => roamable with { GlobalDataPacksEnabled = true });

        var descriptor = await InstanceDescriptorStore.CreateAsync(_root, new InstanceEnvironment(null,
            TestValidation.Validation, NullLoggerFactory.Instance));
        await descriptor.UpdateAsync(current => current with
        {
            Identity = current.Identity with { Uuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Name = "Split" },
        });

        // the settings files carry none of the descriptor members, and instance.json
        // carries none of the config members
        var descriptorJson = await (_root / "instance.json").ReadAllTextAsync();
        var json = JsonSerializer.Deserialize(descriptorJson, StoreJsonContext.Default.InstanceDescriptorFile)!;
        Assert.Equal("Split", json.Identity.Name);
        Assert.DoesNotContain("\"launch\"", descriptorJson);
        Assert.True(FileOf(settings.FilePath).GlobalDataPacksEnabled);
    }

    [Fact]
    public async Task A_Write_Of_One_Placement_Does_Not_Rewrite_The_Other_File()
    {
        var store = NewStore();
        await store.UpdateAsync(InstancePlacement.Roamable, roamable => roamable with { QuitAfterGameStop = true });
        var roamableBytes = await store.FilePath.ReadAllBytesAsync();

        await store.UpdateAsync(InstancePlacement.Local, local => local with
        {
            Launch = local.Launch with { Memory = new InstanceMemoryConfig { MinMemAlloc = 512 } },
        });

        // the roamable file keeps its exact bytes — the raw layer's byte identity
        Assert.Equal(roamableBytes, await store.FilePath.ReadAllBytesAsync());
        Assert.Equal(512, FileOf(store.LocalFilePath).Launch.Memory.MinMemAlloc);
    }

    [Fact]
    public async Task The_First_Write_After_Construction_Leaves_An_Unchanged_File_Alone()
    {
        var store = NewStore();
        await store.UpdateAsync(InstancePlacement.Roamable, roamable => roamable with { QuitAfterGameStop = true });
        await store.UpdateAsync(InstancePlacement.Local, local => local with
        {
            Launch = local.Launch with { Memory = new InstanceMemoryConfig { MinMemAlloc = 512 } },
        });
        var written = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(store.FilePath.Value, written);
        File.SetLastWriteTimeUtc(store.LocalFilePath.Value, written);

        // the load of the constructor is the fingerprint: a payload the write leaves as it
        // is does not reach the disk — neither by a write that changes nothing, nor by a
        // write that touches the other placement only
        var reloaded = NewStore();
        await reloaded.UpdateAsync(InstancePlacement.Local, local => local);
        Assert.Equal(written, File.GetLastWriteTimeUtc(reloaded.FilePath.Value));
        Assert.Equal(written, File.GetLastWriteTimeUtc(reloaded.LocalFilePath.Value));

        await reloaded.UpdateAsync(InstancePlacement.Roamable, roamable => roamable with { QuitAfterGameStop = false });
        Assert.NotEqual(written, File.GetLastWriteTimeUtc(reloaded.FilePath.Value));
        Assert.Equal(written, File.GetLastWriteTimeUtc(reloaded.LocalFilePath.Value));
    }

    // ------------------------------------------------- the family is the unit of placement

    [Fact]
    public async Task Gate_Families_Sit_Whole_In_One_Settings_File()
    {
        // docs/reform/LAYERING.md section 1: the keys one gate covers land in one store;
        // a split family would derive its gate across two files and need two commits
        // to clear
        foreach (var gate in new[]
                 {
                     "OverrideMemory", "OverrideJavaLocation", "OverrideCommands", "OverrideWindow",
                     "OverrideConsole", "OverrideGameTime", "OverrideMiscellaneous",
                 })
        {
            var gateEntry = InstanceConfigKeys.Resolve(gate) ??
                            throw new InvalidOperationException($"gate '{gate}' unregistered");
            var family = InstanceConfigKeys.All.Where(e => e.GateKey == gateEntry.GateKey).ToArray();
            Assert.NotEmpty(family);
            Assert.All(family, e => Assert.Equal(gateEntry.Placement, e.Placement));
        }
    }

    [Fact]
    public async Task A_Local_Family_Clears_In_One_Local_Commit()
    {
        var store = NewStore();
        await store.UpdateAsync(InstancePlacement.Local, local => local with
        {
            Launch = local.Launch with
            {
                Java = local.Launch.Java with { JavaPath = "/usr/jdk", IgnoreJavaCompatibility = true },
                Memory = new InstanceMemoryConfig { MinMemAlloc = 512, MaxMemAlloc = 2048 },
                Commands = new InstanceCommandsConfig { PreLaunchCommand = "echo hi" },
            },
        });
        Assert.True(Variant.AsBool(InstanceConfigKeys.Resolve("OverrideJavaLocation")!.Get(
            FlintConfigFile.Default(), store.Current, InstanceDescriptorFile.Default())));

        // the gates write through the registry's own clear, one commit per family
        await store.UpdateAsync(InstancePlacement.Local, local =>
            InstanceConfigKeys.Resolve("OverrideJavaLocation")!.ApplySettings!(local, false));

        var cleared = FileOf(store.LocalFilePath);
        Assert.Null(cleared.Launch.Java.JavaPath);
        Assert.Equal(512, cleared.Launch.Memory.MinMemAlloc); // the untouched families stay
        Assert.Equal("echo hi", cleared.Launch.Commands.PreLaunchCommand);
    }

    // ------------------------------------------------------------- the load-time warning

    [Fact]
    public async Task A_Loaded_Rule_Breaking_Local_Payload_Warns_Naming_Both_Files()
    {
        // the rule runs over the fold of the two files, so the warning cannot single out
        // the file that carries the violation — it must not name the roamable one alone
        var sink = new TestLogSink();
        var factory = LoggerFactory.Create(builder => builder.AddProvider(sink));
        (_root / ".local").CreateDirectory();
        await (_root / ".local" / "settings.json").WriteAllTextAsync("""{"launch":{"memory":{"minMemAlloc":4}}}""");
        try
        {
            var store = await InstanceSettingsStore.CreateAsync(_root, new InstanceEnvironment(null,
                TestValidation.Validation, factory));

            // the violating value stays — loads keep, they never refuse
            Assert.Equal(4, store.Current.Launch.Memory.MinMemAlloc);

            var warning = Assert.Single(sink.Entries, entry =>
                entry.Level == LogLevel.Warning && entry.Category == typeof(InstanceSettingsStore).FullName!);
            Assert.Contains("launch.memory.minMemAlloc", warning.Message);
            Assert.Contains(store.LocalFilePath.Value, warning.Message);
        }
        finally
        {
            factory.Dispose();
        }
    }
}
