// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// playtime.json: the per-instance time trio — lastLaunchTime / lastTimePlayed /
// totalTimePlayed — roamable data (docs/reform/LAYERING.md section 5), no longer among
// the machine-local state files, aligned with the launcher-state.json shape (one
// TypedJsonFile, stateVersion evolution, atomic writes). The C++ kept these inside
// instance.cfg (mixed into the settings plane); they are data, not configuration, and
// never participate in the layer stack.

using Microsoft.Extensions.Logging;
using TruePath;

namespace FlintLauncher.Core.Config;

/// <summary>The playtime.json record. Milliseconds/seconds semantics match the
/// C++ exactly: LastLaunchTime is ms-since-epoch, the played durations are seconds.</summary>
public sealed record InstancePlaytimeFile : IStateVersioned
{
    public const int CurrentVersion = 1;

    public int StateVersion { get; init; } = CurrentVersion;
    public long LastLaunchTime { get; init; }
    public long LastTimePlayed { get; init; }
    public long TotalTimePlayed { get; init; }
}

/// <summary>The playtime.json store: one state file per instance directory, read through
/// the stateVersion gate and updated atomically. <see cref="AbsorbLegacyFileAsync"/> takes
/// the trio of a pre-layering instance-state.json beside it (best effort, never after
/// playtime.json exists).</summary>
public sealed class InstancePlaytimeStore
{
    private readonly StateStore<InstancePlaytimeFile> _store;
    private readonly AbsolutePath _legacyPath;
    private readonly ILogger _logger;

    private InstancePlaytimeStore(AbsolutePath filePath, AbsolutePath legacyPath,
        StateStore<InstancePlaytimeFile> store, ILogger logger)
    {
        FilePath = filePath;
        _legacyPath = legacyPath;
        _store = store;
        _logger = logger;
    }

    /// <summary>Reads playtime.json and returns the store over it. The trio of a pre-layering
    /// instance-state.json beside it is taken before the factory returns.</summary>
    public static async Task<InstancePlaytimeStore> CreateAsync(AbsolutePath instanceRoot, InstanceEnvironment environment)
    {
        var filePath = instanceRoot / "playtime.json";
        var store = await StateStore<InstancePlaytimeFile>.CreateAsync(new StateStoreOptions<InstancePlaytimeFile>
        {
            Path = filePath,
            Default = CurrentDefault,
            Format = StateFormat<InstancePlaytimeFile>.Json(StoreJsonContext.Default.InstancePlaytimeFile),
            Evolve = payload => payload is null ? null : Evolve(payload.StateVersion, payload),
        });
        var playtime = new InstancePlaytimeStore(filePath, instanceRoot / "instance-state.json", store,
            environment.LoggerFactory.CreateLogger<InstancePlaytimeStore>());
        await playtime.AbsorbLegacyFileAsync();
        return playtime;
    }

    /// <summary>The current snapshot. Treat as immutable — mutate through
    /// <see cref="UpdateAsync"/>.</summary>
    public InstancePlaytimeFile Current => _store.Current;

    public AbsolutePath FilePath { get; }

    public static InstancePlaytimeFile CurrentDefault() => new() { StateVersion = InstancePlaytimeFile.CurrentVersion };

    /// <summary>Whether the playtime file was there at the store's last read — false means
    /// the snapshot is the default and nothing was persisted.</summary>
    public bool Exists => _store.Exists;

    /// <summary>Take the trio of a pre-layering instance-state.json beside the (still
    /// missing) playtime.json, through the ordinary write path. The legacy value is taken
    /// only until this store's file exists, and the legacy file stays in place, so a skipped
    /// absorb retries at the next start. Best effort: a failure logs one warning and leaves
    /// the retry to the next start.</summary>
    private async Task AbsorbLegacyFileAsync()
    {
        if (Exists)
        {
            return;
        }

        try
        {
            // the legacy file carries the same record shape under the old name, through the
            // same stateVersion gate; an unreadable one yields null and keeps waiting
            var read = StateFormat<InstancePlaytimeFile>.Json(StoreJsonContext.Default.InstancePlaytimeFile).Read;
            if (await read(_legacyPath) is { } legacy)
            {
                await UpdateAsync(_ => Evolve(legacy.StateVersion, legacy));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e,
                "the legacy instance-state.json beside '{Dir}' was not absorbed into playtime.json; the next start retries",
                _legacyPath.Parent?.Value ?? _legacyPath.Value);
        }
    }

    /// <summary>Atomic update of the file. <paramref name="transform"/> receives the state
    /// the file carries — an outside edit since the last read is read first — and may run
    /// more than once when the file changes before the result lands.</summary>
    /// <returns>The state that landed, once its write is on disk.</returns>
    /// <exception cref="IOException">The file changed and does not read as the record, or it
    /// could not be written; nothing was written.</exception>
    public Task<InstancePlaytimeFile> UpdateAsync(
        Func<InstancePlaytimeFile, InstancePlaytimeFile> transform, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync(transform, cancellationToken);

    /// <summary>Writes the current (possibly zero) snapshot when the file is missing: a
    /// fresh instance's first write of ANY kind lands playtime.json beside the config.</summary>
    public Task EnsureMaterializedAsync() =>
        Exists ? Task.CompletedTask : UpdateAsync(state => state);

    /// <summary>The single stateVersion gate (see LauncherStateStore.Evolve for the
    /// downgrade policy: a newer stamp stays visible instead of being papered over).</summary>
    private static InstancePlaytimeFile Evolve(int onDiskVersion, InstancePlaytimeFile payload) =>
        onDiskVersion < InstancePlaytimeFile.CurrentVersion
            ? payload with { StateVersion = InstancePlaytimeFile.CurrentVersion }
            : payload;
}
