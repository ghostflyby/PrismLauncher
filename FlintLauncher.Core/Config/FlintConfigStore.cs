// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The launcher config store: two TypedJsonFiles — the roamable flint.json in the config
// root and the machine-bound .local/flint.json under the data root, split by the per-key
// placement of FlintConfigKeys (docs/reform/LAYERING.md sections 1 and 3) — over the RAW
// layer: the files carry the values that were set explicitly and nothing else (an unset
// member is absent from the bytes; a value explicitly set to its record default is
// recorded), and the resolved view is the fold defaults ← roamable ← local — local last,
// so a value the non-roaming file carries beats the stale copy the pre-layering flint.json
// still holds for the same key (docs/reform/LAYERING.md section 8). Atomic writes, and an
// immediate save on every mutation (the C++ INI settings object saved per Set; the
// /settings PUT path relies on that). Writes validate the candidate against the
// configuration rules before anything is touched (a write that introduces a violation is
// refused with ValidationFailedException); loads and reloads keep a rule-breaking snapshot
// and log one warning (docs/VALIDATION.md section 1).
//
// With-expressions only, no reflection (AOT). A file that does not exist yet is the blank
// payload's twin (all unset) and is not created until a value of its placement lands.
//
// The store is also the Options provider of the user layer: it is the IOptionsFactory
// (every read face receives the resolved record itself — no configuration binder, no
// Activator) and the IOptionsChangeTokenSource (a token spent on every replaced snapshot)
// behind <see cref="Monitor"/>, the IOptionsMonitor consumers read through. Writes stay
// here (Update/Set/Reset); <see cref="Reload"/> adopts an external edit of either file.
//
// Not thread-safe across instances: the host keeps exactly one; mutations and reloads
// serialize on the store lock, reads are an atomic reference swap away (the same shape as
// LauncherStateStore). Change listeners run on the committing thread under that lock, in
// commit order — they must not wait on another thread's write to this store.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TruePath;

namespace FlintLauncher.Core.Config;

public sealed class FlintConfigStore : IOptionsFactory<FlintConfigFile>, IOptionsChangeTokenSource<FlintConfigFile>
{
    private static readonly JsonTypeInfo<FlintConfigFile> TypeInfo = StoreJsonContext.Default.FlintConfigFile;
    private static readonly StateFormat<FlintConfigFile> Json = StateFormat<FlintConfigFile>.Json(TypeInfo);

    private readonly StateStore<FlintConfigFile> _roamableFile;
    private readonly StateStore<FlintConfigFile> _localFile;
    private readonly FlintValidation _validation;
    private readonly ILogger<FlintConfigStore> _logger;
    private readonly DetachedPasses _watched = new();
    private readonly Lock _foldLock = new();
    private CancellationTokenSource _changeSource = new();
    private FlintConfigFile _current;

    private FlintConfigStore(StateStore<FlintConfigFile> roamableFile, StateStore<FlintConfigFile> localFile,
        FlintValidation validation, ILogger<FlintConfigStore> logger)
    {
        _validation = validation;
        _logger = logger;
        _roamableFile = roamableFile;
        _localFile = localFile;
        _current = Fold();
        ChangeToken.OnChange(() => _roamableFile.GetChangeToken(), TakeOver);
        ChangeToken.OnChange(() => _localFile.GetChangeToken(), TakeOver);
        Monitor = new OptionsMonitor<FlintConfigFile>(this, [this], new OptionsCache<FlintConfigFile>());
    }

    /// <summary>Reads two files and returns the store over them: the roamable
    /// <paramref name="roamablePath"/> (flint.json in the config root) and the non-roaming
    /// <paramref name="localPath"/> (.local/flint.json under the data root). A missing file
    /// contributes nothing (the raw unset state); the payloads are folded over a fresh default
    /// before they become <see cref="Current"/>. A loaded snapshot that breaks a rule is kept,
    /// and one warning is logged before the factory returns (docs/VALIDATION.md section 1:
    /// writes refuse, loads keep).</summary>
    public static async Task<FlintConfigStore> CreateAsync(AbsolutePath roamablePath, AbsolutePath localPath,
        FlintValidation validation, ILogger<FlintConfigStore> logger)
    {
        // a blank payload over a missing file is that missing file: materializing it would
        // read as "this install carries its own config"
        var files = new Files();
        var roamable = Track(files, roamablePath, ConfigPlacement.Roamable, validation);
        var local = Track(files, localPath, ConfigPlacement.Local, validation);
        files.Roamable = await roamable;
        files.Local = await local;
        var store = new FlintConfigStore(files.Roamable, files.Local, validation, logger);
        store.WarnWhenViolating(store.Current);
        return store;
    }

