// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The instance.json record domain — Identity / Launch / Managed / Export / Misc — the
// same domain split as the core config. One file per instance directory next
// to the untouched mmc-pack.json + patches/ (read-compat) and playtime.json
// (the runtime time trio lives there, not here).
//
// Layering shape: this is the DESCRIPTOR record — the data members of an instance
// (identity, type, managed pack, linked instances, export metadata; docs/reform/
// LAYERING.md sections 3 and 4). Its config members (the Launch families and the Misc
// scalars the settings record now carries) are pre-layering leftovers: a pre-layering
// instance.json still loads, but nothing reads those members from it anymore — the
// settings stack reads settings.json / .local/settings.json through
// <see cref="InstanceSettingsStore" />, whose record reuses the Launch/Console/GameTime
// domain records unchanged. The slimming pass retires them from here. The gate booleans
// of the old instance.cfg (OverrideMemory & co) degenerate to "any member of the family
// non-null at the instance layer" and are stored in no file; the reader is
// <see cref="InstanceConfigKeys" />. Every layered member stays NULLABLE (null = not
// set), and no layered member carries a property default: the user layer's record
// defaults are the single default source.
//
// uuid belongs to Identity (identity is not state) and is the addressing chain's persistent
// handle; the INI import carries a Prism instance.cfg's uuid over VERBATIM so references
// survive the format switch.
//
// All types are registered into StoreJsonContext (AOT red line: a missing root registration
// is a runtime failure, not a compile error).

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using FlintLauncher.Core.Instances;
using Microsoft.Extensions.Validation;

namespace FlintLauncher.Core.Config;

/// <summary>The instance.json root — the instance data descriptor. One object with a
/// camelCase member per domain; the config members it still carries are pre-layering
/// leftovers (see the file header).</summary>
[ValidatableType]
public sealed record InstanceConfigFile
{
    /// <summary>The fresh-instance shape: every scalar unset, every domain constructed.</summary>
    public static InstanceConfigFile Default() => new();

    public InstanceIdentityConfig Identity { get; init; } = new();
    public InstanceLaunchConfig Launch { get; init; } = new();
    public InstanceManagedConfig Managed { get; init; } = new();
    public InstanceExportConfig Export { get; init; } = new();
    public InstanceMiscConfig Misc { get; init; } = new();
}

/// <summary>Who this instance is (uuid is identity, not state). Name/iconKey/notes
/// defaults live in the BaseInstance Setting registrations ("Unnamed Instance"/"default"/"").</summary>
public sealed record InstanceIdentityConfig
{
    public string? Uuid { get; init; }
    public string? Name { get; init; }
    public string? IconKey { get; init; }
    public string? Notes { get; init; }

    /// <summary>The registered shortcuts (the C++ stored the QJsonDocument payload as an
    /// opaque string; read compat accepts that legacy form, writes are the native array —
    /// the launcher config write shape is not guaranteed).</summary>
    [JsonConverter(typeof(ShortcutListJsonConverter))]
    public List<ShortcutData>? Shortcuts { get; init; }
}

/// <summary>The launch settings (the override families): java / memory / window /
/// commands / env / performance / nativeLib. The settings record reuses this record
/// unchanged — these are the settings files' members now; the descriptor record keeps the
/// domain only as pre-layering read weight.</summary>
public sealed record InstanceLaunchConfig
{
    public InstanceJavaConfig Java { get; init; } = new();
    public InstanceMemoryConfig Memory { get; init; } = new();
    public InstanceWindowConfig Window { get; init; } = new();
    public InstanceCommandsConfig Commands { get; init; } = new();

    /// <summary>The custom environment map (the C++ "Env" value; gated by OverrideEnv on
    /// import). Read compat accepts the legacy embedded-JSON string form; writes are the
    /// native object — the launcher config write shape is not guaranteed.</summary>
    [JsonConverter(typeof(EnvMapJsonConverter))]
    public EnvMap? Env { get; init; }

    public InstancePerformanceConfig Performance { get; init; } = new();
    public InstanceNativeLibConfig NativeLib { get; init; } = new();
}

/// <summary>Java location/arguments (the OverrideJavaLocation family: JavaPath +
/// IgnoreJavaCompatibility; OverrideJavaArgs: JvmArgs) and the instance-side automatic-java
/// flag (no global gate — instance-only, default false via its Setting registration).</summary>
public sealed record InstanceJavaConfig
{
    public string? JavaPath { get; init; }
    public string? JvmArgs { get; init; }
    public bool? IgnoreJavaCompatibility { get; init; }
    public bool? AutomaticJava { get; init; }
}

/// <summary>JVM memory allocation (OverrideMemory family).</summary>
public sealed record InstanceMemoryConfig
{
    [Range(MemoryConfig.MinimumAlloc, MemoryConfig.MaximumAlloc)]
    public int? MinMemAlloc { get; init; }

    [Range(MemoryConfig.MinimumAlloc, MemoryConfig.MaximumAlloc)]
    public int? MaxMemAlloc { get; init; }

    // PermGen died with the Java <8 support floor (2026-10-05): PermSize is a pre-8 concept.
    public bool? LowMemWarning { get; init; }
}

/// <summary>Launch window shape (OverrideWindow family).</summary>
public sealed record InstanceWindowConfig
{
    public bool? LaunchMaximized { get; init; }

    [Range(1, int.MaxValue)]
    public int? MinecraftWinWidth { get; init; }

    [Range(1, int.MaxValue)]
    public int? MinecraftWinHeight { get; init; }
}

