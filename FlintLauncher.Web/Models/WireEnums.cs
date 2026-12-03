// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Text.Json.Serialization;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Json;
using FlintLauncher.Core.ModPlatform;
using FlintLauncher.Core.ModPlatform.Helpers;

namespace FlintLauncher.Web.Models;

/// <summary>POST /instances/{id}/export format: the export leg.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<ExportFormat>))]
public enum ExportFormat
{
    Modrinth,
    Flame,
    Modlist,
}

/// <summary>The mod-list rendering of an export (the C++ dialog's format2 choices). The core
/// <see cref="ModListFormat"/> is wider: its Custom has no wire spelling.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<ModListRendering>))]
public enum ModListRendering
{
    Html,
    Markdown,
    Plain,
    Json,
    Csv,
}

/// <summary>PUT /settings group: the settings page whose keys the body writes.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<SettingsGroup>))]
public enum SettingsGroup
{
    Launcher,
    Minecraft,
    Java,
    Dirs,
    Language,
    Meta,
    Proxy,
    Api,
    Tools,
}

/// <summary>A release channel a mods update accepts ("release"/"beta"/"alpha"). The values
/// are those of <see cref="IndexedVersionTypeValue"/>; its Unknown is no channel.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<ReleaseChannel>))]
public enum ReleaseChannel : byte
{
    Release = IndexedVersionTypeValue.Release,
    Beta = IndexedVersionTypeValue.Beta,
    Alpha = IndexedVersionTypeValue.Alpha,
}

/// <summary>POST /migration/prism mode: how the import moves bytes. The values are those of
/// <see cref="ImportMode"/>; "cow" is the migration's own spelling of copy-on-write.</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<ImportMethod>))]
public enum ImportMethod
{
    Cow = ImportMode.CopyOnWrite,
    Move = ImportMode.Move,
    Copy = ImportMode.Copy,
}

/// <summary>The domain counterparts of the wire enums.</summary>
internal static class WireEnumMaps
{
    public static ModListFormat ToModListFormat(this ModListRendering rendering) => rendering switch
    {
        ModListRendering.Html => ModListFormat.Html,
        ModListRendering.Markdown => ModListFormat.Markdown,
        ModListRendering.Plain => ModListFormat.Plaintxt,
        ModListRendering.Json => ModListFormat.Json,
        _ => ModListFormat.Csv,
    };

    public static IndexedVersionType ToIndexedVersionType(this ReleaseChannel channel) =>
        new((IndexedVersionTypeValue)channel);

    public static ImportMode ToImportMode(this ImportMethod method) => (ImportMode)method;

    /// <summary>The group's wire name — the key it has in GET /settings.</summary>
    public static string WireName(this SettingsGroup group) => group.ToString().ToLowerInvariant();
}
