// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using JdkFind;
using TruePath;

namespace FlintLauncher.Core.State;

public sealed class LauncherStateStore
{
    private readonly StateStore<LauncherState> _store;

    private LauncherStateStore(StateStore<LauncherState> store) => _store = store;

    /// <summary>Reads the state file and returns the store over it. The on-disk record is
    /// folded over a fresh default and version-gated before it becomes <see cref="Current"/>;
    /// a missing file leaves the default in its place.</summary>
    public static async Task<LauncherStateStore> CreateAsync(AbsolutePath filePath)
    {
        // property initializers materialize the sub-records an older file omits, the merge
        // normalizes their inner scalars, the gate hands differing versions to Evolve
        var store = await StateStore<LauncherState>.CreateAsync(new StateStoreOptions<LauncherState>
        {
            Path = filePath,
            Default = CurrentDefault,
            Format = StateFormat<LauncherState>.Json(StoreJsonContext.Default.LauncherState),
            Evolve = payload => payload is null ? null : Evolve(payload.StateVersion, MergeOverDefault(payload)),
        });
        return new LauncherStateStore(store);
    }

    /// <summary>The current snapshot. Treat as immutable — mutate through
    /// <see cref="UpdateAsync"/>; the reference swap is atomic and the sub-records are never
    /// edited in place.</summary>
    public LauncherState Current => _store.Current;

    public AbsolutePath FilePath => _store.FilePath;

    /// <summary>The store behind this facade: what the Options read faces are registered
    /// over.</summary>
    public StateStore<LauncherState> Store => _store;

    /// <summary>The fresh-install default (schema version 1).</summary>
    public static LauncherState CurrentDefault() => new() { StateVersion = LauncherState.CurrentVersion };

    /// <summary>The fold: normalizes the inner scalars of the sub-records (the property
    /// initializers of <see cref="LauncherState"/> have already re-created absent domains).</summary>
    internal static LauncherState MergeOverDefault(LauncherState merged)
    {
        return merged with
        {
            Java = NormalizeJava(merged.Java),
        };
    }

    private static JavaDetectState NormalizeJava(JavaDetectState java) => java with
    {
        Detections = new Dictionary<string, JavaDetectEntry>(
            java.Detections.ToDictionary(
                pair => pair.Key,
                pair => NormalizeEntry(pair.Value)),
            StringComparer.Ordinal),
    };

    private static JavaDetectEntry NormalizeEntry(JavaDetectEntry? entry) =>
        entry ?? new JavaDetectEntry("", UnknownExecutable());

    private static JavaExecutable UnknownExecutable() => new()
    {
        Path = "",
        Version = JvmVersion.Unknown(),
    };

    /// <summary>Atomic update of the file. <paramref name="transform"/> receives the state
    /// the file carries — an outside edit since the last read is read first — and may run
    /// more than once when the file changes before the result lands.</summary>
    /// <returns>The state that landed, once its write is on disk.</returns>
    /// <exception cref="IOException">The file changed and does not read as the record, or it
    /// could not be written; nothing was written.</exception>
    public Task<LauncherState> UpdateAsync(
        Func<LauncherState, LauncherState> transform, CancellationToken cancellationToken = default) =>
        _store.UpdateAsync(transform, cancellationToken);

    /// <summary>Evolution gate. An OLDER payload is upgraded: the merge already folded the
    /// missing halves over the current defaults, so stamping the current version is truthful.
    /// A NEWER payload (downgrade — an older binary reading a newer state file) keeps its
    /// on-disk stamp: the source-generated deserializer has ALREADY dropped the members this
    /// build doesn't know at load time, and rewriting the file stamped as the current version
    /// would additionally falsify the schema a future binary expects. The stamp staying at
    /// the newer version keeps that damage visible instead of papering over it.</summary>
    private static LauncherState Evolve(int onDiskVersion, LauncherState payload) =>
        onDiskVersion < LauncherState.CurrentVersion
            ? payload with { StateVersion = LauncherState.CurrentVersion }
            : payload;
}