    // each file's rules judge a write as the fold over the other file, so both stores are
    // known to the options a file is created with
    private sealed class Files
    {
        public StateStore<FlintConfigFile> Roamable = null!;
        public StateStore<FlintConfigFile> Local = null!;

        public StateStore<FlintConfigFile>? Other(ConfigPlacement placement) =>
            placement == ConfigPlacement.Local ? Roamable : Local;
    }

    private static Task<StateStore<FlintConfigFile>> Track(Files files, AbsolutePath path,
        ConfigPlacement placement, FlintValidation validation) =>
        StateStore<FlintConfigFile>.CreateAsync(new StateStoreOptions<FlintConfigFile>
        {
            Path = path,
            Default = () => new FlintConfigFile(),
            Format = Json,
            MaterializeDefault = false,
            Validate = (next, current) => IntroducedFailures(validation,
                Fold(placement, next, files.Other(placement)?.Current),
                Fold(placement, current, files.Other(placement)?.Current)),
        });

    /// <summary>The current resolved config snapshot. Treat as immutable — mutate through
    /// <see cref="UpdateAsync(ConfigPlacement, Func{FlintConfigFile, FlintConfigFile}, CancellationToken)"/>
    /// or <see cref="SetAsync"/>.</summary>
    public FlintConfigFile Current => Volatile.Read(ref _current);

    /// <summary>The Options read face over this store: <c>CurrentValue</c> is the snapshot
    /// as of the last write or reload, <c>OnChange</c> hears every one of them. Consumers
    /// that only read depend on this (or, from the container, <c>IOptionsSnapshot</c>);
    /// the writers keep the store. <c>IOptions</c> freezes its first snapshot for the
    /// provider lifetime by framework contract — depend on the monitor for anything that
    /// must follow changes.</summary>
    public IOptionsMonitor<FlintConfigFile> Monitor { get; }

    /// <summary>The roamable file's path (flint.json in the config root — the
    /// authoritative global settings source and the legacy-source path); the non-roaming
    /// sibling lives at <see cref="LocalFilePath"/>.</summary>
    public AbsolutePath FilePath => _roamableFile.FilePath;

    /// <summary>The non-roaming file's path (.local/flint.json under the data root).</summary>
    public AbsolutePath LocalFilePath => _localFile.FilePath;

    /// <summary>The raw payload of the roamable file as it lies on disk, absent members null
    /// (no fold): what a legacy-source read projects onto — everything else reads the
    /// resolved <see cref="Current"/>. A missing/unreadable/corrupt file yields null (the
    /// caller seeds). The non-roaming sibling is <see cref="RawLocalAsync"/>.</summary>
    internal Task<FlintConfigFile?> RawRoamableAsync() => Json.Read(FilePath);

    /// <summary>The raw on-disk payload of the non-roaming file, same contract as
    /// <see cref="RawRoamableAsync"/>.</summary>
    internal Task<FlintConfigFile?> RawLocalAsync() => Json.Read(LocalFilePath);

    /// <summary>The fresh-install default (every domain record at its property defaults).</summary>
    public static FlintConfigFile CurrentDefault() => FlintConfigFile.Default();

    /// <summary>The typed read of one key over the resolved snapshot (the adapter's
    /// RetrieveValue path). Unknown keys yield null.</summary>
    public object? Get(string key) => FlintConfigKeys.Resolve(key)?.Get(Current);

    /// <summary>The rule check a legacy import runs before it commits: the outcome the
    /// store's own refusal is computed from, for a candidate snapshot.</summary>
    internal ValidationOutcome Validate(FlintConfigFile snapshot) => _validation.Validate(snapshot);

    /// <summary>Atomic update of the one file <paramref name="placement"/> owns.
    /// <paramref name="transform"/> receives that file's raw payload — the blank record
    /// while the file was never read; one that went missing or unreadable since keeps its
    /// last payload — and returns the one that replaces it. An outside
    /// edit is read before the function runs, and the function runs again when the file
    /// changes before the result lands. The candidate is judged as the fold over the other
    /// file; a write that introduces a rule violation is refused
    /// (docs/VALIDATION.md section 1).</summary>
    /// <param name="placement">The file to update.</param>
    /// <param name="transform">Maps the file's raw payload to the payload that replaces
    /// it.</param>
    /// <param name="cancellationToken">Cancels the update before it runs.</param>
    /// <returns>The payload that landed, once its write is on disk.</returns>
    /// <exception cref="ValidationFailedException">The write introduces a rule violation;
    /// nothing was written.</exception>
    /// <exception cref="IOException">The file changed and does not read as the record, or
    /// the write did not land; nothing was written.</exception>
    public Task<FlintConfigFile> UpdateAsync(ConfigPlacement placement,
        Func<FlintConfigFile, FlintConfigFile> transform, CancellationToken cancellationToken = default) =>
        File(placement).UpdateAsync(transform, cancellationToken);

