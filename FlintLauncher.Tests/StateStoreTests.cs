// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Diagnostics;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public sealed class StateStoreTests : IDisposable
{
    private readonly AbsolutePath _dir = Temporary.SystemTempDirectory() / $"flint-statestore-{Guid.NewGuid():N}";

    public StateStoreTests() => _dir.CreateDirectory();

    public void Dispose()
    {
        try
        {
            _dir.DeleteDirectoryRecursively();
        }
        catch (DirectoryNotFoundException) { }
    }

    private Task<StateStore<InstancePlaytimeFile>> NewStoreAsync() =>
        StateStore<InstancePlaytimeFile>.CreateAsync(new StateStoreOptions<InstancePlaytimeFile>
        {
            Path = _dir / "playtime.json",
            Default = () => new InstancePlaytimeFile(),
            Format = StateFormat<InstancePlaytimeFile>.Json(StoreJsonContext.Default.InstancePlaytimeFile),
        });

    [Fact]
    public async Task The_Consumer_Ends_Once_The_Queue_Is_Drained_And_The_Next_Job_Starts_Another()
    {
        var store = await NewStoreAsync();
        await IdleAsync(store);
        Assert.False(store.ConsumerIsRunning);

        // a job enqueued while the last consumer is still ending is not stranded
        for (var played = 1L; played <= 200; played++)
        {
            var landed = await store.UpdateAsync(state => state with { TotalTimePlayed = played });
            Assert.Equal(played, landed.TotalTimePlayed);
        }

        await IdleAsync(store);
        Assert.False(store.ConsumerIsRunning);
        Assert.Equal(200, store.Current.TotalTimePlayed);
        Assert.Equal(200, (await StateFormat<InstancePlaytimeFile>.Json(
            StoreJsonContext.Default.InstancePlaytimeFile).Read(_dir / "playtime.json"))!.TotalTimePlayed);
    }

    [Fact]
    public async Task Idle_Stores_Keep_No_Thread()
    {
        var before = Process.GetCurrentProcess().Threads.Count;
        for (var i = 0; i < 200; i++)
        {
            var store = await NewStoreAsync();
            await store.UpdateAsync(state => state with { TotalTimePlayed = i });
            await IdleAsync(store);
        }

        var after = Process.GetCurrentProcess().Threads.Count;
        Assert.True(after - before < 50, $"{after - before} threads more after 200 idle stores");
    }

    private static async Task IdleAsync(StateStore<InstancePlaytimeFile> store)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (store.ConsumerIsRunning)
        {
            Assert.True(DateTime.UtcNow < deadline, "the consumer thread did not end");
            await Task.Delay(10);
        }
    }
}
