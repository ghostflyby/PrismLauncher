// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The single settings-key registry: every global settings key maps
// to its record domain member exactly once — GET/PUT /settings (the wire groups reference
// this table, the old Web Groups value-table retired), the instance-side adapter view
// (FlintConfigSettings — the override/passthrough pairs pull Setting objects from it),
// and the INI importer (one pass sorts keys through the same Apply functions).
//
// Each key also names its placement: the roamable flint.json in the config root or the
// machine-bound .local/flint.json under the data root (docs/reform/LAYERING.md section 3;
// the placement is a per-key annotation and does not move record-domain members).
//
// Defaults come from the record property initializers via the resolved fold — this table
// never states a value twice. The three secret keys are listed with Secret=true so the
// wire groups keep accepting them; their storage is the ISecretStore, never the config.

using FlintLauncher.Core.Settings;

namespace FlintLauncher.Core.Config;

/// <summary>Which launcher config file a key persists to (docs/reform/LAYERING.md
/// section 3): a placement of the key, not of its record domain — two keys of one domain
/// can land in different files.</summary>
public enum ConfigPlacement
{
    /// <summary>The config-root flint.json — usable on another machine.</summary>
    Roamable,

    /// <summary>The data-root .local/flint.json — bound to this machine.</summary>
    Local,
}

/// <summary>One settings key: identity, boxed record default (the wire's type anchor),
/// whether the value is a store secret, which file the key persists to, the resolved-value
/// getter and the typed setter (applied immutably over a resolved config; coerces
/// INI/JSON/boxed inputs like the C++ QVariant reads did), and the JSON shape a JSON-shaped
/// value takes (null for a scalar).</summary>
public sealed record ConfigKeyEntry(
    string Key,
    object? Default,
    bool Secret,
    ConfigPlacement Placement,
    Func<FlintConfigFile, object?> Get,
    Func<FlintConfigFile, object?, FlintConfigFile> Apply,
    SettingsJsonShape? JsonShape = null);

public static class FlintConfigKeys
{
    /// <summary>The secret keys: same names as the old settings keys (the wire is
    /// unchanged) but stored in the ISecretStore, never in flint.json.</summary>
    public static readonly IReadOnlyList<string> SecretKeys =
    [
        "ProxyPass",
        "ModrinthToken",
        "FlameKeyOverride",
    ];

    /// <summary>The C++ Setting synonym lists (launcher/Application.cpp registerSetting brace
    /// lists): the legacy INI spellings → the primary registry key. The C++ settings chain
    /// answered reads through the whole synonym list (INISettingsObject::retrieveValue walks
    /// configKeys() and takes the first hit), so an old prismlauncher.cfg carrying e.g.
    /// ProxyPassword/CFKeyOverride must land under the primary — not be silently dropped.
    /// flint.json itself stays primary-name-only (the aliases are an INI-read compat layer);
    /// the CentralModsDir|ModsDir pair is deliberately absent — the primary itself is
    /// unregistered (a true dead setting), and an alias of a dead key stays dead.</summary>
    private static readonly Dictionary<string, string> AliasToPrimary = new(StringComparer.Ordinal)
    {
        // Application.cpp:740-742 (window size)
        ["MCWindowMaximize"] = "LaunchMaximized",
        ["MCWindowWidth"] = "MinecraftWinWidth",
        ["MCWindowHeight"] = "MinecraftWinHeight",
        // Application.cpp:746-749 (proxy)
        ["ProxyHostName"] = "ProxyAddr",
        ["ProxyUsername"] = "ProxyUser",
        ["ProxyPassword"] = "ProxyPass", // the secret alias — redirects with the primary
        // Application.cpp:752-753 (memory)
        ["MinMemoryAlloc"] = "MinMemAlloc",
        ["MaxMemoryAlloc"] = "MaxMemAlloc",
        // Application.cpp:811-813 (custom commands)
        ["PreLoadCmd"] = "PreLoadCommand",
        ["PreLaunchCmd"] = "PreLaunchCommand",
        ["PostExitCmd"] = "PostExitCommand",
        // Application.cpp:894 (resource mirror)
        ["ResourceURL"] = "ResourceURLOverride",
        // Application.cpp:912 (flame api key — the secret alias)
        ["CFKeyOverride"] = "FlameKeyOverride",
    };

    private static readonly Dictionary<string, ConfigKeyEntry> AllMap = Build();

