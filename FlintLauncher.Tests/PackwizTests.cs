// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2022 flowln <flowlnlnln@gmail.com>
// SPDX-FileCopyrightText: 2022 Sefa Eyeoglu <contact@scrumplex.net>
//
// Port of tests/Packwiz_test.cpp (fixtures: tests/testdata/Packwiz -> TestData/Packwiz),
// plus coverage for the create/update/delete/by-id paths and the Tomlyn TOML reader.

using FlintLauncher.Core.Minecraft;
using FlintLauncher.Core.ModPlatform;
using FlintLauncher.Core.ModPlatform.Packwiz;
using TruePath;
using Xunit;

namespace FlintLauncher.Tests;

public class PackwizTests
{
    private static string TestDataDir()
    {
        // QFINDTESTDATA("testdata/Packwiz") equivalent (TestData/** is copied to the output dir)
        var dir = Path.Combine(AppContext.BaseDirectory, "TestData", "Packwiz");
        Assert.True(Directory.Exists(dir), $"Missing test data: {dir}");
        return dir;
    }

    // ------------------------------------------------- Packwiz_test.cpp ports

    [Fact]
    public void LoadFromFile_Modrinth()
    {
        var indexDir = TestDataDir();
        var slugMod = "borderless-mining";
        var fileName = slugMod + ".pw.toml";
        Assert.Contains(fileName, Directory.GetFiles(indexDir).Select(Path.GetFileName));

        var metadata = Packwiz.GetIndexForMod(new AbsolutePath(indexDir), slugMod);

        Assert.NotNull(metadata);
        Assert.True(metadata.IsValid);

        Assert.Equal("Borderless Mining", metadata.Name);
        Assert.Equal("borderless-mining-1.1.1+1.18.jar", metadata.Filename);
        Assert.Equal(new SideType(SideTypeValue.ClientSide), metadata.Side);

        Assert.Equal("https://cdn.modrinth.com/data/kYq5qkSL/versions/1.1.1+1.18/borderless-mining-1.1.1+1.18.jar",
            metadata.Url);
        Assert.Equal("sha512", metadata.HashFormat);
        Assert.Equal("c8fe6e15ddea32668822dddb26e1851e5f03834be4bcb2eff9c0da7fdc086a9b6cead78e31a44d3bc66335cba11144ee0337c6d5346f1ba6362306449" +
                     "9b3188d", metadata.Hash);

        Assert.Equal(ResourceProvider.Modrinth, metadata.Provider);
        Assert.Equal("ug2qKTPR", metadata.Version());
        Assert.Equal("kYq5qkSL", metadata.ModId());
    }

    [Fact]
    public void LoadFromFile_Curseforge()
    {
        var indexDir = TestDataDir();
        var nameMod = "screenshot-to-clipboard-fabric.pw.toml";
        Assert.Contains(nameMod, Directory.GetFiles(indexDir).Select(Path.GetFileName));

        // Try without the .pw.toml at the end
        nameMod = nameMod[..^8];

        var metadata = Packwiz.GetIndexForMod(new AbsolutePath(indexDir), nameMod);

        Assert.NotNull(metadata);
        Assert.True(metadata.IsValid);

        Assert.Equal("Screenshot to Clipboard (Fabric)", metadata.Name);
        Assert.Equal("screenshot-to-clipboard-1.0.7-fabric.jar", metadata.Filename);
        Assert.Equal(new SideType(SideTypeValue.UniversalSide), metadata.Side);

        Assert.Equal("https://edge.forgecdn.net/files/3509/43/screenshot-to-clipboard-1.0.7-fabric.jar", metadata.Url);
        Assert.Equal("murmur2", metadata.HashFormat);
        Assert.Equal("1781245820", metadata.Hash);

        Assert.Equal(ResourceProvider.Flame, metadata.Provider);
        Assert.Equal("3509043", metadata.FileId);
        Assert.Equal("327154", metadata.ProjectId);
    }

    // ---------------------------------------------------------- write/read paths

    private static (IndexedPack Pack, IndexedVersion Version) ModrinthSample()
    {
        var pack = new IndexedPack
        {
            AddonId = "kYq5qkSL",
            Provider = ResourceProvider.Modrinth,
            Name = "Borderless Mining",
            Slug = "borderless-mining",
        };
        var version = new IndexedVersion
        {
            AddonId = "kYq5qkSL",
            FileId = "ug2qKTPR",
            Version = "1.1.1+1.18",
            Date = "2024-01-01T00:00:00Z",
            FileName = "borderless-mining-1.1.1+1.18.jar",
            DownloadUrl = "https://cdn.modrinth.com/data/kYq5qkSL/versions/1.1.1+1.18/borderless-mining-1.1.1+1.18.jar",
            HashType = "sha512",
            Hash = "abc123",
            VersionNumber = "1.1.1+1.18",
            McVersion = ["1.18", "1.18.1"],
            Loaders = ModLoaderType.Fabric,
            VersionType = new IndexedVersionType(IndexedVersionTypeValue.Release),
        };
        return (pack, version);
    }

