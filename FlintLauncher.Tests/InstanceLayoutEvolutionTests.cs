// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests for the instance half of the layout evolution at start (docs/reform/LAYERING.md
// section 8): a pre-layering instance directory (unversioned descriptor + config members)
// moves to the current layout — the config lands in the settings files by placement, the
// descriptor keeps its data and gains the version stamp, the game directory settles by a
// rename, the legacy state file stays in place — the version gate keeps a finished
// directory finished, an interrupted pass completes, and one failing directory never
// stops the walk.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.Migration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class InstanceLayoutEvolutionTests : IDisposable
{
    private readonly AbsolutePath _root =
        new(Path.Combine(Path.GetTempPath(), $"flint-instevolve-{Guid.NewGuid():N}"));

    private readonly AbsolutePath _instancesDir;

    public InstanceLayoutEvolutionTests()
    {
        _instancesDir = _root / "instances";
        _instancesDir.CreateDirectory();
    }

    public void Dispose()
    {
        try
        {
            _root.DeleteDirectoryRecursively();
        }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>The pre-layering instance.json: descriptor data and the config of section 3
    /// in one file, no format version — the shape the pre-split launcher wrote.</summary>
    private const string LegacyWholeJson = """
        {
            "identity": {"uuid": "0123456789abcdef0123456789abcdef", "name": "Legacy", "notes": "kept"},
            "launch": {
                "java": {"javaPath": "/legacy/jdk", "jvmArgs": "-Xss4m", "ignoreJavaCompatibility": true},
                "memory": {"minMemAlloc": 1024, "maxMemAlloc": 4096},
                "window": {"launchMaximized": true},
                "commands": {"preLaunchCommand": "echo legacy"}
            },
            "managed": {"isManagedPack": true, "name": "Legacy Pack"},
            "export": {"name": "Legacy Pack", "profiler": "jprofiler"},
            "misc": {
                "console": {"showConsole": true},
                "gameTime": {"recordGameTime": false},
                "closeAfterLaunch": true,
                "joinServerOnLaunch": true,
                "joinServerOnLaunchAddress": "127.0.0.1:25565",
                "globalDataPacksPath": "/srv/packs",
                "instanceType": "OneSix",
                "linkedInstances": ["sibling"]
            }
        }
        """;

    private static readonly string LegacyStateJson =
        """{"stateVersion":1,"lastLaunchTime":1700000000000,"lastTimePlayed":120,"totalTimePlayed":3600}""";

    private AbsolutePath Dir(string name) => _instancesDir / name;

    /// <summary>The full pre-layering fixture: the whole legacy instance.json, the runtime
    /// trio in the legacy state file, and the game directory under its old name.</summary>
    private void WriteFullFixture(AbsolutePath dir)
    {
        dir.CreateDirectory();
        (dir / "instance.json").WriteAllText(LegacyWholeJson);
        (dir / "instance-state.json").WriteAllText(LegacyStateJson);
        (dir / ".minecraft" / "saves").CreateDirectory();
        (dir / ".minecraft" / "options.txt").WriteAllText("keepMe=1");
    }

    private static T FileOf<T>(AbsolutePath path, JsonTypeInfo<T> typeInfo) where T : class =>
        JsonSerializer.Deserialize(path.ReadAllText(), typeInfo)
        ?? throw new InvalidOperationException($"'{path.Value}' did not parse");

    private static InstanceDescriptorFile DescriptorOf(AbsolutePath dir) =>
        FileOf(dir / "instance.json", StoreJsonContext.Default.InstanceDescriptorFile);

    // ----------------------------------------------------- the pre-layering fixture evolves

    [Fact]
    public void Evolve_Carries_A_PreLayering_Directory_To_The_Current_Layout()
    {
        var dir = Dir("evolved");
        WriteFullFixture(dir);

        var result = InstanceLayoutEvolution.Evolve([_instancesDir], TestInstanceEnvironment.Default());

        Assert.Equal(1, result.Converted);
        Assert.Equal(0, result.Failed);
        Assert.Empty(result.Rejected);

        // the roamable settings file carries the roamable placements (window, console,
        // game time, misc preferences, the profiler that rode the legacy export record)
        var roamable = FileOf(dir / "settings.json", StoreJsonContext.Default.InstanceSettingsFile);
        Assert.True(roamable.Launch.Window.LaunchMaximized);
        Assert.True(roamable.Console.ShowConsole);
        Assert.False(roamable.GameTime.RecordGameTime);
        Assert.True(roamable.CloseAfterLaunch);
        Assert.True(roamable.JoinServerOnLaunch);
        Assert.Equal("127.0.0.1:25565", roamable.JoinServerOnLaunchAddress);
        Assert.Equal("jprofiler", roamable.Profiler);

        // the machine-bound file carries the local placements (java, memory, commands, the
        // pack path)
        var local = FileOf(dir / ".local" / "settings.json", StoreJsonContext.Default.InstanceSettingsFile);
        Assert.Equal("/legacy/jdk", local.Launch.Java.JavaPath);
        Assert.Equal("-Xss4m", local.Launch.Java.JvmArgs);
        Assert.True(local.Launch.Java.IgnoreJavaCompatibility);
        Assert.Equal(1024, local.Launch.Memory.MinMemAlloc);
        Assert.Equal(4096, local.Launch.Memory.MaxMemAlloc);
        Assert.Equal("echo legacy", local.Launch.Commands.PreLaunchCommand);
        Assert.Equal("/srv/packs", local.GlobalDataPacksPath);

        // the trio absorbed the legacy state file, which stays in place (read-and-migrate
        // keeps its leftovers)
        Assert.Equal(3600, FileOf(dir / "playtime.json", StoreJsonContext.Default.InstancePlaytimeFile).TotalTimePlayed);
        Assert.True((dir / "instance-state.json").ExistsFile());
        Assert.Equal(LegacyStateJson, (dir / "instance-state.json").ReadAllText());

        // the game directory settled by a rename, content and all
        Assert.False((dir / ".minecraft").ExistsDirectory());
        Assert.Equal("keepMe=1", (dir / "minecraft" / "options.txt").ReadAllText());

        // the descriptor keeps its data and carries the version stamp — the config members
        // are gone from the bytes, and the misc-carried type and links moved to the root
        var json = (dir / "instance.json").ReadAllText();
        Assert.DoesNotContain("\"launch\"", json);
        Assert.DoesNotContain("\"misc\"", json);
        var descriptor = DescriptorOf(dir);
        Assert.Equal(InstanceDescriptorFile.CurrentVersion, descriptor.FormatVersion);
        Assert.Equal("Legacy", descriptor.Identity.Name);
        Assert.Equal("0123456789abcdef0123456789abcdef", descriptor.Identity.Uuid);
        Assert.Equal("kept", descriptor.Identity.Notes);
        Assert.True(descriptor.Managed.IsManagedPack);
        Assert.Equal("Legacy Pack", descriptor.Export.Name);
        Assert.Equal("OneSix", descriptor.InstanceType);
        Assert.Equal(["sibling"], descriptor.LinkedInstances);

        // the profiler the legacy export record carried left for the settings file
        Assert.DoesNotContain("\"profiler\"", json);
    }

    [Fact]
    public void Evolve_Keeps_A_Duplicated_GameRoot_And_Reports_It()
    {
        var dir = Dir("both");
        dir.CreateDirectory();
        (dir / "instance.json").WriteAllText(
            """{"identity":{"name":"Both"},"misc":{"instanceType":"OneSix"}}""");
        (dir / ".minecraft").CreateDirectory();
        (dir / ".minecraft" / "dot.txt").WriteAllText("dot");
        (dir / "minecraft").CreateDirectory();
        (dir / "minecraft" / "plain.txt").WriteAllText("plain");

        var sink = new TestLogSink();
        var factory = LoggerFactory.Create(builder => builder.AddProvider(sink));
        try
        {
            Assert.True(InstanceLayoutEvolution.EvolveOne(dir, new InstanceEnvironment(null,
                TestValidation.Validation, factory)));

            // minecraft/ is already the game directory: nothing moves, the .minecraft copy
            // stays, and the duplication is reported
            Assert.True((dir / ".minecraft" / "dot.txt").ExistsFile());
            Assert.True((dir / "minecraft" / "plain.txt").ExistsFile());
            Assert.True(sink.Has(LogLevel.Warning, typeof(LegacyInstanceConversion).FullName!, "minecraft"),
                "the duplicated game directory must be reported");
            Assert.Equal(InstanceDescriptorFile.CurrentVersion, DescriptorOf(dir).FormatVersion);
        }
        finally
        {
            factory.Dispose();
        }
    }

    // -------------------------------------------------------------- re-runnability

    [Fact]
    public void Evolve_Is_A_Noop_Once_The_Version_Gate_Closed_The_Directory()
    {
        var dir = Dir("evolved");
        WriteFullFixture(dir);
        Assert.Equal(1, InstanceLayoutEvolution.Evolve([_instancesDir], TestInstanceEnvironment.Default()).Converted);
        var descriptorBytes = (dir / "instance.json").ReadAllBytes();
        var roamableBytes = (dir / "settings.json").ReadAllBytes();

        // the version gate: a second pass finds nothing pending and rewrites nothing
        var second = InstanceLayoutEvolution.Evolve([_instancesDir], TestInstanceEnvironment.Default());
        Assert.Equal(0, second.Converted);
        Assert.Equal(0, second.Failed);
        Assert.Equal(descriptorBytes, (dir / "instance.json").ReadAllBytes());
        Assert.Equal(roamableBytes, (dir / "settings.json").ReadAllBytes());
    }

    [Fact]
    public void Evolve_Completes_An_Interrupted_Pass_And_Never_Replaces_A_Set_Value()
    {
        // the shape of a first pass that died between the settings commit and the stamp:
        // the settings files carry their share (a value the legacy file also sets, at a
        // DIFFERENT value — the file's own choice), the descriptor is unversioned and the
        // game directory is still under its old name
        var dir = Dir("interrupted");
        dir.CreateDirectory();
        (dir / ".local").CreateDirectory();
        (dir / ".local" / "settings.json").WriteAllText(
            """{"launch":{"memory":{"maxMemAlloc":2048}}}""");
        (dir / "instance.json").WriteAllText(LegacyWholeJson);
        (dir / ".minecraft").CreateDirectory();

        Assert.Equal(1, InstanceLayoutEvolution.Evolve([_instancesDir], TestInstanceEnvironment.Default()).Converted);

        // the stamp and the rename completed what the first run left, and the file's own
        // maximum survived the legacy copy beside it
        Assert.Equal(InstanceDescriptorFile.CurrentVersion, DescriptorOf(dir).FormatVersion);
        Assert.False((dir / ".minecraft").ExistsDirectory());
        var local = FileOf(dir / ".local" / "settings.json", StoreJsonContext.Default.InstanceSettingsFile);
        Assert.Equal(2048, local.Launch.Memory.MaxMemAlloc);
        Assert.Equal(1024, local.Launch.Memory.MinMemAlloc);
    }

    // ------------------------------------------------------------ the all-unset candidate

    [Fact]
    public void Evolve_An_AllUnset_Config_Directory_Only_Renames_And_Stamps()
    {
        // docs/reform/LAYERING.md section 8: a fresh instance has no settings.json until
        // its first write — an evolved directory whose legacy file carries no config member
        // must not gain empty ones (and no playtime.json without a legacy state file)
        var dir = Dir("bare");
        dir.CreateDirectory();
        (dir / "instance.json").WriteAllText(
            """{"identity":{"uuid":"0123456789abcdef0123456789abcdef","name":"Bare"},"misc":{"instanceType":"OneSix"}}""");
        (dir / ".minecraft").CreateDirectory();

        var result = InstanceLayoutEvolution.Evolve([_instancesDir], TestInstanceEnvironment.Default());

        Assert.Equal(1, result.Converted);
        Assert.False((dir / "settings.json").ExistsFile());
        Assert.False((dir / ".local" / "settings.json").ExistsFile());
        Assert.False((dir / "playtime.json").ExistsFile());
        Assert.Equal(InstanceDescriptorFile.CurrentVersion, DescriptorOf(dir).FormatVersion);
        Assert.False((dir / ".minecraft").ExistsDirectory());
    }

    // --------------------------------------------------- the never-replace and rule halves

    [Fact]
    public void Evolve_Never_Replaces_A_Value_The_Settings_File_Already_Carries()
    {
        // a pre-layering directory can already carry settings files: a write (a rename
        // before the start evolution ran) landed one placement while the legacy config
        // members were still uncarried — the file's own value keeps its place, the legacy
        // copy only fills what the files lack
        var dir = Dir("both-set");
        dir.CreateDirectory();
        (dir / "settings.json").WriteAllText("""{"profiler":"myprofiler"}""");
        (dir / "instance.json").WriteAllText(LegacyWholeJson);

        Assert.Equal(1, InstanceLayoutEvolution.Evolve([_instancesDir], TestInstanceEnvironment.Default()).Converted);

        var roamable = FileOf(dir / "settings.json", StoreJsonContext.Default.InstanceSettingsFile);
        Assert.Equal("myprofiler", roamable.Profiler); // the file's own value kept its place
        Assert.True(roamable.CloseAfterLaunch); // the legacy copy filled the unset member
    }

    [Fact]
    public void Evolve_Prunes_A_Value_The_Rules_Refuse_Reports_It_And_Lands_The_Rest()
    {
        // the legacy minimum breaks the memory pair against the rest; the value is not
        // carried over and is reported (docs/VALIDATION.md section 6), the rest of the
        // family lands
        var dir = Dir("refused");
        dir.CreateDirectory();
        (dir / "instance.json").WriteAllText(
            """{"identity":{"name":"Refused"},"launch":{"memory":{"minMemAlloc":6144,"maxMemAlloc":4096}},"misc":{"instanceType":"OneSix"}}""");

        var result = InstanceLayoutEvolution.Evolve([_instancesDir], TestInstanceEnvironment.Default());

        Assert.Equal(1, result.Converted);
        var refusal = Assert.Single(result.Rejected);
        Assert.Equal("MinMemAlloc", refusal.Key);
        Assert.Equal(dir.Value, refusal.Source);
        var local = FileOf(dir / ".local" / "settings.json", StoreJsonContext.Default.InstanceSettingsFile);
        Assert.Equal(4096, local.Launch.Memory.MaxMemAlloc);
        Assert.Null(local.Launch.Memory.MinMemAlloc);
        Assert.Equal(InstanceDescriptorFile.CurrentVersion, DescriptorOf(dir).FormatVersion);
    }

    // --------------------------------------------------------------- the source of truth

    [Fact]
    public void Evolve_Reads_The_Preserved_Source_When_A_Write_Got_There_First()
    {
        // an ordinary descriptor write over a pre-layering file preserves the source beside
        // itself — the live file is the slim shape then, and the evolution reads the copy
        var dir = Dir("evidence");
        dir.CreateDirectory();
        (dir / "instance.json").WriteAllText(LegacyWholeJson);

        var store = new InstanceDescriptorStore(dir,
            new InstanceEnvironment(null, TestValidation.Validation, NullLoggerFactory.Instance));
        store.Update(current => current with { Identity = current.Identity with { Name = "Renamed" } });
        Assert.True(store.PreLayeringSourcePath.ExistsFile());
        Assert.DoesNotContain("\"launch\"", (dir / "instance.json").ReadAllText());

        Assert.Equal(1, InstanceLayoutEvolution.Evolve([_instancesDir], TestInstanceEnvironment.Default()).Converted);

        // the config members came from the preserved source, and the live identity write
        // (newer than the source) survived
        Assert.Equal("jprofiler",
            FileOf(dir / "settings.json", StoreJsonContext.Default.InstanceSettingsFile).Profiler);
        Assert.Equal("Renamed", DescriptorOf(dir).Identity.Name);
        Assert.Equal(InstanceDescriptorFile.CurrentVersion, DescriptorOf(dir).FormatVersion);
    }

    // ------------------------------------------------------------------- the pending view

    [Fact]
    public void EnumeratePending_Takes_Only_Unversioned_Descriptors_And_Tolerates_Legacy_Members()
    {
        // the pre-layering file's launch/misc members are not the slim descriptor's — the
        // read must skip them and still see the missing version stamp
        var legacy = Dir("legacy");
        legacy.CreateDirectory();
        (legacy / "instance.json").WriteAllText(LegacyWholeJson);

        // a descriptor at the current shape, a cfg-only directory (the conversion's
        // material), a corrupt file and a bare directory are not pending
        var current = Dir("current");
        current.CreateDirectory();
        (current / "instance.json").WriteAllText(
            """{"formatVersion":1,"identity":{"name":"Current"},"launch":{"memory":{"maxMemAlloc":2048}}}""");
        var cfgOnly = Dir("cfg-only");
        cfgOnly.CreateDirectory();
        (cfgOnly / "instance.cfg").WriteAllText("[General]\nname=Cfg\n");
        var corrupt = Dir("corrupt");
        corrupt.CreateDirectory();
        (corrupt / "instance.json").WriteAllText("{ not json");
        Dir("bare").CreateDirectory();

        var pending = InstanceLayoutEvolution.EnumeratePending([_instancesDir]);
        Assert.Equal("legacy", Assert.Single(pending).FileName);
    }

    // --------------------------------------------------------- the per-directory isolation

    [Fact]
    public void Evolve_Isolates_A_Failing_Directory_And_The_Walk_Continues()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // posix chmod-based negative case
        }

        var bad = Dir("bad");
        WriteFullFixture(bad);
        var goodOne = Dir("good-one");
        WriteFullFixture(goodOne);
        var goodTwo = Dir("good-two");
        goodTwo.CreateDirectory();
        (goodTwo / "instance.json").WriteAllText(LegacyWholeJson);

        var unixMode = File.GetUnixFileMode(bad.Value);
        File.SetUnixFileMode(bad.Value, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // one unwritable directory: its settings commit throws, the walk counts it and
            // continues — the call returns (a start is never blocked) and the healthy
            // directories evolve whole
            var result = InstanceLayoutEvolution.Evolve([_instancesDir], TestInstanceEnvironment.Default());

            Assert.Equal(2, result.Converted);
            Assert.Equal(1, result.Failed);
            Assert.Equal(InstanceDescriptorFile.CurrentVersion, DescriptorOf(goodOne).FormatVersion);
            Assert.True((goodOne / "minecraft" / "options.txt").ExistsFile());
            Assert.Equal(InstanceDescriptorFile.CurrentVersion, DescriptorOf(goodTwo).FormatVersion);

            // the failing directory stays pending (unversioned, unrenamed) and the next
            // start retries it whole
            File.SetUnixFileMode(bad.Value, unixMode);
            var retry = InstanceLayoutEvolution.Evolve([_instancesDir], TestInstanceEnvironment.Default());
            Assert.Equal(1, retry.Converted);
            Assert.Equal(0, retry.Failed);
            Assert.Equal(InstanceDescriptorFile.CurrentVersion, DescriptorOf(bad).FormatVersion);
            Assert.True((bad / "minecraft" / "options.txt").ExistsFile());
        }
        finally
        {
            File.SetUnixFileMode(bad.Value, unixMode);
        }
    }
}