    /// <summary>Every registered key, ordered by name (deterministic adapter registration).</summary>
    public static IReadOnlyCollection<ConfigKeyEntry> All => AllMap.Values;

    /// <summary>The primary registry name for an INI spelling: an alias folds to its primary,
    /// a primary (or unknown key) passes through unchanged.</summary>
    public static string Canonical(string key) => AliasToPrimary.GetValueOrDefault(key, key);

    public static ConfigKeyEntry? Resolve(string key) => AllMap.GetValueOrDefault(Canonical(key));

    public static object? Default(string key) => AllMap.GetValueOrDefault(Canonical(key))?.Default;

    /// <summary>The JSON shape a JSON-shaped key takes; null for a scalar key.</summary>
    public static SettingsJsonShape? ShapeOf(string key) => AllMap.GetValueOrDefault(Canonical(key))?.JsonShape;

    /// <summary>Which launcher config file one registered key persists to (the secret keys
    /// are registered for the wire only and land in neither file); null for an unknown
    /// key.</summary>
    public static ConfigPlacement? PlacementOf(string key) =>
        AllMap.GetValueOrDefault(Canonical(key))?.Placement;

    public static bool IsSecret(string key) => SecretKeys.Contains(Canonical(key));

    private static ConfigKeyEntry Entry(string key, ConfigPlacement placement,
        Func<FlintConfigFile, object?> get, Func<FlintConfigFile, object?, FlintConfigFile> apply) =>
        new(key, Default0(get), Secret: false, placement, get, apply);

    /// <summary>A key whose value is JSON, stored through a setter that also reads the
    /// legacy JSON-text form.</summary>
    private static ConfigKeyEntry JsonEntry(string key, SettingsJsonShape shape, ConfigPlacement placement,
        Func<FlintConfigFile, object?> get, Func<FlintConfigFile, object?, FlintConfigFile> apply) =>
        new(key, Default0(get), Secret: false, placement, get, apply, shape);

    private static ConfigKeyEntry SecretEntry(string key) =>
        new(key, "", Secret: true, ConfigPlacement.Roamable, _ => "", static (f, _) => f);

    /// <summary>The boxed default of a key = its value in the all-defaults record.</summary>
    private static object? Default0(Func<FlintConfigFile, object?> get) => get(FlintConfigFile.Default());