    [Fact]
    public void CreateModFormat_ProducesPackwizMod()
    {
        var (pack, version) = ModrinthSample();
        var mod = Packwiz.CreateModFormat(pack, version);
        Assert.NotNull(mod);

        Assert.True(mod.IsValid);
        Assert.Equal("borderless-mining", mod.Slug);
        Assert.Equal("Borderless Mining", mod.Name);
        Assert.Equal("borderless-mining-1.1.1+1.18.jar", mod.Filename);
        Assert.Equal("url", mod.Mode);
        Assert.Equal(version.DownloadUrl, mod.Url);
        Assert.Equal("sha512", mod.HashFormat);
        Assert.Equal(ResourceProvider.Modrinth, mod.Provider);
        Assert.Equal("kYq5qkSL", mod.ModId());
        Assert.Equal("ug2qKTPR", mod.Version());
        Assert.Equal("1.1.1+1.18", mod.VersionNumber);
        // sorted with the Version comparator and de-duplicated
        Assert.Equal(["1.18", "1.18.1"], mod.McVersions);
        Assert.Equal(ModLoaderType.Fabric, mod.Loaders);
    }

    [Fact]
    public void CreateModFormat_FlameUsesMetadataMode()
    {
        var pack = new IndexedPack
        {
            AddonId = "327154",
            Provider = ResourceProvider.Flame,
            Name = "Screenshot to Clipboard",
            Slug = "screenshot-to-clipboard",
        };
        var version = new IndexedVersion
        {
            AddonId = "327154",
            FileId = "3509043",
            Version = "1.0.7",
            Date = "2024-01-01T00:00:00Z",
            FileName = "screenshot-to-clipboard-1.0.7-fabric.jar",
            HashType = "murmur2",
            Hash = "1781245820",
        };
        var mod = Packwiz.CreateModFormat(pack, version);
        Assert.NotNull(mod);

        Assert.Equal("metadata:curseforge", mod.Mode);
        Assert.Null(mod.Url);
        // on CurseForge, there is only a version name - not a version number
        Assert.Equal("1.0.7", mod.VersionNumber);
    }

    [Fact]
    public void UpdateModIndex_AndReadBack()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var (pack, version) = ModrinthSample();
        var mod = Packwiz.CreateModFormat(pack, version);
        Assert.NotNull(mod);
        mod.Dependencies.Add(new Dependency { AddonId = "P7dR8mSH", Type = DependencyType.FromString("REQUIRED") });

        Packwiz.UpdateModIndex(new AbsolutePath(dir), mod);

        var indexFile = Path.Combine(dir, "borderless-mining.pw.toml");
        Assert.True(File.Exists(indexFile));

