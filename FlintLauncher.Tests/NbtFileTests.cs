// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests for the raw/gzip container handling around NbtSharp.

using FlintLauncher.Core.Minecraft.Worlds;
using NbtSharp;
using Xunit;

namespace FlintLauncher.Tests;

public class NbtFileTests
{
    [Fact]
    public void WriteRaw_WritesNamedRootWithoutGzip()
    {
        var document = new ServersDatDocument
        {
            Servers = [new ServerDocument { Name = "value", Address = "host" }],
        };

        var bytes = NbtFile.WriteRaw(document, WorldsNbtContext.Default.ServersDatDocument);

        Assert.Equal((byte)NbtTagType.Compound, bytes[0]);
        var root = NbtSerializer.Deserialize(bytes);
        Assert.Equal("", root.Name);

        var read = NbtFile.TryRead(bytes, WorldsNbtContext.Default.ServersDatDocument);
        Assert.NotNull(read);
        Assert.Equal("value", Assert.Single(read.Servers!).Name);
    }

    [Fact]
    public void WriteGzip_StartsWithGzipMagic_AndRoundTrips()
    {
        var document = new ServersDatDocument
        {
            Servers =
            [
                new ServerDocument
                {
                    Name = "héllo",
                    Address = "host",
                    AcceptsTextures = 1,
                },
            ],
        };

        var bytes = NbtFile.WriteGzip(document, WorldsNbtContext.Default.ServersDatDocument);

        Assert.Equal(0x1F, bytes[0]);
        Assert.Equal(0x8B, bytes[1]);

        var read = NbtFile.TryRead(bytes, WorldsNbtContext.Default.ServersDatDocument);
        Assert.NotNull(read);
        var server = Assert.Single(read.Servers!);
        Assert.Equal("héllo", server.Name);
        Assert.Equal((sbyte?)1, server.AcceptsTextures);
    }

    [Fact]
    public void TryRead_AcceptsRawAndGzip()
    {
        var document = new ServersDatDocument
        {
            Servers = [new ServerDocument { Name = "value", Address = "host" }],
        };
        var raw = NbtFile.WriteRaw(document, WorldsNbtContext.Default.ServersDatDocument);
        var gzip = NbtFile.WriteGzip(document, WorldsNbtContext.Default.ServersDatDocument);

        Assert.NotNull(NbtFile.TryRead(raw, WorldsNbtContext.Default.ServersDatDocument));
        Assert.NotNull(NbtFile.TryRead(gzip, WorldsNbtContext.Default.ServersDatDocument));
    }

    [Fact]
    public void TryRead_MalformedData_ReturnsNull()
    {
        Assert.Null(NbtFile.TryRead([], WorldsNbtContext.Default.ServersDatDocument));
        Assert.Null(NbtFile.TryRead([1, 2, 3, 4], WorldsNbtContext.Default.ServersDatDocument));

        var gzip = NbtFile.WriteGzip(
            new ServersDatDocument(),
            WorldsNbtContext.Default.ServersDatDocument);
        Assert.Null(NbtFile.TryRead(
            gzip[..5],
            WorldsNbtContext.Default.ServersDatDocument));
    }

    [Fact]
    public void TryRead_CorruptGzip_ReturnsNull()
    {
        byte[] corrupt = [0x1F, 0x8B, 0x08, 0, 0, 0, 0, 0, 0, 0xFF, 0x07];
        Assert.Null(NbtFile.TryRead(corrupt, WorldsNbtContext.Default.ServersDatDocument));
    }

    [Fact]
    public void TryRead_ExcessiveNesting_ReturnsNull()
    {
        const int depth = 600;
        var bytes = new List<byte> { 0x0A, 0x00, 0x00, 0x0A, 0x00, 0x04 };
        bytes.AddRange("Data"u8.ToArray());
        for (var i = 0; i < depth; i++)
        {
            bytes.AddRange(new byte[] { 0x0A, 0x00, 0x01, (byte)'a' });
        }

        bytes.AddRange(new byte[depth + 2]);
        Assert.Null(NbtFile.TryRead(bytes.ToArray(), WorldsNbtContext.Default.LevelDatDocument));
    }

    [Fact]
    public void TryRead_InvalidArrayLength_ReturnsNull()
    {
        byte[] huge =
        [
            0x0A, 0x00, 0x00,
            0x0A, 0x00, 0x04, (byte)'D', (byte)'a', (byte)'t', (byte)'a',
            0x07, 0x00, 0x01, (byte)'b',
            0x7F, 0xFF, 0xFF, 0xFF,
            0x00,
            0x00,
        ];
        Assert.Null(NbtFile.TryRead(huge, WorldsNbtContext.Default.LevelDatDocument));

        byte[] negative =
        [
            0x0A, 0x00, 0x00,
            0x0A, 0x00, 0x04, (byte)'D', (byte)'a', (byte)'t', (byte)'a',
            0x07, 0x00, 0x01, (byte)'b',
            0xFF, 0xFF, 0xFF, 0xFF,
            0x00,
            0x00,
        ];
        Assert.Null(NbtFile.TryRead(negative, WorldsNbtContext.Default.LevelDatDocument));
    }

    [Fact]
    public void TryRead_NonCompoundRoot_ReturnsNull()
    {
        var bytes = NbtSerializer.Serialize(new NbtRoot("", 5));
        Assert.Null(NbtFile.TryRead(bytes, WorldsNbtContext.Default.ServersDatDocument));
    }
}