    /// <summary>The same update, for a function that also reports something back.</summary>
    /// <typeparam name="TResult">What the function reports.</typeparam>
    /// <param name="placement">The file to update.</param>
    /// <param name="transform">Maps the file's raw payload to the payload that replaces it and
    /// its result.</param>
    /// <param name="cancellationToken">Cancels the update before it runs.</param>
    /// <returns>The result of the run that landed.</returns>
    /// <exception cref="ValidationFailedException">The write introduces a rule violation;
    /// nothing was written.</exception>
    /// <exception cref="IOException">The file changed and does not read as the record, or
    /// the write did not land; nothing was written.</exception>
    public async Task<TResult> UpdateAsync<TResult>(ConfigPlacement placement,
        Func<FlintConfigFile, (FlintConfigFile Next, TResult Result)> transform,
        CancellationToken cancellationToken = default)
    {
        var result = default(TResult)!;
        await File(placement).UpdateAsync(current =>
        {
            var (next, reported) = transform(current);
            result = reported;
            return next;
        }, cancellationToken);
        return result;
    }

    private StateStore<FlintConfigFile> File(ConfigPlacement placement) =>
        placement == ConfigPlacement.Local ? _localFile : _roamableFile;

    // runs when either file landed or was read: the fold replaces the snapshot when it
    // differs. Serialized, so two files landing at once cannot let the older fold win.
    private void TakeOver()
    {
        lock (_foldLock)
        {
            var resolved = Fold();
            if (SameContent(resolved, Volatile.Read(ref _current)))
            {
                return;
            }

            Volatile.Write(ref _current, resolved);
        }

        RaiseChanged();
    }

    /// <summary>Writes one registry key to the file of its placement; null clears the member
    /// to the unset state. Values coerce like the C++ QVariant reads did.</summary>
    public Task<FlintConfigFile> SetAsync(string key, object? value, CancellationToken cancellationToken = default)
    {
        var entry = FlintConfigKeys.Resolve(key) ??
                    throw new ArgumentException($"unknown settings key '{key}'", nameof(key));
        return UpdateAsync(entry.Placement == ConfigPlacement.Local ? ConfigPlacement.Local : ConfigPlacement.Roamable,
            current => entry.Apply(current, value), cancellationToken);
    }

    /// <summary>Clears one key back to the unset state (the Setting.Reset path): the member
    /// leaves its file and inherits the fold again.</summary>
    public Task<FlintConfigFile> ResetAsync(string key, CancellationToken cancellationToken = default) =>
        SetAsync(key, null, cancellationToken);

    /// <summary>Reads an outside edit of either file and, when the resolved union differs,
    /// replaces the snapshot and notifies once. Returns whether it did. A missing, unreadable
    /// or corrupt file keeps its last payload, and a merely re-formatted file changes
    /// nothing and fires nothing. An adopted snapshot that breaks a rule stays adopted — a
    /// reload violation is a warning, never a refusal (docs/VALIDATION.md section 1).</summary>
    public async Task<bool> ReloadAsync(CancellationToken cancellationToken = default)
    {
        var before = Current;
        await Task.WhenAll(_roamableFile.ReloadAsync(cancellationToken), _localFile.ReloadAsync(cancellationToken));
        if (SameContent(Current, before))
        {
            return false;
        }

        WarnWhenViolating(Current);
        return true;
    }

    /// <summary>Opts the store into the watcher-driven live model: an external edit of
    /// either file (an editor, a sync client) reloads through the space's serialized
    /// reconcile instead of waiting for the next process start. The watched roots are the
    /// two files' directories — the atomic saves' temp files and the groups file raise
    /// there too, and those raises resolve to the current snapshot. The .local directory
    /// is created here (nothing writes it before the first mutation), so its tree holds
    /// only flint.json — the watcher cost docs/reform/LAYERING.md section 1 allows.</summary>
    public void AttachWatcher(DirectorySpace space)
    {
        space.Register(Materialized(FilePath), () => _watched.Run(() => ReloadAsync()));
        space.Register(Materialized(LocalFilePath), () => _watched.Run(() => ReloadAsync()));
    }

    /// <summary>Completes once every reload the watcher started has run.</summary>
    public Task WatcherReloadsAsync => _watched.IdleAsync();

    private static MaterializedDirectory Materialized(AbsolutePath file)
    {
        var directory = file.Parent
                        ?? throw new InvalidOperationException(
                            $"config file '{file.Value}' sits at the filesystem root");
        return MaterializedDirectory.Ensure(directory)
               ?? throw new InvalidOperationException(
                   $"cannot create the config directory '{directory.Value}'");
    }

