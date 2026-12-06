// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the typed layer-stack fold (upper non-null wins, null
// inherits, record property defaults single-source), the launcher config store pair
// (load-or-default, atomic save per file, resolved-shape round-trip, placement routing
// over flint.json and .local/flint.json), the one-shot INI import pipeline (chain probing
// with the MultiMC dual-name rider, the secret trio → the store, the state keys →
// launcher-state.json, the rest → the record domains) and the wire rerouting (PUT/GET of
// the secret trio through secrets.json, never the config files).

using System.Net;
using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Migration;
using FlintLauncher.Core.Secrets;
using FlintLauncher.Core.Settings;
using FlintLauncher.Core.State;
using FlintLauncher.ExternalApi.Paste;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class FlintConfigStoreTests : IDisposable
{
    private readonly AbsolutePath _dir = Temporary.SystemTempDirectory() / $"flint-config-{Guid.NewGuid():N}";

    private AbsolutePath ConfigPath => _dir / "flint.json";

    private AbsolutePath LocalConfigPath => _dir / ".local" / "flint.json";

    public FlintConfigStoreTests() => _dir.CreateDirectory();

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

    // ------------------------------------------------------------------------ fold

    [Fact]
    public async Task Fold_Defaults_Come_From_The_Default_Table()
    {
        // an all-null layer stack resolves to exactly the Default() table (single source —
        // the old double table is gone; the domain records are blank)
        var resolved = FlintConfigFold.MergeOverDefault(new FlintConfigFile());
        Assert.Equal(10, resolved.Launcher.NumberOfConcurrentTasks);
        Assert.Equal(6, resolved.Launcher.NumberOfConcurrentDownloads);
        Assert.Equal("Name", resolved.Launcher.InstSortMode);
        Assert.True(resolved.Console.ShowConsoleOnError);
        Assert.Equal(100000, resolved.Console.ConsoleMaxLines);
        Assert.Equal(512, resolved.Memory.MinMemAlloc);
        Assert.Equal(MemoryConfig.DefaultMaxMemAlloc, resolved.Memory.MaxMemAlloc);
        Assert.Equal(854, resolved.Window.MinecraftWinWidth);
        Assert.Equal("None", resolved.Proxy.ProxyType);
        Assert.Equal("127.0.0.1", resolved.Proxy.ProxyAddr);
        Assert.Equal(8080, resolved.Proxy.ProxyPort);
        Assert.Equal((int)PasteType.Mclogs, resolved.Api.PastebinType);
        Assert.NotNull(resolved.MinecraftMisc.Env);
        Assert.Empty(resolved.MinecraftMisc.Env);
        Assert.Equal("[]", resolved.ModDownload.ModUpdateReleaseTypes);
    }

    [Fact]
    public async Task Fold_Upper_Layer_Wins_Where_NonNull_Null_Inherits()
    {
        // Layers are partial payloads (the shape deserialization produces — absent scalars
        // are null and inherit; property initializers re-create absent DOMAINS as blank
        // records, so a domain's presence never masks the layer below — only its set
        // scalars win):
        // user layer sets memory + java, the instance layer (typed payloads arrive)
        // overrides only MinMemAlloc.
        var user = JsonSerializer.Deserialize(
            """{"memory":{"minMemAlloc":1024},"java":{"javaPath":"/opt/jdk-21"}}""",
            StoreJsonContext.Default.FlintConfigFile);
        var instance = JsonSerializer.Deserialize(
            """{"memory":{"minMemAlloc":2048}}""",
            StoreJsonContext.Default.FlintConfigFile);

        Assert.NotNull(user);
        Assert.NotNull(instance);
        var resolved = FlintConfigFold.MergeOverDefault(FlintConfigFold.Merge(user, instance));
        Assert.Equal(2048, resolved.Memory.MinMemAlloc);                            // instance wins
        Assert.Equal("/opt/jdk-21", resolved.Java.JavaPath);                        // inherited from user
        Assert.Equal(MemoryConfig.DefaultMaxMemAlloc, resolved.Memory.MaxMemAlloc); // default
        Assert.Equal(FlintConfigFile.Default().Dirs.IconsDir, resolved.Dirs.IconsDir);
    }

    // ------------------------------------------------------------------------ store

    [Fact]
    public async Task Store_Missing_File_Yields_Defaults_And_First_Write_Seals_The_Placement_File()
    {
        Assert.False(ConfigPath.ExistsFile());
        Assert.False(LocalConfigPath.ExistsFile());
        var store = NewStore();
        Assert.Equal(512, store.Current.Memory.MinMemAlloc);
        Assert.False(LocalConfigPath.ExistsFile()); // a load without writes creates nothing

        await store.SetAsync("MinMemAlloc", 3072);
        Assert.True(LocalConfigPath.ExistsFile());
        Assert.Equal(3072, store.Current.Memory.MinMemAlloc);
        // the raw layer: a file that does not exist is the all-unset state, so the other
        // placement's file is not materialized by a write it carries nothing of
        Assert.False(ConfigPath.ExistsFile());

        // reload from disk: the raw member round-trips (Flint-only write side)
        var reloaded = NewStore();
        Assert.Equal(3072, reloaded.Current.Memory.MinMemAlloc);
    }

    [Fact]
    public async Task Store_First_Write_After_Construction_Leaves_An_Unchanged_File_Alone()
    {
        await NewStore().SetAsync("Language", "de");
        await NewStore().SetAsync("MinMemAlloc", 3072);
        var written = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(ConfigPath.Value, written);
        File.SetLastWriteTimeUtc(LocalConfigPath.Value, written);

        // the load of the constructor is the fingerprint: a payload the write leaves as it
        // is does not reach the disk — neither by a write that changes nothing, nor by a
        // write that touches the other placement only
        var store = NewStore();
        await store.UpdateAsync(ConfigPlacement.Local, local => local);
        Assert.Equal(written, File.GetLastWriteTimeUtc(ConfigPath.Value));
        Assert.Equal(written, File.GetLastWriteTimeUtc(LocalConfigPath.Value));

        await store.SetAsync("InstSortMode", "LastLaunch");
        Assert.NotEqual(written, File.GetLastWriteTimeUtc(ConfigPath.Value));
        Assert.Equal(written, File.GetLastWriteTimeUtc(LocalConfigPath.Value));
    }

    [Fact]
    public async Task Store_Set_Coerces_Like_The_QVariant_Reads_Did()
    {
        var store = NewStore();
        // INI-era boxed values arrive as strings/longs; the registry's Apply coerces
        await store.SetAsync("ProxyPort", "3128");
        Assert.Equal(3128, store.Current.Proxy.ProxyPort);
        await store.SetAsync("ProxyPort", 9999L);
        Assert.Equal(9999, store.Current.Proxy.ProxyPort);
        await store.SetAsync("LaunchMaximized", "true");
        Assert.True(store.Current.Window.LaunchMaximized);
    }

    [Fact]
    public async Task Store_Partial_Payload_Folds_Over_The_Current_Defaults()
    {
        // a payload written by an older schema (fewer members) keeps its stored values and
        // takes the record defaults for the absent ones — no nulls reach the resolved view
        await ConfigPath.WriteAllTextAsync(
            """{"launcher":{"numberOfConcurrentTasks":3},"memory":{"minMemAlloc":768}}""");
        var store = NewStore();
        Assert.Equal(3, store.Current.Launcher.NumberOfConcurrentTasks);
        Assert.Equal(768, store.Current.Memory.MinMemAlloc);
        Assert.Equal(6, store.Current.Launcher.NumberOfConcurrentDownloads);
    }

    [Fact]
    public async Task Store_Resolves_Every_Registry_Key_And_Persists_Through_The_Store()
    {
        var store = NewStore();
        foreach (var entry in FlintConfigKeys.All)
        {
            if (entry.Secret)
            {
                // the secret trio is never a config member — the store serves an empty
                // placeholder (the real values live in the ISecretStore)
                Assert.Equal("", Variant.AsString(store.Get(entry.Key)));
            }
            else
            {
                // the resolved fold materializes every key's default
                Assert.NotNull(store.Get(entry.Key));
            }
        }

        await store.SetAsync("JavaPath", "/usr/bin/java");
        Assert.Equal("/usr/bin/java", Variant.AsString(store.Get("JavaPath")));
        await store.ResetAsync("JavaPath");
        Assert.Equal("", Variant.AsString(store.Get("JavaPath")));
        Assert.True(LocalConfigPath.ExistsFile()); // every mutation persisted (the config files, not INI)
    }

    // ------------------------------------------------------------------------ placement

    [Fact]
    public async Task Store_Raw_Bytes_Carry_Only_Explicit_Values()
    {
        // the raw layer (docs/reform/LAYERING.md section 1): the files carry the values
        // that were set explicitly and nothing else — unset members are absent, and an
        // explicit false / 0 / empty string / record-default value is recorded all the same
        var store = NewStore();
        await store.SetAsync("RequestTimeout", 60);   // equals the record default — explicit all the same
        await store.SetAsync("ShowConsole", false);   // explicit false
        await store.SetAsync("PreLaunchCommand", ""); // explicit empty string
        await store.SetAsync("ProxyPort", 0);         // explicit 0
        await store.SetAsync("MinMemAlloc", 1024);

        var roamable = JsonDocument.Parse(await ConfigPath.ReadAllTextAsync()).RootElement;
        Assert.Equal(60, roamable.GetProperty("launcher").GetProperty("requestTimeout").GetInt32());
        Assert.False(roamable.GetProperty("console").GetProperty("showConsole").GetBoolean());
        Assert.False(roamable.GetProperty("launcher").TryGetProperty("numberOfConcurrentTasks", out _));
        Assert.False(roamable.GetProperty("console").TryGetProperty("showConsoleOnError", out _));

        var local = JsonDocument.Parse(await LocalConfigPath.ReadAllTextAsync()).RootElement;
        Assert.Equal("", local.GetProperty("commands").GetProperty("preLaunchCommand").GetString());
        Assert.Equal(0, local.GetProperty("proxy").GetProperty("proxyPort").GetInt32());
        Assert.Equal(1024, local.GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
        Assert.False(local.GetProperty("memory").TryGetProperty("maxMemAlloc", out _));

        // the resolved view serves the values (an explicit default reads as its default —
        // the safe side docs/reform/LAYERING.md section 8 pins for the file readers)
        Assert.Equal(60, store.Current.Launcher.RequestTimeout);
        Assert.False(store.Current.Console.ShowConsole);
        Assert.Equal("", store.Current.Commands.PreLaunchCommand);
        Assert.Equal(0, store.Current.Proxy.ProxyPort);
    }

    [Fact]
    public async Task Reset_Clears_The_Member_From_Its_File()
    {
        var store = NewStore();
        await store.SetAsync("MinMemAlloc", 3072);
        Assert.Equal(3072, JsonDocument.Parse(await LocalConfigPath.ReadAllTextAsync()).RootElement
            .GetProperty("memory").GetProperty("minMemAlloc").GetInt32());

        // Reset clears to the unset state: the member leaves the file and inherits the
        // fold's default again
        await store.ResetAsync("MinMemAlloc");
        Assert.Equal(512, store.Current.Memory.MinMemAlloc);
        Assert.False(JsonDocument.Parse(await LocalConfigPath.ReadAllTextAsync()).RootElement
            .GetProperty("memory").TryGetProperty("minMemAlloc", out _));
    }

    [Fact]
    public async Task Store_Routes_Writes_By_Placement_Across_The_Two_Files()
    {
        Assert.Equal(ConfigPlacement.Local, FlintConfigKeys.PlacementOf("ProxyType"));
        Assert.Equal(ConfigPlacement.Roamable, FlintConfigKeys.PlacementOf("NumberOfManualRetries"));

        var store = NewStore();
        await store.SetAsync("ProxyType", "HTTP");
        await store.SetAsync("ProxyAddr", "proxy.corp");
        await store.SetAsync("NumberOfManualRetries", 4);

        // Get serves the resolved union: a value is visible no matter which file holds it
        Assert.Equal("HTTP", Variant.AsString(store.Get("ProxyType")));
        Assert.Equal("proxy.corp", Variant.AsString(store.Get("ProxyAddr")));
        Assert.Equal(4, Variant.AsInt(store.Get("NumberOfManualRetries")));

        // each file carries exactly its placement set (parsed shape, not byte offsets;
        // the unset domains serialize as empty objects — WhenWritingNull drops their
        // null members)
        var local = JsonDocument.Parse(await LocalConfigPath.ReadAllTextAsync()).RootElement;
        var roamable = JsonDocument.Parse(await ConfigPath.ReadAllTextAsync()).RootElement;
        Assert.Equal("HTTP", local.GetProperty("proxy").GetProperty("proxyType").GetString());
        Assert.Equal("proxy.corp", local.GetProperty("proxy").GetProperty("proxyAddr").GetString());
        Assert.False(local.GetProperty("launcher").EnumerateObject().Any());
        Assert.Equal(4, roamable.GetProperty("launcher").GetProperty("numberOfManualRetries").GetInt32());
        Assert.False(roamable.GetProperty("proxy").EnumerateObject().Any());
    }

    [Fact]
    public async Task Store_The_Local_File_Beats_A_Stale_Roamable_Copy_Of_The_Same_Key()
    {
        // the transition overlap: the pre-split flint.json still carries the non-roaming
        // members; until the launch evolution moves them, a value the non-roaming file
        // carries wins over the stale copy (the fold folds local last)
        await ConfigPath.WriteAllTextAsync("""{"proxy":{"proxyPort":1111},"launcher":{"requestTimeout":5}}""");
        (_dir / ".local").CreateDirectory();
        await LocalConfigPath.WriteAllTextAsync("""{"proxy":{"proxyPort":2222}}""");
        var store = NewStore();
        Assert.Equal(2222, store.Current.Proxy.ProxyPort);
        Assert.Equal(5, store.Current.Launcher.RequestTimeout);
    }

    [Fact]
    public async Task Reload_Adopts_Each_Files_External_Edit_And_Suppresses_Each_Own_Save_Echo()
    {
        var store = NewStore();
        await store.SetAsync("RequestTimeout", 60); // seals both files
        var commits = 0;
        using var subscription = store.Monitor.OnChange(_ => commits++);

        // an external edit of the roamable file is adopted; the untouched local file keeps
        // its payload (the resolved union folds both)
        await ConfigPath.WriteAllTextAsync("""{"launcher":{"requestTimeout":120}}""");
        Assert.True(await store.ReloadAsync());
        Assert.Equal(120, store.Current.Launcher.RequestTimeout);
        Assert.Equal(1, commits);

        // the store's own save of the other file is one commit of its own (a mutation
        // always notifies), but its echo through the watched directories is suppressed at
        // each file's own fingerprint: no reload adopts it
        await store.SetAsync("ProxyUser", "corpus");
        Assert.Equal(2, commits);
        Assert.False(await store.ReloadAsync());
        Assert.False(await store.ReloadAsync());
        Assert.Equal(2, commits);
        Assert.Equal("corpus", store.Current.Proxy.ProxyUser);

        // an external edit of the local file is adopted as well; the roamable edit survives
        await LocalConfigPath.WriteAllTextAsync("""{"proxy":{"proxyPort":3128}}""");
        Assert.True(await store.ReloadAsync());
        Assert.Equal(3128, store.Current.Proxy.ProxyPort);
        Assert.Equal(120, store.Current.Launcher.RequestTimeout);
        Assert.Equal(3, commits);
    }

    [Fact]
    public async Task Split_Round_Trips_Every_Registered_Key_Through_The_Union()
    {
        // the fold does not report a dropped or unknown member, so the net under the
        // registry's Get→Apply loop is this round-trip: every non-secret key carries a
        // value distinct from its default, and the split's union must be byte-identical
        var store = NewStore();
        var resolved = store.Current;
        foreach (var entry in FlintConfigKeys.All)
        {
            if (!entry.Secret)
            {
                resolved = entry.Apply(resolved, DistinctFromDefault(entry.Default));
            }
        }

        var (roamable, local) = store.Split(resolved);
        var union = FlintConfigFold.Fold(roamable, local);
        Assert.True(SameBytes(resolved, union),
            "the placement split must carry every registered key's value across the two files");
    }

    /// <summary>A value of the key's kind that differs from the given default; the string
    /// forms stay inside their OneOf rules.</summary>
    private static object? DistinctFromDefault(object? d) => d switch
    {
        bool b => !b,
        int i => i - 1,
        string s => s switch
        {
            "Name" => "LastLaunch",
            "AskEverytime" => "PhysicalDir",
            "None" => "HTTP",
            _ => $"{s}x",
        },
        EnvMap => new EnvMap { ["FLINT_TEST"] = "1" },
        _ => d,
    };

    // record equality cannot serve here (EnvMap is a dictionary — reference equality),
    // the serialized form is the identity the config files round-trip on anyway
    private static bool SameBytes(FlintConfigFile left, FlintConfigFile right) =>
        JsonSerializer.SerializeToUtf8Bytes(left, StoreJsonContext.Default.FlintConfigFile).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right, StoreJsonContext.Default.FlintConfigFile));

    // ------------------------------------------------------------------------ importer

    /// <summary>Secrets + state over the fixture roots (the import's two side destinations).</summary>
    private async Task<(FileSecretStore Secrets, LauncherStateStore State)> NewSideStoresAsync()
    {
        var secrets = await FileSecretStore.CreateAsync(_dir / "secrets.json");
        var state = await LauncherStateStore.CreateAsync(_dir / "launcher-state.json");
        return (secrets, state);
    }

    /// <summary>The decision records over the fixture's state root: the run files the
    /// layout evolution's and the projection's one-shot seals there, and the projection
    /// half is pending only behind the evolution's.</summary>
    private MigrationDecisionStore NewDecisions() =>
        new(_dir / "state" / "migration");

    private FlintPaths Paths
    {
        get
        {
            AbsolutePath dataRoot = _dir / "data";
            AbsolutePath storeRoot = _dir / "store";
            AbsolutePath cacheRoot = _dir / "cache";
            AbsolutePath stateRoot = _dir / "state";
            return new FlintPaths()
            {
                ConfigRoot = _dir,
                DataRoot = dataRoot,
                StoreRoot = storeRoot,
                CacheRoot = cacheRoot,
                StateRoot = stateRoot,
            };
        }
    }

    [Fact]
    public async Task Import_Maps_The_Ini_Chain_Into_Records_Secrets_And_State()
    {
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync("""
                                                                             [General]
                                                                             ConfigVersion=1.3
                                                                             NumberOfConcurrentTasks=4
                                                                             MaxMemAlloc=8192
                                                                             JavaPath=/opt/jdk
                                                                             ProxyType=HTTP
                                                                             ProxyAddr=proxy.corp
                                                                             ProxyPort=3128
                                                                             ProxyUser=corpus
                                                                             ProxyPass=hunter2
                                                                             ModrinthToken=mr-token
                                                                             TotalPlayTime=123456
                                                                             TotalPlayTimeMigrated=true
                                                                             LastOfflinePlayerName=OfflineOne
                                                                             UserAskedAboutAutomaticJavaDownload=true
                                                                             Language=zh_CN
                                                                             IconTheme=pebble
                                                                             MainWindowGeometry=@ByteArray(\0\0)
                                                                             """);

        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();
        var imported = await FlintConfigImporter.ImportAsync(paths, store, secrets, state);

        // the chain file that won + the one-shot seal
        Assert.EndsWith("prismlauncher.cfg", imported.ImportedIni);
        Assert.True(ConfigPath.ExistsFile());

        // (3) record domains — the recognized keys landed, unknown keys did not
        Assert.Equal(4, store.Current.Launcher.NumberOfConcurrentTasks);
        Assert.Equal(8192, store.Current.Memory.MaxMemAlloc);
        Assert.Equal("/opt/jdk", store.Current.Java.JavaPath);
        Assert.Equal("HTTP", store.Current.Proxy.ProxyType);
        Assert.Equal("proxy.corp", store.Current.Proxy.ProxyAddr);
        Assert.Equal(3128, store.Current.Proxy.ProxyPort);
        Assert.Equal("corpus", store.Current.Proxy.ProxyUser);
        Assert.Equal("zh_CN", store.Current.Language.Language);
        // secrets must NOT be config members (the format carries no secret fields)
        Assert.DoesNotContain("hunter2", await ConfigPath.ReadAllTextAsync());
        Assert.DoesNotContain("mr-token", await ConfigPath.ReadAllTextAsync());

        // (1) the secret trio → the store
        Assert.Equal("hunter2", secrets.Get("ProxyPass"));
        Assert.Equal("mr-token", secrets.Get("ModrinthToken"));
        Assert.Null(secrets.Get("FlameKeyOverride"));

        // (2) the state keys → launcher-state.json
        Assert.Equal(123456, state.Current.Playtime.Total);
        Assert.True(state.Current.Playtime.Migrated);
        Assert.Equal("OfflineOne", state.Current.LastOfflinePlayerName);
        Assert.True(state.Current.UserAskedAboutAutomaticJavaDownload);
    }

    [Fact]
    public async Task Import_Probes_The_Chain_With_The_Multimc_Dual_Names()
    {
        // preference order: flint.cfg > prismlauncher.cfg > polymc.cfg > multimc.cfg | mmc.cfg
        Assert.Null(FlintConfigImporter.FindChainFile(Paths));
        var paths = Paths;
        paths.DataRoot.CreateDirectory();

        await (paths.DataRoot / "mmc.cfg").WriteAllTextAsync("[General]\nLanguage=from-mmc\n");
        Assert.EndsWith("mmc.cfg", FlintConfigImporter.FindChainFile(paths)?.Value);

        await (paths.DataRoot / "multimc.cfg").WriteAllTextAsync("[General]\nLanguage=from-multimc\n");
        Assert.EndsWith("multimc.cfg", FlintConfigImporter.FindChainFile(paths)?.Value);

        await (paths.DataRoot / "polymc.cfg").WriteAllTextAsync("[General]\nLanguage=from-polymc\n");
        Assert.EndsWith("polymc.cfg", FlintConfigImporter.FindChainFile(paths)?.Value);

        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync("[General]\nLanguage=from-prism\n");
        Assert.EndsWith("prismlauncher.cfg", FlintConfigImporter.FindChainFile(paths)?.Value);

        // the config root outranks the flat data root for the same name
        await (paths.ConfigRoot / "flint.cfg").WriteAllTextAsync("[General]\nLanguage=from-flint\n");
        Assert.EndsWith("flint.cfg", FlintConfigImporter.FindChainFile(paths)?.Value);

        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();
        var imported = await FlintConfigImporter.ImportAsync(paths, store, secrets, state);
        Assert.EndsWith("flint.cfg", imported.ImportedIni);
        Assert.Equal("from-flint", store.Current.Language.Language);
    }

    [Fact]
    public async Task Import_Merges_Idempotently_And_Never_Downgrades_Written_Values()
    {
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync(
            "[General]\nMinMemAlloc=256\nProxyPass=first\n");
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.Equal(256, store.Current.Memory.MinMemAlloc);

        // the merge rule: a member the user's INI already set (≠ its record default) is
        // customized — a later INI change lands nowhere, and a stored secret is never
        // overwritten (a value that coincidentally EQUALS the default is the heuristic's
        // known blind spot: only MaxMemAlloc is machine-derived, the rest are fixed)
        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync(
            "[General]\nMinMemAlloc=999\nProxyPass=second\n");
        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.Equal(256, store.Current.Memory.MinMemAlloc);
        Assert.Equal("first", secrets.Get("ProxyPass"));

        // the projection fills members still at default: an INI key the first pass missed
        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync(
            "[General]\nMinMemAlloc=999\nProxyPass=second\nRequestTimeout=90\n");
        await FlintConfigImporter.ImportAsync(paths, store, secrets, state);
        Assert.Equal(256, store.Current.Memory.MinMemAlloc);
        Assert.Equal(90, store.Current.Launcher.RequestTimeout);
    }

    [Fact]
    public async Task Import_Leaves_A_Scalar_The_Ini_Cannot_Deliver_Unset()
    {
        // a value that cannot be read as its member's type stays unset — it inherits the
        // default instead of landing as the coercion's 0 (docs/VALIDATION.md section 6)
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync(
            "[General]\nMinMemAlloc=not-a-number\nProxyPort=banana\nRequestTimeout=90\nLanguage=zh_CN\n");
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);

        // the resolved fold carries the DEFAULTS for the unreadable pair (512/8080 — under
        // the old 0-coercion they would have materialized as 0), and the readable keys
        // landed on their members
        Assert.Equal(512, store.Current.Memory.MinMemAlloc);
        Assert.Equal(8080, store.Current.Proxy.ProxyPort);
        Assert.Equal(90, store.Current.Launcher.RequestTimeout);
        Assert.Equal("zh_CN", store.Current.Language.Language);
    }

    [Fact]
    public async Task Project_Leaves_Unreadable_Scalars_Unset()
    {
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync(
            "[General]\nMinMemAlloc=not-a-number\nProxyPort=banana\nRequestTimeout=90\n");
        var ini = new IniFile();
        Assert.True(ini.LoadFile(paths.DataRoot / "flint.cfg"));

        // the blank seed (the fresh-install raw state): the merge signal is absence, so
        // the projection fills the unset members
        var projected = LegacyConfigProjection.Project(new FlintConfigFile(), ini);

        // under the absence merge an unreadable scalar stays UNSET (it inherits the
        // default at the fold — it does not land, and it does not land as the coercion's
        // 0); the readable int landed
        Assert.Null(projected.Memory.MinMemAlloc);
        Assert.Null(projected.Proxy.ProxyPort);
        Assert.Equal(90, projected.Launcher.RequestTimeout);
    }

    [Fact]
    public async Task Import_Merges_Over_An_Existing_FlintJson()
    {
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync("[General]\nMinMemAlloc=999\nProxyAddr=proxy.corp\n");
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        // the user wrote a setting before running the migration: the customized value wins,
        // the member still at default that the INI carries is filled
        await store.SetAsync("MinMemAlloc", 256);
        var imported = await FlintConfigImporter.ImportAsync(paths, store, secrets, state);
        Assert.EndsWith("flint.cfg", imported.ImportedIni);
        Assert.Equal(256, store.Current.Memory.MinMemAlloc);
        Assert.Equal("proxy.corp", store.Current.Proxy.ProxyAddr);
    }

    [Fact]
    public async Task Import_Ignores_Legacy_Java_Probe_Keys()
    {
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync("""
                                                                     [General]
                                                                     JavaSignature=abc
                                                                     JavaArchitecture=64
                                                                     JavaRealArchitecture=x86_64
                                                                     JavaVersion=17.0.2
                                                                     JavaVendor=temurin
                                                                     NumberOfManualRetries=2
                                                                     """);
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        // the legacy probe keys are neither config members nor importable state
        Assert.Empty(state.Current.Java.Detections);
        // the ordinary config key still landed and the seal was written
        Assert.Equal(2, store.Current.Launcher.NumberOfManualRetries);
        Assert.True(ConfigPath.ExistsFile());
    }

    [Fact]
    public async Task Import_C9_Bool_Keys_Read_Qt_Truthy_Strings()
    {
        // the seals must judge the INI string the way QVariant(QString).toBool() did —
        // a hand-edited "True" reads true, so the playtime one-shot seal holds (no re-migration)
        // and the wizard question stays asked. The strict "true"/"1" match read these false.
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync("""
                                                                             [General]
                                                                             TotalPlayTime=999
                                                                             TotalPlayTimeMigrated=True
                                                                             UserAskedAboutAutomaticJavaDownload=True
                                                                             """);
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.Equal(999, state.Current.Playtime.Total);
        Assert.True(state.Current.Playtime.Migrated);
        Assert.True(state.Current.UserAskedAboutAutomaticJavaDownload);
    }

    // ------------------------------------------------- C++ setting synonyms

    [Fact]
    public async Task Registry_Folds_The_Cpp_Synonyms_Onto_The_Primary_Keys()
    {
        // the C++ registerSetting brace lists (launcher/Application.cpp:708-912): every
        // legacy INI spelling answers as its primary entry — and is never an entry of its own
        (string Alias, string Primary)[] pairs =
        [
            ("MCWindowMaximize", "LaunchMaximized"),
            ("MCWindowWidth", "MinecraftWinWidth"),
            ("MCWindowHeight", "MinecraftWinHeight"),
            ("ProxyHostName", "ProxyAddr"),
            ("ProxyUsername", "ProxyUser"),
            ("ProxyPassword", "ProxyPass"),
            ("MinMemoryAlloc", "MinMemAlloc"),
            ("MaxMemoryAlloc", "MaxMemAlloc"),
            ("PreLoadCmd", "PreLoadCommand"),
            ("PreLaunchCmd", "PreLaunchCommand"),
            ("PostExitCmd", "PostExitCommand"),
            ("ResourceURL", "ResourceURLOverride"),
            ("CFKeyOverride", "FlameKeyOverride"),
        ];
        foreach (var (alias, primary) in pairs)
        {
            Assert.Equal(primary, FlintConfigKeys.Canonical(alias));
            var resolved = FlintConfigKeys.Resolve(alias);
            Assert.NotNull(resolved);
            Assert.Equal(primary, resolved.Key);
            Assert.Equal(FlintConfigKeys.Default(primary), FlintConfigKeys.Default(alias));
            Assert.True(FlintConfigKeys.Resolve(alias) == FlintConfigKeys.Resolve(primary));
        }

        // the secret aliases read as secrets (the import redirects them with the primary)
        Assert.True(FlintConfigKeys.IsSecret("ProxyPassword"));
        Assert.True(FlintConfigKeys.IsSecret("CFKeyOverride"));
        // CentralModsDir|ModsDir stays dead: the alias of an unregistered key is
        // unregistered — a leftover alias in an imported INI stays unread in the file
        Assert.Null(FlintConfigKeys.Resolve("CentralModsDir"));
        Assert.Null(FlintConfigKeys.Resolve("ModsDir"));
    }

    [Fact]
    public async Task Import_Folds_The_Legacy_Synonym_Spellings_Onto_The_Primary_Keys()
    {
        // an old Prism cfg can carry the alias spellings — they must land under the
        // primary (record domains; secret aliases redirect with the primary), not drop
        // on the single pass's exact match
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync("""
                                                                             [General]
                                                                             ConfigVersion=1.3
                                                                             MCWindowMaximize=true
                                                                             MCWindowWidth=1024
                                                                             MCWindowHeight=768
                                                                             ProxyHostName=old.corp
                                                                             ProxyUsername=olduser
                                                                             ProxyPassword=oldpass
                                                                             MinMemoryAlloc=2048
                                                                             MaxMemoryAlloc=4096
                                                                             PreLoadCmd=echo preload
                                                                             PreLaunchCmd=echo prelaunch
                                                                             PostExitCmd=echo postexit
                                                                             ResourceURL=https://resources.example
                                                                             CFKeyOverride=cf-old
                                                                             """);
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);

        Assert.True(store.Current.Window.LaunchMaximized);
        Assert.Equal(1024, store.Current.Window.MinecraftWinWidth);
        Assert.Equal(768, store.Current.Window.MinecraftWinHeight);
        Assert.Equal("old.corp", store.Current.Proxy.ProxyAddr);
        Assert.Equal("olduser", store.Current.Proxy.ProxyUser);
        Assert.Equal(2048, store.Current.Memory.MinMemAlloc);
        Assert.Equal(4096, store.Current.Memory.MaxMemAlloc);
        Assert.Equal("echo preload", store.Current.Commands.PreLoadCommand);
        Assert.Equal("echo prelaunch", store.Current.Commands.PreLaunchCommand);
        Assert.Equal("echo postexit", store.Current.Commands.PostExitCommand);
        Assert.Equal("https://resources.example", store.Current.Mirror.ResourceUrlOverride);

        // the secret aliases land under the PRIMARY names — nothing under the aliases
        Assert.Equal("oldpass", secrets.Get("ProxyPass"));
        Assert.Equal("cf-old", secrets.Get("FlameKeyOverride"));
        Assert.Null(secrets.Get("ProxyPassword"));
        Assert.Null(secrets.Get("CFKeyOverride"));
        // and never reach flint.json
        var flintJson = await ConfigPath.ReadAllTextAsync();
        Assert.DoesNotContain("oldpass", flintJson);
        Assert.DoesNotContain("cf-old", flintJson);
    }

    [Fact]
    public async Task Import_Primary_Spelling_Wins_When_A_File_Carries_Both_Spellings()
    {
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync("""
                                                                     [General]
                                                                     MinMemAlloc=1111
                                                                     MinMemoryAlloc=2222
                                                                     ProxyPass=primary-secret
                                                                     ProxyPassword=alias-secret
                                                                     """);
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);

        // INISettingsObject::retrieveValue walks configKeys() primary-first: the alias line
        // drops when the primary spelling is present, regardless of file order
        Assert.Equal(1111, store.Current.Memory.MinMemAlloc);
        Assert.Equal("primary-secret", secrets.Get("ProxyPass"));
    }

    // ------------------------------------------------------------ playtime.cfg probe

    [Fact]
    public async Task Import_Probes_The_DataRoot_PlaytimeCfg_For_The_TotalPlayTime_Pair()
    {
        // the C++ keeps the pair in <data-root>/playtime.cfg (Application.cpp:943-949 —
        // the relative name resolves against the chdir'd data root), never in the cfg chain;
        // a real Prism import takes the pair from the separate file
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync(
            "[General]\nLanguage=zh_CN\n");
        await (paths.DataRoot / "playtime.cfg").WriteAllTextAsync("""
                                                                        [General]
                                                                        TotalPlayTime=654321
                                                                        TotalPlayTimeMigrated=true
                                                                        """);
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.Equal(654321, state.Current.Playtime.Total);
        Assert.True(state.Current.Playtime.Migrated);
        // the ordinary chain keys landed as usual (the probe rides the same one-shot)
        Assert.Equal("zh_CN", store.Current.Language.Language);
    }

    [Fact]
    public async Task Import_PlaytimeCfg_Ouranks_The_In_Chain_Compat_Pair_Per_Member()
    {
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync("""
                                                                     [General]
                                                                     TotalPlayTime=111
                                                                     TotalPlayTimeMigrated=true
                                                                     """);
        // a half-populated playtime.cfg: only the total — the migrated flag falls back to
        // the in-chain branch, member by member
        await (paths.DataRoot / "playtime.cfg").WriteAllTextAsync(
            "[General]\nTotalPlayTime=222\n");
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.Equal(222, state.Current.Playtime.Total); // the file outranks the chain
        Assert.True(state.Current.Playtime.Migrated);    // the chain fills the absent member
    }

    // ------------------------------------------- automatic-java default derivation

    [Fact]
    public async Task Import_Derives_The_Automatic_Java_Pair_From_The_Imported_JavaPath()
    {
        // Application.cpp:768-770 registers the pair with the default "JavaPath is
        // empty", evaluated AFTER the INI loads — a cfg that pins JavaPath while silent on
        // the pair must land false, or the auto-java machinery would override the pinned
        // JVM on the next launch (AutoInstallJava / BaseInstance consult this value)
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync(
            "[General]\nJavaPath=/opt/pinned-jdk\n");
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.False(store.Current.Java.AutomaticJavaSwitch);
        Assert.False(store.Current.Java.AutomaticJavaDownload);
        // the derived pair materialized as EXPLICIT raw members of the roamable file (the
        // launch path reads the resolved fold — with the pair unset it would fall back to
        // the records' `?? true` and override the user's pinned JVM)
        var written = JsonDocument.Parse(await ConfigPath.ReadAllTextAsync()).RootElement;
        Assert.False(written.GetProperty("java").GetProperty("automaticJavaSwitch").GetBoolean());
        Assert.False(written.GetProperty("java").GetProperty("automaticJavaDownload").GetBoolean());

        // the derived pair is set in the raw layer: a re-run reads it set and re-derives
        // nothing (idempotent)
        var bytes = await ConfigPath.ReadAllTextAsync();
        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.Equal(bytes, await ConfigPath.ReadAllTextAsync());
    }

    [Fact]
    public async Task Import_Explicit_Automatic_Java_Keys_Win_Over_The_Derived_Default_Per_Key()
    {
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync("""
                                                                             [General]
                                                                             JavaPath=/opt/pinned-jdk
                                                                             AutomaticJavaSwitch=true
                                                                             """);
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.True(store.Current.Java.AutomaticJavaSwitch);    // explicit — untouched
        Assert.False(store.Current.Java.AutomaticJavaDownload); // derived from the pin
    }

    [Fact]
    public async Task Import_Empty_JavaPath_Keeps_The_Automatic_Java_Pair_True()
    {
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync(
            "[General]\nLanguage=en\n");
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.True(store.Current.Java.AutomaticJavaSwitch);
        Assert.True(store.Current.Java.AutomaticJavaDownload);
    }

    [Fact]
    public async Task Import_Does_Not_Take_A_Chain_Cfg_AutomaticJava_Into_The_Launcher_Record()
    {
        // AutomaticJava is an instance key (docs/reform/LAYERING.md section 3): the INI
        // chain is the launcher-level source, so its AutomaticJava line retires unread —
        // an instance's own flag lives in its instance.cfg import, which this pass does
        // not touch
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync(
            "[General]\nAutomaticJava=false\nLanguage=zh_CN\n");
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();

        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);

        // the recognized keys still land, and the launcher java record carries no
        // automaticJava member at all — the raw file carries only what the chain set, so
        // the java domain does not even materialize (the resolved fold still serves the
        // automatic-java pair's default true)
        Assert.Equal("zh_CN", store.Current.Language.Language);
        var written = JsonDocument.Parse(await ConfigPath.ReadAllTextAsync()).RootElement;
        Assert.False(written.GetProperty("java").TryGetProperty("automaticJava", out _));
        Assert.False(written.GetProperty("java").TryGetProperty("automaticJavaSwitch", out _));
        Assert.True(store.Current.Java.AutomaticJavaSwitch);
    }

    [Fact]
    public async Task Import_Is_Idle_Only_Without_A_Chain_File()
    {
        // no chain file at any root → Idle (neither imported nor unreadable); the projection
        // itself has no guard — a chain file always reports, it just fills nothing on a
        // re-run
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();
        var idle = await FlintConfigImporter.ImportAsync(paths, store, secrets, state);
        Assert.Null(idle.ImportedIni);
        Assert.Null(idle.UnreadableIni);
        Assert.False(store.FilePath.ExistsFile());

        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync("[General]\nLanguage=x\n");
        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
    }

    [Fact]
    public async Task Import_Lands_The_Ini_Values_As_Raw_Members_And_Is_Idempotent()
    {
        // the fresh-install seed is the all-unset record (the merge signal is the raw
        // layer's absence), so every INI key lands as a raw member of its placement file —
        // and nothing else materializes: the seed flip is what lets a fresh install take
        // INI values at all under the absence merge
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "flint.cfg").WriteAllTextAsync("[General]\nRequestTimeout=90\nMinMemAlloc=3072\n");

        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();
        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);

        var roamable = JsonDocument.Parse(await ConfigPath.ReadAllTextAsync()).RootElement;
        Assert.Equal(90, roamable.GetProperty("launcher").GetProperty("requestTimeout").GetInt32());
        Assert.False(roamable.GetProperty("launcher").TryGetProperty("numberOfConcurrentTasks", out _));
        Assert.False(roamable.GetProperty("window").EnumerateObject().Any());
        var local = JsonDocument.Parse(await LocalConfigPath.ReadAllTextAsync()).RootElement;
        Assert.Equal(3072, local.GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
        Assert.False(local.GetProperty("memory").TryGetProperty("maxMemAlloc", out _));

        // a re-run over the now-set members merges on absence: no byte changes
        var roamableBytes = await ConfigPath.ReadAllTextAsync();
        var localBytes = await LocalConfigPath.ReadAllTextAsync();
        Assert.NotNull((await FlintConfigImporter.ImportAsync(paths, store, secrets, state)).ImportedIni);
        Assert.Equal(roamableBytes, await ConfigPath.ReadAllTextAsync());
        Assert.Equal(localBytes, await LocalConfigPath.ReadAllTextAsync());
    }

    [Fact]
    public async Task RunAll_Gates_The_Projection_Half_On_The_Evolution_s_Seal()
    {
        // an evolution half that failed (the local save throws — a directory occupies the
        // file path) leaves no seal: the projection half is skipped entirely, flint-config
        // is not sealed (the INI values would be buried behind it), and the chain file
        // stays on disk for the next run's retry
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync("[General]\nLanguage=zh_CN\n");
        // the pre-layering roamable file carries an explicit non-roaming member, so the
        // evolution really has a local value to save
        await ConfigPath.WriteAllTextAsync("""{"memory":{"minMemAlloc":2048}}""");
        (_dir / ".local" / "flint.json").CreateDirectory();

        var store = NewStore();
        var decisions = NewDecisions();
        var (secrets, state) = await NewSideStoresAsync();
        var run = await FlintMigration.RunAllAsync(paths, decisions, store, secrets, state, [],
            TestInstanceEnvironment.Default(store));

        Assert.Null(run.Config.ImportedIni);                          // the projection never ran
        Assert.Null(run.Config.UnreadableIni);
        Assert.Null(await decisions.ReadAsync(FlintMigration.ConfigSourceName)); // flint-config not sealed
        Assert.True((paths.DataRoot / "prismlauncher.cfg").ExistsFile());
        // the candidate view agrees: no chain file is proposed while the seal is missing
        Assert.Null((await FlintMigration.DetectAsync(paths, decisions, [])).IniChainFile);

        // unblock and re-run: the evolution completes (the stale roamable copy moves
        // home), and the projection runs behind the seal
        (_dir / ".local" / "flint.json").DeleteDirectoryRecursively();
        var second = await FlintMigration.RunAllAsync(paths, decisions, store, secrets, state, [],
            TestInstanceEnvironment.Default(store));
        Assert.EndsWith("prismlauncher.cfg", second.Config.ImportedIni);
        Assert.Equal("zh_CN", store.Current.Language.Language);
        Assert.Equal(2048, store.Current.Memory.MinMemAlloc);
        Assert.Equal(2048, JsonDocument.Parse(await LocalConfigPath.ReadAllTextAsync()).RootElement
            .GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
        Assert.NotNull(await decisions.ReadAsync(FlintMigration.ConfigSourceName));
    }

    [Fact]
    public async Task RunAll_Garbage_Ini_Values_Import_As_Unset_And_The_Instance_Half_Still_Converts()
    {
        // docs/VALIDATION.md section 6 across both halves: a chain file whose values the
        // reads cannot deliver leaves those members unset (the resolved fold carries the
        // defaults, so the commit passes the rules) while the readable members land, and
        // the instance conversion runs in the same pass — nothing fails the run
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync("""
                                                             [General]
                                                             MinMemAlloc=not-a-number
                                                             ProxyPort=banana
                                                             MaxMemAlloc=8192
                                                             Language=zh_CN
                                                             TotalPlayTime=oops
                                                             """);
        var instancesRoot = _dir / "instances";
        var instanceDir = instancesRoot / "garbage-inst";
        instanceDir.CreateDirectory();
        await (instanceDir / "instance.cfg").WriteAllTextAsync("[General]\nname=Garbage Inst\n");

        var store = NewStore();
        var decisions = NewDecisions();
        var (secrets, state) = await NewSideStoresAsync();
        var run = await FlintMigration.RunAllAsync(paths, decisions, store, secrets, state, [instancesRoot],
            TestInstanceEnvironment.Default(store));

        // the config half committed over the garbage values (the projection left them
        // unset — no rule violation, no refusal) and the readable members landed
        Assert.EndsWith("prismlauncher.cfg", run.Config.ImportedIni);
        Assert.Empty(run.Config.Rejected);
        Assert.Equal(512, store.Current.Memory.MinMemAlloc);
        Assert.Equal(8080, store.Current.Proxy.ProxyPort);
        Assert.Equal(8192, store.Current.Memory.MaxMemAlloc);
        Assert.Equal("zh_CN", store.Current.Language.Language);
        Assert.Equal(0, state.Current.Playtime.Total); // the unparsable trio lands the default

        // the instance half ran alongside
        Assert.Equal(1, run.Instances.Converted);
        Assert.Equal(0, run.Instances.Failed);
    }

    [Fact]
    public async Task RunAll_Drops_The_Values_The_Rules_Refuse_And_Reports_Them()
    {
        // a value that READS but breaks a rule is not imported (docs/VALIDATION.md section
        // 6): its member keeps the value it had, the rest of the file lands, and the run
        // names every value it dropped — the half completes instead of idling
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync("""
                                                             [General]
                                                             MinMemAlloc=4
                                                             ProxyPort=99999
                                                             ProxyType=Bogus
                                                             MaxMemAlloc=8192
                                                             Language=zh_CN
                                                             """);
        var instancesRoot = _dir / "instances";
        var instanceDir = instancesRoot / "violating-inst";
        instanceDir.CreateDirectory();
        await (instanceDir / "instance.cfg").WriteAllTextAsync(
            "[General]\nname=Violating Inst\nOverrideMemory=true\nMaxMemAlloc=9999999\nOverrideJavaArgs=true\nJvmArgs=-Xmx2G\n");

        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();
        var run = await FlintMigration.RunAllAsync(paths, NewDecisions(), store, secrets, state, [instancesRoot],
            TestInstanceEnvironment.Default(store));

        // the config half completed and reports the three refused values by key
        Assert.EndsWith("prismlauncher.cfg", run.Config.ImportedIni);
        Assert.Equal(
            new[] { "MinMemAlloc", "ProxyPort", "ProxyType" },
            run.Config.Rejected.Select(static value => value.Key).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("4", run.Config.Rejected.Single(static value => value.Key == "MinMemAlloc").Value);

        // the refused members keep their defaults; everything readable landed
        Assert.Equal(512, store.Current.Memory.MinMemAlloc);
        Assert.Equal(8080, store.Current.Proxy.ProxyPort);
        Assert.Equal("None", store.Current.Proxy.ProxyType);
        Assert.Equal(8192, store.Current.Memory.MaxMemAlloc);
        Assert.Equal("zh_CN", store.Current.Language.Language);

        // the instance half converted too: its refused value is reported and left unset,
        // the readable one landed
        Assert.Equal(1, run.Instances.Converted);
        var refused = Assert.Single(run.Instances.Rejected);
        Assert.Equal("MaxMemAlloc", refused.Key);
        Assert.Contains("violating-inst", refused.Source);
        var converted = await InstanceSettingsStore.CreateAsync(instanceDir, TestInstanceEnvironment.Default(store));
        Assert.Null(converted.Current.Launch.Memory.MaxMemAlloc);
        Assert.Equal("-Xmx2G", converted.Current.Launch.Java.JvmArgs);
    }

    [Fact]
    public async Task RunAll_Drops_The_Side_Of_A_Reversed_Memory_Pair_And_Reports_It()
    {
        // the memory pair rule names the maximum, whichever side of the pair moved
        // (docs/VALIDATION.md section 6): the maximum goes back first, and when that
        // leaves the pair reversed the minimum is the value the import drops
        var paths = Paths;
        paths.DataRoot.CreateDirectory();
        await (paths.DataRoot / "prismlauncher.cfg").WriteAllTextAsync(
            "[General]\nMinMemAlloc=6144\nMaxMemAlloc=2048\nLanguage=zh_CN\n");
        var store = NewStore();
        var (secrets, state) = await NewSideStoresAsync();
        var run = await FlintMigration.RunAllAsync(paths, NewDecisions(), store, secrets, state, [],
            TestInstanceEnvironment.Default(store));

        var refused = Assert.Single(run.Config.Rejected);
        Assert.Equal("MinMemAlloc", refused.Key);
        Assert.Equal("6144", refused.Value);

        // the pair landed rule-conforming, and the rest of the file with it
        Assert.Equal(512, store.Current.Memory.MinMemAlloc);
        Assert.Equal(2048, store.Current.Memory.MaxMemAlloc);
        Assert.Equal("zh_CN", store.Current.Language.Language);
    }
}

// ------------------------------------------------------------- wire rerouting (API level)

[Collection("LauncherJars")]
public class SettingsSecretReroutingApiTests
{
    private static async Task<JsonElement> GetGroups(FlintApiHost host)
    {
        var response = await host.GetAsync("/api/v1/settings");
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("groups").Clone();
    }

    [Fact]
    public async Task Secret_Trio_Round_Trips_Through_The_Store_Never_Through_FlintJson()
    {
        await using var host = await FlintApiHost.StartAsync();
        // the home layout (--home-dir): flint.json lives under <home>/config, the secret
        // store under <home>/data
        var configPath = Path.Combine(host.HomeDir, "config", "flint.json");
        var secretsPath = Path.Combine(host.HomeDir, "data", "secrets.json");

        var put = await host.PutAsync("/api/v1/settings", new
        {
            group = "proxy",
            values = new Dictionary<string, object>
            {
                ["ProxyType"] = "HTTP",
                ["ProxyUser"] = "corpus",
                ["ProxyPass"] = "hunter2",
            },
        });
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        var apiPut = await host.PutAsync("/api/v1/settings", new
        {
            group = "api",
            values = new Dictionary<string, object>
            {
                ["ModrinthToken"] = "mr-token",
                ["FlameKeyOverride"] = "flame-key",
            },
        });
        Assert.Equal(HttpStatusCode.NoContent, apiPut.StatusCode);

        // GET serves the stored secrets (the wire contract is unchanged for the host)
        var groups = await GetGroups(host);
        Assert.Equal("hunter2", groups.GetProperty("proxy").GetProperty("ProxyPass").GetString());
        Assert.Equal("mr-token", groups.GetProperty("api").GetProperty("ModrinthToken").GetString());
        Assert.Equal("flame-key", groups.GetProperty("api").GetProperty("FlameKeyOverride").GetString());

        // the secrets live ONLY in secrets.json — the config files carry no secret fields
        var flintJson = File.Exists(configPath) ? await File.ReadAllTextAsync(configPath) : "";
        Assert.DoesNotContain("hunter2", flintJson);
        Assert.DoesNotContain("mr-token", flintJson);
        Assert.DoesNotContain("flame-key", flintJson);
        var secretsJson = await File.ReadAllTextAsync(secretsPath);
        Assert.Contains("hunter2", secretsJson);
        Assert.Contains("mr-token", secretsJson);
        Assert.Contains("flame-key", secretsJson);
        // the non-secret proxy keys are the typed stack's business, and the proxy is
        // non-roaming: they land in .local/flint.json (docs/reform/LAYERING.md section 3)
        var localConfigPath = Path.Combine(host.HomeDir, "data", ".local", "flint.json");
        var localFlintJson = await File.ReadAllTextAsync(localConfigPath);
        Assert.Contains("proxyType", localFlintJson);
        Assert.Contains("proxyUser", localFlintJson);
        // the raw layer: the group carried no roamable key, so the roamable file was never
        // materialized (a file that does not exist IS the all-unset state)
        Assert.False(File.Exists(configPath));

        // clearing: an empty PUT deletes the stored secret and GET reports ""
        var clear = await host.PutAsync("/api/v1/settings", new
        {
            group = "proxy",
            values = new Dictionary<string, object> { ["ProxyPass"] = "" },
        });
        Assert.Equal(HttpStatusCode.NoContent, clear.StatusCode);
        // the stored secret is gone from secrets.json too
        Assert.DoesNotContain("hunter2", await File.ReadAllTextAsync(secretsPath));
        groups = await GetGroups(host);
        Assert.Equal("", groups.GetProperty("proxy").GetProperty("ProxyPass").GetString());
    }

    [Fact]
    public async Task Wire_Shape_Is_Unchanged_Group_Keys_And_Values()
    {
        await using var host = await FlintApiHost.StartAsync();
        var groups = await GetGroups(host);

        // the nine groups survive with the same membership (the wire keys stay)
        var expectedGroups = new[]
        {
            "launcher", "minecraft", "java", "dirs", "language", "meta", "proxy", "api", "tools",
        };
        foreach (var group in expectedGroups)
        {
            Assert.True(groups.TryGetProperty(group, out _), $"missing group '{group}'");
        }

        // spot defaults (the record property defaults are the single source)
        Assert.Equal(1, groups.GetProperty("launcher").GetProperty("NumberOfManualRetries").GetInt32());
        Assert.True(groups.GetProperty("launcher").GetProperty("ConsoleOverflowStop").GetBoolean());
        Assert.Equal("Name", groups.GetProperty("launcher").GetProperty("InstSortMode").GetString());
        Assert.Equal(512, groups.GetProperty("minecraft").GetProperty("MinMemAlloc").GetInt32());
        Assert.Equal("", groups.GetProperty("java").GetProperty("JavaPath").GetString());
        // AutomaticJava is the instance-level flag — retired from the launcher view
        Assert.False(groups.GetProperty("java").TryGetProperty("AutomaticJava", out _));
        // CentralModsDir is unregistered and gone from the wire
        Assert.False(groups.GetProperty("dirs").TryGetProperty("CentralModsDir", out _));
        Assert.Equal("", groups.GetProperty("proxy").GetProperty("ProxyPass").GetString());
        Assert.Equal(3, groups.GetProperty("api").GetProperty("PastebinType").GetInt32());

        // an unknown key is still rejected
        var unknown = await host.PutAsync("/api/v1/settings", new
        {
            group = "launcher",
            values = new Dictionary<string, object> { ["NotAKey"] = 1 },
        });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("unknown_setting", JsonDocument.Parse(await unknown.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetProperty("code").GetString());
    }
}
