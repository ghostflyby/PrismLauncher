// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The flint.json record domain full set: one record per
// domain, all of them registered into FlintJsonContext (AOT red line — a missing root
// registration is a runtime failure, not a compile error).
//
// Layering shape: the DOMAIN members are non-null — a payload that omits a domain takes
// its property initializer (a blank record), and the domain records are BLANK (no scalar
// initializers) so that record is inert: every scalar stays null = "not set at this layer,
// inherit from the layer below". The single source of the C++ Application::registerSettings
// defaults is <see cref="FlintConfigFile.Default"/>: <see cref="FlintConfigFold"/> folds
// each layer over it, so an all-null layer resolves to exactly the defaults.
//
// Secret members are deliberately absent: ProxyPass / ModrinthToken / FlameKeyOverride
// live in the secret store (FlintLauncher.Core.Secrets) and code reads them by name through
// ISecretStore — the config format carries no secret fields.

using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using FlintLauncher.Core.Launch;
using FlintLauncher.Core.Validation;
using FlintLauncher.ExternalApi.Paste;
using Microsoft.Extensions.Validation;

namespace FlintLauncher.Core.Config;

/// <summary>The flint.json user-layer root. The JSON shape is one object with a
/// camelCase member per domain; a future system layer is another
/// payload of the same record at the head of the fold stack — the format does not change.</summary>
[ValidatableType]
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record FlintConfigFile
{
    /// <summary>The fresh-install default: the single source of the C++
    /// Application::registerSettings defaults (the domain records themselves are BLANK —
    /// all scalars null — so a payload-omitted domain stays inert and inherits all).</summary>
    public static FlintConfigFile Default() => new()
    {
        Launcher = new LauncherConfig
        {
            MenuBarInsteadOfToolBar = false,
            NumberOfConcurrentTasks = 10,
            NumberOfConcurrentDownloads = 6,
            NumberOfManualRetries = 1,
            RequestTimeout = 60,
            CloseAfterLaunch = false,
            QuitAfterGameStop = false,
            InstSortMode = "Name",
            InstRenamingMode = "AskEverytime",
        },
        Console = new ConsoleConfig
        {
            ShowConsole = false,
            AutoCloseConsole = false,
            ShowConsoleOnError = true,
            LogPrePostOutput = true,
            ConsoleMaxLines = 100000,
            ConsoleOverflowStop = true,
        },
        GameTime = new GameTimeConfig
        {
            ShowGameTime = true,
            ShowGlobalGameTime = true,
            ShowGameTimeWithoutDays = false,
            RecordGameTime = true,
        },
        Window = new WindowConfig
        {
            LaunchMaximized = false,
            MinecraftWinWidth = 854,
            MinecraftWinHeight = 480,
        },
        Memory = new MemoryConfig
        {
            MinMemAlloc = 512,
            MaxMemAlloc = MemoryConfig.DefaultMaxMemAlloc,
            LowMemWarning = true,
        },
        Performance = new PerformanceConfig
        {
            EnableFeralGamemode = false,
            EnableMangoHud = false,
            UseDiscreteGpu = false,
            UseZink = false,
        },
        NativeLib = new NativeLibConfig
        {
            UseNativeOpenAl = false,
            CustomOpenAlPath = "",
            UseNativeGlfw = false,
            CustomGlfwPath = "",
            UseNativeSdl = false,
            CustomSdlPath = "",
        },
        Commands = new CommandsConfig
        {
            PreLoadCommand = "",
            PreLaunchCommand = "",
            WrapperCommand = "",
            PostExitCommand = "",
        },
        MinecraftMisc = new MinecraftMiscConfig
        {
            OnlineFixes = false,
            Env = new EnvMap(),
        },
        ModDownload = new ModDownloadConfig
        {
            ModMetadataDisabled = false,
            ModDependenciesDisabled = false,
            SkipModpackUpdatePrompt = false,
            ShowModIncompat = false,
            DownloadGameFilesDuringInstanceCreation = true,
            ModUpdateReleaseTypes = "[]",
        },
        Java = new JavaConfig
        {
            JavaPath = "",
            JvmArgs = "",
            IgnoreJavaCompatibility = false,
            IgnoreJavaWizard = false,
            AutomaticJavaSwitch = true,
            AutomaticJavaDownload = true,
            AutomaticJava = true,
        },
        Dirs = new DirsConfig
        {
            IconsDir = "icons",
            SkinsDir = "skins",
            JavaDir = "java",
            DownloadsDir = DirsConfig.DefaultDownloadsDir,
            DownloadsDirWatchRecursive = false,
            MoveModsFromDownloadsDir = false,
        },
        Language = new LanguageConfig
        {
            Language = "",
            UseSystemLocale = false,
        },
        Mirror = new MirrorConfig
        {
            MetaUrlOverride = "",
            ResourceUrlOverride = "",
            LegacyFmlLibsUrlOverride = "",
        },
        Proxy = new ProxyConfig
        {
            ProxyType = "None",
            ProxyAddr = "127.0.0.1",
            ProxyPort = 8080,
            ProxyUser = "",
        },
        Api = new ApiConfig
        {
            MsaClientIdOverride = "",
            UserAgentOverride = "",
            PastebinCustomApiBase = "",
            PastebinType = (int)PasteType.Mclogs,
        },
        Tools = new ToolsConfig
        {
            JsonEditor = "",
            JProfilerPath = "",
            JVisualVmPath = "",
            McEditPath = "",
        },
    };

    public LauncherConfig Launcher { get; init; } = new();
    public ConsoleConfig Console { get; init; } = new();
    public GameTimeConfig GameTime { get; init; } = new();
    public WindowConfig Window { get; init; } = new();
    public MemoryConfig Memory { get; init; } = new();
    public PerformanceConfig Performance { get; init; } = new();
    public NativeLibConfig NativeLib { get; init; } = new();
    public CommandsConfig Commands { get; init; } = new();
    public MinecraftMiscConfig MinecraftMisc { get; init; } = new();
    public ModDownloadConfig ModDownload { get; init; } = new();
    public JavaConfig Java { get; init; } = new();
    public DirsConfig Dirs { get; init; } = new();
    public LanguageConfig Language { get; init; } = new();
    public MirrorConfig Mirror { get; init; } = new();
    public ProxyConfig Proxy { get; init; } = new();
    public ApiConfig Api { get; init; } = new();
    public ToolsConfig Tools { get; init; } = new();
}

