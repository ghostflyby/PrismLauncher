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
// Port of launcher/meta/VersionList.{h,cpp} (the non-Qt subset). The QAbstractItemModel
// machinery (data()/roles/roleNames/waitToLoad/QEventLoop), the BaseVersionList interface and
// the change signals are UI-layer plumbing and are not ported; everything metadata-related is.

using System.Collections;
using System.Text.Json.Nodes;

namespace FlintLauncher.Core.Meta;

public sealed class VersionList(string uid) : MetaEntity, IReadOnlyList<MetaVersion>
{
    private readonly List<MetaVersion> _versions = [];
    private readonly Dictionary<string, MetaVersion> _lookup = new(StringComparer.Ordinal);

    private MetaVersion? _recommended;

    public string Uid { get; } = uid;

    /// <summary>The display name; a settable property for the parsers (setName upstream); null until the index provided it.</summary>
    public string? Name { get; set; }

    public override string LocalFilename => Uid + "/index.json";

    public string HumanReadable() => string.IsNullOrEmpty(Name) ? Uid : Name;

    public IReadOnlyList<MetaVersion> Versions => _versions;

    public int Count => _versions.Count;

    public MetaVersion this[int index] => _versions[index];

    public IEnumerator<MetaVersion> GetEnumerator() => _versions.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public MetaVersion GetVersion(string version)
    {
        if (_lookup.TryGetValue(version, out var outVersion)) return outVersion;
        outVersion = new MetaVersion(Uid, version);
        if (Cache is { } cache)
        {
            outVersion.Cache = cache;
        }

        _lookup[version] = outVersion;
        _versions.Add(outVersion);

        return outVersion;
    }

    public bool HasVersion(string version)
    {
        return _lookup.ContainsKey(version);
    }

    /// <summary>
    /// Port of sortVersions(): `*a &lt; *b` resolves to BaseVersion::operator&lt;, which
    /// compares name() (QString ordering = ordinal).
    /// </summary>
    public void SortVersions()
    {
        _versions.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
    }

    public override void Parse(JsonObject obj)
    {
        MetaJsonFormat.ParseVersionList(obj, this);
    }

    public void SetVersions(IReadOnlyList<MetaVersion> versions)
    {
        _versions.Clear();
        foreach (var version in versions)
        {
            if (Cache is { } cache)
            {
                version.Cache = cache;
            }
        }

        _versions.AddRange(versions);
        // newest first by raw time (std::sort upstream, so ties may reorder either way)
        _versions.Sort((a, b) => b.RawTime.CompareTo(a.RawTime));
        _lookup.Clear();
        foreach (var version in _versions)
        {
            _lookup[version.Version] = version;
        }

        // FIXME upstream: this is dumb, we have 'recommended' as part of the metadata already...
        _recommended = _versions.Find(ptr => ptr.Type == "release");
    }

    public void MergeFromIndex(VersionList other)
    {
        if (Name != other.Name)
        {
            Name = other.Name;
        }

        if (other.Sha256 is { Length: > 0 })
        {
            Sha256 = other.Sha256;
        }
    }

    public void Merge(VersionList other)
    {
        if (Name != other.Name)
        {
            Name = other.Name;
        }

        if (other.Sha256 is { Length: > 0 })
        {
            Sha256 = other.Sha256;
        }

        if (other._versions.Count == 0)
        {
            // qWarning() << "Empty list loaded ...";
        }

        foreach (var otherVersion in other._versions)
        {
            MetaVersion version;
            // we already have the version. merge the contents
            if (_lookup.TryGetValue(otherVersion.Version, out var existing))
            {
                existing.MergeFromList(otherVersion);
                version = existing;
            }
            else
            {
                if (Cache is { } cache)
                {
                    otherVersion.Cache = cache;
                }

                _lookup[otherVersion.Version] = otherVersion;
                _versions.Add(otherVersion);
                version = otherVersion;
            }

            _recommended = GetBetterVersion(_recommended, version);
        }
    }

    // FIXME upstream: this is dumb, we have 'recommended' as part of the metadata already...
    private static MetaVersion? GetBetterVersion(MetaVersion? a, MetaVersion? b)
    {
        if (a is null)
        {
            return b;
        }

        if (b is null)
        {
            return a;
        }

        if (a.Type == b.Type)
        {
            // newer of same type wins
            return a.RawTime > b.RawTime ? a : b;
        }

        // 'release' type wins
        return a.Type == "release" ? a : b;
    }

    public MetaVersion? GetRecommended() => _recommended;

    public MetaVersion? GetRecommendedForParent(string uid, string? version)
    {
        var foundExplicit = _versions.Find(ver =>
        {
            foreach (var req in ver.RequiredSet)
            {
                if (req.Uid == uid && req.EqualsVersion == version)
                {
                    return ver.IsRecommended;
                }
            }

            return false;
        });
        return foundExplicit;
    }

    public MetaVersion? GetLatestForParent(string uid, string? version)
    {
        MetaVersion? latestCompat = null;
        foreach (var ver in _versions)
        {
            foreach (var req in ver.RequiredSet)
            {
                if (req.Uid == uid && req.EqualsVersion == version)
                {
                    latestCompat = GetBetterVersion(latestCompat, ver);
                    break;
                }
            }
        }

        return latestCompat;
    }

    public MetaVersion? GetLatest(bool onlyRelease = true)
    {
        MetaVersion? latestCompat = null;
        foreach (var ver in _versions)
        {
            if (!onlyRelease || ver.Type == "release")
            {
                latestCompat = GetLatestVersion(latestCompat, ver);
            }
        }

        return latestCompat;
    }

    private static MetaVersion? GetLatestVersion(MetaVersion? a, MetaVersion? b)
    {
        if (a is null)
        {
            return b;
        }

        if (b is null)
        {
            return a;
        }

        return a.RawTime > b.RawTime ? a : b;
    }
}
