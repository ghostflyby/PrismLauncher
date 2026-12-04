// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the launcher's own layout evolution (docs/reform/LAYERING.md section 8) — the
// pre-layering resolved flint.json becomes the raw pair of explicit values at start; the
// three reachable states each stay self-consistent (the upgrade first start, the split-era
// resolved pair, the re-run over an already-raw pair), the local file is authoritative
// over the roamable stale copies, the values the rules refuse are pruned and reported, a
// config file that does not read keeps the pass pending, and the seal is what unblocks the
// INI projection.

using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Migration;
using FlintLauncher.Core.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class FlintLayeringEvolutionTests : IDisposable
{
    private readonly AbsolutePath _dir = Temporary.SystemTempDirectory() / $"flint-evolve-{Guid.NewGuid():N}";

    private AbsolutePath ConfigPath => _dir / "flint.json";

    private AbsolutePath LocalConfigPath => _dir / ".local" / "flint.json";

    public FlintLayeringEvolutionTests() => _dir.CreateDirectory();

    public void Dispose()
    {
        try
        {
            _dir.DeleteDirectoryRecursively();
        }
        catch (DirectoryNotFoundException) { }
    }

    private FlintConfigStore NewStore() =>
        new(ConfigPath, LocalConfigPath, TestValidation.Validation,
            NullLoggerFactory.Instance.CreateLogger<FlintConfigStore>());

    private MigrationDecisionStore NewDecisions() =>
        new(_dir / "state" / "migration");

    /// <summary>The pre-layering resolved fixture: the fresh-install defaults materialized
    /// (every member non-null — what the old store wrote), with the explicit overlays the
    /// fixture's user had set. Serializing <see cref="FlintConfigFile.Default"/> keeps the
    /// machine-derived defaults (the RAM-derived maximum, the home-derived downloads
    /// directory) equal to what the reader compares against, on every machine.</summary>
    private void WriteResolvedFixture()
    {
        var resolved = FlintConfigFile.Default() with
        {
            Launcher = FlintConfigFile.Default().Launcher with { InstSortMode = "LastLaunch" },
            Proxy = FlintConfigFile.Default().Proxy with { ProxyType = "HTTP", ProxyPort = 3128 },
            Memory = FlintConfigFile.Default().Memory with { MinMemAlloc = 2048 },
            Java = FlintConfigFile.Default().Java with { JavaPath = "/opt/jdk" },
        };
        ConfigPath.WriteAllText(JsonSerializer.Serialize(resolved, StoreJsonContext.Default.FlintConfigFile));
    }

    /// <summary>The file content as JSON (parsed shape, not byte offsets).</summary>
    private JsonElement Parsed(AbsolutePath file) =>
        JsonDocument.Parse(file.ReadAllText()).RootElement.Clone();

    // ------------------------------------------------------------- the upgrade first start

    [Fact]
    public void Run_Splits_A_Resolved_FlintJson_Into_The_Raw_Pair_Keeping_Only_Explicit_Values()
    {
        WriteResolvedFixture();
        var store = NewStore();
        var decisions = NewDecisions();

        var rejected = FlintLayeringEvolution.Run(store, decisions);
        Assert.Empty(rejected);

        // the roamable file keeps its explicit roamable members only — the materialized
        // defaults (RequestTimeout 60, the window size, …) are legacy source, not choices
        var roamable = Parsed(ConfigPath);
        Assert.Equal("LastLaunch", roamable.GetProperty("launcher").GetProperty("instSortMode").GetString());
        Assert.False(roamable.GetProperty("launcher").TryGetProperty("requestTimeout", out _));
        Assert.False(roamable.GetProperty("window").EnumerateObject().Any());

        // the non-roaming file gains the explicit local members; the proxy (explicit, but
        // machine-bound) moved here with its placement
        var local = Parsed(LocalConfigPath);
        Assert.Equal("HTTP", local.GetProperty("proxy").GetProperty("proxyType").GetString());
        Assert.Equal(3128, local.GetProperty("proxy").GetProperty("proxyPort").GetInt32());
        Assert.Equal(2048, local.GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
        Assert.Equal("/opt/jdk", local.GetProperty("java").GetProperty("javaPath").GetString());
        // the two machine-derived defaults did not travel as choices
        Assert.False(local.GetProperty("memory").TryGetProperty("maxMemAlloc", out _));
        Assert.False(local.GetProperty("dirs").TryGetProperty("downloadsDir", out _));

        // the resolved view is unchanged and the seal stands
        Assert.Equal(2048, store.Current.Memory.MinMemAlloc);
        Assert.Equal("LastLaunch", store.Current.Launcher.InstSortMode);
        Assert.Equal(FlintConfigFile.Default().Memory.MaxMemAlloc, store.Current.Memory.MaxMemAlloc);
        Assert.NotNull(decisions.Read(FlintMigration.LayeringSourceName));
    }

    [Fact]
    public void Run_Over_A_Fresh_Layout_Seals_And_Writes_Nothing()
    {
        var store = NewStore();
        var decisions = NewDecisions();

        Assert.Empty(FlintLayeringEvolution.Run(store, decisions));

        // the idle completion seals too (the layout is the raw pair already, and the seal
        // is what unblocks the INI projection) — without materializing empty files
        Assert.NotNull(decisions.Read(FlintMigration.LayeringSourceName));
        Assert.False(ConfigPath.ExistsFile());
        Assert.False(LocalConfigPath.ExistsFile());
    }

    [Fact]
    public void Run_Is_A_Noop_Second_Time_Once_Sealed()
    {
        WriteResolvedFixture();
        var store = NewStore();
        var decisions = NewDecisions();
        FlintLayeringEvolution.Run(store, decisions);
        var roamableBytes = ConfigPath.ReadAllText();

        // the sealed pass returns immediately — a second call never rewrites
        Assert.Empty(FlintLayeringEvolution.Run(store, decisions));
        Assert.Equal(roamableBytes, ConfigPath.ReadAllText());
    }

    [Fact]
    public void Run_Leaves_A_Config_File_It_Cannot_Read_Alone_And_Stays_Pending()
    {
        // the bytes are there but read as nothing: the pass has no source for their values,
        // and replacing the file would drop them — the seal must not close over it
        const string broken = """{"launcher":{"instSortMode":""";
        ConfigPath.WriteAllText(broken);
        var store = NewStore();
        var decisions = NewDecisions();

        Assert.Throws<IOException>(() => FlintLayeringEvolution.Run(store, decisions));

        Assert.Equal(broken, ConfigPath.ReadAllText());
        Assert.Null(decisions.Read(FlintMigration.LayeringSourceName));
        Assert.False(LocalConfigPath.ExistsFile());
    }

    // ------------------------------------------------------- the split-era transition

    [Fact]
    public void Run_Keeps_The_Split_Era_Local_File_s_True_Explicit_Set()
    {
        // the split-era pair stored the resolved shape of each placement set: .local
        // materialized every non-roaming member. The reader takes its true explicit set —
        // the materialized defaults read as unset — and the roamable file's stale copy of
        // a member the local file carries only at its default never wins
        var seedStore = NewStore();
        var resolved = FlintConfigFile.Default() with
        {
            Memory = FlintConfigFile.Default().Memory with { MinMemAlloc = 2048 },
            Launcher = FlintConfigFile.Default().Launcher with { RequestTimeout = 120 },
        };
        // the placement split materializes every registered member, so this fabricates
        // the resolved-shape pair the files carried before the raw layer
        var (roamable, local) = seedStore.Split(resolved);
        ConfigPath.WriteAllText(JsonSerializer.Serialize(roamable, StoreJsonContext.Default.FlintConfigFile));
        (_dir / ".local").CreateDirectory();
        LocalConfigPath.WriteAllText(JsonSerializer.Serialize(local, StoreJsonContext.Default.FlintConfigFile));

        var store = NewStore();
        var decisions = NewDecisions();
        Assert.Empty(FlintLayeringEvolution.Run(store, decisions));

        // the true explicit set survived: the minimum stays, the materialized maximum and
        // the rest of the materialized defaults left the file
        var localFile = Parsed(LocalConfigPath);
        Assert.Equal(2048, localFile.GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
        Assert.False(localFile.GetProperty("memory").TryGetProperty("maxMemAlloc", out _));
        Assert.False(localFile.GetProperty("commands").EnumerateObject().Any());
        Assert.Equal(120, Parsed(ConfigPath).GetProperty("launcher").GetProperty("requestTimeout").GetInt32());
        Assert.Equal(2048, store.Current.Memory.MinMemAlloc);
    }

    // ------------------------------------------------------ the interrupted-pass branches

    [Fact]
    public void Run_Over_A_Legacy_Roamable_File_Keeps_The_Local_File_Authoritative()
    {
        // the interrupted first pass: .local/flint.json is already raw (the local save
        // runs first), flint.json is still the legacy resolved file whose stale copy of
        // the same member carries an older value — the local file wins, never the other
        // way (docs/reform/LAYERING.md section 8)
        var legacy = FlintConfigFile.Default() with
        {
            Memory = FlintConfigFile.Default().Memory with { MinMemAlloc = 1111 },
            Launcher = FlintConfigFile.Default().Launcher with { InstSortMode = "LastLaunch" },
        };
        ConfigPath.WriteAllText(JsonSerializer.Serialize(legacy, StoreJsonContext.Default.FlintConfigFile));
        (_dir / ".local").CreateDirectory();
        LocalConfigPath.WriteAllText("""{"memory":{"minMemAlloc":2048}}""");

        var store = NewStore();
        var decisions = NewDecisions();
        Assert.Empty(FlintLayeringEvolution.Run(store, decisions));

        Assert.Equal(2048, Parsed(LocalConfigPath).GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
        Assert.Equal(2048, store.Current.Memory.MinMemAlloc);
        Assert.Equal("LastLaunch", Parsed(ConfigPath).GetProperty("launcher").GetProperty("instSortMode").GetString());
        Assert.NotNull(decisions.Read(FlintMigration.LayeringSourceName));
    }

    [Fact]
    public void Run_Over_An_Already_Raw_Unsealed_Pair_Is_A_Noop_And_Seals()
    {
        // the pass was interrupted after the writes but before the seal: the readers see
        // the raw payloads' members, the replacement equals what the files carry (the
        // files are in the store's own serialization, so the no-op is byte-exact), and
        // the seal lands without clearing the local file
        (_dir / ".local").CreateDirectory();
        LocalConfigPath.WriteAllText(JsonSerializer.Serialize(
            new FlintConfigFile { Memory = new MemoryConfig { MinMemAlloc = 2048 } },
            StoreJsonContext.Default.FlintConfigFile));
        ConfigPath.WriteAllText(JsonSerializer.Serialize(
            new FlintConfigFile { Launcher = new LauncherConfig { InstSortMode = "LastLaunch" } },
            StoreJsonContext.Default.FlintConfigFile));
        var localBytes = LocalConfigPath.ReadAllText();

        var store = NewStore();
        var decisions = NewDecisions();
        Assert.Empty(FlintLayeringEvolution.Run(store, decisions));

        Assert.Equal(localBytes, LocalConfigPath.ReadAllText());
        Assert.Equal("LastLaunch", Parsed(ConfigPath).GetProperty("launcher").GetProperty("instSortMode").GetString());
        Assert.NotNull(decisions.Read(FlintMigration.LayeringSourceName));
    }

    // --------------------------------------------------------------- the rule refusals

    [Fact]
    public void Run_Drops_A_Value_The_Rules_Refuse_Reports_It_And_Still_Seals()
    {
        // the unmasking case: the legacy file's stale explicit minimum (6144) was shadowed
        // in the resolved view by the split-era local file's materialized default, and the
        // evolution would unearth it against a machine default maximum below it — a write
        // the rules refuse. The pass prunes the refused value (docs/VALIDATION.md section
        // 6) instead of refusing: the member goes back to unset, the default takes over,
        // and the seal still lands
        var legacy = FlintConfigFile.Default() with
        {
            Memory = FlintConfigFile.Default().Memory with { MinMemAlloc = 6144 },
        };
        ConfigPath.WriteAllText(JsonSerializer.Serialize(legacy, StoreJsonContext.Default.FlintConfigFile));
        (_dir / ".local").CreateDirectory();
        // the split-era local file materialized every non-roaming member (its minimum,
        // a record default, reads as unset; its maximum is the machine default)
        var seedStore = NewStore();
        LocalConfigPath.WriteAllText(JsonSerializer.Serialize(
            seedStore.Split(FlintConfigFile.Default()).Local, StoreJsonContext.Default.FlintConfigFile));

        var store = NewStore();
        // the resolved view the files serve today is rule-conforming (the split-era local
        // file's materialized minimum wins the fold) — the refusal is the evolution's own
        Assert.True(store.Current.Memory.MinMemAlloc < store.Current.Memory.MaxMemAlloc);
        var decisions = NewDecisions();

        var rejected = FlintLayeringEvolution.Run(store, decisions);

        // the report names the key and the file the stale copy came from (the evolution
        // has no INI — the value text is empty)
        var refusal = Assert.Single(rejected);
        Assert.Equal("MinMemAlloc", refusal.Key);
        Assert.Equal("", refusal.Value);
        Assert.Equal("flint.json", refusal.Source);
        // the member left the file: the value the resolved view served (the record
        // default) is what the fold serves again
        Assert.False(Parsed(LocalConfigPath).GetProperty("memory").TryGetProperty("minMemAlloc", out _));
        Assert.Equal(512, store.Current.Memory.MinMemAlloc);
        Assert.True(store.Current.Memory.MinMemAlloc <= store.Current.Memory.MaxMemAlloc);
        Assert.NotNull(decisions.Read(FlintMigration.LayeringSourceName));
    }

    // ------------------------------------------------------- the explicit-set-to-default

    [Fact]
    public void The_Reader_Reads_An_Explicit_Default_As_Unset_The_Safe_Side()
    {
        // docs/reform/LAYERING.md section 8:403-405: a member at its record default reads
        // as unset — the explicitness of a value equal to the default is lost (the value
        // is unchanged, the behavior is invisible), and the safe side is pinned here
        (_dir / ".local").CreateDirectory();
        LocalConfigPath.WriteAllText("""{"launcher":{},"memory":{"minMemAlloc":512,"maxMemAlloc":2048}}""");
        var store = NewStore();
        var decisions = NewDecisions();

        Assert.Empty(FlintLayeringEvolution.Run(store, decisions));

        Assert.Equal(2048, Parsed(LocalConfigPath).GetProperty("memory").GetProperty("maxMemAlloc").GetInt32());
        Assert.False(Parsed(LocalConfigPath).GetProperty("memory").TryGetProperty("minMemAlloc", out _));
    }
}
