// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The instance-side key registry (the instance.json/settings.json counterpart of
// FlintConfigKeys): every instance settings key maps to its record member exactly once.
//
// Resolution shape: Get(user, settings, descriptor) resolves a key as instance-layer
// member ?? user-layer (flint.json) member — the fold — for the layered keys, or reads
// the instance layer alone for the instance-only keys (their defaults stay in the
// BaseInstance/MinecraftInstance Setting registrations, which Setting.Get falls back to
// when this getter yields null). The instance layer is the merged settings view plus the
// descriptor record: the key's placement names the payload its members live in.
//
// Placement (docs/reform/LAYERING.md section 3): descriptor keys land in instance.json,
// Roamable keys in settings.json, Local keys in .local/settings.json, and the passthrough
// pair in no instance file at all. The override family is the unit of placement — every
// member a gate covers sits in ONE file, and the gate keys carry their family's placement
// (the file the family's clear touches; the gates themselves are stored in no file).
//
// The Override* gate booleans DEGENERATE: reading one yields "any member of its family
// is non-null at the instance layer"; writing false CLEARS the family (reset to inherit) and
// writing true is a no-op (the member write is what makes the override real — exactly how the
// old GUI/tasks used the gate+value pair). The INI importer consults the same gate keys to
// drop gate=false values into inheritance.
//
// The runtime time trio (lastLaunchTime/lastTimePlayed/totalTimePlayed) is NOT here — it
// lives in playtime.json and is routed by the settings adapter directly.
//
// The passthrough pair (ConsoleMaxLines/ConsoleOverflowStop) is deliberately global-only:
// reads come from the user layer, instance-side writes are dropped (non-layered).

using System.Globalization;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.Settings;

namespace FlintLauncher.Core.Config;

/// <summary>
///     Which instance file a key persists to (docs/reform/LAYERING.md sections 1 and 3):
///     a placement of the key, not of its record domain — the settings record reuses the
///     descriptor record's launch-family domains, and two keys of one domain can land in
///     different files.
/// </summary>
public enum InstancePlacement
{
    /// <summary>The instance.json descriptor — the data members (identity, type, managed
    /// pack, linked instances, export metadata).</summary>
    Descriptor,

    /// <summary>settings.json beside the descriptor — usable on another machine.</summary>
    Roamable,

    /// <summary>.local/settings.json — bound to this machine.</summary>
    Local,

    /// <summary>No instance file: the read resolves through the user layer alone and an
    /// instance-side write is dropped (the console buffer pair).</summary>
    Passthrough,
}

/// <summary>
///     One instance settings key: the gate family it belongs to — a derived gate lists
///     its own family (the OverrideLaunchCmd synonym lists OverrideCommands); the INI spellings
///     that set each family live in <see cref="InstanceConfigKeys.GateIniSpellings" /> (null = instance-only or
///     global-only). Plus the placement the key persists at, the resolved getter over
///     (user, instance settings, instance descriptor), the instance-layer set probe, and the
///     typed setters applied immutably over the payload of the key's placement — exactly one
///     of the two is non-null (Passthrough has neither) (null value = reset to inherit;
///     gate keys: false/null = clear the family, true = no-op).
/// </summary>
public sealed record InstanceKeyEntry(
    string Key,
    string? GateKey,
    InstancePlacement Placement,
    Func<FlintConfigFile, InstanceSettingsFile, InstanceConfigFile, object?> Get,
    Func<InstanceSettingsFile, InstanceConfigFile, bool> IsSet,
    Func<InstanceSettingsFile, object?, InstanceSettingsFile>? ApplySettings,
    Func<InstanceConfigFile, object?, InstanceConfigFile>? ApplyDescriptor)
{
    /// <summary>
    ///     The JSON shape a JSON-shaped key takes — an environment map, a list stored through
    ///     a converter that also reads the legacy JSON-text form; null for a scalar key.
    /// </summary>
    public SettingsJsonShape? JsonShape { get; init; }

    /// <summary>
    ///     The kind the key stores, as a boxed sample: what its coercion makes of the number 0 —
    ///     an int, long, bool or string member answers its own type. The kind a setting declares
    ///     when it carries neither a value nor a default.
    /// </summary>
    public object? StoredKind
    {
        get
        {
            var settings = ApplySettings?.Invoke(InstanceSettingsFile.Default(), 0L) ?? InstanceSettingsFile.Default();
            var descriptor = ApplyDescriptor?.Invoke(InstanceConfigFile.Default(), 0L) ?? InstanceConfigFile.Default();
            return Get(FlintConfigFile.Default(), settings, descriptor);
        }
    }
}

public static class InstanceConfigKeys
{
    private static readonly Dictionary<string, InstanceKeyEntry> AllMap = Build();

