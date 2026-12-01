// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests for Worlds/ServersDat.cs: synthesize a servers.dat, round-trip it, edit it,
// save, and reload — mirroring the ServersPage.cpp parse/serialize logic.

using FlintLauncher.Core.Minecraft.Worlds;
using NbtSharp;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class ServersDatTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "flint-servers-" + Guid.NewGuid().ToString("N"));

    public ServersDatTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException) { }
    }

    private static List<ServerEntry> SampleServers()
    {
        return
        [
            new ServerEntry("Local Host", "127.0.0.1:25565")
            {
                Icon = [1, 2, 3, 4],
                AcceptsTextures = AcceptsTextures.Never,
            },
            new ServerEntry("Hypixel  \u597d", "mc.hypixel.net"),
        ];
    }

    private static byte[] RawServers(params ServerDocument[] servers) =>
        NbtFile.WriteRaw(
            new ServersDatDocument { Servers = new List<ServerDocument>(servers) },
            WorldsNbtContext.Default.ServersDatDocument);

    private static bool ContainsSequence(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;

    [Fact]
    public void Serialize_Parse_RoundTrip_PreservesFields()
    {
        var servers = SampleServers();

        var bytes = ServersDat.Serialize(servers);
        var parsed = ServersDat.Parse(bytes);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("Local Host", parsed[0].Name);
        Assert.Equal("127.0.0.1:25565", parsed[0].Address);
        Assert.Equal(AcceptsTextures.Never, parsed[0].AcceptsTextures);
        Assert.NotNull(parsed[0].Icon);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, parsed[0].Icon);

        Assert.Equal("Hypixel  \u597d", parsed[1].Name);
        Assert.Equal("mc.hypixel.net", parsed[1].Address);
        Assert.Equal(AcceptsTextures.Ask, parsed[1].AcceptsTextures);
        Assert.Null(parsed[1].Icon);
    }

    [Fact]
    public void Serialize_IsByteStable()
    {
        var servers = SampleServers();
        var once = ServersDat.Serialize(servers);
        var twice = ServersDat.Serialize(ServersDat.Parse(once));
        Assert.Equal(once, twice);
    }

    [Fact]
    public void Serialize_EmptyList_RoundTrips()
    {
        var bytes = ServersDat.Serialize([]);
        Assert.Empty(ServersDat.Parse(bytes));
    }

    [Fact]
    public void Serialize_MatchesMinecraftWireFormat()
    {
        byte[] expected =
        [
            0x0A, 0x00, 0x00,
            0x09, 0x00, 0x07,
            (byte)'s', (byte)'e', (byte)'r', (byte)'v', (byte)'e', (byte)'r', (byte)'s',
            0x0A, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x00, 0x04, (byte)'n', (byte)'a', (byte)'m', (byte)'e',
            0x00, 0x04, (byte)'t', (byte)'e', (byte)'s', (byte)'t',
            0x08, 0x00, 0x02, (byte)'i', (byte)'p',
            0x00, 0x09, (byte)'l', (byte)'o', (byte)'c', (byte)'a', (byte)'l', (byte)'h', (byte)'o', (byte)'s', (byte)'t',
            0x00,
            0x00,
        ];

        var bytes = ServersDat.Serialize([new ServerEntry("test", "localhost")]);
        Assert.Equal(expected, bytes);

        var parsed = Assert.Single(ServersDat.Parse(expected));
        Assert.Equal("test", parsed.Name);
        Assert.Equal("localhost", parsed.Address);
    }

    [Fact]
    public void Serialize_UsesJavaModifiedUtf8()
    {
        const string loneSurrogate = "x\ud83dy";
        var bytes = ServersDat.Serialize(
        [
            new ServerEntry("a\0b", "\U0001F30D"),
            new ServerEntry(loneSurrogate, "host"),
        ]);

        Assert.True(ContainsSequence(bytes, [0xC0, 0x80]));
        Assert.True(ContainsSequence(bytes, [0xED, 0xA0, 0xBC, 0xED, 0xBC, 0x8D]));
        Assert.True(ContainsSequence(bytes, [0xED, 0xA0, 0xBD]));

        var parsed = ServersDat.Parse(bytes);
        Assert.Equal("a\0b", parsed[0].Name);
        Assert.Equal("\U0001F30D", parsed[0].Address);
        Assert.Equal(loneSurrogate, parsed[1].Name);
    }

    [Fact]
    public void Parse_ToleratesMistypedFieldsAndPreservesUnknownMembers()
    {
        var server = new NbtCompound
        {
            ["name"] = "tex",
            ["ip"] = "host",
            ["acceptTextures"] = 1,
            ["extraKey"] = "keep",
        };
        var bytes = NbtSerializer.Serialize(new NbtRoot("", new NbtCompound
        {
            ["servers"] = new NbtList(new List<NbtCompound> { server }),
        }));

        var entry = Assert.Single(ServersDat.Parse(bytes));
        Assert.Equal("tex", entry.Name);
        Assert.Equal("host", entry.Address);
        Assert.Equal(AcceptsTextures.Ask, entry.AcceptsTextures);

        var root = Assert.IsAssignableFrom<NbtCompound>(
            NbtSerializer.Deserialize(ServersDat.Serialize([entry])).Value.Value);
        var rewritten = Assert.Single((List<NbtCompound>)((NbtList)root["servers"].Value!).Value!);
        Assert.Equal("keep", Assert.IsType<string>(rewritten["extraKey"].Value));
        Assert.False(rewritten.ContainsKey("acceptTextures"));
    }

    [Fact]
    public void Parse_ToleratesMistypedContainers()
    {
        var server = new NbtCompound
        {
            ["name"] = new NbtCompound { ["nested"] = 1 },
            ["ip"] = new NbtList(new List<string> { "a", "b" }),
            ["icon"] = new NbtList(new List<string> { "not-an-icon" }),
            ["extraKey"] = "keep",
        };
        var bytes = NbtSerializer.Serialize(new NbtRoot("", new NbtCompound
        {
            ["servers"] = new NbtList(new List<NbtCompound> { server }),
        }));

        var entry = Assert.Single(ServersDat.Parse(bytes));
        Assert.Equal("", entry.Name);
        Assert.Equal("", entry.Address);
        Assert.Null(entry.Icon);

        var root = Assert.IsAssignableFrom<NbtCompound>(
            NbtSerializer.Deserialize(ServersDat.Serialize([entry])).Value.Value);
        var rewritten = Assert.Single((List<NbtCompound>)((NbtList)root["servers"].Value!).Value!);
        Assert.Equal("keep", Assert.IsType<string>(rewritten["extraKey"].Value));
    }

    [Fact]
    public void Parse_UnknownRootMember_StillLoadsServers()
    {
        var bytes = NbtSerializer.Serialize(new NbtRoot("", new NbtCompound
        {
            ["servers"] = new NbtList(new List<NbtCompound>
            {
                new() { ["name"] = "tex", ["ip"] = "host" },
            }),
            ["futureRoot"] = 1,
        }));

        var entry = Assert.Single(ServersDat.Parse(bytes));
        Assert.Equal("tex", entry.Name);
        Assert.Equal("host", entry.Address);
    }

    [Fact]
    public void Serialize_RawNbt_NoGzipMagic()
    {
        var bytes = ServersDat.Serialize(SampleServers());
        Assert.True(bytes[0] != 0x1F || bytes[1] != 0x8B, "servers.dat is stored raw, not gzipped");
        Assert.Equal((byte)NbtTagType.Compound, bytes[0]);
    }

    [Fact]
    public void Serialize_TrimsNameAndAddress()
    {
        // Server::serialize stores m_name.trimmed()/m_address.trimmed()
        var bytes = ServersDat.Serialize([new ServerEntry("  spaced  ", "  1.2.3.4  ")]);
        var parsed = ServersDat.Parse(bytes);
        Assert.Equal("spaced", parsed[0].Name);
        Assert.Equal("1.2.3.4", parsed[0].Address);
    }

    [Fact]
    public void Serialize_OmitsOptionalFieldsWhenDefaulted()
    {
        var bytes = ServersDat.Serialize([new ServerEntry("plain", "example.com")]);
        var root = Assert.IsAssignableFrom<NbtCompound>(NbtSerializer.Deserialize(bytes).Value.Value);
        var serverTag = Assert.Single((List<NbtCompound>)((NbtList)root["servers"].Value!).Value!);
        Assert.False(serverTag.ContainsKey("icon"));
        Assert.False(serverTag.ContainsKey("acceptTextures"));
        Assert.Equal(2, serverTag.Count); // only name and ip
    }

    [Fact]
    public void Parse_AcceptsTexturesByte()
    {
        var always = Assert.Single(ServersDat.Parse(RawServers(new ServerDocument
        {
            Name = "tex",
            Address = "tex.example.com",
            AcceptsTextures = 1,
        })));
        Assert.Equal(AcceptsTextures.Always, always.AcceptsTextures);

        var never = Assert.Single(ServersDat.Parse(RawServers(new ServerDocument
        {
            Name = "tex",
            Address = "tex.example.com",
            AcceptsTextures = 0,
        })));
        Assert.Equal(AcceptsTextures.Never, never.AcceptsTextures);
    }

    [Fact]
    public void Parse_GarbageData_ReturnsEmpty()
    {
        Assert.Empty(ServersDat.Parse([1, 2, 3, 4, 5]));
        Assert.Empty(ServersDat.Parse([]));
    }

    [Fact]
    public void Parse_MissingServersTag_ReturnsEmpty()
    {
        var bytes = NbtSerializer.Serialize(new NbtRoot("", new NbtCompound { ["something"] = 3 }));
        Assert.Empty(ServersDat.Parse(bytes));
    }

    [Fact]
    public void Parse_NonCompoundList_ReturnsEmpty()
    {
        var bytes = NbtSerializer.Serialize(new NbtRoot("", new NbtCompound
        {
            ["servers"] = new NbtList(new List<string> { "not a compound" }),
        }));

        Assert.Empty(ServersDat.Parse(bytes));
    }

    [Fact]
    public void Save_Load_RoundTrip_ThenEdit()
    {
        var path = new AbsolutePath(Path.Combine(_tempDir, "servers.dat"));
        ServersDat.Save(path, SampleServers());
        Assert.True(path.ExistsFile());

        var loaded = ServersDat.Load(path);
        Assert.Equal(2, loaded.Count);

        // edit: flip the first server's texture preference and reload
        loaded[0].AcceptsTextures = AcceptsTextures.Always;
        loaded.Add(new ServerEntry("New Server", "new.example.com:25565"));
        ServersDat.Save(path, loaded);

        var reloaded = ServersDat.Load(path);
        Assert.Equal(3, reloaded.Count);
        Assert.Equal(AcceptsTextures.Always, reloaded[0].AcceptsTextures);
        Assert.Equal("New Server", reloaded[2].Name);
    }

    [Fact]
    public void Load_MissingFile_ReturnsEmpty()
    {
        Assert.Empty(ServersDat.Load(new AbsolutePath(Path.Combine(_tempDir, "does-not-exist.dat"))));
    }
}
