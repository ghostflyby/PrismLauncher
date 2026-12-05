// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// playtime.json: the per-instance time trio — lastLaunchTime / lastTimePlayed /
// totalTimePlayed — roamable data (docs/reform/LAYERING.md section 5), no longer among
// the machine-local state files, aligned with the launcher-state.json shape (one
// TypedJsonFile, stateVersion evolution, atomic writes). The C++ kept these inside
// instance.cfg (mixed into the settings plane); they are data, not configuration, and
// never participate in the layer stack.

using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using TruePath;
using TruePath.SystemIo;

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

/// <summary>The playtime.json store: one TypedJsonFile per instance directory, loaded
/// through the shared stateVersion gate, immediate atomic write on every mutation
/// (SetMinecraftRunning writes on every launch/stop). On first load it absorbs the trio
/// of a pre-layering instance-state.json beside it (best effort, never after playtime.json
/// exists). Not thread-safe across instances; the adapter serializes per store like
/// FlintConfigStore does.</summary>
public sealed class InstancePlaytimeStore
{
    private readonly object _lock = new();
    private readonly TypedJsonFile<InstancePlaytimeFile> _file;
    private readonly AbsolutePath _legacyPath;
    private readonly JsonTypeInfo<InstancePlaytimeFile> _typeInfo;
    private readonly ILogger _logger;

    public InstancePlaytimeStore(AbsolutePath instanceRoot, InstanceEnvironment environment)
    {
        FilePath = instanceRoot / "playtime.json";
        _legacyPath = instanceRoot / "instance-state.json";
        _typeInfo = StoreJsonContext.Default.InstancePlaytimeFile;
        _logger = environment.LoggerFactory.CreateLogger<InstancePlaytimeStore>();
        _file = new TypedJsonFile<InstancePlaytimeFile>(FilePath, _typeInfo);
        Current = FilePath.ExistsFile() ? Load() : CurrentDefault();
        TryAbsorbLegacyFile();
    }

    /// <summary>The current in-memory snapshot. Treat as immutable — mutate through Update.</summary>
    public InstancePlaytimeFile Current { get; private set; }

    public AbsolutePath FilePath { get; }

    public static InstancePlaytimeFile CurrentDefault() => new() { StateVersion = InstancePlaytimeFile.CurrentVersion };

    private InstancePlaytimeFile Load() => _file.LoadEvolved(CurrentDefault, Evolve);

    /// <summary>Whether the playtime file exists yet — false means the in-memory snapshot
    /// came from the legacy seed (or zeros) and nothing was persisted.</summary>
    public bool Exists => FilePath.ExistsFile();

    /// <summary>Take the trio of a pre-layering instance-state.json beside the (still
    /// missing) playtime.json, through the ordinary write path. Re-runnability
    /// (docs/reform/LAYERING.md section 8): the legacy value is taken only until this
    /// store's file exists — playtime.json already there wins and is never overwritten,
    /// and the legacy file stays in place (read-and-migrate never deletes it), so a
    /// skipped absorb retries at the next construction. Best effort only: the store
    /// constructor must not throw on IO (the host's fail-fast startup load and the
    /// watcher reconcile construct stores without per-instance isolation), so a failure
    /// logs one warning and leaves the retry to the next construction.</summary>
    private void TryAbsorbLegacyFile()
    {
        if (Exists || !_legacyPath.ExistsFile())
        {
            return;
        }

        try
        {
            // the legacy file carries the same record shape under the old name; the read
            // goes through the same stateVersion gate as the store's own load (docs/reform/
            // LAYERING.md section 5), and an unreadable or corrupt legacy file yields null
            // and keeps waiting — the .corrupt evidence mechanism covers it
            var legacy = new TypedJsonFile<InstancePlaytimeFile>(_legacyPath, _typeInfo)
                .LoadEvolvedOrNull(CurrentDefault, Evolve);
            if (legacy is not null)
            {
                Update(_ => legacy);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e,
                "the legacy instance-state.json beside '{Dir}' was not absorbed into playtime.json; the next start retries",
                _legacyPath.Parent?.Value ?? _legacyPath.Value);
        }
    }

    public void Update(Func<InstancePlaytimeFile, InstancePlaytimeFile> mutate)
    {
        lock (_lock)
        {
            Current = mutate(Current);
            _file.Save(Current);
        }
    }

    /// <summary>Materialize the trio's home now, with the current (possibly zero) snapshot:
    /// a fresh instance's first write of ANY kind lands playtime.json beside the config, so
    /// the trio never depends on a later mutation to exist on disk.</summary>
    public void EnsureMaterialized()
    {
        if (!Exists)
        {
            Update(state => state);
        }
    }

    /// <summary>The single stateVersion gate (see LauncherStateStore.Evolve for the
    /// downgrade policy: a newer stamp stays visible instead of being papered over).</summary>
    private static InstancePlaytimeFile Evolve(int onDiskVersion, InstancePlaytimeFile payload) =>
        onDiskVersion < InstancePlaytimeFile.CurrentVersion
            ? payload with { StateVersion = InstancePlaytimeFile.CurrentVersion }
            : payload;
}
