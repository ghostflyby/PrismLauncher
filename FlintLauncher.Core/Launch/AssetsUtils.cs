// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2022 flowln <flowlnlnln@gmail.com>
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
// Port of launcher/minecraft/AssetsUtils.{h,cpp} (the AssetObject/AssetsIndex data types,
// loadAssetsIndexJson and reconstructAssets) plus the AssetsIndex::getDownloadJob download
// pipeline, placed under Launch/ because only the launch pipeline (AssetUpdateTask and
// ReconstructAssets) consumes them. Note: upstream's mapToResources JSON key is
// "map_to_resources" (LaunchProfile's makeProfileVarMapping consumer reads "mapToResources"
// through the local getAssetsDir in MinecraftInstance.cs — both spellings exist upstream).

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Net;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Launch;

/// <summary>The on-disk assets index shape (assets/indexes/&lt;id&gt;.json): Mojang's
/// virtual/map_to_resources flags and the object map keyed by resource path.</summary>
public sealed record AssetsIndexFileJson
{
    public bool? Virtual { get; init; }

    [JsonPropertyName("map_to_resources")]
    public bool? MapToResources { get; init; }

    public required Dictionary<string, AssetObjectJson> Objects { get; init; }
}

public sealed record AssetObjectJson
{
    public required string Hash { get; init; }

    public required long Size { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(AssetsIndexFileJson))]
internal sealed partial class AssetsJsonContext : JsonSerializerContext;

/// <summary>Port of AssetObject.</summary>
public sealed class AssetObject
{
    public required string Hash { get; init; }

    public long Size { get; init; }

    /// <summary>Port of AssetObject::getRelPath.</summary>
    public string GetRelPath() => (Hash.Length >= 2 ? Hash[..2] : Hash) + "/" + Hash;

    /// <summary>Port of AssetObject::getAbsolutePath (upstream was CWD-relative "assets/objects";
    /// the assets root is injected here).</summary>
    public string GetAbsolutePath(AbsolutePath assetsRoot)
    {
        string a2 = GetRelPath();
        return (assetsRoot / "objects" / a2).Value;
    }

    /// <summary>Port of AssetObject::getDownloadAction; null when the local file is present.</summary>
    public HttpDownloadTask? GetDownloadAction(AbsolutePath assetsRoot, string resourceUrl, HttpClient http)
    {
        var objectFile = new FileInfo(GetAbsolutePath(assetsRoot));
        if (!objectFile.Exists || objectFile.Length != Size)
        {
            var objectDl = HttpDownloadTask.ToFile(new Uri(resourceUrl + GetRelPath()),
                new AbsolutePath(objectFile.FullName), http);
            if (Hash.Length != 0)
            {
                objectDl.RequireChecksum(HashAlgorithmName.SHA1, Hash);
            }

            return objectDl;
        }

        return null;
    }
}

/// <summary>Port of AssetsIndex.</summary>
public sealed class AssetsIndex
{
    /// <summary>the assets id the index document was loaded for.</summary>
    public required string Id { get; set; }

    /// <summary>the object entries; a null entry is a JSON null in the index document.</summary>
    public SortedDictionary<string, AssetObject?> Objects { get; } = new(StringComparer.Ordinal);

    public bool IsVirtual { get; set; }

    public bool MapToResources { get; set; }

    /// <summary>Port of AssetsIndex::getDownloadJob; null when everything is already present.
    /// <paramref name="assetsRoot"/> anchors the local object store (injected); the object
    /// downloads ride <paramref name="http"/>.</summary>
    public List<HttpDownloadTask>? GetDownloadJob(string resourceUrl, AbsolutePath assetsRoot, HttpClient http)
    {
        List<HttpDownloadTask> downloads = [];
        foreach (var @object in Objects.Values)
        {
            if (@object?.GetDownloadAction(assetsRoot, resourceUrl, http) is { } dl)
            {
                downloads.Add(dl);
            }
        }

        return downloads.Count != 0 ? downloads : null;
    }
}

public static class AssetsUtils
{
    /// <summary>Port of AssetsUtils::loadAssetsIndexJson; null when the document could not be
    /// read or decoded.</summary>
    public static AssetsIndex? LoadAssetsIndexJson(string assetsId, AbsolutePath path)
    {
        AssetsIndexFileJson? document;
        try
        {
            document = JsonSerializer.Deserialize(File.ReadAllText(path.Value),
                AssetsJsonContext.Default.AssetsIndexFileJson);
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return null;
        }

        if (document is null)
        {
            return null;
        }

        var index = new AssetsIndex { Id = assetsId };

        if (document.Virtual is { } virtualFlag)
        {
            index.IsVirtual = virtualFlag;
        }

        if (document.MapToResources is { } mapFlag)
        {
            index.MapToResources = mapFlag;
        }

        foreach (var (key, value) in document.Objects)
        {
            index.Objects[key] = value is null
                ? null
                : new AssetObject
                {
                    Hash = value.Hash,
                    Size = value.Size,
                };
        }

        return index;
    }

    /// <summary>Port of AssetsUtils::reconstructAssets: rebuild a virtual assets folder (or the
    /// resources folder) for the given assets ID. <paramref name="assetsRoot"/> anchors the
    /// asset store (injected; upstream anchored at the launcher working directory).</summary>
    public static bool ReconstructAssets(string assetsId, AbsolutePath resourcesFolder, AbsolutePath assetsRoot)
    {
        var indexDir = assetsRoot / "indexes";
        var objectDir = assetsRoot / "objects";
        var virtualDir = assetsRoot / "virtual";
        var indexPath = indexDir / (assetsId + ".json");
        var virtualRoot = (virtualDir / assetsId).Value;

        if (!indexPath.ExistsFile())
        {
            return false;
        }

        var index = LoadAssetsIndexJson(assetsId, indexPath);
        if (index is null)
        {
            return false;
        }

        string? targetPath = null;
        var removeLeftovers = false;
        if (index.IsVirtual)
        {
            targetPath = virtualRoot;
            removeLeftovers = true;
        }
        else if (index.MapToResources)
        {
            targetPath = resourcesFolder.Value;
        }

        if (targetPath is null)
        {
            return true;
        }

        var presentFiles = CollectPathsFromDir(targetPath);
        foreach (var (map, assetObject) in index.Objects)
        {
            if (assetObject is not { Hash: { } hash })
            {
                continue;
            }

            var targetPathForMap = new AbsolutePath(targetPath) / map;
            var tlk = hash.Length >= 2 ? hash[..2] : hash;
            var originalPath = (objectDir / tlk / hash).Value;
            if (!File.Exists(originalPath))
            {
                continue;
            }

            presentFiles.Remove(targetPathForMap.Value);
            if (targetPathForMap.ExistsFile())
            {
                continue;
            }

            var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetPathForMap.Value));
            if (targetDir is not null)
            {
                FileOps.EnsureFolderPathExists(new AbsolutePath(targetDir));
            }

            try
            {
                File.Copy(originalPath, targetPathForMap.Value);
            }
            catch (IOException)
            {
                return false;
            }
        }

        // TODO: Write last used time to virtualRoot/.lastused
        if (removeLeftovers)
        {
            // (upstream only logs "Would remove <file>" here)
        }

        return true;
    }

    /// <summary>Port of the collectPathsFromDir helper.</summary>
    private static HashSet<string> CollectPathsFromDir(string dirPath)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(dirPath))
        {
            return result;
        }

        var files = Directory.EnumerateFiles(dirPath, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
        });
        foreach (var file in files)
        {
            result.Add(file);
        }

        return result;
    }
}
