// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Regression tests for the subagent-review fixes on the typed JSON readers: every fix
// pins input compatibility that the first typed conversion had silently narrowed.
//
//  - ATL Configs.json required members (loader.type / configs.sha1 / decompFile) fail the
//    manifest again instead of degrading;
//  - QtCoercing* converters coerce JSON null members (HandleNull) — the FTB case lives in
//    FtbTests, the metacache/ATL cases ride on the same converters;
//  - collection/dictionary null elements and values surface as "Value is not an object"
//    or fall back to the former defaults instead of NullReferenceException;
//  - Modrinth hash lookups and version lists keep the former per-entry tolerance
//    and the sha512->sha1 fallback walks past a JSON null hash (in ModrinthApiTests);
//  - the OneSix removed-feature problems probe QJsonObject::contains semantics, so a
//    JSON null member still counts as present.

using System.Text.Json;
using System.Text.Json.Nodes;
using FlintLauncher.Core.Launch;
using FlintLauncher.Core.Meta;
using FlintLauncher.Core.Minecraft;
using FlintLauncher.Core.Net;
using FlintLauncher.Core.Skins;
using FlintLauncher.ExternalApi.AtLauncher;
using FlintLauncher.ExternalApi.Technic;
using TruePath;
using Xunit;
using MetaIndex = FlintLauncher.Core.Meta.Index;
using ModrinthJsonContext = FlintLauncher.ExternalApi.Modrinth.ModrinthJsonContext;
using PackConfigJsonContext = FlintLauncher.Core.Minecraft.PackConfigJsonContext;

namespace FlintLauncher.Tests;

public class JsonNullToleranceTests
{
    private static JsonObject Parse(string json) => (JsonObject)(JsonNode.Parse(json) ?? throw new InvalidOperationException());

    // ------------------------------------------------------------------ ATL

    [Fact]
    public void Atl_Configs_MissingSha1_FailsTheManifest()
    {
        var e = Assert.Throws<JsonException>(() => AtLauncherJson.LoadPackVersion(
            """{"version":"1","minecraft":"1.12.2","noConfigs":false,"configs":{"filesize":10}}"""));
        Assert.Equal("'sha1' is not a string", e.Message);
    }

    [Fact]
    public void Atl_Loader_MissingType_FailsTheManifest()
    {
        var e = Assert.Throws<JsonException>(() => AtLauncherJson.LoadPackVersion(
            """{"version":"1","minecraft":"1.12.2","noConfigs":true,"loader":{"choose":false,"metadata":{"latest":true}}}"""));
        Assert.StartsWith("JSON response from ATLauncher: Error parsing JSON:", e.Message);
    }

    [Fact]
    public void Atl_ModDecomp_WithoutDecompFile_FailsTheManifest()
    {
        var e = Assert.Throws<JsonException>(() => AtLauncherJson.LoadPackVersion(
            """
            {"version":"1","minecraft":"1.12.2","noConfigs":true,
             "mods":[{"name":"D","version":"1","url":"u","file":"f.jar","md5":"m",
                      "download":"direct","type":"decomp","decompType":"decomp"}]}
            """));
        Assert.Equal("'decompFile' is not a string", e.Message);
    }

    // ------------------------------------------------------------------ Solder

    [Fact]
    public void Solder_Build_NullMinecraft_FailsWithTheRequireText()
    {
        var e = Assert.Throws<JsonException>(() => TechnicJson.LoadSolderPackBuild(
            """{"minecraft":null,"mods":[]}"""));
        Assert.Equal("'minecraft' is not a string", e.Message);
    }

    [Fact]
    public void Solder_Build_NullModElement_FailsAsAnObjectCheck()
    {
        var e = Assert.Throws<JsonException>(() => TechnicJson.LoadSolderPackBuild(
            """{"minecraft":"1.0","mods":[null]}"""));
        Assert.Equal("Value is not an object", e.Message);
    }

    // ------------------------------------------------------------------ meta

    [Fact]
    public void Meta_Index_NullPackageElement_FailsTheDocument()
    {
        var e = Assert.Throws<MetaParseException>(() => MetaJsonFormat.ParseIndex(
            Parse("""{"formatVersion":1,"packages":[null]}"""), new MetaIndex()));
        Assert.Equal("Document is not an object", e.Message);
    }

