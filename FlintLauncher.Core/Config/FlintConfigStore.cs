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

using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Config;

public sealed class FlintConfigStore : IOptionsFactory<FlintConfigFile>, IOptionsChangeTokenSource<FlintConfigFile>
{
    private readonly Lock _lock = new();
    private readonly TypedJsonFile<FlintConfigFile> _roamableFile;
    private readonly TypedJsonFile<FlintConfigFile> _localFile;
    private static readonly JsonTypeInfo<FlintConfigFile> TypeInfo = StoreJsonContext.Default.FlintConfigFile;
    private readonly FlintValidation _validation;
    private readonly ILogger<FlintConfigStore> _logger;
    private CancellationTokenSource _changeSource = new();

    // the raw payloads as each file sits on disk (absent members null); null = the file
    // is missing, unreadable or corrupt and contributes nothing to the fold
    private FlintConfigFile? _roamablePayload;
    private FlintConfigFile? _localPayload;

    // per file: the last bytes known to be on disk — set by the load of the constructor
    // and by every later read. A save compares its payload against it (the first write
    // after construction included), and a save's own watcher echo and a corrupt file's
    // evidence copy are suppressed at it
    private byte[]? _observedRoamablePayload;
    private byte[]? _observedLocalPayload;

    /// <summary>Build (and load) the store over two files: the roamable
    /// <paramref name="roamablePath"/> (flint.json in the config root) and the non-roaming
    /// <paramref name="localPath"/> (.local/flint.json under the data root). A missing
    /// file contributes nothing (the raw unset state); the payloads are folded over a
    /// fresh default before they become <see cref="Current"/>. A loaded snapshot that
    /// breaks a rule is kept, and the load logs one warning (docs/VALIDATION.md section 1:
    /// writes refuse, loads keep).</summary>
    public FlintConfigStore(AbsolutePath roamablePath, AbsolutePath localPath, FlintValidation validation,
        ILogger<FlintConfigStore> logger)
    {
        _roamableFile = new TypedJsonFile<FlintConfigFile>(roamablePath, TypeInfo);
        _localFile = new TypedJsonFile<FlintConfigFile>(localPath, TypeInfo);
        _validation = validation;
        _logger = logger;
        _roamablePayload = _roamableFile.LoadOrNull();
        _localPayload = _localFile.LoadOrNull();
        // the load is the first fingerprint: the first save after construction already
        // compares its payload against the bytes read here
        _observedRoamablePayload = _roamableFile.ReadBytesOrNull();
        _observedLocalPayload = _localFile.ReadBytesOrNull();
        var resolved = Fold();
        WarnWhenViolating(resolved);
        Current = resolved;
        Monitor = new OptionsMonitor<FlintConfigFile>(this, [this], new OptionsCache<FlintConfigFile>());
    }

    /// <summary>The current resolved config snapshot. Treat as immutable — mutate through
    /// <see cref="Update"/>/<see cref="Set(string, object?)"/>.</summary>
    public FlintConfigFile Current { get; private set; }

    /// <summary>The Options read face over this store: <c>CurrentValue</c> is the snapshot
    /// as of the last commit or reload, <c>OnChange</c> hears every one of them. Consumers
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

    /// <summary>The raw on-disk payload of the roamable file, absent members null (no
    /// fold): what a legacy-source read projects onto — everything else reads the resolved
    /// <see cref="Current"/>. A missing/unreadable/corrupt file yields null (the caller
    /// seeds). The non-roaming sibling is <see cref="RawLocal"/>.</summary>
    internal FlintConfigFile? RawRoamable() => _roamableFile.LoadOrNull();

    /// <summary>The raw on-disk payload of the non-roaming file, same contract as
    /// <see cref="RawRoamable"/>.</summary>
    internal FlintConfigFile? RawLocal() => _localFile.LoadOrNull();

    /// <summary>The fresh-install default (every domain record at its property defaults).</summary>
    public static FlintConfigFile CurrentDefault() => FlintConfigFile.Default();

    /// <summary>The typed read of one key over the resolved snapshot (the adapter's
    /// RetrieveValue path). Unknown keys yield null.</summary>
    public object? Get(string key) => FlintConfigKeys.Resolve(key)?.Get(Current);

    /// <summary>The rule check a legacy import runs before it commits: the outcome the
    /// store's own refusal is computed from, for a candidate snapshot.</summary>
    // _validation is readonly and stateless — the lock guards the payloads, not the rule check
    // ReSharper disable once InconsistentlySynchronizedField
    internal ValidationOutcome Validate(FlintConfigFile snapshot) => _validation.Validate(snapshot);

