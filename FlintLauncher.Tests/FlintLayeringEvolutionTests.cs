// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the launcher's own layout evolution (docs/reform/LAYERING.md section 8) — the
// pre-layering resolved flint.json becomes the raw pair of explicit values at start; the
// reachable states each stay self-consistent (the upgrade first start, the interrupted
// pass, the re-run over an already-raw pair), the local file is authoritative over the
// roamable stale copies, a config file that does not read keeps the pass pending, a reset
// ahead of the pass does not fall back to the stale roamable copy, and the seal is what
// unblocks the INI projection.

using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Migration;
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
        // the fixture's synchronous gateway: the files are read when the store is returned
        FlintConfigStore.CreateAsync(ConfigPath, LocalConfigPath, TestValidation.Validation,
            NullLoggerFactory.Instance.CreateLogger<FlintConfigStore>()).GetAwaiter().GetResult();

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
    public async Task Run_Splits_A_Resolved_FlintJson_Into_The_Raw_Pair_Keeping_Only_Explicit_Values()
    {
        WriteResolvedFixture();
        var store = NewStore();
        var decisions = NewDecisions();

        var rejected = await FlintLayeringEvolution.RunAsync(store, decisions);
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
        Assert.NotNull(await decisions.ReadAsync(FlintMigration.LayeringSourceName));
    }

    [Fact]
    public async Task Run_Over_A_Fresh_Layout_Seals_And_Writes_Nothing()
    {
        var store = NewStore();
        var decisions = NewDecisions();

        Assert.Empty(await FlintLayeringEvolution.RunAsync(store, decisions));

        // the idle completion seals too (the layout is the raw pair already, and the seal
        // is what unblocks the INI projection) — without materializing empty files
        Assert.NotNull(await decisions.ReadAsync(FlintMigration.LayeringSourceName));
        Assert.False(ConfigPath.ExistsFile());
        Assert.False(LocalConfigPath.ExistsFile());
    }

    [Fact]
    public async Task Run_Is_A_Noop_Second_Time_Once_Sealed()
    {
        WriteResolvedFixture();
        var store = NewStore();
        var decisions = NewDecisions();
        await FlintLayeringEvolution.RunAsync(store, decisions);
        var roamableBytes = await ConfigPath.ReadAllTextAsync();

        // the sealed pass returns immediately — a second call never rewrites
        Assert.Empty(await FlintLayeringEvolution.RunAsync(store, decisions));
        Assert.Equal(roamableBytes, await ConfigPath.ReadAllTextAsync());
    }

    [Fact]
    public async Task Run_Leaves_A_Config_File_It_Cannot_Read_Alone_And_Stays_Pending()
    {
        // the bytes are there but read as nothing: the pass has no source for their values,
        // and replacing the file would drop them — the seal must not close over it
        const string broken = """{"launcher":{"instSortMode":""";
        await ConfigPath.WriteAllTextAsync(broken);
        var store = NewStore();
        var decisions = NewDecisions();

        await Assert.ThrowsAsync<IOException>(() => FlintLayeringEvolution.RunAsync(store, decisions));

        Assert.Equal(broken, await ConfigPath.ReadAllTextAsync());
        Assert.Null(await decisions.ReadAsync(FlintMigration.LayeringSourceName));
        Assert.False(LocalConfigPath.ExistsFile());
    }

    // ------------------------------------------------------ the interrupted-pass branches

    [Fact]
    public async Task Run_Over_A_Legacy_Roamable_File_Keeps_The_Local_File_Authoritative()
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
        await ConfigPath.WriteAllTextAsync(JsonSerializer.Serialize(legacy, StoreJsonContext.Default.FlintConfigFile));
        (_dir / ".local").CreateDirectory();
        await LocalConfigPath.WriteAllTextAsync("""{"memory":{"minMemAlloc":2048}}""");

        var store = NewStore();
        var decisions = NewDecisions();
        Assert.Empty(await FlintLayeringEvolution.RunAsync(store, decisions));

        Assert.Equal(2048, Parsed(LocalConfigPath).GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
        Assert.Equal(2048, store.Current.Memory.MinMemAlloc);
        Assert.Equal("LastLaunch", Parsed(ConfigPath).GetProperty("launcher").GetProperty("instSortMode").GetString());
        Assert.NotNull(await decisions.ReadAsync(FlintMigration.LayeringSourceName));
    }

    [Fact]
    public async Task Run_Over_An_Already_Raw_Unsealed_Pair_Is_A_Noop_And_Seals()
    {
        // the pass was interrupted after the writes but before the seal: the readers see
        // the raw payloads' members, the replacement equals what the files carry (the
        // files are in the store's own serialization, so the no-op is byte-exact), and
        // the seal lands without clearing the local file
        (_dir / ".local").CreateDirectory();
        await LocalConfigPath.WriteAllTextAsync(JsonSerializer.Serialize(
            new FlintConfigFile { Memory = new MemoryConfig { MinMemAlloc = 2048 } },
            StoreJsonContext.Default.FlintConfigFile));
        await ConfigPath.WriteAllTextAsync(JsonSerializer.Serialize(
            new FlintConfigFile { Launcher = new LauncherConfig { InstSortMode = "LastLaunch" } },
            StoreJsonContext.Default.FlintConfigFile));
        var localBytes = await LocalConfigPath.ReadAllTextAsync();

        var store = NewStore();
        var decisions = NewDecisions();
        Assert.Empty(await FlintLayeringEvolution.RunAsync(store, decisions));

        Assert.Equal(localBytes, await LocalConfigPath.ReadAllTextAsync());
        Assert.Equal("LastLaunch", Parsed(ConfigPath).GetProperty("launcher").GetProperty("instSortMode").GetString());
        Assert.NotNull(await decisions.ReadAsync(FlintMigration.LayeringSourceName));
    }

    // ------------------------------------------------------- the explicit-set-to-default

    [Fact]
    public async Task The_Reader_Reads_An_Explicit_Default_As_Unset_The_Safe_Side()
    {
        // docs/reform/LAYERING.md section 8: a member at its record default reads
        // as unset — the explicitness of a value equal to the default is lost (the value
        // is unchanged, the behavior is invisible), and the safe side is pinned here
        (_dir / ".local").CreateDirectory();
        await LocalConfigPath.WriteAllTextAsync("""{"launcher":{},"memory":{"minMemAlloc":512,"maxMemAlloc":2048}}""");
        var store = NewStore();
        var decisions = NewDecisions();

        Assert.Empty(await FlintLayeringEvolution.RunAsync(store, decisions));

        Assert.Equal(2048, Parsed(LocalConfigPath).GetProperty("memory").GetProperty("maxMemAlloc").GetInt32());
        Assert.False(Parsed(LocalConfigPath).GetProperty("memory").TryGetProperty("minMemAlloc", out _));
    }
}
