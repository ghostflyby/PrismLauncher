// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// This file incorporates work covered by the following copyright and
// permission notice:
//
//     Copyright 2015-2021 MultiMC Contributors
//
//     Licensed under the Apache License, Version 2.0 (the "License");
//     you may not use this file except in compliance with the License.
//     You may obtain a copy of the License at
//
//         http://www.apache.org/licenses/LICENSE-2.0
//
//     Unless required by applicable law or agreed to in writing, software
//     distributed under the License is distributed on an "AS IS" BASIS,
//     WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
//     See the License for the specific language governing permissions and
//     limitations under the License.
//
// Port of launcher/meta/JsonFormat.{h,cpp}: the shared metadata format version handling and
// the Require type plus the index/version/version-list parsers.
//
// Serialization decision (revised): the index and version-list readers deserialize typed
// probes through the MetaJsonContext and fail the DOCUMENT on malformed members — the
// former requireIsArrayOf quirks (a non-array packages/versions member parsing to an EMPTY
// list, per-key require texts) were internal failure-path behavior with no external
// consumer: meta documents come from the metadata server, fail the sha256 gate on any
// deviation, and a failed parse just refetches. Input compatibility is kept where it is
// external: formatVersion accepts any JSON number token with value 0/1 (raw element gate),
// and the optional members keep their QJsonValue fallbacks. The version DOCUMENT reader
// stays node-based (shares the Require reads with OneSixVersionFormat, own batch); the
// requires (de)serialization helpers are shared with PackProfile and stay node-based too.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FlintLauncher.Core.Json;
using FlintLauncher.Core.Minecraft;

namespace FlintLauncher.Core.Meta;

public enum MetadataVersion
{
    Invalid = -1,
    InitialRelease = 1,
}

/// <summary>Port of Meta::ParseException. Routed to the same refetch path as
/// JsonException by the metadata-document consumers (see the MetaEntity parse gate,
/// whose filter used to miss this type); derives directly from Exception like the upstream
/// ::Exception root.</summary>
public sealed class MetaParseException(string message) : Exception(message);

/// <summary>Port of Meta::Require. Set identity is by uid only, like the C++ operator==/operator&lt;.
/// DeepEquals compares all fields (used by Component's deep-inspect change detection).</summary>
public sealed class Require : IEquatable<Require>, IComparable<Require>
{
    public required string Uid { get; init; }

    /// <summary>the "equals" pin; null when the requirement carries none.</summary>
    public string? EqualsVersion { get; init; }

    public string? Suggests { get; init; }

    /// <summary>Uid-only equality — the set identity semantics (C++ operator==).</summary>
    public bool Equals(Require? other) => other is not null && Uid == other.Uid;

    public override bool Equals(object? obj) => Equals(obj as Require);

    public override int GetHashCode() => Uid.GetHashCode();

    /// <summary>Uid-only ordering — matches the C++ operator&lt; (port of std::set ordering).</summary>
    public int CompareTo(Require? other) =>
        other is null ? 1 : string.CompareOrdinal(Uid, other.Uid);

    /// <summary>Full-field comparison — detects content changes within the same uid.</summary>
    public bool DeepEquals(Require rhs)
    {
        return Uid == rhs.Uid && EqualsVersion == rhs.EqualsVersion && Suggests == rhs.Suggests;
    }

    public override string ToString() => Uid;
}

/// <summary>The index/version-list shapes as parsed DTOs. formatVersion stays a raw element
/// so the "any JSON number token" input compatibility of the former EnsureDouble read is
/// preserved (a quoted "1" is NOT a format version); the required members are enforced by
/// the wire and the collection elements by the parsers.</summary>
internal sealed record MetaIndexJson
{
    public required JsonElement? FormatVersion { get; init; }

    public required List<MetaPackageJson?> Packages { get; init; }
}

