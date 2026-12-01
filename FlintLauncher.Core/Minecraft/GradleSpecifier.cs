// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2022 Sefa Eyeoglu <contact@scrumplex.net>
//
// This file incorporates work covered by the following copyright and
// permission notice:
//
//     Copyright 2013-2021 MultiMC Contributors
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
// Port of launcher/minecraft/GradleSpecifier.h: a maven-style coordinate
// "group:artifact:version[:classifier][@extension]".
//
// Ported as a readonly struct so C++ value-copy semantics (e.g. `GradleSpecifier
// nativeSpec = m_name; nativeSpec.setClassifier(...)`) are preserved; classification
// changes go through WithClassifier() which returns the modified copy.

using System.Text.RegularExpressions;

namespace FlintLauncher.Core.Minecraft;

public readonly struct GradleSpecifier : IEquatable<GradleSpecifier>
{
    /*
    org.gradle.test.classifiers : service : 1.0 : jdk15 @ jar
     0 "org.gradle.test.classifiers:service:1.0:jdk15@jar"
     1 "org.gradle.test.classifiers"
     2 "service"
     3 "1.0"
     4 "jdk15"
     5 "jar"
    */
    private static readonly Regex Matcher =
        new(@"\A(?:([^:@]+):([^:@]+):([^:@]+)(?::([^:@]+))?(?:@([^:@]+))?)\z",
            RegexOptions.Compiled, TimeSpan.FromSeconds(5));

    public GradleSpecifier()
    {
        // default constructed: not valid, everything null
    }

    public GradleSpecifier(string? value)
    {
        var match = Matcher.Match(value ?? "");
        IsValid = match.Success;
        if (!IsValid)
        {
            InvalidValue = value ?? "";
            return;
        }

        GroupId = match.Groups[1].Value;
        ArtifactId = match.Groups[2].Value;
        Version = match.Groups[3].Value;
        Classifier = match.Groups[4].Success ? match.Groups[4].Value : null;
        // match.lastCapturedIndex() >= 5: the extension group participated
        if (match.Groups[5].Success)
        {
            Extension = match.Groups[5].Value;
        }
    }

    /// <summary>The raw unparsable input of an invalid specifier, returned by
    /// <see cref="Serialize"/>; null when the specifier is valid (the default struct is
    /// invalid with everything null).</summary>
    public string? InvalidValue { get; private init; }

    /// <summary>The coordinate parts; null unless the specifier is valid.</summary>
    public string? GroupId { get; private init; }

    public string? ArtifactId { get; private init; }

    public string? Version { get; private init; }

    /// <summary>the ":classifier" part; null when the valid specifier carries none.</summary>
    public string? Classifier { get; private init; }

    /// <summary>Present only when the "@extension" part was given (std::optional&lt;QString&gt; upstream).</summary>
    public string? Extension { get; private init; }

    public bool IsValid { get; private init; }

    public GradleSpecifier WithClassifier(string classifier)
    {
        return new GradleSpecifier
        {
            IsValid = IsValid,
            InvalidValue = InvalidValue,
            GroupId = GroupId,
            ArtifactId = ArtifactId,
            Version = Version,
            Classifier = classifier,
            Extension = Extension,
        };
    }

    public readonly string Serialize()
    {
        if (!IsValid)
        {
            return InvalidValue ?? "";
        }

        var retval = GroupId + ":" + ArtifactId + ":" + Version;
        if (Classifier is { Length: > 0 })
        {
            retval += ":" + Classifier;
        }

        if (Extension is not null)
        {
            retval += "@" + Extension;
        }

        return retval;
    }

    public readonly string? GetFileName() => IsValid ? BuildFileName() : null;

    private readonly string BuildFileName()
    {
        var filename = ArtifactId + '-' + Version;
        if (Classifier is { Length: > 0 })
        {
            filename += "-" + Classifier;
        }

        filename += "." + (Extension ?? "jar");
        return filename;
    }

    /// <summary>Port of toPath(); returns null for invalid specifiers (QString() upstream).</summary>
    public readonly string? ToPath(string? filenameOverride = "")
    {
        if (!IsValid || GroupId is not { } groupId || ArtifactId is not { } artifactId || Version is not { } version)
        {
            return null;
        }

        var filename = filenameOverride is { Length: > 0 } overrideName
            ? overrideName
            : BuildFileName();
        var path = groupId.Replace('.', '/');
        path += '/' + artifactId + '/' + version + '/' + filename;
        return path;
    }

    /// <summary>returns the full group and artifact prefix</summary>
    public readonly string ArtifactPrefix() => GroupId + ":" + ArtifactId;

    public readonly bool MatchName(GradleSpecifier other)
    {
        return other.ArtifactId == ArtifactId && other.GroupId == GroupId && other.Classifier == Classifier;
    }

    // C++ operator== = default: compares every member, including validity state,
    // the invalid value and the optional extension.
    public readonly bool Equals(GradleSpecifier other)
    {
        return IsValid == other.IsValid
               && InvalidValue == other.InvalidValue
               && GroupId == other.GroupId
               && ArtifactId == other.ArtifactId
               && Version == other.Version
               && Classifier == other.Classifier
               && Extension == other.Extension;
    }

    public override readonly bool Equals(object? obj) => obj is GradleSpecifier other && Equals(other);

    public override readonly int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(IsValid);
        hash.Add(InvalidValue, StringComparer.Ordinal);
        hash.Add(GroupId, StringComparer.Ordinal);
        hash.Add(ArtifactId, StringComparer.Ordinal);
        hash.Add(Version, StringComparer.Ordinal);
        hash.Add(Classifier, StringComparer.Ordinal);
        hash.Add(Extension, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    public static bool operator ==(GradleSpecifier left, GradleSpecifier right) => left.Equals(right);

    public static bool operator !=(GradleSpecifier left, GradleSpecifier right) => !left.Equals(right);

    public override readonly string ToString() => Serialize();
}
