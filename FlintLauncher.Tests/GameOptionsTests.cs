// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Minecraft.GameOptions;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class GameOptionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"flint-gameoptions-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private AbsolutePath OptionsPath(string content)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "options.txt");
        File.WriteAllText(path, content);
        return new AbsolutePath(path);
    }

    /// <summary>The options over <paramref name="path"/>, read.</summary>
    private static Task<GameOptions> LoadAsync(AbsolutePath path) => GameOptions.CreateAsync(path);

    // ---------------------------------------------------------------- load

    [Fact]
    public async Task Load_Parses_Key_Value_Lines()
    {
        var path = OptionsPath("version:3583\nlang:en_us\nfov:0.0\nmusic:0.53212\n");
        var options = await LoadAsync(path);

        Assert.True(options.IsLoaded);
        Assert.Equal(3583, options.Version);
        Assert.Equal(3, options.Count);
        Assert.Equal("lang", options.Contents[0].Key);
        Assert.Equal("en_us", options.Contents[0].Value);
        Assert.Equal("fov", options.Contents[1].Key);
        Assert.Equal("0.0", options.Contents[1].Value);
        Assert.Equal("music", options.Contents[2].Key);
        Assert.Equal("0.53212", options.Contents[2].Value);
    }

    // values are everything after the FIRST ':', taken verbatim (no trimming/escaping)
    [Fact]
    public async Task Load_Values_May_Contain_Colons_And_Are_Not_Trimmed()
    {
        var path = OptionsPath("key with:colon:value\nspaces:  padded value  \n");
        var options = await LoadAsync(path);

        Assert.Equal("key with", options.Contents[0].Key);
        Assert.Equal("colon:value", options.Contents[0].Value);
        Assert.Equal("spaces", options.Contents[1].Key);
        Assert.Equal("  padded value  ", options.Contents[1].Value);
    }

    [Fact]
    public async Task Load_Skips_Lines_Without_A_Colon()
    {
        var path = OptionsPath("\nno colon here\nvalid:1\n");
        var options = await LoadAsync(path);

        Assert.Single(options.Contents);
        Assert.Equal("valid", options.Contents[0].Key);
    }

    // QFile::readLine() chops only the '\n'; a '\r' survives inside the value.
    [Fact]
    public async Task Load_Keeps_Carriage_Returns_In_Values()
    {
        var path = OptionsPath("lang:en_us\r\nmusic:1.0\r\n");
        var options = await LoadAsync(path);

        Assert.Equal("en_us\r", options.Contents[0].Value);
        Assert.Equal("1.0\r", options.Contents[1].Value);
    }

    [Fact]
    public async Task Version_Line_Is_Not_An_Item_And_Parses_Like_QString_ToInt()
    {
        var path = OptionsPath("version:1234\nversioned:keep\n");
        var options = await LoadAsync(path);

        // only the exact "version" key is pulled out
        Assert.Equal(1234, options.Version);
        Assert.DoesNotContain(options.Contents, i => i.Key == "version");
        Assert.Equal("keep", Assert.Single(options.Contents, i => i.Key == "versioned").Value);

        // a non-numeric version parses to 0 (QString::toInt failure), like the C++
        var bad = await LoadAsync(OptionsPath("version:notanumber\na:b\n"));
        Assert.Equal(0, bad.Version);
        Assert.DoesNotContain(bad.Contents, i => i.Key == "version");

        // leading whitespace + sign are accepted; trailing whitespace is not
        Assert.Equal(-5, (await LoadAsync(OptionsPath("version: -5\n"))).Version);
        Assert.Equal(0, (await LoadAsync(OptionsPath("version:5 \n"))).Version);
    }

    [Fact]
    public async Task Missing_File_Is_Not_Loaded()
    {
        var options = await LoadAsync(new AbsolutePath(Path.Combine(_dir, "missing", "options.txt")));
        Assert.False(options.IsLoaded);
        Assert.Empty(options.Contents);
        Assert.Equal(0, options.Version);
    }

    // ---------------------------------------------------------------- update / round-trip

    [Fact]
    public async Task Update_Rewrites_The_File_In_The_Cpp_Layout()
    {
        var path = OptionsPath("version:3583\nlang:en_us\nmusic:0.53212\n");
        var options = await LoadAsync(path);

        await options.UpdateAsync(items => GameOptions.With(items, "lang", "de_de"));

        // the "version:" line comes FIRST (when non-zero), then every item as key:value\n
        Assert.Equal("version:3583\nlang:de_de\nmusic:0.53212\n", await path.ReadAllTextAsync());
    }

    [Fact]
    public async Task Update_Omits_The_Version_Line_When_Zero()
    {
        var path = OptionsPath("a:1\n");
        var options = await LoadAsync(path);

        await options.UpdateAsync(items => GameOptions.With(items, "a", "2"));
        Assert.Equal("a:2\n", await path.ReadAllTextAsync());
    }

    [Fact]
    public async Task RoundTrip_Preserves_Values_With_Colons()
    {
        var path = OptionsPath("resourcePacks:[\"vanilla\",\"weird:name\"]\n");
        var options = await LoadAsync(path);
        Assert.Equal("[\"vanilla\",\"weird:name\"]", options.Contents[0].Value);

        // a key cannot carry a ':' — it ends at the first one — so only the value round-trips
        // one
        await options.UpdateAsync(items => GameOptions.With(items, "server", "tcp://host:25565"));

        var reloaded = await LoadAsync(path);
        Assert.Equal(options.Contents, reloaded.Contents);
    }

    [Fact]
    public async Task Update_Creates_A_Missing_File()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "new", "options.txt");
        var options = await LoadAsync(new AbsolutePath(path));
        Assert.False(options.IsLoaded);

        await options.UpdateAsync(items => GameOptions.With(items, "a", "1"));
        Assert.Equal("a:1\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Update_Leaves_The_File_Alone_When_Nothing_Changes()
    {
        var original = "version:3465\nsneakToggle:true\nlang:de_de\n";
        var path = OptionsPath(original);
        var options = await LoadAsync(path);

        await options.UpdateAsync(items => items);
        Assert.Equal(original, await path.ReadAllTextAsync());
    }

    // an edit made outside since the last read is part of what the function maps
    [Fact]
    public async Task Update_Maps_What_The_File_Carries_Now()
    {
        var path = OptionsPath("a:1\n");
        var options = await LoadAsync(path);
        await path.WriteAllTextAsync("a:1\nb:2\n");

        await options.UpdateAsync(items => GameOptions.With(items, "a", "9"));

        Assert.Equal("a:9\nb:2\n", await path.ReadAllTextAsync());
    }

    // ---------------------------------------------------------------- item helpers

    [Fact]
    public async Task With_Replaces_In_Place_And_Appends()
    {
        var path = OptionsPath("lang:en_us\n");
        var options = await LoadAsync(path);

        await options.UpdateAsync(items => GameOptions.With(GameOptions.With(items, "lang", "de_de"), "fov", "0.75"));

        var lang = options.Find("lang");
        Assert.NotNull(lang);
        Assert.Equal("de_de", lang.Value);
        Assert.Equal(2, options.Count);
        Assert.Equal("lang:de_de\nfov:0.75\n", await path.ReadAllTextAsync());
    }

    [Fact]
    public async Task Update_Drops_Every_Item_Of_A_Key()
    {
        var path = OptionsPath("lang:en_us\nlang:fr_fr\nmusic:1.0\n");
        var options = await LoadAsync(path);

        await options.UpdateAsync(items => items.Where(item => item.Key != "lang").ToArray());
        await options.UpdateAsync(items => items.Where(item => item.Key != "lang").ToArray());

        Assert.Single(options.Contents);
        Assert.Equal("music:1.0\n", await path.ReadAllTextAsync());
    }

    [Fact]
    public async Task Reload_ReReads_The_File()
    {
        var path = OptionsPath("a:1\n");
        var options = await LoadAsync(path);
        await path.WriteAllTextAsync("version:9\nb:2\n");
        Assert.True(await options.ReloadAsync());
        Assert.Equal(9, options.Version);
        Assert.Equal("b", Assert.Single(options.Contents).Key);
    }

    [Fact]
    public async Task Find_Returns_Null_For_Unknown_Keys()
    {
        var options = await LoadAsync(OptionsPath("a:1\n"));
        Assert.Null(options.Find("zzz"));
        Assert.NotNull(options.Find("a"));
    }
}