[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
internal sealed record MetaPackageJson
{
    public required string Uid { get; init; }

    public string? Name { get; init; }
    public string? Sha256 { get; init; }
}

internal sealed record MetaVersionListJson
{
    public required JsonElement? FormatVersion { get; init; }

    public required string Uid { get; init; }

    public string? Name { get; init; }

    public required List<MetaVersionEntryJson?> Versions { get; init; }
}

internal sealed record MetaVersionEntryJson
{
    public required string Version { get; init; }

    public required string ReleaseTime { get; init; }

    public string? Type { get; init; }
    public bool? Recommended { get; init; }
    public bool? Volatile { get; init; }
    public List<MetaRequireJson?>? Requires { get; init; }
    public List<MetaRequireJson?>? Conflicts { get; init; }
    public string? Sha256 { get; init; }
}

/// <summary>The ONE requires wire — shared by the meta documents, the OneSix version
/// format and the mmc-pack components. equals/suggests coerce (a junk member reads as
/// absent, like the former Str read); uid is required.</summary>
internal sealed record MetaRequireJson
{
    public required string Uid { get; init; }

    [JsonPropertyName("equals")]
    [JsonConverter(typeof(QtCoercingNullableStringConverter))]
    public string? EqualsVersion { get; init; }

    [JsonConverter(typeof(QtCoercingNullableStringConverter))]
    public string? Suggests { get; init; }
}

/// <summary>The version DOCUMENT header (uid + the common version members); the OneSix
/// body keys are read by OneSixVersionFormat over the same node.</summary>
internal sealed record MetaVersionDocumentJson
{
    public required JsonElement? FormatVersion { get; init; }

    public required string Uid { get; init; }

    public required string Version { get; init; }

    public required string ReleaseTime { get; init; }

    public string? Type { get; init; }
    public bool? Recommended { get; init; }
    public bool? Volatile { get; init; }
    public List<MetaRequireJson?>? Requires { get; init; }
    public List<MetaRequireJson?>? Conflicts { get; init; }
    public string? Sha256 { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(MetaIndexJson))]
[JsonSerializable(typeof(MetaVersionListJson))]
[JsonSerializable(typeof(MetaVersionDocumentJson))]
internal sealed partial class MetaJsonContext : JsonSerializerContext;

public static class MetaJsonFormat
{
    /// <summary>Port of Meta::currentFormatVersion().</summary>
    public static MetadataVersion CurrentFormatVersion() => MetadataVersion.InitialRelease;

    /// <summary>The formatVersion gate over the raw member: a JSON number of 0 or 1 is the
    /// InitialRelease, everything else (missing, null, non-number, any other value) fails
    /// the document — the EnsureDouble(raw token) input compatibility of the former read.</summary>
    private static MetadataVersion FormatVersionOf(JsonElement? formatVersion)
    {
        if (formatVersion is { ValueKind: JsonValueKind.Number } raw)
        {
            var value = raw.GetDouble();
            // exact comparison is the point: the gate accepts precisely the numbers 0 and 1
            // ReSharper disable once CompareOfFloatsByEqualityOperator
            if (value == 0 || value == 1)
            {
                return MetadataVersion.InitialRelease;
            }
        }

        return MetadataVersion.Invalid;
    }

    private static string RequireStringOf(string? value, string key) =>
        value ?? throw new MetaParseException("'" + key + "' is not a string");

    /// <summary>QJsonObject::contains(key) equivalent: true even when the member holds JSON null.</summary>
    private static bool Has(JsonNode? node, string key) => node is JsonObject obj && obj.ContainsKey(key);

    // ------------------------------------------------------------------ Index

    private static Index ParseIndexInternal(MetaIndexJson dto)
    {
        var lists = new List<VersionList>(dto.Packages.Count);
        foreach (var element in dto.Packages)
        {
            if (element is null)
            {
                throw new MetaParseException("Document is not an object");
            }

            var list = new VersionList(element.Uid)
            {
                Name = element.Name ?? "",
                Sha256 = element.Sha256 ?? "",
            };
            lists.Add(list);
        }

        return new Index(lists);
    }

    // ------------------------------------------------------------------ Version document
    //
    // The version DOCUMENT parse stays node-based: it shares the Require reads with the
    // OneSix version format and hands the whole object to OneSixVersionFormat (own batch).

    private static MetaVersion ParseVersionInternal(JsonObject obj, MetaVersionDocumentJson dto)
    {
        var version = MapCommonVersion(dto.Uid, new MetaVersionEntryJson
        {
            Version = dto.Version,
            ReleaseTime = dto.ReleaseTime,
            Type = dto.Type,
            Recommended = dto.Recommended,
            Volatile = dto.Volatile,
            Requires = dto.Requires,
            Conflicts = dto.Conflicts,
            Sha256 = dto.Sha256,
        });

        version.Data = OneSixVersionFormat.VersionFileFromJson(
            obj,
            $"{version.Uid}/{version.Version}.json",
            Has(obj, "order"));
        return version;
    }

    // ------------------------------------------------------- Version list / package

    private static MetaVersion MapCommonVersion(string uid, MetaVersionEntryJson dto)
    {
        var version = new MetaVersion(uid, dto.Version);
        // QDateTime::fromString(..., Qt::ISODate).toMSecsSinceEpoch() / 1000; an invalid
        // QDateTime contributes 0
        var releaseTime = ParseUtils.TimeFromS3Time(dto.ReleaseTime);
        version.RawTime = releaseTime?.ToUnixTimeMilliseconds() / 1000 ?? 0;
        version.Type = dto.Type;
        version.IsRecommended = dto.Recommended ?? false;
        version.Volatile = dto.Volatile ?? false;
        var reqs = new SortedSet<Require>();
        var conflicts = new SortedSet<Require>();
        MapRequires(dto.Requires, reqs);
        MapRequires(dto.Conflicts, conflicts);
        version.RequiredSet = reqs;
        version.Conflicts = conflicts;
        var sha256 = dto.Sha256 ?? "";
        if (sha256.Length != 0)
        {
            version.Sha256 = sha256;
        }

        return version;
    }

    /// <summary>The requires/conflicts arrays of a parsed member (absent member -> empty).
    /// The meta documents flow through here (not the JsonException ParseRequires);
    /// a null entry fails as a MetaParseException like the former node read.</summary>
    private static void MapRequires(List<MetaRequireJson?>? raw, SortedSet<Require> ptr)
    {
        if (raw is null)
        {
            return;
        }

        foreach (var req in raw)
        {
            ptr.Add(new Require
            {
                Uid = RequireStringOf(req?.Uid, "uid"),
                EqualsVersion = req?.EqualsVersion,
                Suggests = req?.Suggests,
            });
        }
    }

    private static VersionList ParseVersionListInternal(MetaVersionListJson dto)
    {
        var uid = dto.Uid;

        var versions = new List<MetaVersion>(dto.Versions.Count);
        foreach (var entry in dto.Versions)
        {
            if (entry is null)
            {
                throw new MetaParseException("Document is not an object");
            }

            var version = MapCommonVersion(uid, entry);
            version.ProvidesRecommendations = true;
            versions.Add(version);
        }

        var list = new VersionList(uid)
        {
            Name = dto.Name ?? "",
        };
        list.SetVersions(versions);
        return list;
    }

    // ------------------------------------------------------------ format version

    /// <summary>The formatVersion gate over the RAW member element (the probes carry it as
    /// an unbound JsonElement?, so any token binds): a JSON number of 0 or 1 is the
    /// InitialRelease, any other PRESENT value fails the document in both modes, and only
    /// the ABSENT member falls back (Invalid when required, InitialRelease otherwise) — the
    /// EnsureDouble(raw token) input compatibility of the former read.</summary>
    public static MetadataVersion ParseFormatVersion(JsonElement? formatVersion, bool required = true)
    {
        if (formatVersion is null || formatVersion.Value.ValueKind == JsonValueKind.Null)
        {
            // the ABSENT member falls back; an explicit JSON null counts as absent too,
            // uniformly on both the probe path (the nullable binds it as no value) and the
            // direct Null-kind element path (accepted deviation, ledger 4.1)
            return required ? MetadataVersion.Invalid : MetadataVersion.InitialRelease;
        }

        var value = formatVersion.Value.ValueKind == JsonValueKind.Number
            ? formatVersion.Value.GetDouble()
            : double.NaN;
        return value is 0 or 1
            ? MetadataVersion.InitialRelease
            : MetadataVersion.Invalid;
    }

    public static void SerializeFormatVersion(JsonObject obj, MetadataVersion version)
    {
        if (version == MetadataVersion.Invalid)
        {
            return;
        }

        obj["formatVersion"] = (int)version;
    }

    // ----------------------------------------------------------------- entry points

    public static void ParseIndex(JsonObject obj, Index ptr)
    {
        var dto = DeserializeDocument(obj, "index", MetaJsonContext.Default.MetaIndexJson);
        switch (FormatVersionOf(dto.FormatVersion))
        {
            case MetadataVersion.InitialRelease:
                ptr.Merge(ParseIndexInternal(dto));
                break;
            case MetadataVersion.Invalid:
                throw new MetaParseException("Unknown format version!");
        }
    }

    public static void ParseVersionList(JsonObject obj, VersionList ptr)
    {
        var dto = DeserializeDocument(obj, "version list", MetaJsonContext.Default.MetaVersionListJson);
        switch (FormatVersionOf(dto.FormatVersion))
        {
            case MetadataVersion.InitialRelease:
                ptr.Merge(ParseVersionListInternal(dto));
                break;
            case MetadataVersion.Invalid:
                throw new MetaParseException("Unknown format version!");
        }
    }

    public static void ParseVersion(JsonObject obj, MetaVersion ptr)
    {
        var dto = DeserializeDocument(obj, "version", MetaJsonContext.Default.MetaVersionDocumentJson);
        switch (ParseFormatVersion(dto.FormatVersion))
        {
            case MetadataVersion.InitialRelease:
                ptr.Merge(ParseVersionInternal(obj, dto));
                break;
            case MetadataVersion.Invalid:
                throw new MetaParseException("Unknown format version!");
        }
    }

    /// <summary>The typed document read over the entity JsonObject contract: a malformed
    /// document (bad shape, wrong member kinds) fails as a MetaParseException, which every
    /// metadata-document consumer already routes to a refetch.</summary>
    private static T DeserializeDocument<T>(JsonObject obj, string what, JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            return obj.Deserialize(typeInfo)
                   ?? throw new MetaParseException($"The metadata {what} document is null.");
        }
        catch (JsonException e)
        {
            throw new MetaParseException($"The metadata {what} document is malformed: {e.Message}");
        }
    }

    /*
    [
    {"uid":"foo", "equals":"version"}
    ]
    */

    /// <summary>The typed requires/conflicts arrays over the shared MetaRequireJson wire
    /// (absent member reads as empty; a null or uid-less entry fails with the collapsed
    /// kind text). Serves the version format and the mmc-pack components — the meta
    /// documents route through MapRequires (MetaParseException semantics).</summary>
    internal static void ParseRequires(List<MetaRequireJson?>? raw, SortedSet<Require> ptr, string keyName = "requires")
    {
        foreach (var req in raw ?? [])
        {
            ptr.Add(new Require
            {
                Uid = (req is not null ? req.Uid : null)
                      ?? throw new JsonException("'" + keyName + "' entry has no 'uid' string"),
                EqualsVersion = req?.EqualsVersion,
                Suggests = req?.Suggests,
            });
        }
    }
}
