// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests for the BaseInstance/MinecraftInstance ports over the typed layer stack:
// instance.json (the descriptor), settings.json / .local/settings.json and playtime.json
// (the runtime time trio) — everything synthetic (temp dirs). A Prism-format instance.cfg
// is conversion material only: the fixtures that need one run the conversion pass.

using System.Text.Json;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.Migration;
using FlintLauncher.Core.Settings;
using Microsoft.Extensions.Logging;
using TruePath;
using Xunit;

namespace FlintLauncher.Tests;

public class InstanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"flint-inst-{Guid.NewGuid():N}");
    private readonly TestGlobalSettings _global = new();
    private readonly string _cfgPath;

    public InstanceTests()
    {
        Directory.CreateDirectory(_root);
        _cfgPath = Path.Combine(_root, "instance.cfg");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private string JsonPath => Path.Combine(_root, "instance.json");
    private string PlaytimePath => Path.Combine(_root, "playtime.json");

    private InstanceJsonSettingsObject Settings() =>
        // the fixture's synchronous gateway: the files are read when the adapter is returned
        InstanceJsonSettingsObject.CreateAsync(new AbsolutePath(_root), TestInstanceEnvironment.Default(_global.Store))
            .GetAwaiter().GetResult();

    private async Task<MinecraftInstance> CreateInstanceAsync() =>
        await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));

    /// <summary>An instance the way its owner gets it: settings read, uuid in place.</summary>
    private static async Task<TInstance> InitializeAsync<TInstance>(TInstance instance) where TInstance : BaseInstance
    {
        await instance.InitializeAsync();
        return instance;
    }

    [Fact]
    public async Task Defaults_MatchUpstream()
    {
        var instance = await CreateInstanceAsync();
        Assert.Equal("Unnamed Instance", instance.Name());
        Assert.Equal("default", instance.IconKey());
        Assert.Equal("", instance.Notes());
        // uuid: QUuid::Id128 form = 32 hex digits
        Assert.Equal(32, instance.Uuid!.Length);
        Assert.True(instance.Uuid.All(char.IsAsciiHexDigit));
        Assert.Equal(Path.GetFileName(_root), instance.Id());
    }

    [Fact]
    public async Task Identity_PersistsToInstanceJson()
    {
        var instance = await CreateInstanceAsync();
        await instance.SetNameAsync("My Test");
        await instance.SetIconKeyAsync("custom-icon");
        await instance.SetNotesAsync("some notes\nwith a newline");

        // the write landed in instance.json (the INI write path is gone)
        Assert.True(File.Exists(JsonPath));
        Assert.False(File.Exists(_cfgPath)); // nothing ever wrote an instance.cfg
        Assert.Contains("My Test", await File.ReadAllTextAsync(JsonPath));

        var reloaded = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.Equal("My Test", reloaded.Name());
        Assert.Equal("custom-icon", reloaded.IconKey());
        Assert.Equal("some notes\nwith a newline", reloaded.Notes());
    }

    [Fact]
    public async Task InstanceType_DefaultsToOneSix()
    {
        var instance = await CreateInstanceAsync();
        // loadSpecificSettings runs lazily through Settings(); the record default IS OneSix
        // — nothing force-writes the type anymore (a non-OneSix type never constructs a
        // MinecraftInstance; InstanceList yields NullInstance instead)
        _ = instance.Settings;
        Assert.Equal("OneSix", instance.InstanceType());
        // the only thing a fresh construction persists is the generated uuid identity —
        // no InstanceType write, no INI
        Assert.DoesNotContain("InstanceType", await File.ReadAllTextAsync(JsonPath));
        Assert.False(File.Exists(_cfgPath));
    }

    [Fact]
    public async Task CommandOverrides_ResolveThroughTheFold()
    {
        await _global.StubSetAsync("PreLaunchCommand", "echo global");
        var instance = await CreateInstanceAsync();

        // instance layer unset -> the user layer's value (the fold)
        Assert.Equal("echo global", instance.GetPreLaunchCommand());

        // instance-layer write -> the override (the gate DEGENERATED to member-set:
        // there is no separate OverrideCommands write; the derived gate reads true)
        await instance.Settings.SetAsync("PreLaunchCommand", "echo local");
        Assert.Equal("echo local", instance.GetPreLaunchCommand());
        Assert.True(Variant.AsBool(instance.Settings.Get("OverrideCommands")));

        // persisted to instance.json and reloaded
        var reloaded = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.Equal("echo local", reloaded.GetPreLaunchCommand());

        // reset -> member null -> inherits the user layer again
        await reloaded.Settings.ResetAsync("PreLaunchCommand");
        Assert.Equal("echo global", reloaded.GetPreLaunchCommand());
        Assert.False(Variant.AsBool(reloaded.Settings.Get("OverrideCommands")));
    }

    [Fact]
    public async Task MemoryOverride_InstanceLayerWrite()
    {
        var instance = await CreateInstanceAsync();
        // unset -> the user layer's seeded value
        Assert.Equal(4096, Variant.AsInt(instance.Settings.Get("MaxMemAlloc")));
        Assert.False(Variant.AsBool(instance.Settings.Get("OverrideMemory")));

        await instance.Settings.SetAsync("MaxMemAlloc", 8192);
        Assert.Equal(8192, Variant.AsInt(instance.Settings.Get("MaxMemAlloc")));
        // the derived gate: a set family member IS the override
        Assert.True(Variant.AsBool(instance.Settings.Get("OverrideMemory")));
        // the override persists in the settings file of its placement (memory is local)
        Assert.Contains("8192", await File.ReadAllTextAsync(Path.Combine(_root, ".local", "settings.json")));

        // gate-write false clears the family back to inheritance
        await instance.Settings.SetAsync("OverrideMemory", false);
        Assert.Equal(4096, Variant.AsInt(instance.Settings.Get("MaxMemAlloc")));
        Assert.False(Variant.AsBool(instance.Settings.Get("OverrideMemory")));
    }

    [Fact]
    public async Task Registered_Shortcuts_Accumulate_Over_The_Stored_List()
    {
        var instance = await CreateInstanceAsync();
        var first = Path.Combine(_root, "first.txt");
        var second = Path.Combine(_root, "second.txt");
        await File.WriteAllTextAsync(first, "1");
        await File.WriteAllTextAsync(second, "2");

        // the stored list is read back whatever form the setting holds it in, so the second
        // registration adds to it instead of replacing it
        await instance.RegisterShortcutAsync(new ShortcutData("First", first));
        await instance.RegisterShortcutAsync(new ShortcutData("Second", second));

        Assert.Equal(["First", "Second"], instance.Shortcuts().Select(static shortcut => shortcut.Name));
        Assert.Equal(["First", "Second"],
            (await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)))).Shortcuts()
                .Select(static shortcut => shortcut.Name));

        // the list handed out is a copy: the stored list is not mutated through it
        instance.Shortcuts().Clear();
        Assert.Equal(2, instance.Shortcuts().Count);
    }

    [Fact]
    public async Task The_Custom_Environment_Reaches_The_Launch_Environment()
    {
        await _global.StubSetAsync("Env", """{"FROM_USER_LAYER":"global"}""");
        var instance = await CreateInstanceAsync();

        // the user layer's map reaches the environment, and the instance's own map replaces it
        Assert.Equal("global", instance.CreateEnvironment()["FROM_USER_LAYER"]);
        await instance.Settings.SetAsync("Env", """{"FROM_INSTANCE":"local"}""");
        var environment = instance.CreateEnvironment();
        Assert.False(environment.ContainsKey("FROM_USER_LAYER"));
        Assert.Equal("local", environment["FROM_INSTANCE"]);
    }

    [Fact]
    public async Task GameRoot_Is_Minecraft_And_Stays_On_The_Game_Until_The_Old_Directory_Moves()
    {
        var instance = await CreateInstanceAsync();
        // nothing exists yet -> minecraft/ is where the game goes
        Assert.Equal(FileSystemPathCombine(_root, "minecraft"), instance.GameRoot.Value);

        // an old .minecraft/ whose move did not land still carries the game: the launcher
        // resolves one name (docs/reform/LAYERING.md section 1), and until the move lands
        // the game root stays on the game rather than on a vacant minecraft/
        Directory.CreateDirectory(Path.Combine(_root, ".minecraft"));
        await File.WriteAllTextAsync(Path.Combine(_root, ".minecraft", "options.txt"), "keepMe=1");
        Assert.Equal(FileSystemPathCombine(_root, ".minecraft"), instance.GameRoot.Value);

        // a minecraft/ that is an empty shell is vacant too: it does not take the game away
        Directory.CreateDirectory(Path.Combine(_root, "minecraft"));
        Assert.Equal(FileSystemPathCombine(_root, ".minecraft"), instance.GameRoot.Value);

        // a minecraft/ that holds anything is the game directory, an old copy notwithstanding
        await File.WriteAllTextAsync(Path.Combine(_root, "minecraft", "options.txt"), "fresh=1");
        Assert.Equal(FileSystemPathCombine(_root, "minecraft"), instance.GameRoot.Value);

        // the layout entries move the old directory — anchored here on the evolution, over
        // an empty shell: the shell gives way, the game content lands under the one name,
        // and the resolution follows. The constructed descriptor is already at the current
        // version; restore the pre-layering shape the anchor evolves from
        File.Delete(Path.Combine(_root, "minecraft", "options.txt"));
        await File.WriteAllTextAsync(JsonPath, """{"identity":{"name":"Anchor"},"misc":{"instanceType":"OneSix"}}""");
        Assert.True(await InstanceLayoutEvolution.EvolveOneAsync(new AbsolutePath(_root), TestInstanceEnvironment.Default()));

        Assert.False(Directory.Exists(Path.Combine(_root, ".minecraft")));
        Assert.Equal("keepMe=1", await File.ReadAllTextAsync(Path.Combine(_root, "minecraft", "options.txt")));
        Assert.Equal(FileSystemPathCombine(_root, "minecraft"), instance.GameRoot.Value);
    }

    [Fact]
    public async Task PathAccessors_MatchUpstreamComposition()
    {
        var instance = await CreateInstanceAsync();
        var gameRoot = instance.GameRoot;

        Assert.Equal(FileSystemPathCombine(gameRoot.Value, "mods"), instance.ModsRoot.Value);
        Assert.Equal(FileSystemPathCombine(gameRoot.Value, "coremods"), instance.CoreModsDir.Value);
        Assert.Equal(FileSystemPathCombine(gameRoot.Value, "resourcepacks"), instance.ResourcePacksDir.Value);
        Assert.Equal(FileSystemPathCombine(gameRoot.Value, "shaderpacks"), instance.ShaderPacksDir.Value);
        Assert.Equal(FileSystemPathCombine(gameRoot.Value, "bin"), instance.BinRoot().Value);
        // these live under the instance root, not gameRoot
        Assert.Equal(FileSystemPathCombine(_root, "jarmods"), instance.JarModsDir.Value);
        Assert.Equal(FileSystemPathCombine(FileSystemPathCombine(_root, ".local"), "natives"),
            instance.GetNativePath().Value);
        Assert.Equal(FileSystemPathCombine(_root, "libraries"), instance.GetLocalLibraryPath().Value);
    }

    [Fact]
    public async Task PackProfile_WiresUpComponents()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_root, "mmc-pack.json"),
            """
            {
                "formatVersion": 1,
                "components": [
                    {
                        "important": true,
                        "uid": "net.minecraft",
                        "version": "1.20.1"
                    },
                    {
                        "uid": "org.quiltmc.foo",
                        "version": "1.0.0"
                    }
                ]
            }
            """);

        var instance = await CreateInstanceAsync();
        var profile = instance.GetPackProfile();
        profile.Load();

        var uids = profile.Components.Select(c => c.Uid).ToList();
        Assert.Contains("net.minecraft", uids);
        Assert.Contains("org.quiltmc.foo", uids);
    }

    [Fact]
    public async Task Playtime_AccumulatesIntoPlaytimeFile()
    {
        var instance = await CreateInstanceAsync();
        Assert.Equal(0, instance.TotalTimePlayed());
        // construction persisted the fresh identity (uuid) — which converts the whole
        // instance, trio side included (zeros)

        await instance.SetMinecraftRunningAsync(true);
        Assert.Equal(0, instance.TotalTimePlayed()); // reset base while running
        Assert.True(instance.LastLaunch() > 0);
        Assert.True(File.Exists(PlaytimePath)); // the launch stamped playtime.json

        await instance.SetMinecraftRunningAsync(false);
        // ~0 seconds elapsed, but the playtime file must carry the bookkeeping
        Assert.True(instance.TotalTimePlayed() >= 0);
        Assert.True(Variant.AsLong(instance.Settings.Get("lastTimePlayed")) >= 0);

        // the trio survives a reload (playtime.json, not instance.json)
        var reloaded = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.Equal(instance.TotalTimePlayed(), reloaded.TotalTimePlayed());
        Assert.Equal(instance.LastLaunch(), reloaded.LastLaunch());
    }

    [Fact]
    public async Task Playtime_SkippedWhenRecordingDisabled()
    {
        await _global.StubSetAsync("RecordGameTime", false);
        var instance = await CreateInstanceAsync();
        await instance.SetMinecraftRunningAsync(true);
        await instance.SetMinecraftRunningAsync(false);
        // RecordGameTime=false: no bookkeeping at all (upstream returns early) — the playtime
        // file (materialized by the identity write) still carries zeros
        Assert.Equal(0, instance.LastLaunch());
        Assert.Equal(0, instance.TotalTimePlayed());
        Assert.Equal(0, Variant.AsLong(instance.Settings.Get("lastTimePlayed")));
    }

    [Fact]
    public async Task ManagedPack_SettersAndAutomaticJavaReset()
    {
        var instance = await CreateInstanceAsync();
        await instance.Settings.SetAsync("AutomaticJava", true);
        // the gate is the member — an explicit JavaPath at the instance layer
        await instance.Settings.SetAsync("JavaPath", "/opt/pinned-jdk");
        Assert.True(Variant.AsBool(instance.Settings.Get("OverrideJavaLocation")));
        await _global.StubSetAsync("AutomaticJavaSwitch", true);

        await instance.SetManagedPackAsync("modrinth", "id1", "Pack", "vid", "1.0.0");

        Assert.True(instance.IsManagedPack());
        Assert.Equal("modrinth", instance.GetManagedPackType());
        Assert.Equal("id1", instance.GetManagedPackId());
        // managed-pack adoption cleared the instance java-location family: JavaPath resolves
        // through the fold to the user layer again
        Assert.False(Variant.AsBool(instance.Settings.Get("OverrideJavaLocation")));
        Assert.Equal("java", Variant.AsString(instance.Settings.Get("JavaPath")));
    }

    [Fact]
    public async Task Legacy_Cfg_Converts_Eagerly_The_Cfg_Stays_Unwritten()
    {
        // a Prism-format instance directory (instance.cfg, no instance.json)
        File.WriteAllLines(_cfgPath,
        [
            "[General]",
            "ConfigVersion=1.3",
            "name=Prism Inst",
            "iconKey=grass",
            "uuid=0123456789abcdef0123456789abcdef",
            "InstanceType=OneSix",
            "OverrideMemory=true",
            "MaxMemAlloc=2048",
            "lastLaunchTime=1700000000000",
            "totalTimePlayed=3600",
            "lastTimePlayed=120",
        ]);

        // the migration pass materializes BOTH halves before the store reads anything (the
        // trio's seed lands in playtime.json, the gate-folded payload in instance.json —
        // stamped at the current descriptor version, its write created the file)
        await TestLegacyConversion.ConvertOneAsync(new AbsolutePath(_root));
        Assert.True(File.Exists(JsonPath));
        Assert.True(File.Exists(PlaytimePath));
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(JsonPath)))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("formatVersion").GetInt32());
        }

        var instance = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        // reads come from the converted layer (gate honored: gate=true keeps the value)
        Assert.Equal("Prism Inst", instance.Name());
        Assert.Equal("grass", instance.IconKey());
        Assert.Equal("0123456789abcdef0123456789abcdef", instance.Uuid);
        Assert.Equal(2048, Variant.AsInt(instance.Settings.Get("MaxMemAlloc")));
        Assert.True(Variant.AsBool(instance.Settings.Get("OverrideMemory")));
        Assert.Equal(1700000000000, instance.LastLaunch());
        Assert.Equal(3600, instance.TotalTimePlayed());
        // the cfg is never rewritten or deleted (read-compat), but instance.json wins
        Assert.Contains("name=Prism Inst", await File.ReadAllTextAsync(_cfgPath));

        await instance.SetNotesAsync("converted");
        Assert.Contains("converted", await File.ReadAllTextAsync(JsonPath));
        var reloaded = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.Equal("converted", reloaded.Notes());
        Assert.Equal("0123456789abcdef0123456789abcdef", reloaded.Uuid);
        Assert.Equal(2048, Variant.AsInt(reloaded.Settings.Get("MaxMemAlloc")));
        Assert.Equal(3600, reloaded.TotalTimePlayed());
    }

    [Fact]
    public async Task Conversion_TrioSeed_Takes_Legacy_Values_Only_Until_Playtime_Exists()
    {
        // a pass interrupted after the trio's seed left playtime.json behind but no
        // instance.json — the directory is still pending, so the retry runs the seed step
        // again against a cfg whose trio values differ. Re-runnability (§8): the legacy
        // value never replaces a value that is set, so the earlier seed survives and only
        // the config half completes.
        File.WriteAllLines(_cfgPath,
        [
            "[General]",
            "name=Retry Inst",
            "uuid=0123456789abcdef0123456789abcdef",
            "InstanceType=OneSix",
            "totalTimePlayed=3600",
        ]);
        await File.WriteAllTextAsync(PlaytimePath,
            """{"stateVersion":1,"lastLaunchTime":1700000000000,"lastTimePlayed":120,"totalTimePlayed":99}""");

        Assert.True(await TestLegacyConversion.ConvertOneAsync(new AbsolutePath(_root)));
        Assert.True(File.Exists(JsonPath)); // the interrupted config half completed

        var instance = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.Equal("Retry Inst", instance.Name());
        Assert.Equal(99, instance.TotalTimePlayed()); // the first seed, not the cfg's 3600
        Assert.Equal(1700000000000, instance.LastLaunch());
        Assert.Equal(120, Variant.AsLong(instance.Settings.Get("lastTimePlayed")));

        // fully converted: a further pass is a no-op
        Assert.False(await TestLegacyConversion.ConvertOneAsync(new AbsolutePath(_root)));
    }

    [Fact]
    public async Task PrismFormat_GateFalse_DropsIntoInheritance()
    {
        // gate=false values are treated as unset on import — the user layer's value wins
        File.WriteAllLines(_cfgPath,
        [
            "[General]",
            "name=Gate Inst",
            "OverrideMemory=false",
            "MaxMemAlloc=2048",
        ]);

        await TestLegacyConversion.ConvertOneAsync(new AbsolutePath(_root));
        var instance = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.False(Variant.AsBool(instance.Settings.Get("OverrideMemory")));
        Assert.Equal(4096, Variant.AsInt(instance.Settings.Get("MaxMemAlloc"))); // user layer
    }

    [Fact]
    public async Task PrismFormat_HandEditedGate_QtTruthyForms_KeepTheInstanceValue()
    {
        // QVariant(QString).toBool() reads every string but ""/"0"/"false" as true, so a
        // hand-edited "True" gate must import like Qt's own read did. Under the strict
        // "true"/"1" match the gate read false and the instance value folded away to the
        // user layer (4096) — the override silently vanished on every load.
        File.WriteAllLines(_cfgPath,
        [
            "[General]",
            "name=Case Gate",
            "OverrideMemory=True",
            "MaxMemAlloc=2048",
        ]);

        await TestLegacyConversion.ConvertOneAsync(new AbsolutePath(_root));
        var instance = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.True(Variant.AsBool(instance.Settings.Get("OverrideMemory")));
        Assert.Equal(2048, Variant.AsInt(instance.Settings.Get("MaxMemAlloc"))); // kept, not the user layer's 4096
    }

    [Fact]
    public async Task PrismFormat_QSettingsKeyOrder_ValuesBeforeGates_StillImport()
    {
        // QSettings writes instance.cfg keys in ORDINAL order, so the member keys (JavaPath,
        // JvmArgs, LowMemWarning, MaxMemAlloc, MinMemAlloc) all precede their Override* gate
        // keys. The gate must be decided by the Override* keys only — a member value like
        // "8192" (AsBool=false) must never disable its own family.
        File.WriteAllLines(_cfgPath,
        [
            "[General]",
            "name=Ordered Inst",
            "JavaPath=/opt/jdk-21/bin/java",
            "JvmArgs=-Xss1m",
            "LowMemWarning=false",
            "MaxMemAlloc=8192",
            "MinMemAlloc=1024",
            "OverrideJavaArgs=true",
            "OverrideJavaLocation=true",
            "OverrideMemory=true",
        ]);

        await TestLegacyConversion.ConvertOneAsync(new AbsolutePath(_root));
        var instance = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.Equal("/opt/jdk-21/bin/java", Variant.AsString(instance.Settings.Get("JavaPath")));
        Assert.Equal("-Xss1m", Variant.AsString(instance.Settings.Get("JvmArgs")));
        Assert.Equal(8192, Variant.AsInt(instance.Settings.Get("MaxMemAlloc")));
        Assert.Equal(1024, Variant.AsInt(instance.Settings.Get("MinMemAlloc")));
        Assert.False(Variant.AsBool(instance.Settings.Get("LowMemWarning")));
        Assert.True(Variant.AsBool(instance.Settings.Get("OverrideMemory")));
        Assert.True(Variant.AsBool(instance.Settings.Get("OverrideJavaLocation")));
        Assert.True(Variant.AsBool(instance.Settings.Get("OverrideJavaArgs")));
    }

    [Fact]
    public async Task PrismFormat_ValueKeyCannotPolluteAnExplicitFalseGate()
    {
        // the reverse direction: a member key must never flip a gate the cfg set to false —
        // a Prism instance that explicitly does NOT override memory must not load as one
        File.WriteAllLines(_cfgPath,
        [
            "[General]",
            "name=No Override",
            "LowMemWarning=true",
            "OverrideMemory=false",
        ]);

        await TestLegacyConversion.ConvertOneAsync(new AbsolutePath(_root));
        var instance = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.False(Variant.AsBool(instance.Settings.Get("OverrideMemory")));
        // the orphaned value was dropped (gate=false), the seeded user-layer default applies
        Assert.True(Variant.AsBool(instance.Settings.Get("LowMemWarning")));
    }

    [Fact]
    public async Task PrismFormat_UnreadableValues_StayUnset_OthersImport()
    {
        // an INI value that cannot be read as its member's type stays unset — the member
        // inherits instead of landing as the coercion's 0 (docs/VALIDATION.md section 6);
        // the readable members around it import normally and the conversion does not fail
        File.WriteAllLines(_cfgPath,
        [
            "[General]",
            "name=Garbage Inst",
            "OverrideMemory=true",
            "MinMemAlloc=not-a-number",
            "MaxMemAlloc=2048",
            "OverrideWindow=true",
            "MinecraftWinWidth=wide",
            "MinecraftWinHeight=480",
        ]);

        Assert.True(await TestLegacyConversion.ConvertOneAsync(new AbsolutePath(_root)));

        // the converted layers: the garbage pair is absent (null — inherit; under
        // the old AsInt coercion MinMemAlloc would read 0, a value the instance rules
        // refuse at every later store write), the readable members landed in the
        // settings files, the identity in instance.json
        var descriptor = await InstanceDescriptorStore.CreateAsync(new AbsolutePath(_root),
            TestInstanceEnvironment.Default());
        Assert.Equal("Garbage Inst", descriptor.Current.Identity.Name);
        var settings = await InstanceSettingsStore.CreateAsync(new AbsolutePath(_root),
            TestInstanceEnvironment.Default());
        Assert.Null(settings.Current.Launch.Memory.MinMemAlloc);
        Assert.Equal(2048, settings.Current.Launch.Memory.MaxMemAlloc);
        Assert.Null(settings.Current.Launch.Window.MinecraftWinWidth);
        Assert.Equal(480, settings.Current.Launch.Window.MinecraftWinHeight);
    }

    [Fact]
    public async Task PrismFormat_AbsentGate_DropsIntoInheritance()
    {
        // a layered value whose gate key is absent resolves like the C++ OverrideSetting with
        // its registered default (false): through to the user layer
        File.WriteAllLines(_cfgPath,
        [
            "[General]",
            "name=No Gate Key",
            "MaxMemAlloc=8192",
        ]);

        await TestLegacyConversion.ConvertOneAsync(new AbsolutePath(_root));
        var instance = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.False(Variant.AsBool(instance.Settings.Get("OverrideMemory")));
        Assert.Equal(4096, Variant.AsInt(instance.Settings.Get("MaxMemAlloc"))); // user layer
    }

    [Fact]
    public async Task Conversion_Renames_A_Thin_DotMinecraft_GameRoot()
    {
        // the game directory settles by a rename, not by a store, as the directory enters
        // Flint's layout (docs/reform/LAYERING.md section 8): only .minecraft exists, so it
        // becomes minecraft — the game content moves with it
        File.WriteAllLines(_cfgPath, ["[General]", "name=Rename Inst"]);
        Directory.CreateDirectory(Path.Combine(_root, ".minecraft", "saves"));
        await File.WriteAllTextAsync(Path.Combine(_root, ".minecraft", "options.txt"), "keepMe=1\n");

        Assert.True(await TestLegacyConversion.ConvertOneAsync(new AbsolutePath(_root)));

        Assert.False(Directory.Exists(Path.Combine(_root, ".minecraft")));
        Assert.True(File.Exists(Path.Combine(_root, "minecraft", "options.txt")));
        Assert.True(Directory.Exists(Path.Combine(_root, "minecraft", "saves")));
    }

    [Fact]
    public async Task Conversion_Keeps_A_Duplicated_GameRoot_And_Reports_It()
    {
        // both names present: minecraft is already the game directory, so nothing moves and
        // the .minecraft copy is left in place — but the duplication is reported
        File.WriteAllLines(_cfgPath, ["[General]", "name=Both Inst"]);
        Directory.CreateDirectory(Path.Combine(_root, ".minecraft"));
        await File.WriteAllTextAsync(Path.Combine(_root, ".minecraft", "dot.txt"), "dot");
        Directory.CreateDirectory(Path.Combine(_root, "minecraft"));
        await File.WriteAllTextAsync(Path.Combine(_root, "minecraft", "plain.txt"), "plain");

        var sink = new TestLogSink();
        var factory = LoggerFactory.Create(builder => builder.AddProvider(sink));
        try
        {
            Assert.True(await LegacyInstanceConversion.ConvertOneAsync(new AbsolutePath(_root),
                new InstanceEnvironment(null, TestValidation.Validation, factory)));

            Assert.True(File.Exists(Path.Combine(_root, ".minecraft", "dot.txt")));
            Assert.True(File.Exists(Path.Combine(_root, "minecraft", "plain.txt")));
            Assert.True(sink.Has(LogLevel.Warning, typeof(LegacyInstanceConversion).FullName!, "minecraft"),
                "the duplicated game directory must be reported");
        }
        finally
        {
            factory.Dispose();
        }
    }

    [Fact]
    public async Task LinkedInstances_RoundTripThroughTheTypedLayer()
    {
        var instance = await CreateInstanceAsync();
        Assert.Empty(instance.GetLinkedInstances());

        await instance.AddLinkedInstanceIdAsync("11111111111111111111111111111111");
        await instance.AddLinkedInstanceIdAsync("22222222222222222222222222222222");
        Assert.Equal(2, instance.GetLinkedInstances().Count);
        Assert.True(instance.IsLinkedToInstanceId("22222222222222222222222222222222"));
        Assert.Contains("22222222222222222222222222222222", await File.ReadAllTextAsync(JsonPath));

        var reloaded = await InitializeAsync(new MinecraftInstance(Settings(), new AbsolutePath(_root)));
        Assert.Equal(2, reloaded.GetLinkedInstances().Count);
        Assert.True(await reloaded.RemoveLinkedInstanceIdAsync("11111111111111111111111111111111"));
        Assert.Single(reloaded.GetLinkedInstances());
    }

    [Fact]
    public async Task NullInstance_IsBrokenByDefault()
    {
        var instance = await InitializeAsync(new NullInstance(Settings(), new AbsolutePath(_root)));
        Assert.True(instance.HasVersionBroken);
        Assert.False(instance.CanLaunch());
    }

    private static string FileSystemPathCombine(string a, string b) =>
        Path.Combine(a, b).TrimEnd('/');
}
