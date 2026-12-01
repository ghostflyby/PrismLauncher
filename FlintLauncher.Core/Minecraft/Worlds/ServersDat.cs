// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2022 Jamie Mansfield <jmansfield@cadixdev.org>
// SPDX-FileCopyrightText: 2022 Sefa Eyeoglu <contact@scrumplex.net>
// SPDX-FileCopyrightText: 2023 TheKodeToad <TheKodeToad@proton.me>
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
// Port of the servers.dat NBT logic from launcher/ui/pages/instance/ServersPage.cpp
// (struct Server + parseServersDat/serializeServerDat + ServersModel::load/save_internal).
// The Qt page/model itself (ServersModel, the FS watcher, the save timer, the ping
// integration) is intentionally NOT ported — this is the clean data layer.
//
// Deviations:
//  - The C++ Server ctor indexes server["ip"]/server["name"] directly, which throws
//    (uncaught) when tags are missing; the port tolerates missing tags with "" defaults.
//  - ServersModel::load() called serversDat->at("servers").as<tag_list>() without error
//    handling; the port returns an empty list when the tag is missing or mistyped.
//  - server["icon"] truthiness (a null/empty value check) maps to "tag present and
//    non-empty"; invalid base64 yields no icon instead of partial bytes.

using FlintLauncher.Core.IO;
using NbtSharp;
using TruePath;

namespace FlintLauncher.Core.Minecraft.Worlds;

/// <summary>Port of Server::AcceptsTextures.</summary>
public enum AcceptsTextures
{
    Ask = 0,
    Always = 1,
    Never = 2,
}

/// <summary>One entry of the Minecraft multiplayer server list (ServersPage.cpp struct Server).</summary>
public sealed class ServerEntry
{
    /// <summary>Default like Server() with QObject::tr("Minecraft Server") (no i18n here).</summary>
    public string Name { get; set; } = "Minecraft Server";

    /// <summary>"host:port" address (Server::m_address); null when the file carried none.</summary>
    public string? Address { get; set; }

    public AcceptsTextures AcceptsTextures { get; set; } = AcceptsTextures.Ask;

    /// <summary>Decoded server icon bytes (Server::m_icon); null when absent.</summary>
    public byte[]? Icon { get; init; }

    /// <summary>Unknown servers.dat members, kept so a load-modify-save round-trip does not drop them.</summary>
    internal NbtCompound? Extra { get; init; }

    public ServerEntry() { }

    public ServerEntry(string name, string address)
    {
        Name = name;
        Address = address;
    }

    /// <summary>Port of Server(nbt::tag_compound& server).</summary>
    internal ServerEntry(ServerDocument server)
    {
        Address = server.Address ?? "";
        Name = server.Name ?? "";
        Extra = server.Extra;
        if (!string.IsNullOrEmpty(server.Icon))
        {
            try
            {
                Icon = Convert.FromBase64String(server.Icon);
            }
            catch (FormatException)
            {
                Icon = null;
            }
        }

        if (server.AcceptsTextures is { } acceptTextures)
        {
            AcceptsTextures = acceptTextures != 0 ? AcceptsTextures.Always : AcceptsTextures.Never;
        }
    }

    /// <summary>Port of Server::serialize(nbt::tag_compound& server).</summary>
    internal ServerDocument ToDocument()
    {
        sbyte? acceptTextures = null;
        if (AcceptsTextures != AcceptsTextures.Ask)
        {
            acceptTextures = AcceptsTextures == AcceptsTextures.Always ? (sbyte)1 : (sbyte)0;
        }

        return new ServerDocument
        {
            Name = Name.Trim(),
            Address = Address?.Trim() ?? "",
            Icon = Icon is { Length: > 0 } ? Convert.ToBase64String(Icon) : null,
            AcceptsTextures = acceptTextures,
            Extra = Extra,
        };
    }
}

/// <summary>
/// Load/save of the raw-NBT servers.dat file ("servers" list of compound tags).
/// Corresponds to parseServersDat/serializeServerDat and ServersModel::load/save_internal.
/// </summary>
public static class ServersDat
{
    /// <summary>
    /// Port of ServersModel::load + parseServersDat: reads &lt;instance&gt;/servers.dat.
    /// A missing or unreadable file, or unparseable contents, yields an empty list.
    /// </summary>
    public static List<ServerEntry> Load(AbsolutePath path)
    {
        try
        {
            return Parse(File.ReadAllBytes(path.Value));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Parses servers.dat contents through the shared raw/gzip container reader.</summary>
    public static List<ServerEntry> Parse(byte[] data)
    {
        var document = NbtFile.TryRead(data, WorldsNbtContext.Default.ServersDatDocument);
        if (document?.Servers is not { } servers)
        {
            return [];
        }

        var entries = new List<ServerEntry>(servers.Count);
        foreach (var server in servers)
        {
            entries.Add(new ServerEntry(server));
        }

        return entries;
    }

    /// <summary>
    /// Port of ServersModel::save_internal + serializeServerDat: builds the compound and
    /// writes it as raw NBT (atomically, like FS::write/QSaveFile).
    /// </summary>
    public static void Save(AbsolutePath path, IReadOnlyList<ServerEntry> servers)
    {
        FileOps.EnsureFilePathExists(new AbsolutePath(path));
        FileOps.Write(new AbsolutePath(path), Serialize(servers));
    }

    /// <summary>Serializes servers to the servers.dat NBT structure (raw bytes).</summary>
    public static byte[] Serialize(IReadOnlyList<ServerEntry> servers)
    {
        var document = new ServersDatDocument { Servers = new List<ServerDocument>(servers.Count) };
        foreach (var server in servers)
        {
            document.Servers.Add(server.ToDocument());
        }

        return NbtFile.WriteRaw(document, WorldsNbtContext.Default.ServersDatDocument);
    }
}