    /// <summary>The change token of the current snapshot: fires once it is replaced (a
    /// write, or a reload that found different content), after which a fresh token stands
    /// for the next change — the ChangeToken.OnChange shape the Options monitor rides.</summary>
    public IChangeToken GetChangeToken() =>
        new CancellationChangeToken(Volatile.Read(ref _changeSource).Token);

    string IOptionsChangeTokenSource<FlintConfigFile>.Name => Options.DefaultName;

    // The factory face: the resolved snapshot itself, for every read face (IOptions,
    // IOptionsSnapshot, the monitor). The user layer has no named variants — and the monitor
    // only ever evicts the default name, so a named snapshot would never refresh.
    FlintConfigFile IOptionsFactory<FlintConfigFile>.Create(string name)
    {
        if (name != Options.DefaultName)
        {
            throw new ArgumentException(
                $"the user config layer has no named variants (requested '{name}')", nameof(name));
        }

        return Current;
    }

    /// <summary>The resolved union of the two raw payloads over the record defaults:
    /// roamable below, local above. Local last is the transition contract — the
    /// pre-layering flint.json still carries the non-roaming members until the launch
    /// evolution moves them, and a value the local file carries must beat that stale copy
    /// (docs/reform/LAYERING.md section 8).</summary>
    private FlintConfigFile Fold() => Fold(_roamableFile.Current, _localFile.Current);

    private static FlintConfigFile Fold(ConfigPlacement placement, FlintConfigFile? own, FlintConfigFile? other) =>
        placement == ConfigPlacement.Local ? Fold(other, own) : Fold(own, other);

    private static FlintConfigFile Fold(FlintConfigFile? roamable, FlintConfigFile? local) =>
        FlintConfigFold.Fold(roamable, local);

    /// <summary>The placement split of a resolved union candidate into the two raw
    /// payloads: a member that is set (non-null in the raw layer) lands in the payload of
    /// its placement through the registry's own Get→Apply loop — the single mapping
    /// between keys and record members, so a key the loop misses would silently drop from
    /// the files — and an unset member stays absent. The round-trip test over
    /// <see cref="FlintConfigKeys.All"/> guards that loop; internal for the migration
    /// passes' commit step (a resolved union candidate → the dual raw candidate).</summary>
    internal (FlintConfigFile Roamable, FlintConfigFile Local) Split(FlintConfigFile resolved)
    {
        FlintConfigFile roamable = new(), local = new();
        foreach (var entry in FlintConfigKeys.All)
        {
            if (entry.Secret)
            {
                continue; // the secret trio is the ISecretStore's; the config carries none of it
            }

            var value = entry.Get(resolved);
            if (value is null)
            {
                continue; // the raw layer: an unset member stays absent
            }

            if (entry.Placement == ConfigPlacement.Local)
            {
                local = entry.Apply(local, value);
            }
            else
            {
                roamable = entry.Apply(roamable, value);
            }
        }

        return (roamable, local);
    }

    /// <summary>The failures a write introduces: those the current fold does not already
    /// carry. A violation inherited from the loaded payload is not the write's doing:
    /// refusing it would lock the store against the design in docs/VALIDATION.md section 1,
    /// where kept loads stay usable and repairable.</summary>
    private static ValidationFailure[]? IntroducedFailures(
        FlintValidation validation, FlintConfigFile candidate, FlintConfigFile current)
    {
        var introduced = validation.Validate(candidate).Failures
            .Except(validation.Validate(current).Failures)
            .ToArray();
        return introduced.Length > 0 ? introduced : null;
    }

    /// <summary>One warning for a loaded snapshot that breaks a rule — the data stays (the
    /// load face of docs/VALIDATION.md section 1).</summary>
    private void WarnWhenViolating(FlintConfigFile resolved)
    {
        var outcome = _validation.Validate(resolved);
        if (!outcome.Succeeded)
        {
            _logger.LogWarning(
                "the launcher config breaks {Count} configuration rule(s), the values stay: {Failures}",
                outcome.Failures.Count,
                string.Join("; ", outcome.Failures.Select(static f => $"{f.Member}: {f.Message}")));
        }
    }

    // the spent token's callbacks (the monitor's eviction and its listeners) run on the
    // writer thread of the file that landed, so notifications arrive in landing order
    private void RaiseChanged()
    {
        var spent = Interlocked.Exchange(ref _changeSource, new CancellationTokenSource());
        spent.Cancel();
    }

    // record equality cannot serve here (EnvMap is a dictionary — reference equality), the
    // serialized form is the identity flint.json round-trips on anyway
    private bool SameContent(FlintConfigFile left, FlintConfigFile right) =>
        JsonSerializer.SerializeToUtf8Bytes(left, TypeInfo).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right, TypeInfo));
}
