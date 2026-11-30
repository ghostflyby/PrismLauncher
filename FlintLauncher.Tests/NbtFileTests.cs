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
    public void TryRead_NonCompoundRoot_ReturnsNull()
    {
        var bytes = NbtSerializer.Serialize(new NbtRoot("", 5));
        Assert.Null(NbtFile.TryRead(bytes, WorldsNbtContext.Default.ServersDatDocument));
    }
}
