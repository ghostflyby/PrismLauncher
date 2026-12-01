// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.IO.Compression;
using NbtSharp;

namespace FlintLauncher.Core.Minecraft.Worlds;

/// <summary>
/// Reads and writes NBT documents using the launcher's container convention: level.dat and
/// world_gen_settings.dat are gzip-compressed while servers.dat is raw.
/// </summary>
internal static class NbtFile
{
    private const byte GzipMagic1 = 0x1F;
    private const byte GzipMagic2 = 0x8B;

    /// <summary>
    /// Deserializes a generated document type from raw or gzip-compressed data; unreadable or
    /// malformed data yields null.
    /// </summary>
    public static T? TryRead<T>(byte[] data, NbtTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            if (data.Length >= 2 && data[0] == GzipMagic1 && data[1] == GzipMagic2)
            {
                using var compressed = new MemoryStream(data, writable: false);
                using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
                return NbtSerializer.Deserialize(gzip, typeInfo);
            }

            return NbtSerializer.Deserialize(data, typeInfo);
        }
        catch (Exception e) when (e is NbtException or IOException or InvalidDataException)
        {
            return default;
        }
    }

    /// <summary>Serializes a generated document type as raw NBT (servers.dat form).</summary>
    public static byte[] WriteRaw<T>(T value, NbtTypeInfo<T> typeInfo) =>
        NbtSerializer.Serialize(value, typeInfo, rootName: "");

    /// <summary>Serializes a generated document type as gzip-compressed NBT (level.dat form).</summary>
    public static byte[] WriteGzip<T>(T value, NbtTypeInfo<T> typeInfo)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            NbtSerializer.Serialize(gzip, value, typeInfo, rootName: "");
        }

        return output.ToArray();
    }
}