    /// <summary>Apply the two raw mutations and persist immediately (atomic temp+rename
    /// per file, the non-roaming file first and flint.json last). Each mutator receives
    /// its file's current raw payload — a missing or unreadable file hands it the blank
    /// record, the unset state, not the defaults — and returns the new one; the resolved
    /// candidate is the fold of the two results, and it is the candidate the rules judge.
    /// A write that introduces a rule violation is refused before anything is swapped or
    /// persisted: the exception carries the failures the write introduces, and the
    /// snapshot, the files and the change faces keep their previous state
    /// (docs/VALIDATION.md section 1). A violation the loaded snapshot already carried
    /// stays advisory — the store stays writable, so the violation can also be repaired
    /// through it. Serialized internally; the change faces hear the replaced snapshot
    /// before this returns.</summary>
    /// <exception cref="ValidationFailedException">The write introduces a rule violation;
    /// nothing was written.</exception>
    public void Update(Func<FlintConfigFile, FlintConfigFile> mutateRoamable,
        Func<FlintConfigFile, FlintConfigFile> mutateLocal)
    {
        lock (_lock)
        {
            var roamable = mutateRoamable(_roamablePayload ?? new FlintConfigFile());
            var local = mutateLocal(_localPayload ?? new FlintConfigFile());
            var candidate = Fold(roamable, local);
            ThrowIfIntroducesViolations(candidate);
            Current = candidate;
            _roamablePayload = roamable;
            _localPayload = local;
            Exception? persistFailure = null;
            try
            {
                // local first, the roamable file last: flint.json shares its path with the
                // legacy source (the pre-layering resolved file), so a pass interrupted
                // between the two saves stays recoverable — the stale roamable copies lose
                // to the saved local values in the fold, the reverse order could drop them
                SaveIfChanged(_localFile, local, ref _observedLocalPayload);
                SaveIfChanged(_roamableFile, roamable, ref _observedRoamablePayload);
            }
            catch (Exception e)
            {
                persistFailure = e;
            }

            // readers already observe the replaced snapshot (a failed save does not roll it
            // back), so the change faces must hear it too; when the save failed, a listener
            // fault must not displace the persist failure — both surface, the failure first
            try
            {
                RaiseChanged();
            }
            catch (Exception listenerFailure) when (persistFailure is not null)
            {
                persistFailure = new AggregateException(persistFailure, listenerFailure);
            }

            if (persistFailure is { } failure)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
    }

    /// <summary>Typed write of one registry key (the adapter's ChangeSetting path and the
    /// importer's single pass): the value lands on the raw payload of the key's placement;
    /// a null value clears the member to the unset state. A key of the local placement
    /// leaves the roamable payload without its member: the pre-layering flint.json of an
    /// unsealed layout still carries a stale copy, and a reset must not resolve to it.
    /// Values coerce like the C++ QVariant reads did.</summary>
    public void Set(string key, object? value)
    {
        var entry = FlintConfigKeys.Resolve(key) ??
                    throw new ArgumentException($"unknown settings key '{key}'", nameof(key));
        if (entry.Placement == ConfigPlacement.Local)
        {
            Update(roamable => entry.Apply(roamable, null), local => entry.Apply(local, value));
        }
        else
        {
            Update(roamable => entry.Apply(roamable, value), local => local);
        }
    }

    /// <summary>Typed write of several registry keys as ONE commit: one atomic save per
    /// touched file, one change notification (the /settings PUT writes a whole group this
    /// way, so a listener never applies a half-written proxy tuple). Every key resolves
    /// before anything is applied — an unknown key refuses the whole write; an empty batch
    /// writes nothing. A key of the local placement leaves the roamable payload without its
    /// member, as in <see cref="Set(string, object?)" />.</summary>
    public void Set(IEnumerable<KeyValuePair<string, object?>> values)
    {
        var writes = values
            .Select(pair => (
                Entry: FlintConfigKeys.Resolve(pair.Key) ??
                       throw new ArgumentException($"unknown settings key '{pair.Key}'", nameof(values)),
                pair.Value))
            .ToArray();
        if (writes.Length == 0)
        {
            return;
        }

        Update(
            roamable => writes.Aggregate(roamable, (current, write) =>
                write.Entry.Placement == ConfigPlacement.Roamable
                    ? write.Entry.Apply(current, write.Value)
                    : write.Entry.Apply(current, null)),
            local => writes.Aggregate(local, (current, write) =>
                write.Entry.Placement == ConfigPlacement.Local
                    ? write.Entry.Apply(current, write.Value)
                    : current));
    }

    /// <summary>Clear one key back to the unset state (the Setting.Reset path): the member
    /// leaves its file and inherits the fold again.</summary>
    public void Reset(string key) => Set(key, null);

    /// <summary>Adopts an external edit of either file: re-reads each file whose bytes
    /// changed (fingerprinted per file, so each save's own echo is suppressed at its own
    /// fingerprint) and, when the resolved union differs, replaces the snapshot and
    /// notifies once. Returns whether it did. A missing, unreadable or corrupt file keeps
    /// its last payload; a corrupt one also re-fingerprints its bytes (the payload is kept
    /// as evidence, like a startup load, and that copy is a change in the watched
    /// directory too — the fingerprint keeps it from being re-read), and a merely
    /// re-formatted file changes nothing and fires nothing. Our own saves, which the
    /// watcher reports as well, resolve to the current snapshot.</summary>
    public bool Reload()
    {
        lock (_lock)
        {
            var changed = AdoptIfChanged(_roamableFile, ref _observedRoamablePayload, ref _roamablePayload);
            changed |= AdoptIfChanged(_localFile, ref _observedLocalPayload, ref _localPayload);
            if (!changed)
            {
                return false;
            }

            var resolved = Fold();
            if (SameContent(resolved, Current))
            {
                return false;
            }

            // an adopted snapshot that breaks a rule stays adopted — a reload violation is
            // a warning, never a refusal (docs/VALIDATION.md section 1)
            WarnWhenViolating(resolved);
            Current = resolved;
            RaiseChanged();
            return true;
        }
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
        space.Register(Materialized(_roamableFile.FilePath), () => Reload());
        space.Register(Materialized(_localFile.FilePath), () => Reload());
    }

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
    private FlintConfigFile Fold() => Fold(_roamablePayload, _localPayload);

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

    // One save per file, and only when the file would change: the payload is serialized
    // (the raw payload is the identity these files round-trip on) and compared against the
    // last bytes known to be on disk, so a mutation that touches only the other placement
    // leaves its file alone. The bytes just put on disk are the fingerprint the watcher
    // echo of this save is suppressed at, and a later external restore of OLDER bytes
    // still differs and is adopted. A failed save leaves the fingerprint untouched — it
    // still describes the disk. A blank payload over a file that does not exist yet is
    // recorded without a write: the missing file IS the all-unset state, and materializing
    // it would read as "this install carries its own config".
    private void SaveIfChanged(TypedJsonFile<FlintConfigFile> file, FlintConfigFile payload,
        ref byte[]? observed)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, TypeInfo);
        if (observed is { } seen && seen.AsSpan().SequenceEqual(bytes))
        {
            return;
        }