/// <summary>The reflection-rooting shape of every config record: the legacy-config migration
/// projects onto this closed set by member name (Core/Migration/LegacyConfigProjection.cs),
/// and the annotation is what lets the trimmer vouch for members reached that way — the
/// Native AOT publish stays warning-free. No dynamic type ever enters the set.</summary>
public static class ConfigRecord
{
    public const DynamicallyAccessedMemberTypes Members =
        DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors
        | DynamicallyAccessedMemberTypes.PublicMethods;
}

/// <summary>Launcher shell + concurrency/network behavior (the C++ "launcher" settings
/// sections: parallelism, instance-list ordering, launcher close-on-launch switches).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record LauncherConfig
{
    /// <summary>GUI-only today (no window chrome is ported); kept so the /settings wire
    /// shape survives unchanged (the group keys stay).</summary>
    public bool? MenuBarInsteadOfToolBar { get; init; }

    [Range(1, int.MaxValue)]
    public int? NumberOfConcurrentTasks { get; init; }

    [Range(1, int.MaxValue)]
    public int? NumberOfConcurrentDownloads { get; init; }

    [Range(0, int.MaxValue)]
    public int? NumberOfManualRetries { get; init; }

    public int? RequestTimeout { get; init; }
    public bool? CloseAfterLaunch { get; init; }
    public bool? QuitAfterGameStop { get; init; }

    [OneOf("Name", "LastLaunch", "Playtime")]
    public string? InstSortMode { get; init; }

    [OneOf("AskEverytime", "PhysicalDir", "MetadataOnly")]
    public string? InstRenamingMode { get; init; }
}

/// <summary>Console visibility + the line buffer (ConsoleMaxLines/ConsoleOverflowStop are
/// the passthrough pair: never instance-layered, they stay global-only).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record ConsoleConfig
{
    public bool? ShowConsole { get; init; }
    public bool? AutoCloseConsole { get; init; }
    public bool? ShowConsoleOnError { get; init; }
    public bool? LogPrePostOutput { get; init; }

    [Range(10000, 1000000)]
    public int? ConsoleMaxLines { get; init; }
    public bool? ConsoleOverflowStop { get; init; }
}

/// <summary>Game-time display/recording (BaseInstance override-gated at the instance layer).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record GameTimeConfig
{
    public bool? ShowGameTime { get; init; }
    public bool? ShowGlobalGameTime { get; init; }
    public bool? ShowGameTimeWithoutDays { get; init; }
    public bool? RecordGameTime { get; init; }
}

/// <summary>Launch window shape (the C++ "Window Size" section).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record WindowConfig
{
    public bool? LaunchMaximized { get; init; }

    [Range(1, int.MaxValue)]
    public int? MinecraftWinWidth { get; init; }

    [Range(1, int.MaxValue)]
    public int? MinecraftWinHeight { get; init; }
}