    [Fact]
    public void Meta_VersionList_NullVersionElement_FailsTheDocument()
    {
        var e = Assert.Throws<MetaParseException>(() => MetaJsonFormat.ParseVersionList(
            Parse("""{"formatVersion":1,"uid":"u","versions":[null]}"""), new VersionList("u")));
        Assert.Equal("Document is not an object", e.Message);
    }

    // ---------------------------------------------------------- OneSix

    [Fact]
    public void OneSix_Libraries_NullElement_FailsAsAnObjectCheck()
    {
        var e = Assert.Throws<JsonException>(() => OneSixVersionFormat.VersionFileFromJson(
            Parse("""{"formatVersion":1,"uid":"u","version":"1","libraries":[null]}"""), "t.json", false));
        Assert.Equal("Value is not an object", e.Message);
    }

    [Fact]
    public void OneSix_RemovedFeature_NullMember_StillCountsAsPresent()
    {
        // QJsonObject::contains semantics: "tweakers": null is present
        var vfile = OneSixVersionFormat.VersionFileFromJson(
            Parse("""{"formatVersion":1,"uid":"u","version":"1","tweakers":null}"""), "t.json", false);
        Assert.Contains(vfile.GetProblems(), p => p.Severity == ProblemSeverity.Error &&
                                                  p.Description.Contains("'tweakers'"));
    }

    [Fact]
    public void OneSix_AbsoluteUrl_FixedAndPreFixKeys_AreAliases()
    {
        var fixedKey = OneSixVersionFormat.VersionFileFromJson(
            Parse("""{"formatVersion":1,"uid":"u","libraries":[{"name":"a:b:c","MMC-absoluteUrl":"https://fixed"}]}"""),
            "t.json", false);
        Assert.Equal("https://fixed", fixedKey.Libraries[0].AbsoluteUrl);

        var preFixKey = OneSixVersionFormat.VersionFileFromJson(
            Parse("""{"formatVersion":1,"uid":"u","libraries":[{"name":"a:b:c","MMC-absulute_url":"https://prefix"}]}"""),
            "t.json", false);
        Assert.Equal("https://prefix", preFixKey.Libraries[0].AbsoluteUrl);

        // both keys present: the corrected key wins
        var bothKeys = OneSixVersionFormat.VersionFileFromJson(
            Parse("""{"formatVersion":1,"uid":"u","libraries":[{"name":"a:b:c","MMC-absulute_url":"https://prefix","MMC-absoluteUrl":"https://fixed"}]}"""),
            "t.json", false);
        Assert.Equal("https://fixed", bothKeys.Libraries[0].AbsoluteUrl);
    }

    [Fact]
    public void OneSix_VanillaDocument_DoesNotClassify()
    {
        // a vanilla document (id, no formatVersion/uid) does not classify as the OneSix case
        var e = Assert.Throws<JsonException>(() => OneSixVersionFormat.VersionFileFromJson(
            Parse("""{"id": "1.12.2", "mainClass": "net.minecraft.client.main.Main"}"""), "t.json", false));
        Assert.Contains("does not contain a recognizable version", e.Message);
    }

    [Fact]
    public void OneSix_BothAnchors_ClassifiesAsOneSix_AndReadsId()
    {
        // Prism-written patches may carry the vanilla "id" next to the OneSix members —
        // such a document classifies as OneSix and readVersionProperties reads the id
        var vfile = OneSixVersionFormat.VersionFileFromJson(
            Parse("""{"formatVersion":1,"uid":"u","id":"1.12.2","version":"1","mainClass":"net.minecraft.client.main.Main"}"""),
            "t.json", false);
        Assert.Equal("1.12.2", vfile.MinecraftVersion);
        Assert.Equal("u", vfile.Uid);
    }

    // ------------------------------------------------- Mojang download map

    [Fact]
    public void Mojang_Downloads_NullEntry_FailsAsAnObjectCheck()
    {
        var downloadsNode = JsonNode.Parse("""{"id": "1.0", "downloads": {"client": null}}""");
        Assert.NotNull(downloadsNode);
        var e = Assert.Throws<JsonException>(() =>
            MojangVersionFormat.ReadVersionProperties(downloadsNode, new VersionFile()));
        Assert.Equal("Value is not an object", e.Message);
    }

    // ------------------------------------------------------- assets index