    private static Dictionary<string, ConfigKeyEntry> Build()
    {
        List<ConfigKeyEntry> entries =
        [
            // ---- launcher (concurrency/network + instance list + launcher close switches)
            Entry("MenuBarInsteadOfToolBar", ConfigPlacement.Roamable,
                f => f.Launcher.MenuBarInsteadOfToolBar,
                (f, v) => f with { Launcher = f.Launcher with { MenuBarInsteadOfToolBar = Variant.AsBool(v) } }),
            Entry("NumberOfConcurrentTasks", ConfigPlacement.Roamable,
                f => f.Launcher.NumberOfConcurrentTasks,
                (f, v) => f with { Launcher = f.Launcher with { NumberOfConcurrentTasks = Variant.AsInt(v) } }),
            Entry("NumberOfConcurrentDownloads", ConfigPlacement.Roamable,
                f => f.Launcher.NumberOfConcurrentDownloads,
                (f, v) => f with { Launcher = f.Launcher with { NumberOfConcurrentDownloads = Variant.AsInt(v) } }),
            Entry("NumberOfManualRetries", ConfigPlacement.Roamable,
                f => f.Launcher.NumberOfManualRetries,
                (f, v) => f with { Launcher = f.Launcher with { NumberOfManualRetries = Variant.AsInt(v) } }),
            Entry("RequestTimeout", ConfigPlacement.Roamable,
                f => f.Launcher.RequestTimeout,
                (f, v) => f with { Launcher = f.Launcher with { RequestTimeout = Variant.AsInt(v) } }),
            Entry("CloseAfterLaunch", ConfigPlacement.Roamable,
                f => f.Launcher.CloseAfterLaunch,
                (f, v) => f with { Launcher = f.Launcher with { CloseAfterLaunch = Variant.AsBool(v) } }),
            Entry("QuitAfterGameStop", ConfigPlacement.Roamable,
                f => f.Launcher.QuitAfterGameStop,
                (f, v) => f with { Launcher = f.Launcher with { QuitAfterGameStop = Variant.AsBool(v) } }),
            Entry("InstSortMode", ConfigPlacement.Roamable,
                f => f.Launcher.InstSortMode,
                (f, v) => f with { Launcher = f.Launcher with { InstSortMode = Variant.AsString(v) } }),
            Entry("InstRenamingMode", ConfigPlacement.Roamable,
                f => f.Launcher.InstRenamingMode,
                (f, v) => f with { Launcher = f.Launcher with { InstRenamingMode = Variant.AsString(v) } }),

            // ---- console
            Entry("ShowConsole", ConfigPlacement.Roamable,
                f => f.Console.ShowConsole,
                (f, v) => f with { Console = f.Console with { ShowConsole = Variant.AsBool(v) } }),
            Entry("AutoCloseConsole", ConfigPlacement.Roamable,
                f => f.Console.AutoCloseConsole,
                (f, v) => f with { Console = f.Console with { AutoCloseConsole = Variant.AsBool(v) } }),
            Entry("ShowConsoleOnError", ConfigPlacement.Roamable,
                f => f.Console.ShowConsoleOnError,
                (f, v) => f with { Console = f.Console with { ShowConsoleOnError = Variant.AsBool(v) } }),
            Entry("LogPrePostOutput", ConfigPlacement.Roamable,
                f => f.Console.LogPrePostOutput,
                (f, v) => f with { Console = f.Console with { LogPrePostOutput = Variant.AsBool(v) } }),
            Entry("ConsoleMaxLines", ConfigPlacement.Roamable,
                f => f.Console.ConsoleMaxLines,
                (f, v) => f with { Console = f.Console with { ConsoleMaxLines = Variant.AsInt(v) } }),
            Entry("ConsoleOverflowStop", ConfigPlacement.Roamable,
                f => f.Console.ConsoleOverflowStop,
                (f, v) => f with { Console = f.Console with { ConsoleOverflowStop = Variant.AsBool(v) } }),

            // ---- game time
            Entry("ShowGameTime", ConfigPlacement.Roamable,
                f => f.GameTime.ShowGameTime,
                (f, v) => f with { GameTime = f.GameTime with { ShowGameTime = Variant.AsBool(v) } }),
            Entry("ShowGlobalGameTime", ConfigPlacement.Roamable,
                f => f.GameTime.ShowGlobalGameTime,
                (f, v) => f with { GameTime = f.GameTime with { ShowGlobalGameTime = Variant.AsBool(v) } }),
            Entry("ShowGameTimeWithoutDays", ConfigPlacement.Roamable,
                f => f.GameTime.ShowGameTimeWithoutDays,
                (f, v) => f with { GameTime = f.GameTime with { ShowGameTimeWithoutDays = Variant.AsBool(v) } }),
            Entry("RecordGameTime", ConfigPlacement.Roamable,
                f => f.GameTime.RecordGameTime,
                (f, v) => f with { GameTime = f.GameTime with { RecordGameTime = Variant.AsBool(v) } }),

            // ---- window
            Entry("LaunchMaximized", ConfigPlacement.Roamable,
                f => f.Window.LaunchMaximized,
                (f, v) => f with { Window = f.Window with { LaunchMaximized = Variant.AsBool(v) } }),
            Entry("MinecraftWinWidth", ConfigPlacement.Roamable,
                f => f.Window.MinecraftWinWidth,
                (f, v) => f with { Window = f.Window with { MinecraftWinWidth = Variant.AsInt(v) } }),
            Entry("MinecraftWinHeight", ConfigPlacement.Roamable,
                f => f.Window.MinecraftWinHeight,
                (f, v) => f with { Window = f.Window with { MinecraftWinHeight = Variant.AsInt(v) } }),

            // ---- memory
            Entry("MinMemAlloc", ConfigPlacement.Local,
                f => f.Memory.MinMemAlloc,
                (f, v) => f with { Memory = f.Memory with { MinMemAlloc = Variant.AsInt(v) } }),
            Entry("MaxMemAlloc", ConfigPlacement.Local,
                f => f.Memory.MaxMemAlloc,
                (f, v) => f with { Memory = f.Memory with { MaxMemAlloc = Variant.AsInt(v) } }),
            Entry("LowMemWarning", ConfigPlacement.Local,
                f => f.Memory.LowMemWarning,
                (f, v) => f with { Memory = f.Memory with { LowMemWarning = Variant.AsBool(v) } }),

            // ---- performance
            Entry("EnableFeralGamemode", ConfigPlacement.Local,
                f => f.Performance.EnableFeralGamemode,
                (f, v) => f with { Performance = f.Performance with { EnableFeralGamemode = Variant.AsBool(v) } }),
            Entry("EnableMangoHud", ConfigPlacement.Local,
                f => f.Performance.EnableMangoHud,
                (f, v) => f with { Performance = f.Performance with { EnableMangoHud = Variant.AsBool(v) } }),
            Entry("UseDiscreteGpu", ConfigPlacement.Local,
                f => f.Performance.UseDiscreteGpu,
                (f, v) => f with { Performance = f.Performance with { UseDiscreteGpu = Variant.AsBool(v) } }),
            Entry("UseZink", ConfigPlacement.Local,
                f => f.Performance.UseZink,
                (f, v) => f with { Performance = f.Performance with { UseZink = Variant.AsBool(v) } }),

            // ---- native library workarounds
            Entry("UseNativeOpenAL", ConfigPlacement.Local,
                f => f.NativeLib.UseNativeOpenAl,
                (f, v) => f with { NativeLib = f.NativeLib with { UseNativeOpenAl = Variant.AsBool(v) } }),
            Entry("CustomOpenALPath", ConfigPlacement.Local,
                f => f.NativeLib.CustomOpenAlPath,
                (f, v) => f with { NativeLib = f.NativeLib with { CustomOpenAlPath = Variant.AsString(v) } }),
            Entry("UseNativeGLFW", ConfigPlacement.Local,
                f => f.NativeLib.UseNativeGlfw,
                (f, v) => f with { NativeLib = f.NativeLib with { UseNativeGlfw = Variant.AsBool(v) } }),
            Entry("CustomGLFWPath", ConfigPlacement.Local,
                f => f.NativeLib.CustomGlfwPath,
                (f, v) => f with { NativeLib = f.NativeLib with { CustomGlfwPath = Variant.AsString(v) } }),
            Entry("UseNativeSDL", ConfigPlacement.Local,
                f => f.NativeLib.UseNativeSdl,
                (f, v) => f with { NativeLib = f.NativeLib with { UseNativeSdl = Variant.AsBool(v) } }),
            Entry("CustomSDLPath", ConfigPlacement.Local,
                f => f.NativeLib.CustomSdlPath,
                (f, v) => f with { NativeLib = f.NativeLib with { CustomSdlPath = Variant.AsString(v) } }),

            // ---- commands
            Entry("PreLoadCommand", ConfigPlacement.Local,
                f => f.Commands.PreLoadCommand,
                (f, v) => f with { Commands = f.Commands with { PreLoadCommand = Variant.AsString(v) } }),
            Entry("PreLaunchCommand", ConfigPlacement.Local,
                f => f.Commands.PreLaunchCommand,
                (f, v) => f with { Commands = f.Commands with { PreLaunchCommand = Variant.AsString(v) } }),
            Entry("WrapperCommand", ConfigPlacement.Local,
                f => f.Commands.WrapperCommand,
                (f, v) => f with { Commands = f.Commands with { WrapperCommand = Variant.AsString(v) } }),
            Entry("PostExitCommand", ConfigPlacement.Local,
                f => f.Commands.PostExitCommand,
                (f, v) => f with { Commands = f.Commands with { PostExitCommand = Variant.AsString(v) } }),

            // ---- minecraft misc
            Entry("OnlineFixes", ConfigPlacement.Roamable,
                f => f.MinecraftMisc.OnlineFixes,
                (f, v) => f with { MinecraftMisc = f.MinecraftMisc with { OnlineFixes = Variant.AsBool(v) } }),
            JsonEntry("Env", SettingsJsonShape.Map, ConfigPlacement.Local,
                f => f.MinecraftMisc.Env,
                (f, v) => f with { MinecraftMisc = f.MinecraftMisc with { Env = EnvMapJsonConverter.FromObject(v) } }),

            // ---- mod download
            Entry("ModMetadataDisabled", ConfigPlacement.Roamable,
                f => f.ModDownload.ModMetadataDisabled,
                (f, v) => f with { ModDownload = f.ModDownload with { ModMetadataDisabled = Variant.AsBool(v) } }),
            Entry("ModDependenciesDisabled", ConfigPlacement.Roamable,
                f => f.ModDownload.ModDependenciesDisabled,
                (f, v) => f with { ModDownload = f.ModDownload with { ModDependenciesDisabled = Variant.AsBool(v) } }),
            Entry("SkipModpackUpdatePrompt", ConfigPlacement.Roamable,
                f => f.ModDownload.SkipModpackUpdatePrompt,
                (f, v) => f with { ModDownload = f.ModDownload with { SkipModpackUpdatePrompt = Variant.AsBool(v) } }),
            Entry("ShowModIncompat", ConfigPlacement.Roamable,
                f => f.ModDownload.ShowModIncompat,
                (f, v) => f with { ModDownload = f.ModDownload with { ShowModIncompat = Variant.AsBool(v) } }),
            Entry("DownloadGameFilesDuringInstanceCreation", ConfigPlacement.Roamable,
                f => f.ModDownload.DownloadGameFilesDuringInstanceCreation,
                (f, v) => f with
                {
                    ModDownload = f.ModDownload with
                    {
                        DownloadGameFilesDuringInstanceCreation = Variant.AsBool(v),
                    },
                }),
            JsonEntry("ModUpdateReleaseTypes", SettingsJsonShape.StringList, ConfigPlacement.Roamable,
                f => f.ModDownload.ModUpdateReleaseTypes,
                (f, v) => f with { ModDownload = f.ModDownload with { ModUpdateReleaseTypes = Variant.AsString(v) } }),

            // ---- java (the placement is per key: location and arguments are
            // machine-bound, the wizard and the automation switches are preferences;
            // AutomaticJava is an instance key the wire still exposes here — it roams
            // with flint.json until the launcher-level key retires)
            Entry("JavaPath", ConfigPlacement.Local,
                f => f.Java.JavaPath,
                (f, v) => f with { Java = f.Java with { JavaPath = Variant.AsString(v) } }),
            Entry("JvmArgs", ConfigPlacement.Local,
                f => f.Java.JvmArgs,
                (f, v) => f with { Java = f.Java with { JvmArgs = Variant.AsString(v) } }),
            Entry("IgnoreJavaCompatibility", ConfigPlacement.Local,
                f => f.Java.IgnoreJavaCompatibility,
                (f, v) => f with { Java = f.Java with { IgnoreJavaCompatibility = Variant.AsBool(v) } }),
            Entry("IgnoreJavaWizard", ConfigPlacement.Roamable,
                f => f.Java.IgnoreJavaWizard,
                (f, v) => f with { Java = f.Java with { IgnoreJavaWizard = Variant.AsBool(v) } }),
            Entry("AutomaticJavaSwitch", ConfigPlacement.Roamable,
                f => f.Java.AutomaticJavaSwitch,
                (f, v) => f with { Java = f.Java with { AutomaticJavaSwitch = Variant.AsBool(v) } }),
            Entry("AutomaticJavaDownload", ConfigPlacement.Roamable,
                f => f.Java.AutomaticJavaDownload,
                (f, v) => f with { Java = f.Java with { AutomaticJavaDownload = Variant.AsBool(v) } }),
            Entry("AutomaticJava", ConfigPlacement.Roamable,
                f => f.Java.AutomaticJava,
                (f, v) => f with { Java = f.Java with { AutomaticJava = Variant.AsBool(v) } }),

            // ---- dirs (CentralModsDir is dead — zero core consumers, no longer
            // registered; a leftover key in an imported INI stays unread in the file)
            Entry("IconsDir", ConfigPlacement.Local,
                f => f.Dirs.IconsDir,
                (f, v) => f with { Dirs = f.Dirs with { IconsDir = Variant.AsString(v) } }),
            Entry("SkinsDir", ConfigPlacement.Local,
                f => f.Dirs.SkinsDir,
                (f, v) => f with { Dirs = f.Dirs with { SkinsDir = Variant.AsString(v) } }),
            Entry("JavaDir", ConfigPlacement.Local,
                f => f.Dirs.JavaDir,
                (f, v) => f with { Dirs = f.Dirs with { JavaDir = Variant.AsString(v) } }),
            Entry("DownloadsDir", ConfigPlacement.Local,
                f => f.Dirs.DownloadsDir,
                (f, v) => f with { Dirs = f.Dirs with { DownloadsDir = Variant.AsString(v) } }),
            Entry("DownloadsDirWatchRecursive", ConfigPlacement.Local,
                f => f.Dirs.DownloadsDirWatchRecursive,
                (f, v) => f with { Dirs = f.Dirs with { DownloadsDirWatchRecursive = Variant.AsBool(v) } }),
            Entry("MoveModsFromDownloadsDir", ConfigPlacement.Local,
                f => f.Dirs.MoveModsFromDownloadsDir,
                (f, v) => f with { Dirs = f.Dirs with { MoveModsFromDownloadsDir = Variant.AsBool(v) } }),

            // ---- language
            Entry("Language", ConfigPlacement.Roamable,
                f => f.Language.Language,
                (f, v) => f with { Language = f.Language with { Language = Variant.AsString(v) } }),
            Entry("UseSystemLocale", ConfigPlacement.Roamable,
                f => f.Language.UseSystemLocale,
                (f, v) => f with { Language = f.Language with { UseSystemLocale = Variant.AsBool(v) } }),

            // ---- mirrors
            Entry("MetaURLOverride", ConfigPlacement.Local,
                f => f.Mirror.MetaUrlOverride,
                (f, v) => f with { Mirror = f.Mirror with { MetaUrlOverride = Variant.AsString(v) } }),
            Entry("ResourceURLOverride", ConfigPlacement.Local,
                f => f.Mirror.ResourceUrlOverride,
                (f, v) => f with { Mirror = f.Mirror with { ResourceUrlOverride = Variant.AsString(v) } }),
            Entry("LegacyFMLLibsURLOverride", ConfigPlacement.Local,
                f => f.Mirror.LegacyFmlLibsUrlOverride,
                (f, v) => f with { Mirror = f.Mirror with { LegacyFmlLibsUrlOverride = Variant.AsString(v) } }),

            // ---- proxy (no Pass member — the password is a secret below)
            Entry("ProxyType", ConfigPlacement.Local,
                f => f.Proxy.ProxyType,
                (f, v) => f with { Proxy = f.Proxy with { ProxyType = Variant.AsString(v) } }),
            Entry("ProxyAddr", ConfigPlacement.Local,
                f => f.Proxy.ProxyAddr,
                (f, v) => f with { Proxy = f.Proxy with { ProxyAddr = Variant.AsString(v) } }),
            Entry("ProxyPort", ConfigPlacement.Local,
                f => f.Proxy.ProxyPort,
                (f, v) => f with { Proxy = f.Proxy with { ProxyPort = Variant.AsInt(v) } }),
            Entry("ProxyUser", ConfigPlacement.Local,
                f => f.Proxy.ProxyUser,
                (f, v) => f with { Proxy = f.Proxy with { ProxyUser = Variant.AsString(v) } }),
            SecretEntry("ProxyPass"),

            // ---- api (no credential members — FlameKeyOverride/ModrinthToken are secrets)
            Entry("MSAClientIDOverride", ConfigPlacement.Roamable,
                f => f.Api.MsaClientIdOverride,
                (f, v) => f with { Api = f.Api with { MsaClientIdOverride = Variant.AsString(v) } }),
            Entry("UserAgentOverride", ConfigPlacement.Roamable,
                f => f.Api.UserAgentOverride,
                (f, v) => f with { Api = f.Api with { UserAgentOverride = Variant.AsString(v) } }),
            Entry("PastebinType", ConfigPlacement.Roamable,
                f => f.Api.PastebinType,
                (f, v) => f with { Api = f.Api with { PastebinType = Variant.AsInt(v) } }),
            Entry("PastebinCustomAPIBase", ConfigPlacement.Roamable,
                f => f.Api.PastebinCustomApiBase,
                (f, v) => f with { Api = f.Api with { PastebinCustomApiBase = Variant.AsString(v) } }),
            SecretEntry("FlameKeyOverride"),
            SecretEntry("ModrinthToken"),

            // ---- tools
            Entry("JsonEditor", ConfigPlacement.Local,
                f => f.Tools.JsonEditor,
                (f, v) => f with { Tools = f.Tools with { JsonEditor = Variant.AsString(v) } }),
            Entry("JProfilerPath", ConfigPlacement.Local,
                f => f.Tools.JProfilerPath,
                (f, v) => f with { Tools = f.Tools with { JProfilerPath = Variant.AsString(v) } }),
            Entry("JVisualVMPath", ConfigPlacement.Local,
                f => f.Tools.JVisualVmPath,
                (f, v) => f with { Tools = f.Tools with { JVisualVmPath = Variant.AsString(v) } }),
            Entry("MCEditPath", ConfigPlacement.Local,
                f => f.Tools.McEditPath,
                (f, v) => f with { Tools = f.Tools with { McEditPath = Variant.AsString(v) } }),
        ];

        var map = new Dictionary<string, ConfigKeyEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            map.Add(entry.Key, entry);
        }

        return map;
    }
}
