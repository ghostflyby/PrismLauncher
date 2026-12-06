// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests for the typed instance settings stack (the SettingsObject shape over
// flint.json -> settings.json + .local/settings.json + instance.json): fold resolution,
// the derived gates, the passthrough pair, the per-key placement routing, persistence and
// the state-trio routing. The former C++ INISettingsObject surface is not ported (Flint
// never writes an INI).

using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class SettingsObjectTests : IDisposable
{
    private readonly AbsolutePath _root = new(Path.Combine(Path.GetTempPath(), $"flint-settings-{Guid.NewGuid():N}"));

    public SettingsObjectTests()
    {
        _root.CreateDirectory();
    }

    public void Dispose()
    {
        try
        {
            _root.DeleteDirectoryRecursively();
        }
        catch (DirectoryNotFoundException) { }
    }

    private AbsolutePath JsonPath => _root / "instance.json";

    private AbsolutePath SettingsPath => _root / "settings.json";

    private AbsolutePath LocalSettingsPath => _root / ".local" / "settings.json";

    private InstanceJsonSettingsObject Settings(FlintConfigStore? user = null) =>
        // the fixture's synchronous gateway: the files are read when the adapter is returned
        InstanceJsonSettingsObject.CreateAsync(_root, new InstanceEnvironment(user?.Monitor, TestValidation.Validation,
                NullLoggerFactory.Instance))
            .GetAwaiter().GetResult();

    /// <summary>A user layer with one non-default member (the fold's lower layer).</summary>
    private async Task<FlintConfigStore> UserWithAsync(string key, object? value)
    {
        var user = await TestGlobalSettings.CreateStoreAsync();
        await user.SetAsync(key, value);
        return user;
    }

    [Fact]
    public async Task RegisterSetGetReset_PersistsToTheSettingsFileOfItsPlacement()
    {
        var settings = Settings();
        settings.RegisterSetting("MaxMemAlloc", 4096);

        Assert.Equal(4096, Variant.AsInt(settings.Get("MaxMemAlloc"))); // user-layer default

        // memory is machine-bound (docs/reform/LAYERING.md section 3): .local/settings.json
        Assert.True(await settings.SetAsync("MaxMemAlloc", 8192));
        Assert.Equal(8192, Variant.AsInt(settings.Get("MaxMemAlloc")));
        Assert.True(LocalSettingsPath.ExistsFile());
        Assert.False(SettingsPath.ExistsFile());
        Assert.Equal(8192, SettingsFileOf(LocalSettingsPath).Launch.Memory.MaxMemAlloc);
        Assert.False((_root / "instance.cfg").ExistsFile());

        await settings.ResetAsync("MaxMemAlloc");
        Assert.Equal(4096, Variant.AsInt(settings.Get("MaxMemAlloc")));
        Assert.Null(SettingsFileOf(LocalSettingsPath).Launch.Memory.MaxMemAlloc);
    }

    [Fact]
    public async Task Fold_UnsetMember_InheritsTheUserLayer()
    {
        var user = await UserWithAsync("MaxMemAlloc", 6144);
        var settings = Settings(user);
        settings.RegisterSetting("MaxMemAlloc", 4096);

        // instance layer unset -> the user layer's live value
        Assert.Equal(6144, Variant.AsInt(settings.Get("MaxMemAlloc")));

        // the user layer changing under the instance reflects immediately (live store)
        await user.SetAsync("MaxMemAlloc", 7168);
        Assert.Equal(7168, Variant.AsInt(settings.Get("MaxMemAlloc")));

        // instance layer set -> wins over the user layer
        await settings.SetAsync("MaxMemAlloc", 1024);
        Assert.Equal(1024, Variant.AsInt(settings.Get("MaxMemAlloc")));

        // reset -> member null -> inherits again
        await settings.ResetAsync("MaxMemAlloc");
        Assert.Equal(7168, Variant.AsInt(settings.Get("MaxMemAlloc")));
    }

    [Fact]
    public async Task Gates_AreDerivedFromSetMembers_And_Clear_Whole_To_The_Settings_Files()
    {
        var settings = Settings();
        settings.RegisterSetting("OverrideMemory", false);
        settings.RegisterSetting("MaxMemAlloc", 4096);

        Assert.False(Variant.AsBool(settings.Get("OverrideMemory")));

        // the old GUI/task pattern (gate write then member write): the gate write is a no-op,
        // the member write IS the override
        await settings.SetAsync("OverrideMemory", true);
        Assert.False(Variant.AsBool(settings.Get("OverrideMemory")));
        await settings.SetAsync("MaxMemAlloc", 1024);
        Assert.True(Variant.AsBool(settings.Get("OverrideMemory")));

        // gate-write false clears the family back to inheritance — one commit of the file
        // the family lives in (docs/reform/LAYERING.md section 1)
        await settings.SetAsync("OverrideMemory", false);
        Assert.False(Variant.AsBool(settings.Get("OverrideMemory")));
        Assert.Equal(4096, Variant.AsInt(settings.Get("MaxMemAlloc")));
        Assert.Null(SettingsFileOf(LocalSettingsPath).Launch.Memory.MaxMemAlloc);

        // a fresh adapter reloads the cleared family: nothing left to override with
        var reloaded = Settings();
        reloaded.RegisterSetting("OverrideMemory", false);
        Assert.False(Variant.AsBool(reloaded.Get("OverrideMemory")));
    }

    [Fact]
    public async Task Passthrough_Pair_ReadsTheUserLayer_AndDropsInstanceWrites()
    {
        // a valid non-default user value (the refusing write rejects an out-of-range seed)
        var user = await UserWithAsync("ConsoleMaxLines", 20000);
        var settings = Settings(user);
        settings.RegisterSetting("ConsoleMaxLines", 100000);
        settings.RegisterSetting("ConsoleOverflowStop", true);

        // the pair is non-layered — the instance layer cannot carry it
        Assert.Equal(20000, Variant.AsInt(settings.Get("ConsoleMaxLines")));
        await settings.SetAsync("ConsoleMaxLines", 77);
        Assert.Equal(20000, Variant.AsInt(settings.Get("ConsoleMaxLines")));

        // the dropped write lands in no instance file — not the descriptor, not the
        // settings pair, not the trio's home
        Assert.False(JsonPath.ExistsFile());
        Assert.False(SettingsPath.ExistsFile());
        Assert.False(LocalSettingsPath.ExistsFile());
        Assert.False((_root / "playtime.json").ExistsFile());
    }

    [Fact]
    public async Task ChangeEvents_Fire()
    {
        var settings = Settings();
        settings.RegisterSetting("name", "Unnamed Instance");

        Setting? changed = null;
        object? newValue = null;
        settings.SettingChanged += (s, v) =>
        {
            changed = s;
            newValue = v;
        };
        Setting? reset = null;
        settings.SettingReset += s => reset = s;

        await settings.SetAsync("name", "Renamed");
        Assert.Equal("name", changed?.Id);
        Assert.Equal("Renamed", newValue);

        await settings.ResetAsync("name");
        Assert.Equal("name", reset?.Id);
    }

    [Fact]
    public async Task StateTrio_RoutesToPlaytimeFile()
    {
        var settings = Settings();
        settings.RegisterSetting("lastLaunchTime", 0L);
        settings.RegisterSetting("lastTimePlayed", 0L);
        settings.RegisterSetting("totalTimePlayed", 0L);

        Assert.Equal(0L, Variant.AsLong(settings.Get("lastLaunchTime")));
        await settings.SetAsync("lastLaunchTime", 1700000000000L);
        await settings.SetAsync("totalTimePlayed", 3600L);
        await settings.SetAsync("lastTimePlayed", 120L);

        // the trio NEVER lands in instance.json — it is playtime.json
        Assert.False(JsonPath.ExistsFile());
        Assert.True((_root / "playtime.json").ExistsFile());

        // a fresh adapter reloads the trio from the playtime file
        var reloaded = Settings();
        reloaded.RegisterSetting("lastLaunchTime", 0L);
        reloaded.RegisterSetting("lastTimePlayed", 0L);
        reloaded.RegisterSetting("totalTimePlayed", 0L);
        Assert.Equal(1700000000000L, Variant.AsLong(reloaded.Get("lastLaunchTime")));
        Assert.Equal(3600L, Variant.AsLong(reloaded.Get("totalTimePlayed")));
        Assert.Equal(120L, Variant.AsLong(reloaded.Get("lastTimePlayed")));
    }

    [Fact]
    public async Task UpdateValue_Runs_Over_The_File_Not_A_Stale_Snapshot()
    {
        var settings = Settings();
        settings.RegisterSetting("totalTimePlayed", 0L);
        await settings.SetAsync("totalTimePlayed", 120L);

        // an outside writer lands a newer value since the store's last read: the mapping
        // must see it, not the snapshot from before the edit
        await (_root / "playtime.json").WriteAllTextAsync("""{"stateVersion":1,"totalTimePlayed":500}""");

        Assert.True(await settings.UpdateValueAsync("totalTimePlayed", current => Variant.AsLong(current) + 30L));
        Assert.Equal(530L, Variant.AsLong(settings.Get("totalTimePlayed")));
        Assert.Equal(530L, JsonSerializer.Deserialize((_root / "playtime.json").ReadAllText(),
            StoreJsonContext.Default.InstancePlaytimeFile)!.TotalTimePlayed);
    }

    [Fact]
    public async Task Legacy_Cfg_Converts_Eagerly_The_Cfg_Stays_Unwritten()
    {
        (_root / "instance.cfg").WriteAllLines(
        [
            "[General]",
            "name=Legacy",
            "uuid=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "OverrideWindow=true",
            "MinecraftWinWidth=1280",
        ]);

        // the migration pass materializes the instance layer before the store reads it
        await TestLegacyConversion.ConvertOneAsync(_root);
        var settings = Settings();
        settings.RegisterSetting("name", "Unnamed Instance");
        settings.RegisterSetting("notes", "");
        Assert.Equal("Legacy", Variant.AsString(settings.Get("name")));
        Assert.True(JsonPath.ExistsFile());
        Assert.Contains("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", await JsonPath.ReadAllTextAsync());
        // the converted config lands in its placement's file (docs/reform/LAYERING.md
        // section 3): the window family roams
        Assert.True(SettingsPath.ExistsFile());
        Assert.Equal(1280, SettingsFileOf(SettingsPath).Launch.Window.MinecraftWinWidth);

        // writes update the file their key's placement owns; the cfg stays read-only forever
        var cfgBefore = await (_root / "instance.cfg").ReadAllTextAsync();
        await settings.SetAsync("notes", "now flint");
        Assert.Contains("now flint", await JsonPath.ReadAllTextAsync());
        settings.RegisterSetting("MinecraftWinHeight", 480);
        await settings.SetAsync("MinecraftWinHeight", 720);
        Assert.Equal(720, SettingsFileOf(SettingsPath).Launch.Window.MinecraftWinHeight);
        Assert.Equal(cfgBefore, await (_root / "instance.cfg").ReadAllTextAsync());
    }

    [Fact]
    public async Task A_Fresh_Instance_s_First_Write_Stamps_The_Descriptor_And_Lands_No_Settings_File()
    {
        // a fresh instance has no settings.json until its first config write (docs/reform/
        // LAYERING.md section 8): creation only lands the descriptor — stamped with the
        // current format version by the descriptor store's first write
        var settings = Settings();
        settings.RegisterSetting("name", "Unnamed Instance");
        settings.RegisterSetting("notes", "");

        await settings.SetAsync("name", "Fresh Inst");

        Assert.True(JsonPath.ExistsFile());
        using (var doc = JsonDocument.Parse(await JsonPath.ReadAllTextAsync()))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("formatVersion").GetInt32());
            Assert.Equal("Fresh Inst", doc.RootElement.GetProperty("identity").GetProperty("name").GetString());
        }

        Assert.False(SettingsPath.ExistsFile());
        Assert.False(LocalSettingsPath.ExistsFile());
    }

    /// <summary>The settings file parsed at the store's own record (the files are indented
    /// typed JSON — the assertions here stay at parse level).</summary>
    private static InstanceSettingsFile SettingsFileOf(AbsolutePath path) =>
        JsonSerializer.Deserialize(path.ReadAllText(), StoreJsonContext.Default.InstanceSettingsFile)
        ?? throw new InvalidOperationException($"'{path.Value}' did not parse");
}