    [Fact]
    public void AssetsIndex_NullObjectEntry_KeepsANullEntry()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flint-nullasset-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"objects": {"x": null}}""");
        try
        {
            var index = AssetsUtils.LoadAssetsIndexJson("test", new AbsolutePath(path));
            Assert.NotNull(index);
            Assert.True(index.Objects.ContainsKey("x"));
            Assert.Null(index.Objects["x"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ------------------------------------------------------- local index files

    [Fact]
    public void SkinIndex_NullEntry_FailsTheFile()
    {
        var dir = Directory.CreateTempSubdirectory("flint-skins-null-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "index.json"), """{"skins":[null]}""");
            Assert.Empty(SkinListStore.Load(new AbsolutePath(dir)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MetaCache_NullEntry_IsSkipped()
    {
        var path = Path.Combine(Path.GetTempPath(), $"flint-metacache-null-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"version":"1","entries":[null]}""");
        try
        {
            using var cache = new HttpMetaCache(new AbsolutePath(path));
            cache.Load();
        }
        finally
        {
            File.Delete(path);
        }
    }

    // --------------------------------------------------- Modrinth (direct decode)

    [Fact]
    public void Modrinth_Lookup_MalformedEntry_FailsTheDocument()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""
                                                                     {
                                                                         "good": {"project_id": "p", "id": "v", "date_published": "2024-01-01",
                                                                                  "game_versions": ["1.20.1"], "loaders": ["fabric"], "name": "V",
                                                                                  "version_number": "1", "version_type": "release",
                                                                                  "files": [{"filename": "a.jar", "primary": true, "hashes": {"sha1": "h"},
                                                                                             "url": "https://x/a.jar", "size": 1}]},
                                                                         "bad": 3
                                                                     }
                                                                     """, ModrinthJsonContext.Default.DictionaryStringModrinthVersion));
    }

    [Fact]
    public void Modrinth_VersionList_MalformedEntry_FailsTheDocument()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""
                                                                      [
                                                                          {"project_id": "p", "id": "v", "date_published": "2024-01-01",
                                                                           "game_versions": ["1.20.1"], "loaders": ["fabric"], "name": "V",
                                                                           "version_number": "1", "version_type": "release",
                                                                           "files": [{"filename": "a.jar", "primary": true, "hashes": {"sha1": "h"},
                                                                                      "url": "https://x/a.jar", "size": 1}]},
                                                                          5
                                                                      ]
                                                                      """, ModrinthJsonContext.Default.ListModrinthVersion));
    }

    [Fact]
    public void Modrinth_NullValueForRequiredMember_FailsTheDocument()
    {
        // the spec types these members as non-nullable strings: an explicit null fails the
        // decode (RespectNullableAnnotations) instead of landing as a null reference
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""
            {
                "project_id": "p", "id": "v1", "date_published": "2024-01-01T00:00:00Z",
                "game_versions": ["1.20.1"], "loaders": ["fabric"],
                "name": "V", "version_number": null, "version_type": "release", "files": []
            }
            """, ModrinthJsonContext.Default.ModrinthVersion));
    }

    [Fact]
    public void Modrinth_NullMemberInsideListElement_FailsTheDocument()
    {
        // element-level nullability is not emitted by the source generator, but the
        // element's own required members still are
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""
            {"hits": [{"project_id": "p", "slug": null, "title": "T", "author": "a", "downloads": 1}]}
            """, ModrinthJsonContext.Default.ModrinthSearchResults));
    }

    // ------------------------------------------------- Solder pack listing (direct decode)

    [Fact]
    public void Solder_Pack_NullBuilds_ReadsAsNoListing()
    {
        // a present-but-null builds list is the same malformed document as a decode
        // failure (the binding cannot enforce a required list's nullness): the callers
        // fall back to the platform's version field instead of a null list downstream
        Assert.Null(TechnicJson.LoadSolderPack(
            """{"recommended":"1.2.1","latest":"1.2.2","builds":null}"""));
        Assert.NotNull(TechnicJson.LoadSolderPack(
            """{"recommended":"1.2.1","latest":"1.2.2","builds":["1.2.1"]}"""));
    }

    // ------------------------------------------------------- mmc-pack (direct decode)

    [Fact]
    public void MmcPack_NullUid_FailsTheDocument()
    {
        // the component's uid is required (the former RequireString): a present-but-null
        // uid fails the decode (RespectNullableAnnotations) instead of landing as a null
        // reference the component list would carry into the API's component view
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(
            """{"formatVersion":1,"components":[{"uid":null,"version":"x"}]}""",
            PackConfigJsonContext.Default.PackConfigJson));
    }
}
