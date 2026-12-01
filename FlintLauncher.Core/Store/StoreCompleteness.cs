// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The layered completeness derivation view (the "dpkg --verify" model): the store roots are content
// stores whose completeness is DERIVED from the manifests that installed them — the version
// manifest's libraries[] for the libraries root, the asset index's objects map for the
// assets root. Nothing is written: manifest-driven reads + file/ledger existence checks only
// (the ledger does not record ownership; the manifest is the sole "config → file" truth).
// The Web layer serves this as GET /store/status/libraries/{versionRef} and
// GET /store/status/assets/{assetsId}.

using System.Text.Json;
using System.Text.Json.Nodes;
using FlintLauncher.Core.Launch;
using FlintLauncher.Core.Meta;
using FlintLauncher.Core.Minecraft;
using FlintLauncher.Core.Net;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Store;

/// <summary>The completeness report of one store area ({complete, missing[], bytes}; the
/// wire shape is fixed and shared by both routes).</summary>
public sealed record StoreStatusReport(bool Complete, IReadOnlyList<string> Missing, long Bytes);

/// <summary>The derivation. Completeness semantics per area:
///  - libraries: every manifest library must exist under the libraries root AND carry a
///    non-stale ledger entry (base "libraries") — a present file without a usable entry is
///    reported missing because the download path (Library.GetDownloads resolves the entry
///    stale → re-downloads) would fetch it again;
///  - assets: every index object must exist under the assets root at its expected size —
///    the exact re-download condition of AssetObject.GetDownloadAction (the object files
///    download directly, MakeFile — they are not ledgered, so there is no entry to check).
/// Native ${arch} classifiers expand to the 32/64 pair (the GetApplicableFiles semantics).
/// Local libraries are excluded: they are instance-anchored overrides, never store content.</summary>
public static class StoreCompleteness
{
    /// <summary>The libraries status of one meta version. versionRef is the meta version
    /// descriptor of net.minecraft (e.g. "1.21.4"); the manifest is read from the meta
    /// cache base (meta/net.minecraft/&lt;versionRef&gt;.json) — the derivation is a pure
    /// view, it never triggers a meta download. The two roots are the only layout the
    /// derivation reads.</summary>
    public static StoreStatusReport? LibrariesStatus(AbsolutePath metaDir, AbsolutePath librariesRoot,
        HttpMetaCache metaCache, string versionRef, RuntimeContext runtimeContext)
    {
        if (IsUnsafeRef(versionRef))
        {
            return null;
        }

        string a2 = versionRef + ".json";
        var manifestPath = metaDir / "net.minecraft" / a2;
        if (!manifestPath.ExistsFile())
        {
            return null;
        }

        var metaVersion = new MetaVersion("net.minecraft", versionRef);
        MetaJsonFormat.ParseVersion(ParseManifest(manifestPath), metaVersion);
        var manifest = metaVersion.Data ?? throw new MetaParseException(
            $"the version manifest '{manifestPath}' parsed without a version file");

        // the manifest's library set: the same pool LibrariesTask downloads (Libraries +
        // MavenFiles + Agents + MainJar), filtered to what this platform would install
        List<Library?> pool =
        [
            .. manifest.Libraries,
            .. manifest.MavenFiles,
        ];
        foreach (var agent in manifest.Agents)
        {
            pool.Add(agent.Library);
        }

        pool.Add(manifest.MainJar);

        var missing = new List<string>();
        long bytes = 0;
        foreach (var lib in pool)
        {
            if (lib is null || lib.IsLocal() || !lib.IsActive(runtimeContext))
            {
                continue;
            }

            foreach (var storage in ExpandStorage(lib.StorageRelativePath(runtimeContext)))
            {
                if (storage.Length == 0)
                {
                    continue;
                }

                var file = new FileInfo((librariesRoot / storage).Value);
                var entry = metaCache.GetEntry("libraries", storage);
                if (!file.Exists || entry is null || entry.IsStale)
                {
                    missing.Add(storage);
                }
                else
                {
                    bytes += file.Length;
                }
            }
        }

        return new StoreStatusReport(missing.Count == 0, missing, bytes);
    }

    /// <summary>The assets status of one asset index. assetsId is the asset index id (e.g.
    /// "17"); the index is read under the injected assets root's indexes dir
    /// (store/assets/indexes/&lt;assetsId&gt;.json) and the objects under the root itself —
    /// the only layout the derivation reads.</summary>
    public static StoreStatusReport? AssetsStatus(AbsolutePath assetsRoot, string assetsId)
    {
        if (IsUnsafeRef(assetsId))
        {
            return null;
        }

        string a1 = assetsId + ".json";
        var indexPath = assetsRoot / "indexes" / a1;
        if (!indexPath.ExistsFile())
        {
            return null;
        }

        var index = AssetsUtils.LoadAssetsIndexJson(assetsId, indexPath);
        if (index is null)
        {
            return null;
        }

        var missing = new List<string>();
        long bytes = 0;
        foreach (var (objectName, assetObject) in index.Objects)
        {
            if (assetObject is not { } asset)
            {
                continue;
            }

            var file = new FileInfo(asset.GetAbsolutePath(assetsRoot));
            // the GetDownloadAction re-download condition: absent OR wrong size
            if (!file.Exists || file.Length != assetObject.Size)
            {
                missing.Add(objectName);
            }
            else
            {
                bytes += file.Length;
            }
        }

        return new StoreStatusReport(missing.Count == 0, missing, bytes);
    }

    /// <summary>A ${arch} storage expands to the 32/64 pair (the two files the launch path
    /// expects — GetApplicableFiles); anything else is a single path.</summary>
    private static IEnumerable<string> ExpandStorage(string storage)
    {
        if (storage.Contains("${arch}", StringComparison.Ordinal))
        {
            yield return storage.Replace("${arch}", "32");
            yield return storage.Replace("${arch}", "64");
        }
        else
        {
            yield return storage;
        }
    }

    /// <summary>Route refs become file names — anything path-like is refused rather than
    /// escaped into a surprising location (the MigrationDecisionStore guard convention).</summary>
    /// <summary>The version-manifest document read (the former RequireObject-of-
    /// RequireNodeFromFile): a broken or non-object manifest fails as a MetaParseException
    /// like every other manifest consumer here.</summary>
    private static JsonObject ParseManifest(AbsolutePath manifestPath)
    {
        try
        {
            return JsonNode.Parse(manifestPath.ReadAllText()) as JsonObject
                   ?? throw new MetaParseException($"the version manifest '{manifestPath}' is not an object");
        }
        catch (JsonException e)
        {
            throw new MetaParseException($"the version manifest '{manifestPath}' is invalid: {e.Message}");
        }
    }

    private static bool IsUnsafeRef(string reference) =>
        string.IsNullOrEmpty(reference) || reference.Contains('/') || reference.Contains('\\') ||
        reference == "." || reference == ".." ||
        reference.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0;
}