/// <summary>JVM memory allocation.</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record MemoryConfig : IValidatableObject
{
    /// <summary>Port of SysInfo::defaultMaxJvmMem: below 6 GiB of total RAM the heap default
    /// is total/1.5, else 4 GiB. Deviation: unknown RAM (TotalRamMiB() == 0) keeps the usable
    /// 4 GiB default instead of the C++ 0. Lives here — the record property default IS the
    /// single source since GlobalSettingsRegistration retired.</summary>
    public static int DefaultMaxMemAlloc
    {
        get
        {
            var totalRam = HardwareInfo.TotalRamMiB();
            if (totalRam == 0)
            {
                return 4096;
            }

            return totalRam < 6144UL ? (int)(totalRam / 1.5) : 4096;
        }
    }

    /// <summary>The allocation bounds in MiB every memory setting accepts.</summary>
    public const int MinimumAlloc = 8;

    public const int MaximumAlloc = 1048576;

    [Range(MinimumAlloc, MaximumAlloc)]
    public int? MinMemAlloc { get; init; }

    [Range(MinimumAlloc, MaximumAlloc)]
    public int? MaxMemAlloc { get; init; }

    // PermGen died with the Java <8 support floor (2026-10-05): PermSize is a pre-8 concept.
    public bool? LowMemWarning { get; init; }

    /// <summary>The maximum is never below the minimum once both are set: an unset side
    /// inherits and does not bind the pair, so the rule only ever decides over resolved
    /// values.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) =>
        PairFailure(MinMemAlloc, MaxMemAlloc) is { } message
            ? [new ValidationResult(message, [nameof(MaxMemAlloc)])]
            : [];

    /// <summary>The pair rule over two resolved values: the message of the failure, or null
    /// when the pair passes. The instance store rules the pair its layer decides through it,
    /// without re-running the member rules over inherited values.</summary>
    internal static string? PairFailure(int? minimum, int? maximum) =>
        minimum is { } min && maximum is { } max && max < min
            ? $"The field {nameof(MaxMemAlloc)} must not be below {nameof(MinMemAlloc)}."
            : null;
}

/// <summary>Linux-only performance wrappers (the C++ "Performance" section).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record PerformanceConfig
{
    public bool? EnableFeralGamemode { get; init; }
    public bool? EnableMangoHud { get; init; }
    public bool? UseDiscreteGpu { get; init; }
    public bool? UseZink { get; init; }
}

/// <summary>Native library workarounds (system OpenAL/GLFW/SDL vs the bundled copies).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record NativeLibConfig
{
    public bool? UseNativeOpenAl { get; init; }
    public string? CustomOpenAlPath { get; init; }
    public bool? UseNativeGlfw { get; init; }
    public string? CustomGlfwPath { get; init; }
    public bool? UseNativeSdl { get; init; }
    public string? CustomSdlPath { get; init; }
}

/// <summary>Custom commands around the game process (BaseInstance override-gated).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record CommandsConfig
{
    public string? PreLoadCommand { get; init; }
    public string? PreLaunchCommand { get; init; }
    public string? WrapperCommand { get; init; }
    public string? PostExitCommand { get; init; }
}

/// <summary>Minecraft-miscellaneous: the legacy-services OnlineFixes gate and the custom
/// environment map. Read compat accepts the legacy embedded-JSON string form (the C++
/// stored it as its JSON object text); writes are the native object.</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record MinecraftMiscConfig
{
    public bool? OnlineFixes { get; init; }

    [JsonConverter(typeof(EnvMapJsonConverter))]
    public EnvMap? Env { get; init; }
}

/// <summary>Mod-download behavior (the ModDownloadLoaders gate family; #3404 release
/// channels stay their JSON string-list form).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record ModDownloadConfig
{
    public bool? ModMetadataDisabled { get; init; }
    public bool? ModDependenciesDisabled { get; init; }
    public bool? SkipModpackUpdatePrompt { get; init; }
    public bool? ShowModIncompat { get; init; }
    public bool? DownloadGameFilesDuringInstanceCreation { get; init; }
    public string? ModUpdateReleaseTypes { get; init; }
}

/// <summary>Java location/arguments plus the automatic-java machinery. The probe quintet
/// (JavaSignature/Architecture/RealArchitecture/Version/Vendor) is deliberately absent —
/// launcher-state.json owns the path-keyed probe cache.</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record JavaConfig
{
    public string? JavaPath { get; init; }
    public string? JvmArgs { get; init; }
    public bool? IgnoreJavaCompatibility { get; init; }
    public bool? IgnoreJavaWizard { get; init; }
    public bool? AutomaticJavaSwitch { get; init; }
    public bool? AutomaticJavaDownload { get; init; }

    /// <summary>Legacy wire key only (never a C++ global): the java group exposes it and
    /// AutoInstallJava consults the instance-level flag; the C++ derive their defaults from
    /// the empty JavaPath. Default true matches the wire table it replaces.</summary>
    public bool? AutomaticJava { get; init; }
}

