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

using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TruePath;

namespace FlintLauncher.Core.Config;

public sealed class InstanceSettingsStore
{
    private static readonly StateFormat<InstanceSettingsFile> Json =
        StateFormat<InstanceSettingsFile>.Json(StoreJsonContext.Default.InstanceSettingsFile);

    private readonly StateStore<InstanceSettingsFile> _roamableFile;
    private readonly StateStore<InstanceSettingsFile> _localFile;
    private readonly IOptionsMonitor<FlintConfigFile>? _userConfig;
    private readonly FlintValidation _validation;
    private readonly ILogger _logger;
    private readonly Lock _foldLock = new();
    private InstanceSettingsFile _current;

    private InstanceSettingsStore(AbsolutePath filePath, AbsolutePath localFilePath, Files files,
        InstanceEnvironment environment)
    {
        FilePath = filePath;
        LocalFilePath = localFilePath;
        _userConfig = environment.UserConfig;
        _validation = environment.Validation;
        _logger = environment.LoggerFactory.CreateLogger<InstanceSettingsStore>();
        _roamableFile = files.Roamable;
        _localFile = files.Local;
        _current = Fold();
        ChangeToken.OnChange(() => _roamableFile.GetChangeToken(), TakeOver);
        ChangeToken.OnChange(() => _localFile.GetChangeToken(), TakeOver);
        files.Store = this;
    }

    /// <summary>Reads the two settings files of an instance root and returns the store over
    /// them. A missing file contributes nothing (the raw unset state); the payloads are folded
    /// into <see cref="Current" />. A loaded snapshot that breaks a rule is kept, and one
    /// warning is logged before the factory returns (docs/VALIDATION.md section 1: writes
    /// refuse, loads keep).</summary>
    public static async Task<InstanceSettingsStore> CreateAsync(AbsolutePath instanceRoot, InstanceEnvironment environment)
    {
        var filePath = instanceRoot / "settings.json";
        var localFilePath = instanceRoot / ".local" / "settings.json";

        // a blank payload over a missing file is that missing file: the all-unset state is
        // not written until a value of its placement lands
        var files = new Files();
        var roamable = Track(files, filePath, InstancePlacement.Roamable);
        var local = Track(files, localFilePath, InstancePlacement.Local);
        files.Roamable = await roamable;
        files.Local = await local;
        var store = new InstanceSettingsStore(filePath, localFilePath, files, environment);
        store.WarnWhenViolating(store.Current);
        return store;
    }

    // each file's rules judge a write as the fold over the other file, so both file stores
    // and the judging store are known to the options a file is created with
    private sealed class Files
    {
        public StateStore<InstanceSettingsFile> Roamable = null!;
        public StateStore<InstanceSettingsFile> Local = null!;
        public InstanceSettingsStore? Store;

        public StateStore<InstanceSettingsFile>? Other(InstancePlacement placement) =>
            placement == InstancePlacement.Local ? Roamable : Local;
    }

    private static Task<StateStore<InstanceSettingsFile>> Track(Files files, AbsolutePath path,
        InstancePlacement placement) =>
        StateStore<InstanceSettingsFile>.CreateAsync(new StateStoreOptions<InstanceSettingsFile>
        {
            Path = path,
            Default = () => new InstanceSettingsFile(),
            Format = Json,
            MaterializeDefault = false,
            Validate = (next, current) => files.Store?.IntroducedFailures(
                Fold(placement, next, files.Other(placement)?.Current),
                Fold(placement, current, files.Other(placement)?.Current)),
        });

    /// <summary>The current resolved settings snapshot (the fold of both files). Treat as
    /// immutable — mutate through <see cref="UpdateAsync"/>.</summary>
    public InstanceSettingsFile Current => Volatile.Read(ref _current);

    /// <summary>The roamable file's path (settings.json in the instance root); the
    /// machine-bound sibling lives at <see cref="LocalFilePath" />.</summary>
    public AbsolutePath FilePath { get; }