        // the written file parses through Tomlyn and round-trips
        var loaded = Packwiz.GetIndexForMod(new AbsolutePath(dir), "borderless-mining");
        Assert.NotNull(loaded);
        Assert.True(loaded.IsValid);
        Assert.Equal(mod.Name, loaded.Name);
        Assert.Equal(mod.Filename, loaded.Filename);
        Assert.Equal(mod.Url, loaded.Url);
        Assert.Equal(mod.HashFormat, loaded.HashFormat);
        Assert.Equal(mod.Hash, loaded.Hash);
        Assert.Equal("kYq5qkSL", loaded.ModId());
        Assert.Equal("ug2qKTPR", loaded.Version());
        Assert.Equal("1.1.1+1.18", loaded.VersionNumber);
        Assert.Equal(["1.18", "1.18.1"], loaded.McVersions);
        Assert.Equal(ModLoaderType.Fabric, loaded.Loaders);
        Assert.Equal(new IndexedVersionType(IndexedVersionTypeValue.Release), loaded.ReleaseType);
        var dep = Assert.Single(loaded.Dependencies);
        Assert.Equal("P7dR8mSH", dep.AddonId);
        Assert.Equal(new DependencyType(DependencyTypeValue.Required), dep.Type);
        // the update lock defaults to false and round-trips (x-prismlauncher-lock-update)
        Assert.False(loaded.LockUpdate);
    }

    [Fact]
    public void UpdateModIndex_LockUpdate_RoundTrips()
    {
        // #3404's update lock: x-prismlauncher-lock-update = true survives the TOML round trip
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var (pack, version) = ModrinthSample();
        var mod = Packwiz.CreateModFormat(pack, version);
        Assert.NotNull(mod);
        mod.LockUpdate = true;
        Packwiz.UpdateModIndex(new AbsolutePath(dir), mod);

        var toml = File.ReadAllText(Path.Combine(dir, "borderless-mining.pw.toml"));
        Assert.Contains("x-prismlauncher-lock-update = true", toml);

        var loaded = Packwiz.GetIndexForMod(new AbsolutePath(dir), "borderless-mining");
        Assert.NotNull(loaded);
        Assert.True(loaded.IsValid);
        Assert.True(loaded.LockUpdate);

        // and unlocking it writes false again
        loaded.LockUpdate = false;
        Packwiz.UpdateModIndex(new AbsolutePath(dir), loaded);
        Assert.Contains("x-prismlauncher-lock-update = false",
            File.ReadAllText(Path.Combine(dir, "borderless-mining.pw.toml")));
    }

    [Fact]
    public void UpdateModIndex_Flame_WritesIntIds_AndReadsBack()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var mod = new Packwiz.Mod
        {
            Slug = "screenshot-to-clipboard-fabric",
            Name = "Screenshot to Clipboard (Fabric)",
            Filename = "screenshot-to-clipboard-1.0.7-fabric.jar",
            Provider = ResourceProvider.Flame,
            FileId = "3509043",
            ProjectId = "327154",
            HashFormat = "murmur2",
            Hash = "1781245820",
            Url = "https://edge.forgecdn.net/files/3509/43/screenshot-to-clipboard-1.0.7-fabric.jar",
            Mode = "metadata:curseforge",
        };
        Packwiz.UpdateModIndex(new AbsolutePath(dir), mod);

        var loaded = Packwiz.GetIndexForMod(new AbsolutePath(dir), "screenshot-to-clipboard-fabric");
        Assert.NotNull(loaded);
        Assert.True(loaded.IsValid);
        Assert.Equal(ResourceProvider.Flame, loaded.Provider);
        Assert.Equal("3509043", loaded.FileId);
        Assert.Equal("327154", loaded.ProjectId);
    }

    [Fact]
    public void CreateModFormat_RejectsMissingRequiredFields()
    {
        Assert.Null(Packwiz.CreateModFormat(
            new IndexedPack { AddonId = "", Name = "" },
            new IndexedVersion { AddonId = "", FileId = "", Version = "", Date = "", FileName = "" }));
    }

    [Fact]
    public void UpdateModIndex_HashlessVersion_RoundTrips()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var (pack, version) = ModrinthSample();
        version.HashType = "";
        version.Hash = "";
        var mod = Packwiz.CreateModFormat(pack, version);
        Assert.NotNull(mod);
        Assert.Null(mod.HashFormat);
        Assert.Null(mod.Hash);

        Packwiz.UpdateModIndex(new AbsolutePath(dir), mod);

        var loaded = Packwiz.GetIndexForMod(new AbsolutePath(dir), "borderless-mining");
        Assert.NotNull(loaded);
        Assert.True(loaded.IsValid);
        Assert.Null(loaded.HashFormat);
        Assert.Null(loaded.Hash);
    }

    [Fact]
    public void UpdateModIndex_NoProvider_WritesAndReadsWithoutUpdate()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var mod = new Packwiz.Mod
        {
            Slug = "no-provider",
            Name = "No Provider",
            Filename = "no-provider.jar",
            Mode = "url",
            Url = "https://example.invalid/no-provider.jar",
        };
        Packwiz.UpdateModIndex(new AbsolutePath(dir), mod);

        var loaded = Packwiz.GetIndexForMod(new AbsolutePath(dir), "no-provider");
        Assert.NotNull(loaded);
        Assert.True(loaded.IsValid);
        Assert.Null(loaded.Provider);
        Assert.Null(loaded.ProjectId);
        Assert.Null(loaded.FileId);
    }

    [Fact]
    public void UpdateModIndex_RejectsInvalidMod()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var invalid = new Packwiz.Mod
        {
            Slug = "invalid",
            Name = "Invalid",
            Filename = "invalid.jar",
        };
        Packwiz.UpdateModIndex(new AbsolutePath(dir), invalid);

        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public void DeleteModIndex_RemovesFile_IgnoreMissing()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var (pack, version) = ModrinthSample();
        var mod = Packwiz.CreateModFormat(pack, version);
        Assert.NotNull(mod);
        Packwiz.UpdateModIndex(new AbsolutePath(dir), mod);
        Assert.True(File.Exists(Path.Combine(dir, "borderless-mining.pw.toml")));

        Packwiz.DeleteModIndex(new AbsolutePath(dir), "borderless-mining");
        Assert.False(File.Exists(Path.Combine(dir, "borderless-mining.pw.toml")));

        // deleting a non-existent index does nothing
        Packwiz.DeleteModIndex(new AbsolutePath(dir), "does-not-exist");
    }

    [Fact]
    public void GetIndexForModById_ScansIndex()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var (pack, version) = ModrinthSample();
        var mod = Packwiz.CreateModFormat(pack, version);
        Assert.NotNull(mod);
        Packwiz.UpdateModIndex(new AbsolutePath(dir), mod);

        var byId = Packwiz.GetIndexForModById(new AbsolutePath(dir), "kYq5qkSL");
        Assert.NotNull(byId);
        Assert.True(byId.IsValid);
        // (upstream quirk kept: the by-id scan passes the file name as the slug)
        Assert.Equal("kYq5qkSL", byId.ModId());
        Assert.Equal("Borderless Mining", byId.Name);

        Assert.Null(Packwiz.GetIndexForModById(new AbsolutePath(dir), "unknown-id"));
    }

    [Fact]
    public void GetIndexForMod_MissingFile_ReturnsNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        Assert.Null(Packwiz.GetIndexForMod(new AbsolutePath(dir), "nope"));
        Assert.Null(Packwiz.GetIndexForMod(new AbsolutePath(dir), "alsonope.pw.toml"));
    }

    [Fact]
    public void IndexFileName_KeepsSuffix()
    {
        Assert.Equal("x.pw.toml", Packwiz.IndexFileName("x"));
        Assert.Equal("x.pw.toml", Packwiz.IndexFileName("x.pw.toml"));
    }

    [Fact]
    public void Read_AcceptsToml11InlineTables()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "toml11.pw.toml"), """
                name = "toml11"
                filename = "toml11.jar"
                side = "both"
                x-prismlauncher-loaders = ["fabric"]
                x-prismlauncher-mc-versions = ["1.21"]
                x-prismlauncher-release-type = "release"
                x-prismlauncher-version-number = "1"
                x-prismlauncher-lock-update = false
                unknownField = "ignored"
                x-prismlauncher-dependencies = [
                  {
                    addonId = "P7dR8mSH",
                    type = "required",
                  },
                ]
                [download]
                mode = "metadata:curseforge"
                url = "https://example.invalid/toml11.jar"
                hash-format = "sha1"
                hash = "00"
                [update]
                [update.curseforge]
                file-id = 1
                project-id = 2
                """);

            var mod = Packwiz.GetIndexForMod(new AbsolutePath(dir), "toml11");

            Assert.NotNull(mod);
            Assert.True(mod.IsValid);
            Assert.Equal("toml11", mod.Name);
            var dep = Assert.Single(mod.Dependencies);
            Assert.Equal("P7dR8mSH", dep.AddonId);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Read_MalformedToml_ReturnsNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "broken.pw.toml"), "name =");

            Assert.Null(Packwiz.GetIndexForMod(new AbsolutePath(dir), "broken"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Read_RequiredFieldsFollowPackwizSpec()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-packwiz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "no-update.pw.toml"), """
                name = "no-update"
                filename = "no-update.jar"
                [download]
                url = "https://example.invalid/no-update.jar"
                hash-format = "sha1"
                hash = "00"
                """);
            File.WriteAllText(Path.Combine(dir, "missing-name.pw.toml"), """
                filename = "missing-name.jar"
                [download]
                url = "https://example.invalid/missing-name.jar"
                hash-format = "sha1"
                hash = "00"
                """);
            File.WriteAllText(Path.Combine(dir, "missing-url.pw.toml"), """
                name = "missing-url"
                filename = "missing-url.jar"
                [download]
                hash-format = "sha1"
                hash = "00"
                """);
            File.WriteAllText(Path.Combine(dir, "missing-download.pw.toml"), """
                name = "missing-download"
                filename = "missing-download.jar"
                """);

            var noUpdate = Packwiz.GetIndexForMod(new AbsolutePath(dir), "no-update");
            Assert.NotNull(noUpdate);
            Assert.Equal("no-update", noUpdate.Name);
            Assert.Equal("no-update.jar", noUpdate.Filename);
            Assert.Equal("https://example.invalid/no-update.jar", noUpdate.Url);
            Assert.Null(noUpdate.ProjectId); // no update provider
            Assert.True(noUpdate.IsValid);

            Assert.Null(Packwiz.GetIndexForMod(new AbsolutePath(dir), "missing-name"));
            Assert.Null(Packwiz.GetIndexForMod(new AbsolutePath(dir), "missing-url"));
            Assert.Null(Packwiz.GetIndexForMod(new AbsolutePath(dir), "missing-download"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