/// <summary>Custom commands around the game process (OverrideCommands, synonym
/// OverrideLaunchCmd).</summary>
public sealed record InstanceCommandsConfig
{
    public string? PreLoadCommand { get; init; }
    public string? PreLaunchCommand { get; init; }
    public string? WrapperCommand { get; init; }
    public string? PostExitCommand { get; init; }
}

/// <summary>Linux performance wrappers (OverridePerformance family).</summary>
public sealed record InstancePerformanceConfig
{
    public bool? EnableFeralGamemode { get; init; }
    public bool? EnableMangoHud { get; init; }
    public bool? UseDiscreteGpu { get; init; }
    public bool? UseZink { get; init; }
}

/// <summary>Native library workarounds (OverrideNativeWorkarounds family).</summary>
public sealed record InstanceNativeLibConfig
{
    public bool? UseNativeOpenAl { get; init; }
    public string? CustomOpenAlPath { get; init; }
    public bool? UseNativeGlfw { get; init; }
    public string? CustomGlfwPath { get; init; }
    public bool? UseNativeSdl { get; init; }
    public string? CustomSdlPath { get; init; }
}

/// <summary>Managed-pack adoption metadata (the ManagedPack family; written by the pack
/// install tasks and the managed-pack update flow).</summary>
public sealed record InstanceManagedConfig
{
    public bool? IsManagedPack { get; init; }
    public string? Type { get; init; }
    public string? Id { get; init; }
    public string? Name { get; init; }
    public string? VersionId { get; init; }
    public string? VersionName { get; init; }
    public string? Url { get; init; }
}

/// <summary>Modpack-export metadata (the Export family) — instance data. The selected
/// profiler rode here until the settings split moved it to the settings record
/// (<see cref="InstanceSettingsFile.Profiler" />).</summary>
public sealed record InstanceExportConfig
{
    public string? Name { get; init; }
    public string? Version { get; init; }
    public string? Summary { get; init; }
    public string? Author { get; init; }
    public bool? OptionalFiles { get; init; }

    /// <summary>Unset = "not configured" (the C++ registered it without a default).</summary>
    public int? RecommendedRam { get; init; }

    public string? Profiler { get; init; }
}

/// <summary>The pre-layering Misc domain: the config half (console/game-time families,
/// the miscellaneous scalars) moved to <see cref="InstanceSettingsFile" /> — the members
/// below stay for the pre-layering reads until the slimming pass; the descriptor half
/// (InstanceType, LinkedInstances) is the record's own data.</summary>
public sealed record InstanceMiscConfig
{
    // ---- layered override families (null member = inherit)

    public InstanceConsoleConfig Console { get; init; } = new();
    public InstanceGameTimeConfig GameTime { get; init; } = new();

    /// <summary>OverrideMiscellaneous family.</summary>
    public bool? CloseAfterLaunch { get; init; }

    public bool? QuitAfterGameStop { get; init; }

    /// <summary>OverrideLegacySettings family.</summary>
    public bool? OnlineFixes { get; init; }

    /// <summary>OverrideModDownloadLoaders family: the loader list. Read compat accepts the
    /// legacy embedded-JSON string form; writes are the native array.</summary>
    [JsonConverter(typeof(StringListJsonConverter))]
    public List<string>? ModDownloadLoaders { get; init; }

    // ---- instance-only keys (no global layer)

    public bool? JoinServerOnLaunch { get; init; }
    public string? JoinServerOnLaunchAddress { get; init; }
    public string? JoinWorldOnLaunch { get; init; }
    public bool? UseAccountForInstance { get; init; }
    public string? InstanceAccountId { get; init; }

    /// <summary>Count this instance's playtime into the launcher-state global total.</summary>
    public bool? CountGameTime { get; init; }

    /// <summary>The persisted reference form is the instance uuid. This layer stores the
    /// list VERBATIM — the INI import lands whatever the Prism cfg carried (dirnames), and
    /// the conversion to uuids is the discovery-side pass (InstanceList
    /// ConvertLinkedInstanceReferences after each LoadList; unresolvable entries are retried
    /// the next round, like the group-file members). The C++ stored the same list as a JSON
    /// string — here it is a real array.</summary>
    public IReadOnlyList<string>? LinkedInstances { get; init; }

    public bool? GlobalDataPacksEnabled { get; init; }

    /// <summary>Machine-local path (not synced), like the C++.</summary>
    public string? GlobalDataPacksPath { get; init; }

    public bool? UseLatestMinecraftVersion { get; init; }
    public string? UseLatestMinecraftVersionType { get; init; }

    /// <summary>The format discriminator ("OneSix" is the only instantiable type; "" and
    /// unset inherit the OneSix default, unknown types load as NullInstance). Defaults to
    /// OneSix through its Setting registration.</summary>
    public string? InstanceType { get; init; }
}

/// <summary>Console visibility family (OverrideConsole). ConsoleMaxLines/ConsoleOverflowStop
/// are NOT here — the passthrough keys stay global-only.</summary>
public sealed record InstanceConsoleConfig
{
    public bool? ShowConsole { get; init; }
    public bool? AutoCloseConsole { get; init; }
    public bool? ShowConsoleOnError { get; init; }
    public bool? LogPrePostOutput { get; init; }
}

/// <summary>Game-time display/recording family (OverrideGameTime).</summary>
public sealed record InstanceGameTimeConfig
{
    public bool? ShowGameTime { get; init; }
    public bool? RecordGameTime { get; init; }
}