        if (!file.FilePath.ExistsFile() && BlankBytes().AsSpan().SequenceEqual(bytes))
        {
            observed = bytes;
            return;
        }

        file.Save(payload);
        observed = bytes;
    }

    private byte[]? _blankBytes;

    private byte[] BlankBytes() => _blankBytes ??= JsonSerializer.SerializeToUtf8Bytes(new FlintConfigFile(), TypeInfo);

    // Adopt one file whose on-disk bytes changed: re-fingerprint, load, move the payload.
    // False leaves everything as it was — unchanged bytes, or a file gone corrupt/unreadable
    // (its last payload stands; its new bytes are still fingerprinted so the evidence copy's
    // own raise does not re-read it).
    private bool AdoptIfChanged(TypedJsonFile<FlintConfigFile> file, ref byte[]? observed,
        ref FlintConfigFile? payload)
    {
        if (file.ReadBytesOrNull() is not { } bytes)
        {
            return false;
        }

        if (observed is { } seen && seen.AsSpan().SequenceEqual(bytes))
        {
            return false;
        }

        observed = bytes;
        if (file.LoadOrNull() is not { } loaded)
        {
            return false;
        }

        payload = loaded;
        return true;
    }

    /// <summary>The refusal check of every write: the candidate is validated against the
    /// rules, and the failures the current snapshot does not already carry are the write's
    /// own — they refuse it. A violation inherited from the loaded payload is not the
    /// write's doing: refusing it would lock the store (every later candidate carries the
    /// same violation) against the write's design in docs/VALIDATION.md section 1, where
    /// kept loads stay usable and repairable.</summary>
    /// <exception cref="ValidationFailedException">Carries only the failures the write
    /// introduces.</exception>
    private void ThrowIfIntroducesViolations(FlintConfigFile candidate)
    {
        var introduced = _validation.Validate(candidate).Failures
            .Except(_validation.Validate(Current).Failures)
            .ToArray();
        if (introduced.Length > 0)
        {
            throw new ValidationFailedException(introduced);
        }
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

    // called under the lock: the spent token's callbacks (the monitor's eviction and its
    // listeners) run right here, so notifications arrive in commit order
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