    /// <summary>The machine-bound file's path (.local/settings.json in the instance root).</summary>
    public AbsolutePath LocalFilePath { get; }

    /// <summary>The rule check a legacy import runs before it commits: the outcome the
    /// store's own refusal is computed from, for a resolved candidate.</summary>
    internal ValidationOutcome Validate(InstanceSettingsFile candidate) => Rule(candidate);

    /// <summary>Atomic update of the one file <paramref name="placement"/> owns.
    /// <paramref name="transform"/> receives that file's raw payload — the blank record
    /// while the file was never read; one that went missing or unreadable since keeps its
    /// last payload — and returns the one that replaces it. An outside
    /// edit is read before the function runs, and the function runs again when the file
    /// changes before the result lands. The candidate is judged as the fold over the other
    /// file; a write that introduces a rule violation is refused
    /// (docs/VALIDATION.md section 1).</summary>
    /// <param name="placement">The file to update: <see cref="InstancePlacement.Roamable"/>
    /// or <see cref="InstancePlacement.Local"/>.</param>
    /// <param name="transform">Maps the file's raw payload to the payload that replaces
    /// it.</param>
    /// <param name="cancellationToken">Cancels the update before it runs.</param>
    /// <returns>The payload that landed, once its write is on disk.</returns>
    /// <exception cref="ValidationFailedException">The write introduces a rule violation;
    /// nothing was written.</exception>
    /// <exception cref="IOException">The file changed and does not read as the record, or
    /// the write did not land; nothing was written.</exception>
    public Task<InstanceSettingsFile> UpdateAsync(InstancePlacement placement,
        Func<InstanceSettingsFile, InstanceSettingsFile> transform, CancellationToken cancellationToken = default) =>
        File(placement).UpdateAsync(transform, cancellationToken);

    private StateStore<InstanceSettingsFile> File(InstancePlacement placement) =>
        placement == InstancePlacement.Local ? _localFile : _roamableFile;

    // runs when either file landed or was read: the fold replaces the snapshot
    // serialized, so two files landing at once cannot let the older fold win
    private void TakeOver()
    {
        lock (_foldLock)
        {
            Volatile.Write(ref _current, Fold());
        }
    }

    private static InstanceSettingsFile Fold(InstancePlacement placement, InstanceSettingsFile? own,
        InstanceSettingsFile? other) =>
        placement == InstancePlacement.Local ? Fold(other, own) : Fold(own, other);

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

    /// <summary>The raw payload of the roamable file as it lies on disk (absent members
    /// null); null when the file is missing, unreadable or corrupt. The machine-bound sibling
    /// is <see cref="RawLocalAsync"/>. Internal for the instance evolution's import prune,
    /// which rules the candidate the write will land over these payloads.</summary>
    internal Task<InstanceSettingsFile?> RawRoamableAsync() => Json.Read(FilePath);

    /// <summary>The raw payload of the machine-bound file, same contract as
    /// <see cref="RawRoamableAsync"/>.</summary>
    internal Task<InstanceSettingsFile?> RawLocalAsync() => Json.Read(LocalFilePath);

    /// <summary>The resolved union of the two raw payloads: roamable below, the
    /// machine-bound file above — the same transition contract the launcher store keeps.</summary>
    private InstanceSettingsFile Fold() => Fold(_roamableFile.Current, _localFile.Current);

    /// <summary>The merge a write's candidate is ruled over: the resolved union of two raw
    /// payloads, exactly as <see cref="UpdateAsync" /> folds the candidate. Internal for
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

    /// <summary>The failures a write introduces: those the current fold does not already
    /// carry. A violation inherited from the loaded payloads is not the write's doing:
    /// refusing it would lock the store against the design in docs/VALIDATION.md section 1,
    /// where kept loads stay usable and repairable.</summary>
    private ValidationFailure[]? IntroducedFailures(InstanceSettingsFile candidate, InstanceSettingsFile current)
    {
        var introduced = Rule(candidate).Failures
            .Except(Rule(current).Failures)
            .ToArray();
        return introduced.Length > 0 ? introduced : null;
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
}
