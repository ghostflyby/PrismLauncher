// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The instance settings store: two TypedJsonFiles — the roamable settings.json in the
// instance root and the machine-bound .local/settings.json beside it, split by the per-key
// placement of InstanceConfigKeys (docs/reform/LAYERING.md sections 1 and 3) over the RAW
// layer: the files carry the values that were set explicitly and nothing else, and the
// resolved view is the fold roamable ← local. Atomic writes, and an immediate save on every
// mutation. Writes validate the resolved candidate against the configuration rules before
// anything is touched (a write that introduces a violation is refused with
// ValidationFailedException); loads keep a rule-breaking snapshot and log one warning
// (docs/VALIDATION.md section 1). The memory pair rule runs over the pair the instance
// layer decides — the instance member when set, else the user layer's.
//
// With-expressions only, no reflection (AOT). A file that does not exist yet is the blank
// payload's twin (all unset) and is not created until a value of its placement lands.
//
// Not thread-safe across instances: the adapter serializes its stores like the descriptor
// store's callers do; reads are an atomic reference swap away.

using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Config;

public sealed class InstanceSettingsStore
{
    private readonly Lock _lock = new();
    private readonly TypedJsonFile<InstanceSettingsFile> _roamableFile;
    private readonly TypedJsonFile<InstanceSettingsFile> _localFile;
    private readonly JsonTypeInfo<InstanceSettingsFile> _typeInfo;
    private readonly IOptionsMonitor<FlintConfigFile>? _userConfig;
    private readonly FlintValidation _validation;
    private readonly ILogger _logger;

    // the raw payloads as each file sits on disk (absent members null); null = the file
    // is missing, unreadable or corrupt and contributes nothing to the fold
    private InstanceSettingsFile? _roamablePayload;
    private InstanceSettingsFile? _localPayload;

    // per file: the last bytes known to be on disk — set by the load of the constructor.
    // A save compares its payload against it (the first write after construction
    // included), so a write that changes nothing leaves the file alone
    private byte[]? _observedRoamablePayload;
    private byte[]? _observedLocalPayload;

    /// <summary>Build (and load) the store over the two settings files of an instance root.
    /// A missing file contributes nothing (the raw unset state); the payloads are folded
    /// into <see cref="Current" />. A loaded snapshot that breaks a rule is kept, and the
    /// load logs one warning (docs/VALIDATION.md section 1: writes refuse, loads keep).</summary>
    public InstanceSettingsStore(AbsolutePath instanceRoot, InstanceEnvironment environment)
    {
        FilePath = instanceRoot / "settings.json";
        LocalFilePath = instanceRoot / ".local" / "settings.json";
        _typeInfo = StoreJsonContext.Default.InstanceSettingsFile;
        _roamableFile = new TypedJsonFile<InstanceSettingsFile>(FilePath, _typeInfo);
        _localFile = new TypedJsonFile<InstanceSettingsFile>(LocalFilePath, _typeInfo);
        _userConfig = environment.UserConfig;
        _validation = environment.Validation;
        _logger = environment.LoggerFactory.CreateLogger<InstanceSettingsStore>();
        _roamablePayload = _roamableFile.LoadOrNull();
        _localPayload = _localFile.LoadOrNull();
        // the load is the first fingerprint: the first save after construction already
        // compares its payload against the bytes read here
        _observedRoamablePayload = _roamableFile.ReadBytesOrNull();
        _observedLocalPayload = _localFile.ReadBytesOrNull();
        var resolved = Fold();
        WarnWhenViolating(resolved);
        Current = resolved;
    }

    /// <summary>The current resolved settings snapshot (the fold of both files). Treat as
    /// immutable — mutate through <see cref="Update"/>.</summary>
    public InstanceSettingsFile Current { get; private set; }

    /// <summary>The roamable file's path (settings.json in the instance root); the
    /// machine-bound sibling lives at <see cref="LocalFilePath" />.</summary>
    public AbsolutePath FilePath { get; }

