// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests for the playtime.json store's absorb of a pre-layering instance-state.json: the
// trio is taken only until playtime.json exists, the legacy file stays in place, and the
// absorb is best effort — an IO failure never escapes the store constructor and the next
// construction retries.

using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Instances;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class InstancePlaytimeStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"flint-playtime-{Guid.NewGuid():N}");
    private readonly string _instancesDir;
    private readonly string _instanceDir;

    public InstancePlaytimeStoreTests()
    {
        Directory.CreateDirectory(_root);
        _instancesDir = Path.Combine(_root, "instances");
        _instanceDir = Path.Combine(_instancesDir, "inst");
        Directory.CreateDirectory(_instanceDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private AbsolutePath InstanceRoot => new(_instanceDir);
    private AbsolutePath PlaytimePath => InstanceRoot / "playtime.json";
    private AbsolutePath LegacyPath => InstanceRoot / "instance-state.json";

    private Task<InstancePlaytimeStore> NewStoreAsync() =>
        InstancePlaytimeStore.CreateAsync(InstanceRoot, TestInstanceEnvironment.Default());

    [Fact]
    public async Task FirstLoad_Absorbs_The_Legacy_Trio_And_Lands_It_Through_The_Write_Path()
    {
        await LegacyPath.WriteAllTextAsync(
            """{"stateVersion":1,"lastLaunchTime":1700000000000,"lastTimePlayed":120,"totalTimePlayed":3600}""");

        var store = await NewStoreAsync();

        // the trio rides store.Update: the in-memory snapshot AND playtime.json on disk
        Assert.Equal(1700000000000, store.Current.LastLaunchTime);
        Assert.Equal(120, store.Current.LastTimePlayed);
        Assert.Equal(3600, store.Current.TotalTimePlayed);
        Assert.True(store.Exists);
        var stored = JsonSerializer.Deserialize(await PlaytimePath.ReadAllTextAsync(),
            StoreJsonContext.Default.InstancePlaytimeFile);
        Assert.NotNull(stored);
        Assert.Equal(3600, stored.TotalTimePlayed);

        // read-and-migrate: the legacy file stays in place, byte for byte, and a later
        // construction reads playtime.json only (the legacy value never wins again)
        var legacyBefore = await LegacyPath.ReadAllTextAsync();
        var reloaded = await NewStoreAsync();
        Assert.Equal(3600, reloaded.Current.TotalTimePlayed);
        Assert.Equal(legacyBefore, await LegacyPath.ReadAllTextAsync());
    }

    [Fact]
    public async Task An_Existing_Playtime_File_Is_Never_Overwritten_By_The_Legacy_Value()
    {
        await PlaytimePath.WriteAllTextAsync(
            """{"stateVersion":1,"lastLaunchTime":111,"lastTimePlayed":22,"totalTimePlayed":33}""");
        await LegacyPath.WriteAllTextAsync(
            """{"stateVersion":1,"lastLaunchTime":1700000000000,"lastTimePlayed":120,"totalTimePlayed":3600}""");

        var store = await NewStoreAsync();

        Assert.Equal(111, store.Current.LastLaunchTime);
        Assert.Equal(33, store.Current.TotalTimePlayed);
        var stored = JsonSerializer.Deserialize(await PlaytimePath.ReadAllTextAsync(),
            StoreJsonContext.Default.InstancePlaytimeFile);
        Assert.NotNull(stored);
        Assert.Equal(33, stored.TotalTimePlayed); // untouched bytes
        Assert.True(LegacyPath.ExistsFile()); // and the legacy file still sits beside it
    }

    [Fact]
    public async Task The_Absorb_Runs_The_Legacy_Trio_Through_The_Evolution_Gate()
    {
        // an older-schema legacy payload is stamped up exactly like the store's own load:
        // the playtime.json the absorb lands carries the current version, not the legacy one
        await LegacyPath.WriteAllTextAsync(
            """{"stateVersion":0,"lastLaunchTime":1700000000000,"lastTimePlayed":120,"totalTimePlayed":3600}""");

        var store = await NewStoreAsync();

        Assert.Equal(InstancePlaytimeFile.CurrentVersion, store.Current.StateVersion);
        Assert.Equal(3600, store.Current.TotalTimePlayed);
        var stored = JsonSerializer.Deserialize(await PlaytimePath.ReadAllTextAsync(),
            StoreJsonContext.Default.InstancePlaytimeFile);
        Assert.NotNull(stored);
        Assert.Equal(InstancePlaytimeFile.CurrentVersion, stored.StateVersion);
    }

    [Fact]
    public async Task The_Absorb_Hands_A_Newer_Legacy_Stamp_To_The_Downgrade_Policy()
    {
        // the same downgrade policy as the store's own load: a newer stamp stays visible
        // (the evolve owner decides), it is not papered over with the current version
        await LegacyPath.WriteAllTextAsync(
            """{"stateVersion":2,"totalTimePlayed":3600}""");

        var store = await NewStoreAsync();

        Assert.Equal(2, store.Current.StateVersion);
        Assert.Equal(3600, store.Current.TotalTimePlayed);
    }

    [Fact]
    public async Task An_IO_Failure_Skips_The_Absorb_And_The_Next_Construction_Retries()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // posix chmod-based negative case
        }

        await (InstanceRoot / "instance.json").WriteAllTextAsync(
            """{"identity":{"name":"Inst","uuid":"0123456789abcdef0123456789abcdef"}}""");
        await LegacyPath.WriteAllTextAsync(
            """{"stateVersion":1,"lastTimePlayed":120,"totalTimePlayed":3600}""");

        var unixMode = File.GetUnixFileMode(_instanceDir);
        File.SetUnixFileMode(_instanceDir,
            UnixFileMode.UserRead | UnixFileMode.UserExecute); // no write anywhere
        try
        {
            // the store constructor must not throw (the host's fail-fast startup load and
            // the watcher reconcile construct stores without per-instance isolation): the
            // absorb's save fails, so playtime.json does not exist and the legacy file is
            // intact (nothing is materialized over the pending trio)
            var store = await NewStoreAsync();
            Assert.False(store.Exists);
            Assert.True(LegacyPath.ExistsFile());
            Assert.False(PlaytimePath.ExistsFile());

            // the startup shape of the same contract: the list loads the instance over the
            // unabsorbable state file without a failure
            var global = new TestGlobalSettings();
            var list = global.BareInstanceList(_instancesDir);
            Assert.Equal(InstListError.NoError, await list.LoadListAsync());
            Assert.NotNull(list.GetInstanceById("inst"));
            Assert.False(PlaytimePath.ExistsFile());
            Assert.True(LegacyPath.ExistsFile());

            // the gate is "only until the file exists": once the directory accepts writes
            // again, the next construction absorbs the still-present legacy trio
            File.SetUnixFileMode(_instanceDir, unixMode);
            var retry = await NewStoreAsync();
            Assert.Equal(3600, retry.Current.TotalTimePlayed);
            Assert.True(retry.Exists);
        }
        finally
        {
            File.SetUnixFileMode(_instanceDir, unixMode);
        }
    }

    [Fact]
    public async Task A_Failed_Absorb_Is_Not_Papered_Over_By_The_Materialized_Default()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // posix chmod-based negative case
        }

        await LegacyPath.WriteAllTextAsync(
            """{"stateVersion":1,"lastTimePlayed":120,"totalTimePlayed":3600}""");

        var unixMode = File.GetUnixFileMode(_instanceDir);
        File.SetUnixFileMode(_instanceDir,
            UnixFileMode.UserRead | UnixFileMode.UserExecute); // no write anywhere
        InstancePlaytimeStore store;
        try
        {
            store = await NewStoreAsync(); // the absorb fails and stays pending
        }
        finally
        {
            File.SetUnixFileMode(_instanceDir, unixMode);
        }

        // any settings write of the same store materializes playtime.json at this point; the
        // pending trio must win, or the file would exist before the retry and the absorb
        // would never run again
        await store.EnsureMaterializedAsync();
        Assert.False(store.Exists);
        Assert.False(PlaytimePath.ExistsFile());
        Assert.True(LegacyPath.ExistsFile());

        // the next construction takes the still-present trio
        var retry = await NewStoreAsync();
        Assert.Equal(3600, retry.Current.TotalTimePlayed);
        Assert.True(retry.Exists);
    }
}
