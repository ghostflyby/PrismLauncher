// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using NbtSharp;

namespace FlintLauncher.Core.Minecraft.Worlds;

/// <summary>Source-generated NBT type information for the worlds data files.</summary>
[NbtSerializable(typeof(ServersDatDocument))]
[NbtSerializable(typeof(LevelDatDocument))]
[NbtSerializable(typeof(WorldGenSettingsDocument))]
internal sealed partial class WorldsNbtContext : NbtSerializerContext;

/// <summary>Root compound of servers.dat: the "servers" list.</summary>
internal sealed class ServersDatDocument
{
    [NbtPropertyName("servers")]
    public List<ServerDocument>? Servers { get; set; }
}

/// <summary>One servers.dat entry (ServersPage.cpp struct Server).</summary>
internal sealed class ServerDocument
{
    [NbtUseConverter(typeof(TolerantStringConverter))]
    [NbtPropertyName("name")]
    public string? Name { get; set; }

    [NbtUseConverter(typeof(TolerantStringConverter))]
    [NbtPropertyName("ip")]
    public string? Address { get; set; }

    [NbtUseConverter(typeof(TolerantStringConverter))]
    [NbtPropertyName("icon")]
    public string? Icon { get; set; }

    [NbtUseConverter(typeof(TolerantSByteConverter))]
    [NbtPropertyName("acceptTextures")]
    public sbyte? AcceptsTextures { get; set; }

    [NbtExtensionData]
    public NbtCompound? Extra { get; set; }
}

/// <summary>Reads a string member, treating any other tag type as missing.</summary>
internal sealed class TolerantStringConverter : NbtConverter<string>
{
    public override string Read(ref NbtReader reader, NbtSerializerOptions options)
    {
        if (reader.TagType == NbtTagType.String)
        {
            return reader.GetString();
        }

        reader.Skip();
        return null!;
    }

    public override void Write(ref NbtWriter writer, string value, NbtSerializerOptions options) =>
        writer.WriteString(value);

    public override bool TryGetTagType(string value, NbtSerializerOptions options, out NbtTagType tagType)
    {
        tagType = NbtTagType.String;
        return true;
    }
}

/// <summary>Reads an acceptTextures byte, treating any other tag type as missing.</summary>
internal sealed class TolerantSByteConverter : NbtConverter<sbyte?>
{
    public override sbyte? Read(ref NbtReader reader, NbtSerializerOptions options)
    {
        if (reader.TagType == NbtTagType.Byte)
        {
            return reader.GetSByte();
        }

        reader.Skip();
        return null;
    }

    public override void Write(ref NbtWriter writer, sbyte? value, NbtSerializerOptions options) =>
        writer.WriteSByte(value!.Value);

    public override bool TryGetTagType(sbyte? value, NbtSerializerOptions options, out NbtTagType tagType)
    {
        tagType = NbtTagType.Byte;
        return value is not null;
    }
}

/// <summary>
/// Root compound of level.dat. The Data subtree stays a DOM compound so every field, including
/// fields the launcher does not read, survives a rewrite unchanged.
/// </summary>
internal sealed class LevelDatDocument
{
    [NbtPropertyName("Data")]
    public NbtCompound? Data { get; set; }

    [NbtExtensionData]
    public NbtCompound? Extra { get; set; }
}

/// <summary>Root compound of data/minecraft/world_gen_settings.dat.</summary>
internal sealed class WorldGenSettingsDocument
{
    [NbtPropertyName("data")]
    public NbtCompound? Data { get; set; }
}