/// <summary>Directory layout plus the downloads-drop folder. CentralModsDir is GONE (a
/// true dead setting — zero core consumers; it is no longer registered, so an
/// imported INI's leftover key simply stays unread). JavaDir resolves under store root
/// semantics since the store remount.</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record DirsConfig
{
    /// <summary>QStandardPaths::writableLocation(DownloadLocation) approximation. The C++
    /// default (Application.cpp:710) is platform-sharp: Qt reads XDG_DOWNLOAD_DIR from
    /// user-dirs.dirs on Linux and SHGetKnownFolderPath(FOLDERID_Downloads) on Windows, so
    /// a localized/redirected downloads folder diverges from this Home+"Downloads" default.
    /// Zero core consumers until the downloads-dir drop/move feature (C++ BlockedModsDialog)
    /// is ported; re-align there if that ever matters — imported DownloadsDir values are
    /// unaffected.</summary>
    public static string DefaultDownloadsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public string? IconsDir { get; init; }
    public string? SkinsDir { get; init; }
    public string? JavaDir { get; init; }
    public string? DownloadsDir { get; init; }
    public bool? DownloadsDirWatchRecursive { get; init; }
    public bool? MoveModsFromDownloadsDir { get; init; }
}

/// <summary>Language selection (the translations UI is not ported; wire-only).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record LanguageConfig
{
    public string? Language { get; init; }
    public bool? UseSystemLocale { get; init; }
}

/// <summary>Metadata/resource mirror overrides (the C++ resets invalid URLs; the port
/// stores the raw string).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record MirrorConfig : IValidatableObject
{
    public string? MetaUrlOverride { get; init; }
    public string? ResourceUrlOverride { get; init; }
    public string? LegacyFmlLibsUrlOverride { get; init; }

    /// <summary>Each override is unset, empty (the default the C++ reset an invalid URL to)
    /// or an absolute URL with an http/https scheme.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var failures = new List<ValidationResult>();
        Check(MetaUrlOverride, nameof(MetaUrlOverride));
        Check(ResourceUrlOverride, nameof(ResourceUrlOverride));
        Check(LegacyFmlLibsUrlOverride, nameof(LegacyFmlLibsUrlOverride));
        return failures;

        void Check(string? url, string member)
        {
            if (string.IsNullOrEmpty(url) || IsHttpUrl(url))
            {
                return;
            }

            failures.Add(new ValidationResult(
                $"The field {member} must be empty or an absolute http/https URL.", [member]));
        }
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}

/// <summary>Proxy coordinates. NO Pass member: the proxy password is a secret, read by
/// name from the secret store.</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record ProxyConfig
{
    /// <summary>"Default" selects the system proxy configuration, "None" disables proxying,
    /// "HTTP"/"SOCKS5" name an explicit proxy.</summary>
    [OneOf("Default", "None", "HTTP", "SOCKS5")]
    public string? ProxyType { get; init; }

    public string? ProxyAddr { get; init; }

    [Range(0, 65535)]
    public int? ProxyPort { get; init; }

    public string? ProxyUser { get; init; }
}

/// <summary>API customization. NO credential members: FlameKeyOverride/ModrinthToken
/// live in the secret store; MSAClientIDOverride is a public client id and stays here.</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record ApiConfig
{
    /// <summary>Empty or a UUIDv4 identifier (the C++ APIPage input validator's shape,
    /// lowercase hex, variant [89ab]).</summary>
    [RegularExpression(@"^(|[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12})$",
        ErrorMessage = "The field {0} must be empty or a UUIDv4 identifier.")]
    public string? MsaClientIdOverride { get; init; }

    public string? UserAgentOverride { get; init; }
    public string? PastebinCustomApiBase { get; init; }

    /// <summary>The PasteType index (the C++ stores the enum's int).</summary>
    [Range(0, 3)]
    public int? PastebinType { get; init; }
}

/// <summary>External tool paths (the C++ ExternalToolsPage tools; the profiler launchers
/// read JProfilerPath/JVisualVMPath).</summary>
[DynamicallyAccessedMembers(ConfigRecord.Members)]
public sealed record ToolsConfig
{
    public string? JsonEditor { get; init; }
    public string? JProfilerPath { get; init; }
    public string? JVisualVmPath { get; init; }
    public string? McEditPath { get; init; }
}
