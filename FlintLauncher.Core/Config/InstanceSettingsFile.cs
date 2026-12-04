// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// settings.json / .local/settings.json: the instance config record — the override
// families and the instance-only settings keys (docs/reform/LAYERING.md section 3).
// The record domain reuses the descriptor record's launch-family records unchanged
// (InstanceLaunchConfig, InstanceConsoleConfig, InstanceGameTimeConfig); the per-key
// placement is the registry's (InstanceConfigKeys), never the record's — members of one
// shared domain land in whichever file their key's placement names, and a gate family
// lands whole in one file (docs/reform/LAYERING.md section 1).
//
// Layering shape: every MEMBER is NULLABLE — null means "not set at this layer,
// inherit from the user layer (flint.json) below". The gate booleans of the old
// instance.cfg (OverrideMemory & co) DEGENERATE to "is any member of the family non-null
// at the instance layer"; the reader is <see cref="InstanceConfigKeys"/>, which resolves
// each key as instance-layer ?? user-layer and derives the gates. There are no property
// defaults on layered members on purpose: the user layer is the single default source,
// and the raw files carry only what was set explicitly.
//
// All types are registered into StoreJsonContext (AOT red line: a missing root
// registration is a runtime failure, not a compile error).

using System.Text.Json.Serialization;
using Microsoft.Extensions.Validation;

namespace FlintLauncher.Core.Config;

/// <summary>The instance settings root, split over settings.json (roamable) and
/// .local/settings.json (machine-bound) by the registry's per-key placement; absent
/// scalar members inherit from the user layer or the registered defaults.</summary>
[ValidatableType]
public sealed record InstanceSettingsFile
{
    /// <summary>The fresh shape: every scalar unset, every domain constructed.</summary>
    public static InstanceSettingsFile Default() => new();

    public InstanceLaunchConfig Launch { get; init; } = new();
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

    // ---- the join target and account binding (instance-only keys)

    public bool? JoinServerOnLaunch { get; init; }
    public string? JoinServerOnLaunchAddress { get; init; }
    public string? JoinWorldOnLaunch { get; init; }
    public bool? UseAccountForInstance { get; init; }
    public string? InstanceAccountId { get; init; }

    /// <summary>Count this instance's playtime into the launcher-state global total.</summary>
    public bool? CountGameTime { get; init; }

    public bool? UseLatestMinecraftVersion { get; init; }
    public string? UseLatestMinecraftVersionType { get; init; }

    public bool? GlobalDataPacksEnabled { get; init; }

    /// <summary>Machine-local path (not synced), like the C++ — the reason this key's
    /// placement is Local while its sibling GlobalDataPacksEnabled roams.</summary>
    public string? GlobalDataPacksPath { get; init; }

    /// <summary>The selected profiler — config that rode inside the export record until
    /// the settings split moved it here (docs/reform/LAYERING.md section 3).</summary>
    public string? Profiler { get; init; }
}