    /// <summary>The machine-bound file's path (.local/settings.json in the instance root).</summary>
    public AbsolutePath LocalFilePath { get; }

    /// <summary>The rule check a legacy import runs before it commits: the outcome the
    /// store's own refusal is computed from, for a resolved candidate.</summary>
    internal ValidationOutcome Validate(InstanceSettingsFile candidate) => Rule(candidate);

    /// <summary>Apply the two raw mutations and persist immediately (atomic temp+rename
    /// per file, the machine-bound file first). Each mutator receives its file's current
    /// raw payload — a missing or unreadable file hands it the blank record, the unset
    /// state — and returns the new one; the resolved candidate is the fold of the two
    /// results, and it is the candidate the rules judge. A write that introduces a rule
    /// violation is refused before anything is swapped or persisted: the snapshot, the
    /// files and the readers keep their previous state (docs/VALIDATION.md section 1). A
    /// violation the loaded snapshot already carried stays advisory — the store stays
    /// writable, so the violation can also be repaired through it. Serialized internally.</summary>
    /// <exception cref="ValidationFailedException">The write introduces a rule violation;
    /// nothing was written.</exception>
    public void Update(Func<InstanceSettingsFile, InstanceSettingsFile> mutateRoamable,
        Func<InstanceSettingsFile, InstanceSettingsFile> mutateLocal)
    {
        lock (_lock)
        {
            var roamable = mutateRoamable(_roamablePayload ?? new InstanceSettingsFile());
            var local = mutateLocal(_localPayload ?? new InstanceSettingsFile());
            var candidate = Fold(roamable, local);
            ThrowIfIntroducesViolations(candidate);
            Current = candidate;
            _roamablePayload = roamable;
            _localPayload = local;
            Exception? persistFailure = null;
            try
            {
                // the machine-bound file first: a pass interrupted between the two saves
                // keeps the saved local values authoritative over any stale roamable copy
                // (the same transition contract the launcher store keeps, docs/reform/
                // LAYERING.md section 8)
                SaveIfChanged(_localFile, local, ref _observedLocalPayload);
                SaveIfChanged(_roamableFile, roamable, ref _observedRoamablePayload);
            }
            catch (Exception e)
            {
                persistFailure = e;
            }

            // readers already observe the replaced snapshot (a failed save does not roll it
            // back), so a listener fault must not displace the persist failure
            if (persistFailure is { } failure)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
    }

    /// <summary>The placement split of a resolved instance-layer candidate into the two raw
    /// payloads: a member that is set lands in the payload of its placement through the
    /// registry's own Get→Apply loop — the single mapping between keys and record members,
    /// so a key the loop misses would silently drop from the files — and an unset member
    /// stays absent. Internal for the conversion pass's commit step (the imported settings
    /// layer → the dual raw candidate).</summary>
    internal (InstanceSettingsFile Roamable, InstanceSettingsFile Local) Split(InstanceSettingsFile resolved)
    {
        InstanceSettingsFile roamable = new(), local = new();
        var bare = InstanceDescriptorFile.Default(); // the descriptor probe never fires here
        foreach (var entry in InstanceConfigKeys.All)
        {
            if (entry.Placement is not (InstancePlacement.Roamable or InstancePlacement.Local) ||
                !entry.IsSet(resolved, bare))
            {
                continue; // the raw layer: an unset member stays absent; gates store nothing
            }

            // the candidate carries the member, so the fold getter resolves to it
            var value = entry.Get(FlintConfigFile.Default(), resolved, bare);
            if (entry.Placement == InstancePlacement.Local)
            {
                local = entry.ApplySettings!(local, value);
            }
            else
            {
                roamable = entry.ApplySettings!(roamable, value);
            }
        }

        return (roamable, local);
    }

    /// <summary>The raw payload of the roamable file as the next write's mutator receives
    /// it (absent members null; null when the file is missing, unreadable or corrupt and
    /// the write sees the blank record). The machine-bound sibling is <see cref="RawLocal"/>.
    /// Internal for the instance evolution's import prune, which rules the candidate the
    /// write will land over these payloads.</summary>
    internal InstanceSettingsFile? RawRoamable() => _roamablePayload;

    /// <summary>The raw payload of the machine-bound file, same contract as
    /// <see cref="RawRoamable"/>.</summary>
    internal InstanceSettingsFile? RawLocal() => _localPayload;

    /// <summary>The resolved union of the two raw payloads: roamable below, the
    /// machine-bound file above — the same transition contract the launcher store keeps.</summary>
    private InstanceSettingsFile Fold() => Fold(_roamablePayload, _localPayload);

    /// <summary>The merge a write's candidate is ruled over: the resolved union of two raw
    /// payloads, exactly as <see cref="Update" /> folds the mutators' results. Internal for
    /// the instance evolution's import prune, which rules the candidate the write will land
    /// (the files' payloads with the legacy fill) through the same merge.</summary>
    internal static InstanceSettingsFile Fold(InstanceSettingsFile? roamable, InstanceSettingsFile? local)
    {
        var resolved = new InstanceSettingsFile();
        foreach (var layer in new[] { roamable, local })
        {
            if (layer is not null)
            {
                resolved = Merge(resolved, layer);
            }
        }

        return resolved;
    }

    // non-null upper members win, null inherits; the domains are always materialized, the
    // layer semantics live at the scalar level (the same shape as FlintConfigFold)
    private static InstanceSettingsFile Merge(InstanceSettingsFile lower, InstanceSettingsFile upper) => new()
    {
        Launch = MergeLaunch(lower.Launch, upper.Launch),
        Console = new InstanceConsoleConfig
        {
            ShowConsole = upper.Console.ShowConsole ?? lower.Console.ShowConsole,
            AutoCloseConsole = upper.Console.AutoCloseConsole ?? lower.Console.AutoCloseConsole,
            ShowConsoleOnError = upper.Console.ShowConsoleOnError ?? lower.Console.ShowConsoleOnError,
            LogPrePostOutput = upper.Console.LogPrePostOutput ?? lower.Console.LogPrePostOutput,
        },
        GameTime = new InstanceGameTimeConfig
        {
            ShowGameTime = upper.GameTime.ShowGameTime ?? lower.GameTime.ShowGameTime,
            RecordGameTime = upper.GameTime.RecordGameTime ?? lower.GameTime.RecordGameTime,
        },
        CloseAfterLaunch = upper.CloseAfterLaunch ?? lower.CloseAfterLaunch,
        QuitAfterGameStop = upper.QuitAfterGameStop ?? lower.QuitAfterGameStop,
        OnlineFixes = upper.OnlineFixes ?? lower.OnlineFixes,
        ModDownloadLoaders = upper.ModDownloadLoaders ?? lower.ModDownloadLoaders,
        JoinServerOnLaunch = upper.JoinServerOnLaunch ?? lower.JoinServerOnLaunch,
        JoinServerOnLaunchAddress = upper.JoinServerOnLaunchAddress ?? lower.JoinServerOnLaunchAddress,
        JoinWorldOnLaunch = upper.JoinWorldOnLaunch ?? lower.JoinWorldOnLaunch,
        UseAccountForInstance = upper.UseAccountForInstance ?? lower.UseAccountForInstance,
        InstanceAccountId = upper.InstanceAccountId ?? lower.InstanceAccountId,
        CountGameTime = upper.CountGameTime ?? lower.CountGameTime,
        UseLatestMinecraftVersion = upper.UseLatestMinecraftVersion ?? lower.UseLatestMinecraftVersion,
        UseLatestMinecraftVersionType = upper.UseLatestMinecraftVersionType ?? lower.UseLatestMinecraftVersionType,
        GlobalDataPacksEnabled = upper.GlobalDataPacksEnabled ?? lower.GlobalDataPacksEnabled,
        GlobalDataPacksPath = upper.GlobalDataPacksPath ?? lower.GlobalDataPacksPath,
        Profiler = upper.Profiler ?? lower.Profiler,
    };

    private static InstanceLaunchConfig MergeLaunch(InstanceLaunchConfig lower, InstanceLaunchConfig upper) => new()
    {
        Java = new InstanceJavaConfig
        {
            JavaPath = upper.Java.JavaPath ?? lower.Java.JavaPath,
            JvmArgs = upper.Java.JvmArgs ?? lower.Java.JvmArgs,
            IgnoreJavaCompatibility = upper.Java.IgnoreJavaCompatibility ?? lower.Java.IgnoreJavaCompatibility,
            AutomaticJava = upper.Java.AutomaticJava ?? lower.Java.AutomaticJava,
        },
        Memory = new InstanceMemoryConfig
        {
            MinMemAlloc = upper.Memory.MinMemAlloc ?? lower.Memory.MinMemAlloc,
            MaxMemAlloc = upper.Memory.MaxMemAlloc ?? lower.Memory.MaxMemAlloc,
            LowMemWarning = upper.Memory.LowMemWarning ?? lower.Memory.LowMemWarning,
        },
        Window = new InstanceWindowConfig
        {
            LaunchMaximized = upper.Window.LaunchMaximized ?? lower.Window.LaunchMaximized,
            MinecraftWinWidth = upper.Window.MinecraftWinWidth ?? lower.Window.MinecraftWinWidth,
            MinecraftWinHeight = upper.Window.MinecraftWinHeight ?? lower.Window.MinecraftWinHeight,
        },
        Commands = new InstanceCommandsConfig
        {
            PreLoadCommand = upper.Commands.PreLoadCommand ?? lower.Commands.PreLoadCommand,
            PreLaunchCommand = upper.Commands.PreLaunchCommand ?? lower.Commands.PreLaunchCommand,
            WrapperCommand = upper.Commands.WrapperCommand ?? lower.Commands.WrapperCommand,
            PostExitCommand = upper.Commands.PostExitCommand ?? lower.Commands.PostExitCommand,
        },
        Env = upper.Env ?? lower.Env,
        Performance = new InstancePerformanceConfig
        {
            EnableFeralGamemode = upper.Performance.EnableFeralGamemode ?? lower.Performance.EnableFeralGamemode,
            EnableMangoHud = upper.Performance.EnableMangoHud ?? lower.Performance.EnableMangoHud,
            UseDiscreteGpu = upper.Performance.UseDiscreteGpu ?? lower.Performance.UseDiscreteGpu,
            UseZink = upper.Performance.UseZink ?? lower.Performance.UseZink,
        },
        NativeLib = new InstanceNativeLibConfig
        {
            UseNativeOpenAl = upper.NativeLib.UseNativeOpenAl ?? lower.NativeLib.UseNativeOpenAl,
            CustomOpenAlPath = upper.NativeLib.CustomOpenAlPath ?? lower.NativeLib.CustomOpenAlPath,
            UseNativeGlfw = upper.NativeLib.UseNativeGlfw ?? lower.NativeLib.UseNativeGlfw,
            CustomGlfwPath = upper.NativeLib.CustomGlfwPath ?? lower.NativeLib.CustomGlfwPath,
            UseNativeSdl = upper.NativeLib.UseNativeSdl ?? lower.NativeLib.UseNativeSdl,
            CustomSdlPath = upper.NativeLib.CustomSdlPath ?? lower.NativeLib.CustomSdlPath,
        },
    };

    /// <summary>The instance layer's rules: the member rules of the raw layer, plus the
    /// memory pair rule over the pair the layer decides — the instance member when the
    /// layer sets it, else the user layer's. A layer that sets neither side decides nothing
    /// (the user layer's store rules that pair), and the member rules are not re-run over
    /// an inherited value. The failure is reported on the instance layer's own member
    /// path.</summary>
    private ValidationOutcome Rule(InstanceSettingsFile candidate) =>
        new([.. _validation.Validate(candidate).Failures, .. ResolvedMemoryPairFailures(candidate)]);

    private IEnumerable<ValidationFailure> ResolvedMemoryPairFailures(InstanceSettingsFile candidate)
    {
        var memory = candidate.Launch.Memory;
        if (memory.MinMemAlloc is null && memory.MaxMemAlloc is null)
        {
            return [];
        }

        var user = ResolvedUserLayer.Memory;
        if (MemoryConfig.PairFailure(memory.MinMemAlloc ?? user.MinMemAlloc, memory.MaxMemAlloc ?? user.MaxMemAlloc)
            is not { } message)
        {
            return [];
        }

        return
        [
            new ValidationFailure(FlintValidation.CamelCase(
                $"{nameof(InstanceSettingsFile.Launch)}.{nameof(InstanceLaunchConfig.Memory)}.{nameof(MemoryConfig.MaxMemAlloc)}"),
                message),
        ];
    }

    /// <summary>The live user layer over the record defaults — the host without a config
    /// store resolves against the defaults alone. CurrentValue is the launcher store's
    /// RESOLVED union of its two files, so this stays one read face however the launcher
    /// config is split on disk, and the merge over the defaults is idempotent for an
    /// already resolved record.</summary>
    private FlintConfigFile ResolvedUserLayer =>
        _userConfig?.CurrentValue is { } user ? FlintConfigFold.MergeOverDefault(user) : FlintConfigFile.Default();

    /// <summary>The refusal check of every write: the candidate is validated against the
    /// rules, and the failures the current snapshot does not already carry are the write's
    /// own — they refuse it. A violation inherited from the loaded payloads is not the
    /// write's doing: refusing it would lock the store against the write's design in
    /// docs/VALIDATION.md section 1, where kept loads stay usable and repairable.</summary>
    /// <exception cref="ValidationFailedException">Carries only the failures the write
    /// introduces.</exception>
    private void ThrowIfIntroducesViolations(InstanceSettingsFile candidate)
    {
        var introduced = Rule(candidate).Failures
            .Except(Rule(Current).Failures)
            .ToArray();
        if (introduced.Length > 0)
        {
            throw new ValidationFailedException(introduced);
        }
    }

    /// <summary>One warning for a loaded snapshot that breaks a rule — the data stays (the
    /// load face of docs/VALIDATION.md section 1). The rule runs over the fold of both
    /// files, so the message names both: the violation cannot be attributed to one of them
    /// from the folded outcome alone.</summary>
    private void WarnWhenViolating(InstanceSettingsFile resolved)
    {
        var outcome = Rule(resolved);
        if (!outcome.Succeeded)
        {
            _logger.LogWarning(
                "{Roamable} and {Local} break {Count} configuration rule(s), the values stay: {Failures}",
                FilePath.Value,
                LocalFilePath.Value,
                outcome.Failures.Count,
                string.Join("; ", outcome.Failures.Select(static f => $"{f.Member}: {f.Message}")));
        }
    }

    // One save per file, and only when the file would change: the payload is serialized
    // and compared against the bytes last known to be on disk, so a mutation that touches
    // only the other placement leaves its file alone. The instance tree is watched
    // recursively (docs/reform/LAYERING.md section 1), so every avoidable rewrite is one
    // avoidable reconcile of the whole list. A blank payload over a file that does not
    // exist yet is recorded without a write: the missing file IS the all-unset state.
    private void SaveIfChanged(TypedJsonFile<InstanceSettingsFile> file, InstanceSettingsFile payload,
        ref byte[]? observed)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, _typeInfo);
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

    private byte[] BlankBytes() =>
        _blankBytes ??= JsonSerializer.SerializeToUtf8Bytes(new InstanceSettingsFile(), _typeInfo);
}