    /// <summary>
    ///     The INI spellings that SET a gate family → the canonical family (the C++
    ///     synonym pair OverrideCommands/OverrideLaunchCmd included). The INI importer collects
    ///     gate values ONLY from these keys — never from a family's member keys. This matters
    ///     because QSettings writes instance.cfg keys in ordinal order, so MaxMemAlloc /
    ///     JavaPath / JvmArgs sort BEFORE their Override* gate: a collector that treats any
    ///     GateKey-carrying key as a gate source would read AsBool("8192")=false and silently
    ///     drop the most common memory/java overrides (and, reversed, let a value key pollute a
    ///     gate the cfg explicitly set to false).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> GateIniSpellings =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OverrideJavaLocation"] = "OverrideJavaLocation",
            ["OverrideJavaArgs"] = "OverrideJavaArgs",
            ["OverrideMemory"] = "OverrideMemory",
            ["OverrideWindow"] = "OverrideWindow",
            ["OverrideCommands"] = "OverrideCommands",
            ["OverrideLaunchCmd"] = "OverrideCommands",
            ["OverrideConsole"] = "OverrideConsole",
            ["OverrideGameTime"] = "OverrideGameTime",
            ["OverrideEnv"] = "OverrideEnv",
            ["OverridePerformance"] = "OverridePerformance",
            ["OverrideNativeWorkarounds"] = "OverrideNativeWorkarounds",
            ["OverrideMiscellaneous"] = "OverrideMiscellaneous",
            ["OverrideLegacySettings"] = "OverrideLegacySettings",
            ["OverrideModDownloadLoaders"] = "OverrideModDownloadLoaders",
        };

    /// <summary>
    ///     Every known instance key, ordered by name (deterministic enumeration for the
    ///     settings endpoint).
    /// </summary>
    public static IReadOnlyCollection<InstanceKeyEntry> All => AllMap.Values;

    public static InstanceKeyEntry? Resolve(string key) => AllMap.GetValueOrDefault(key);

    // ------------------------------------------------------------------ construction helpers

    /// <summary>
    ///     A settings key (the override families and the instance-only config keys): the
    ///     apply closure lands in the settings files, the descriptor probe never fires.
    /// </summary>
    private static InstanceKeyEntry S(string key, InstancePlacement placement, string? gate,
        Func<FlintConfigFile, InstanceSettingsFile, InstanceConfigFile, object?> get,
        Func<InstanceSettingsFile, bool> isSet,
        Func<InstanceSettingsFile, object?, InstanceSettingsFile> apply) =>
        new(key, gate, placement, get, (settings, _) => isSet(settings), apply, null);

    /// <summary>
    ///     A descriptor key (identity, type, managed pack, export): the apply closure lands
    ///     in instance.json, the settings probe never fires.
    /// </summary>
    private static InstanceKeyEntry D(string key,
        Func<FlintConfigFile, InstanceSettingsFile, InstanceConfigFile, object?> get,
        Func<InstanceConfigFile, bool> isSet,
        Func<InstanceConfigFile, object?, InstanceConfigFile> apply) =>
        new(key, null, InstancePlacement.Descriptor, get, (_, descriptor) => isSet(descriptor), null, apply);

    /// <summary>
    ///     A passthrough key: the read resolves through the user layer, neither payload
    ///     takes a write.
    /// </summary>
    private static InstanceKeyEntry P(string key,
        Func<FlintConfigFile, InstanceSettingsFile, InstanceConfigFile, object?> get) =>
        new(key, null, InstancePlacement.Passthrough, get, (_, _) => false, null, null);

    /// <summary>
    ///     null-preserving coercions: a null write RESETS the member to "not set"
    ///     (inherit) — coercing first would materialize zero/false/"" as a real override.
    ///     A legacy value that cannot be read as the member's type stays unset too
    ///     (docs/VALIDATION.md section 6): the ints the INI era cannot deliver (a
    ///     non-numeric string, a list) never land as the coercion's 0.
    /// </summary>
    private static int? IntOf(object? v) => v switch
    {
        null => null,
        int i => i,
        long l => checked((int)l),
        bool b => b ? 1 : 0,
        double d => (int)d,
        string s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null,
        _ => null, // the kinds the INI era cannot deliver as a number (lists, byte arrays)
    };

    private static bool? BoolOf(object? v) => v is null ? null : Variant.AsBool(v);

    private static string? StringOf(object? v) => v is null ? null : Variant.AsString(v);

    // the three former blob members: the settings value arrives as the native collection
    // (runtime Set / Web PUT array-object) or as a legacy JSON-text string — both accepted
    private static List<ShortcutData>? ShortcutListOf(object? v) => ShortcutListJsonConverter.FromObject(v);

    private static EnvMap? EnvMapOf(object? v) => EnvMapJsonConverter.FromObject(v);

    private static List<string>? StringListOf(object? v) => StringListJsonConverter.FromObject(v);

    /// <summary>
    ///     Boxed-member set probe: a member counts as set when its (boxed) value is
    ///     non-null — int?/string?/bool? all box, null stays null.
    /// </summary>
    private static bool Any(params object?[] members)
    {
        foreach (var member in members)
            if (member is not null)
                return true;

        return false;
    }

    // ------------------------------------------------------------- gate getters / clears
    // The gates read the MERGED instance settings view (the settings store's Current) —
    // every family sits whole in one of the store's two files, so the merged view is the
    // one place a family's members can be seen together.

    private static bool GateJavaLocation(InstanceSettingsFile s) =>
        Any(s.Launch.Java.JavaPath, s.Launch.Java.IgnoreJavaCompatibility);

    private static bool GateJavaArgs(InstanceSettingsFile s) => s.Launch.Java.JvmArgs is not null;

    private static bool GateMemory(InstanceSettingsFile s) => Any(
        s.Launch.Memory.MinMemAlloc, s.Launch.Memory.MaxMemAlloc,
        s.Launch.Memory.LowMemWarning);

    private static bool GateWindow(InstanceSettingsFile s) => Any(
        s.Launch.Window.LaunchMaximized, s.Launch.Window.MinecraftWinWidth,
        s.Launch.Window.MinecraftWinHeight);

    private static bool GateCommands(InstanceSettingsFile s) => Any(
        s.Launch.Commands.PreLoadCommand, s.Launch.Commands.PreLaunchCommand,
        s.Launch.Commands.WrapperCommand, s.Launch.Commands.PostExitCommand);

    private static bool GateEnv(InstanceSettingsFile s) => s.Launch.Env is not null;

    private static bool GatePerformance(InstanceSettingsFile s) => Any(
        s.Launch.Performance.EnableFeralGamemode, s.Launch.Performance.EnableMangoHud,
        s.Launch.Performance.UseDiscreteGpu, s.Launch.Performance.UseZink);

    private static bool GateNativeLib(InstanceSettingsFile s) => Any(
        s.Launch.NativeLib.UseNativeOpenAl, s.Launch.NativeLib.CustomOpenAlPath,
        s.Launch.NativeLib.UseNativeGlfw, s.Launch.NativeLib.CustomGlfwPath,
        s.Launch.NativeLib.UseNativeSdl, s.Launch.NativeLib.CustomSdlPath);

    private static bool GateConsole(InstanceSettingsFile s) => Any(
        s.Console.ShowConsole, s.Console.AutoCloseConsole,
        s.Console.ShowConsoleOnError, s.Console.LogPrePostOutput);

    private static bool GateGameTime(InstanceSettingsFile s) => Any(
        s.GameTime.ShowGameTime, s.GameTime.RecordGameTime);

    private static bool GateMiscellaneous(InstanceSettingsFile s) => Any(
        s.CloseAfterLaunch, s.QuitAfterGameStop);

    private static bool GateLegacySettings(InstanceSettingsFile s) => s.OnlineFixes is not null;

    private static bool GateModDownloadLoaders(InstanceSettingsFile s) => s.ModDownloadLoaders is not null;

    /// <summary>
    ///     The gate write: false/null clears the family (the members fall back to
    ///     inheritance); true is a no-op (the family is derived from its members).
    /// </summary>
    private static InstanceSettingsFile GateWrite(InstanceSettingsFile s, object? value,
        Func<InstanceSettingsFile, InstanceSettingsFile> clear) =>
        Variant.AsBool(value) ? s : clear(s);

    // ---- explicit family clears (with-expressions only — no reflection, AOT)

    private static InstanceSettingsFile ClearJavaLocation(InstanceSettingsFile s) => s with
    {
        Launch = s.Launch with
        {
            Java = s.Launch.Java with { JavaPath = null, IgnoreJavaCompatibility = null },
        },
    };

    private static InstanceSettingsFile ClearJavaArgs(InstanceSettingsFile s) => s with
    {
        Launch = s.Launch with
        {
            Java = s.Launch.Java with { JvmArgs = null },
        },
    };

    private static InstanceSettingsFile ClearMemory(InstanceSettingsFile s) => s with
    {
        Launch = s.Launch with { Memory = new InstanceMemoryConfig() },
    };

    private static InstanceSettingsFile ClearWindow(InstanceSettingsFile s) => s with
    {
        Launch = s.Launch with { Window = new InstanceWindowConfig() },
    };

    private static InstanceSettingsFile ClearCommands(InstanceSettingsFile s) => s with
    {
        Launch = s.Launch with { Commands = new InstanceCommandsConfig() },
    };

    private static InstanceSettingsFile ClearEnv(InstanceSettingsFile s) => s with
    {
        Launch = s.Launch with { Env = null },
    };

    private static InstanceSettingsFile ClearPerformance(InstanceSettingsFile s) => s with
    {
        Launch = s.Launch with { Performance = new InstancePerformanceConfig() },
    };

    private static InstanceSettingsFile ClearNativeLib(InstanceSettingsFile s) => s with
    {
        Launch = s.Launch with { NativeLib = new InstanceNativeLibConfig() },
    };

    private static InstanceSettingsFile ClearConsole(InstanceSettingsFile s) => s with
    {
        // the domain is materialized — "clear" resets its scalars to null (inherit)
        Console = new InstanceConsoleConfig
        {
            ShowConsole = null, AutoCloseConsole = null, ShowConsoleOnError = null, LogPrePostOutput = null,
        },
    };

    private static InstanceSettingsFile ClearGameTime(InstanceSettingsFile s) => s with
    {
        GameTime = new InstanceGameTimeConfig { ShowGameTime = null, RecordGameTime = null },
    };

    private static InstanceSettingsFile ClearMiscellaneous(InstanceSettingsFile s) => s with
    {
        CloseAfterLaunch = null,
        QuitAfterGameStop = null,
    };

    private static InstanceSettingsFile ClearLegacySettings(InstanceSettingsFile s) => s with
    {
        OnlineFixes = null,
    };

    private static InstanceSettingsFile ClearModDownloadLoaders(InstanceSettingsFile s) => s with
    {
        ModDownloadLoaders = null,
    };

    // ------------------------------------------------------------------------ the registry

    private static Dictionary<string, InstanceKeyEntry> Build()
    {
        List<InstanceKeyEntry> entries =
        [
            // ---- identity (instance data, docs/reform/LAYERING.md section 3: not config;
            //      defaults via the Setting registrations)
            D("uuid",
                (_, _, i) => i.Identity.Uuid,
                i => i.Identity.Uuid is not null,
                (i, v) => i with { Identity = i.Identity with { Uuid = StringOf(v) } }),
            D("name",
                (_, _, i) => i.Identity.Name,
                i => i.Identity.Name is not null,
                (i, v) => i with { Identity = i.Identity with { Name = StringOf(v) } }),
            D("iconKey",
                (_, _, i) => i.Identity.IconKey,
                i => i.Identity.IconKey is not null,
                (i, v) => i with { Identity = i.Identity with { IconKey = StringOf(v) } }),
            D("notes",
                (_, _, i) => i.Identity.Notes,
                i => i.Identity.Notes is not null,
                (i, v) => i with { Identity = i.Identity with { Notes = StringOf(v) } }),
            D("shortcuts",
                (_, _, i) => i.Identity.Shortcuts,
                i => i.Identity.Shortcuts is not null,
                (i, v) => i with { Identity = i.Identity with { Shortcuts = ShortcutListOf(v) } })
                with { JsonShape = SettingsJsonShape.Shortcuts },

            // ---- java location + arguments — machine-bound, .local/settings.json
            // (OverrideJavaLocation: path + compatibility; OverrideJavaArgs: args)
            S("JavaPath", InstancePlacement.Local, "OverrideJavaLocation",
                (u, s, _) => s.Launch.Java.JavaPath ?? u.Java.JavaPath,
                s => s.Launch.Java.JavaPath is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Java = s.Launch.Java with { JavaPath = StringOf(v) },
                    },
                }),
            S("IgnoreJavaCompatibility", InstancePlacement.Local, "OverrideJavaLocation",
                (u, s, _) => s.Launch.Java.IgnoreJavaCompatibility ?? u.Java.IgnoreJavaCompatibility,
                s => s.Launch.Java.IgnoreJavaCompatibility is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Java = s.Launch.Java with { IgnoreJavaCompatibility = BoolOf(v) },
                    },
                }),
            S("JvmArgs", InstancePlacement.Local, "OverrideJavaArgs",
                (u, s, _) => s.Launch.Java.JvmArgs ?? u.Java.JvmArgs,
                s => s.Launch.Java.JvmArgs is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Java = s.Launch.Java with { JvmArgs = StringOf(v) },
                    },
                }),
            // the automation flag is a preference (no machine binding): settings.json
            S("AutomaticJava", InstancePlacement.Roamable, null,
                (_, s, _) => s.Launch.Java.AutomaticJava,
                s => s.Launch.Java.AutomaticJava is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Java = s.Launch.Java with { AutomaticJava = BoolOf(v) },
                    },
                }),

            // ---- memory (OverrideMemory) — bound by the physical RAM, .local/settings.json
            S("MinMemAlloc", InstancePlacement.Local, "OverrideMemory",
                (u, s, _) => s.Launch.Memory.MinMemAlloc ?? u.Memory.MinMemAlloc,
                s => s.Launch.Memory.MinMemAlloc is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Memory = s.Launch.Memory with { MinMemAlloc = IntOf(v) },
                    },
                }),
            S("MaxMemAlloc", InstancePlacement.Local, "OverrideMemory",
                (u, s, _) => s.Launch.Memory.MaxMemAlloc ?? u.Memory.MaxMemAlloc,
                s => s.Launch.Memory.MaxMemAlloc is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Memory = s.Launch.Memory with { MaxMemAlloc = IntOf(v) },
                    },
                }),
            // PermGen died with the Java <8 support floor (2026-10-05): an imported
            // instance.cfg PermGen key is now an unknown key and drops silently.
            S("LowMemWarning", InstancePlacement.Local, "OverrideMemory",
                (u, s, _) => s.Launch.Memory.LowMemWarning ?? u.Memory.LowMemWarning,
                s => s.Launch.Memory.LowMemWarning is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Memory = s.Launch.Memory with { LowMemWarning = BoolOf(v) },
                    },
                }),

            // ---- window (OverrideWindow) — a preference, settings.json
            S("LaunchMaximized", InstancePlacement.Roamable, "OverrideWindow",
                (u, s, _) => s.Launch.Window.LaunchMaximized ?? u.Window.LaunchMaximized,
                s => s.Launch.Window.LaunchMaximized is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Window = s.Launch.Window with { LaunchMaximized = BoolOf(v) },
                    },
                }),
            S("MinecraftWinWidth", InstancePlacement.Roamable, "OverrideWindow",
                (u, s, _) => s.Launch.Window.MinecraftWinWidth ?? u.Window.MinecraftWinWidth,
                s => s.Launch.Window.MinecraftWinWidth is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Window = s.Launch.Window with { MinecraftWinWidth = IntOf(v) },
                    },
                }),
            S("MinecraftWinHeight", InstancePlacement.Roamable, "OverrideWindow",
                (u, s, _) => s.Launch.Window.MinecraftWinHeight ?? u.Window.MinecraftWinHeight,
                s => s.Launch.Window.MinecraftWinHeight is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Window = s.Launch.Window with { MinecraftWinHeight = IntOf(v) },
                    },
                }),

            // ---- commands (OverrideCommands, synonym OverrideLaunchCmd) — the tools they
            // name are installed per machine, .local/settings.json
            S("PreLoadCommand", InstancePlacement.Local, "OverrideCommands",
                (u, s, _) => s.Launch.Commands.PreLoadCommand ?? u.Commands.PreLoadCommand,
                s => s.Launch.Commands.PreLoadCommand is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Commands = s.Launch.Commands with { PreLoadCommand = StringOf(v) },
                    },
                }),
            S("PreLaunchCommand", InstancePlacement.Local, "OverrideCommands",
                (u, s, _) => s.Launch.Commands.PreLaunchCommand ?? u.Commands.PreLaunchCommand,
                s => s.Launch.Commands.PreLaunchCommand is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Commands = s.Launch.Commands with { PreLaunchCommand = StringOf(v) },
                    },
                }),
            S("WrapperCommand", InstancePlacement.Local, "OverrideCommands",
                (u, s, _) => s.Launch.Commands.WrapperCommand ?? u.Commands.WrapperCommand,
                s => s.Launch.Commands.WrapperCommand is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Commands = s.Launch.Commands with { WrapperCommand = StringOf(v) },
                    },
                }),
            S("PostExitCommand", InstancePlacement.Local, "OverrideCommands",
                (u, s, _) => s.Launch.Commands.PostExitCommand ?? u.Commands.PostExitCommand,
                s => s.Launch.Commands.PostExitCommand is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Commands = s.Launch.Commands with { PostExitCommand = StringOf(v) },
                    },
                }),

            // ---- env (OverrideEnv): the custom environment map's JSON text — the paths and
            // tokens it carries are machine-bound, .local/settings.json
            S("Env", InstancePlacement.Local, "OverrideEnv",
                (u, s, _) => s.Launch.Env ?? u.MinecraftMisc.Env,
                s => s.Launch.Env is not null,
                (s, v) => s with { Launch = s.Launch with { Env = EnvMapOf(v) } })
                with { JsonShape = SettingsJsonShape.Map },

            // ---- performance (OverridePerformance) — one Linux machine's tools, .local/settings.json
            S("EnableFeralGamemode", InstancePlacement.Local, "OverridePerformance",
                (u, s, _) => s.Launch.Performance.EnableFeralGamemode ?? u.Performance.EnableFeralGamemode,
                s => s.Launch.Performance.EnableFeralGamemode is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Performance = s.Launch.Performance with
                        {
                            EnableFeralGamemode = BoolOf(v),
                        },
                    },
                }),
            S("EnableMangoHud", InstancePlacement.Local, "OverridePerformance",
                (u, s, _) => s.Launch.Performance.EnableMangoHud ?? u.Performance.EnableMangoHud,
                s => s.Launch.Performance.EnableMangoHud is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Performance = s.Launch.Performance with
                        {
                            EnableMangoHud = BoolOf(v),
                        },
                    },
                }),
            S("UseDiscreteGpu", InstancePlacement.Local, "OverridePerformance",
                (u, s, _) => s.Launch.Performance.UseDiscreteGpu ?? u.Performance.UseDiscreteGpu,
                s => s.Launch.Performance.UseDiscreteGpu is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Performance = s.Launch.Performance with
                        {
                            UseDiscreteGpu = BoolOf(v),
                        },
                    },
                }),
            S("UseZink", InstancePlacement.Local, "OverridePerformance",
                (u, s, _) => s.Launch.Performance.UseZink ?? u.Performance.UseZink,
                s => s.Launch.Performance.UseZink is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        Performance = s.Launch.Performance with { UseZink = BoolOf(v) },
                    },
                }),

            // ---- native library workarounds (OverrideNativeWorkarounds) — the operating
            // system and the library paths, .local/settings.json
            S("UseNativeOpenAL", InstancePlacement.Local, "OverrideNativeWorkarounds",
                (u, s, _) => s.Launch.NativeLib.UseNativeOpenAl ?? u.NativeLib.UseNativeOpenAl,
                s => s.Launch.NativeLib.UseNativeOpenAl is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        NativeLib = s.Launch.NativeLib with
                        {
                            UseNativeOpenAl = BoolOf(v),
                        },
                    },
                }),
            S("CustomOpenALPath", InstancePlacement.Local, "OverrideNativeWorkarounds",
                (u, s, _) => s.Launch.NativeLib.CustomOpenAlPath ?? u.NativeLib.CustomOpenAlPath,
                s => s.Launch.NativeLib.CustomOpenAlPath is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        NativeLib = s.Launch.NativeLib with
                        {
                            CustomOpenAlPath = StringOf(v),
                        },
                    },
                }),
            S("UseNativeGLFW", InstancePlacement.Local, "OverrideNativeWorkarounds",
                (u, s, _) => s.Launch.NativeLib.UseNativeGlfw ?? u.NativeLib.UseNativeGlfw,
                s => s.Launch.NativeLib.UseNativeGlfw is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        NativeLib = s.Launch.NativeLib with
                        {
                            UseNativeGlfw = BoolOf(v),
                        },
                    },
                }),
            S("CustomGLFWPath", InstancePlacement.Local, "OverrideNativeWorkarounds",
                (u, s, _) => s.Launch.NativeLib.CustomGlfwPath ?? u.NativeLib.CustomGlfwPath,
                s => s.Launch.NativeLib.CustomGlfwPath is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        NativeLib = s.Launch.NativeLib with
                        {
                            CustomGlfwPath = StringOf(v),
                        },
                    },
                }),
            S("UseNativeSDL", InstancePlacement.Local, "OverrideNativeWorkarounds",
                (u, s, _) => s.Launch.NativeLib.UseNativeSdl ?? u.NativeLib.UseNativeSdl,
                s => s.Launch.NativeLib.UseNativeSdl is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        NativeLib = s.Launch.NativeLib with
                        {
                            UseNativeSdl = BoolOf(v),
                        },
                    },
                }),
            S("CustomSDLPath", InstancePlacement.Local, "OverrideNativeWorkarounds",
                (u, s, _) => s.Launch.NativeLib.CustomSdlPath ?? u.NativeLib.CustomSdlPath,
                s => s.Launch.NativeLib.CustomSdlPath is not null,
                (s, v) => s with
                {
                    Launch = s.Launch with
                    {
                        NativeLib = s.Launch.NativeLib with
                        {
                            CustomSdlPath = StringOf(v),
                        },
                    },
                }),

            // ---- console (OverrideConsole) — a preference, settings.json; the passthrough
            // pair is NOT here
            S("ShowConsole", InstancePlacement.Roamable, "OverrideConsole",
                (u, s, _) => s.Console.ShowConsole ?? u.Console.ShowConsole,
                s => s.Console.ShowConsole is not null,
                (s, v) => s with
                {
                    Console = s.Console with { ShowConsole = BoolOf(v) },
                }),
            S("AutoCloseConsole", InstancePlacement.Roamable, "OverrideConsole",
                (u, s, _) => s.Console.AutoCloseConsole ?? u.Console.AutoCloseConsole,
                s => s.Console.AutoCloseConsole is not null,
                (s, v) => s with
                {
                    Console = s.Console with { AutoCloseConsole = BoolOf(v) },
                }),
            S("ShowConsoleOnError", InstancePlacement.Roamable, "OverrideConsole",
                (u, s, _) => s.Console.ShowConsoleOnError ?? u.Console.ShowConsoleOnError,
                s => s.Console.ShowConsoleOnError is not null,
                (s, v) => s with
                {
                    Console = s.Console with { ShowConsoleOnError = BoolOf(v) },
                }),
            S("LogPrePostOutput", InstancePlacement.Roamable, "OverrideConsole",
                (u, s, _) => s.Console.LogPrePostOutput ?? u.Console.LogPrePostOutput,
                s => s.Console.LogPrePostOutput is not null,
                (s, v) => s with
                {
                    Console = s.Console with { LogPrePostOutput = BoolOf(v) },
                }),

            // ---- game time (OverrideGameTime) — a preference, settings.json
            S("ShowGameTime", InstancePlacement.Roamable, "OverrideGameTime",
                (u, s, _) => s.GameTime.ShowGameTime ?? u.GameTime.ShowGameTime,
                s => s.GameTime.ShowGameTime is not null,
                (s, v) => s with
                {
                    GameTime = s.GameTime with { ShowGameTime = BoolOf(v) },
                }),
            S("RecordGameTime", InstancePlacement.Roamable, "OverrideGameTime",
                (u, s, _) => s.GameTime.RecordGameTime ?? u.GameTime.RecordGameTime,
                s => s.GameTime.RecordGameTime is not null,
                (s, v) => s with
                {
                    GameTime = s.GameTime with { RecordGameTime = BoolOf(v) },
                }),

            // ---- miscellaneous gates (OverrideMiscellaneous / OverrideLegacySettings /
            //      OverrideModDownloadLoaders) — preferences, settings.json
            S("CloseAfterLaunch", InstancePlacement.Roamable, "OverrideMiscellaneous",
                (u, s, _) => s.CloseAfterLaunch ?? u.Launcher.CloseAfterLaunch,
                s => s.CloseAfterLaunch is not null,
                (s, v) => s with { CloseAfterLaunch = BoolOf(v) }),
            S("QuitAfterGameStop", InstancePlacement.Roamable, "OverrideMiscellaneous",
                (u, s, _) => s.QuitAfterGameStop ?? u.Launcher.QuitAfterGameStop,
                s => s.QuitAfterGameStop is not null,
                (s, v) => s with { QuitAfterGameStop = BoolOf(v) }),
            S("OnlineFixes", InstancePlacement.Roamable, "OverrideLegacySettings",
                (u, s, _) => s.OnlineFixes ?? u.MinecraftMisc.OnlineFixes,
                s => s.OnlineFixes is not null,
                (s, v) => s with { OnlineFixes = BoolOf(v) }),
            S("ModDownloadLoaders", InstancePlacement.Roamable, "OverrideModDownloadLoaders",
                (_, s, _) => s.ModDownloadLoaders,
                s => s.ModDownloadLoaders is not null,
                (s, v) => s with { ModDownloadLoaders = StringListOf(v) })
                with { JsonShape = SettingsJsonShape.StringList },

            // ---- instance-only config keys (join target, account binding, game-time
            // counting, latest-version tracking) — preferences, settings.json
            S("JoinServerOnLaunch", InstancePlacement.Roamable, null,
                (_, s, _) => s.JoinServerOnLaunch,
                s => s.JoinServerOnLaunch is not null,
                (s, v) => s with { JoinServerOnLaunch = BoolOf(v) }),
            S("JoinServerOnLaunchAddress", InstancePlacement.Roamable, null,
                (_, s, _) => s.JoinServerOnLaunchAddress,
                s => s.JoinServerOnLaunchAddress is not null,
                (s, v) => s with { JoinServerOnLaunchAddress = StringOf(v) }),
            S("JoinWorldOnLaunch", InstancePlacement.Roamable, null,
                (_, s, _) => s.JoinWorldOnLaunch,
                s => s.JoinWorldOnLaunch is not null,
                (s, v) => s with { JoinWorldOnLaunch = StringOf(v) }),
            S("UseAccountForInstance", InstancePlacement.Roamable, null,
                (_, s, _) => s.UseAccountForInstance,
                s => s.UseAccountForInstance is not null,
                (s, v) => s with { UseAccountForInstance = BoolOf(v) }),
            S("InstanceAccountId", InstancePlacement.Roamable, null,
                (_, s, _) => s.InstanceAccountId,
                s => s.InstanceAccountId is not null,
                (s, v) => s with { InstanceAccountId = StringOf(v) }),
            S("CountGameTime", InstancePlacement.Roamable, null,
                (_, s, _) => s.CountGameTime,
                s => s.CountGameTime is not null,
                (s, v) => s with { CountGameTime = BoolOf(v) }),
            // linkedInstances is instance data (docs/reform/LAYERING.md section 3), instance.json
            D("linkedInstances",
                (_, _, i) => i.Misc.LinkedInstances,
                i => i.Misc.LinkedInstances is not null,
                (i, v) => i with
                {
                    Misc = i.Misc with { LinkedInstances = ToStringList(v) },
                }) with { JsonShape = SettingsJsonShape.StringList },
            S("GlobalDataPacksEnabled", InstancePlacement.Roamable, null,
                (_, s, _) => s.GlobalDataPacksEnabled,
                s => s.GlobalDataPacksEnabled is not null,
                (s, v) => s with { GlobalDataPacksEnabled = BoolOf(v) }),
            // the pack path points into this machine's folders — .local/settings.json while
            // the enable flag roams (docs/reform/LAYERING.md section 3)
            S("GlobalDataPacksPath", InstancePlacement.Local, null,
                (_, s, _) => s.GlobalDataPacksPath,
                s => s.GlobalDataPacksPath is not null,
                (s, v) => s with { GlobalDataPacksPath = StringOf(v) }),
            S("UseLatestMinecraftVersion", InstancePlacement.Roamable, null,
                (_, s, _) => s.UseLatestMinecraftVersion,
                s => s.UseLatestMinecraftVersion is not null,
                (s, v) => s with { UseLatestMinecraftVersion = BoolOf(v) }),
            S("UseLatestMinecraftVersionType", InstancePlacement.Roamable, null,
                (_, s, _) => s.UseLatestMinecraftVersionType,
                s => s.UseLatestMinecraftVersionType is not null,
                (s, v) => s with { UseLatestMinecraftVersionType = StringOf(v) }),
            D("InstanceType",
                (_, _, i) => i.Misc.InstanceType,
                i => i.Misc.InstanceType is not null,
                (i, v) => i with
                {
                    Misc = i.Misc with { InstanceType = StringOf(v) },
                }),

            // ---- managed pack (the ManagedPack family) — provenance data, instance.json
            D("ManagedPack",
                (_, _, i) => i.Managed.IsManagedPack,
                i => i.Managed.IsManagedPack is not null,
                (i, v) => i with
                {
                    Managed = i.Managed with { IsManagedPack = BoolOf(v) },
                }),
            D("ManagedPackType",
                (_, _, i) => i.Managed.Type,
                i => i.Managed.Type is not null,
                (i, v) => i with { Managed = i.Managed with { Type = StringOf(v) } }),
            D("ManagedPackID",
                (_, _, i) => i.Managed.Id,
                i => i.Managed.Id is not null,
                (i, v) => i with { Managed = i.Managed with { Id = StringOf(v) } }),
            D("ManagedPackName",
                (_, _, i) => i.Managed.Name,
                i => i.Managed.Name is not null,
                (i, v) => i with { Managed = i.Managed with { Name = StringOf(v) } }),
            D("ManagedPackVersionID",
                (_, _, i) => i.Managed.VersionId,
                i => i.Managed.VersionId is not null,
                (i, v) => i with
                {
                    Managed = i.Managed with { VersionId = StringOf(v) },
                }),
            D("ManagedPackVersionName",
                (_, _, i) => i.Managed.VersionName,
                i => i.Managed.VersionName is not null,
                (i, v) => i with
                {
                    Managed = i.Managed with { VersionName = StringOf(v) },
                }),
            D("ManagedPackURL",
                (_, _, i) => i.Managed.Url,
                i => i.Managed.Url is not null,
                (i, v) => i with { Managed = i.Managed with { Url = StringOf(v) } }),

            // ---- export family — data, instance.json
            D("ExportName",
                (_, _, i) => i.Export.Name,
                i => i.Export.Name is not null,
                (i, v) => i with { Export = i.Export with { Name = StringOf(v) } }),
            D("ExportVersion",
                (_, _, i) => i.Export.Version,
                i => i.Export.Version is not null,
                (i, v) => i with { Export = i.Export with { Version = StringOf(v) } }),
            D("ExportSummary",
                (_, _, i) => i.Export.Summary,
                i => i.Export.Summary is not null,
                (i, v) => i with { Export = i.Export with { Summary = StringOf(v) } }),
            D("ExportAuthor",
                (_, _, i) => i.Export.Author,
                i => i.Export.Author is not null,
                (i, v) => i with { Export = i.Export with { Author = StringOf(v) } }),
            D("ExportOptionalFiles",
                (_, _, i) => i.Export.OptionalFiles,
                i => i.Export.OptionalFiles is not null,
                (i, v) => i with
                {
                    Export = i.Export with { OptionalFiles = BoolOf(v) },
                }),
            D("ExportRecommendedRAM",
                (_, _, i) => i.Export.RecommendedRam,
                i => i.Export.RecommendedRam is not null,
                (i, v) => i with
                {
                    Export = i.Export with
                    {
                        // IntOf already preserves null ("not configured", the C++ default)
                        RecommendedRam = IntOf(v),
                    },
                }),
            // the profiler is config and roamed inside the export record until the settings
            // split moved it to settings.json (docs/reform/LAYERING.md section 3)
            S("Profiler", InstancePlacement.Roamable, null,
                (_, s, _) => s.Profiler,
                s => s.Profiler is not null,
                (s, v) => s with { Profiler = StringOf(v) }),

            // ---- the passthrough pair: global-only reads, instance writes dropped
            P("ConsoleMaxLines", (u, _, _) => u.Console.ConsoleMaxLines),
            P("ConsoleOverflowStop", (u, _, _) => u.Console.ConsoleOverflowStop),

            // ---- the derived gates (read = any family member non-null in the merged
            //      settings view; write false = clear). The placement names the file the
            //      family's clear touches — the family is the unit of placement
            //      (docs/reform/LAYERING.md section 1), so all of its members sit in that
            //      one file; the gates themselves are stored in no file. Every gate's INI
            //      spelling lives in GateIniSpellings.
            S("OverrideJavaLocation", InstancePlacement.Local, "OverrideJavaLocation",
                (_, s, _) => GateJavaLocation(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearJavaLocation)),
            S("OverrideJavaArgs", InstancePlacement.Local, "OverrideJavaArgs",
                (_, s, _) => GateJavaArgs(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearJavaArgs)),
            S("OverrideMemory", InstancePlacement.Local, "OverrideMemory",
                (_, s, _) => GateMemory(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearMemory)),
            S("OverrideWindow", InstancePlacement.Roamable, "OverrideWindow",
                (_, s, _) => GateWindow(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearWindow)),
            S("OverrideCommands", InstancePlacement.Local, "OverrideCommands",
                (_, s, _) => GateCommands(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearCommands)),
            S("OverrideLaunchCmd", InstancePlacement.Local, "OverrideCommands", // the legacy synonym of the commands gate
                (_, s, _) => GateCommands(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearCommands)),
            S("OverrideEnv", InstancePlacement.Local, "OverrideEnv",
                (_, s, _) => GateEnv(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearEnv)),
            S("OverrideConsole", InstancePlacement.Roamable, "OverrideConsole",
                (_, s, _) => GateConsole(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearConsole)),
            S("OverrideGameTime", InstancePlacement.Roamable, "OverrideGameTime",
                (_, s, _) => GateGameTime(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearGameTime)),
            S("OverrideNativeWorkarounds", InstancePlacement.Local, "OverrideNativeWorkarounds",
                (_, s, _) => GateNativeLib(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearNativeLib)),
            S("OverridePerformance", InstancePlacement.Local, "OverridePerformance",
                (_, s, _) => GatePerformance(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearPerformance)),
            S("OverrideMiscellaneous", InstancePlacement.Roamable, "OverrideMiscellaneous",
                (_, s, _) => GateMiscellaneous(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearMiscellaneous)),
            S("OverrideLegacySettings", InstancePlacement.Roamable, "OverrideLegacySettings",
                (_, s, _) => GateLegacySettings(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearLegacySettings)),
            S("OverrideModDownloadLoaders", InstancePlacement.Roamable, "OverrideModDownloadLoaders",
                (_, s, _) => GateModDownloadLoaders(s),
                _ => false,
                (s, v) => GateWrite(s, v, ClearModDownloadLoaders)),
        ];

        var map = new Dictionary<string, InstanceKeyEntry>(StringComparer.Ordinal);
        foreach (var entry in entries) map.Add(entry.Key, entry);
        return map;
    }

    /// <summary>
    ///     linkedInstances accepts a real string list (typed writes) or the legacy JSON
    ///     array text (INI import). Null passes through (reset to inherit). Entries are stored
    ///     verbatim — the dirname→uuid conversion is the discovery-side pass in
    ///     InstanceList, not a transform of this layer.
    /// </summary>
    private static IReadOnlyList<string>? ToStringList(object? value) => value switch
    {
        null => null,
        IReadOnlyList<string> list => list,
        IEnumerable<string> en => en.ToList(),
        string text => SettingsJson.ToStringList(text),
        _ => null,
    };
}
