// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The store records' serializer context (docs/reform/LAYERING.md section 6): the bytes the
// stores write are indented one property per line, unset (null) members stay out of the
// file while explicitly-set false/0/"" land, and payloads written by the compact wire
// context — null members included — still bind (read compatibility; the write shape is
// free).

using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Secrets;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class StoreJsonContextTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"flint-storectx-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    // ------------------------------------------------------------- the written bytes

    [Fact]
    public void Store_Records_Write_Indented_And_Unset_Members_Stay_Out_Of_The_File()
    {
        // a fresh instance.json descriptor: every domain record materializes, every scalar
        // is unset — and no version stamp yet (an unstamped payload is the pre-layering shape)
        var written = JsonSerializer.Serialize(new InstanceDescriptorFile(),
            StoreJsonContext.Default.InstanceDescriptorFile);

        // one property per line: the root members at one indent level (the "\n" anchor
        // matches the "\r\n" form too)
        Assert.Contains("\n  \"identity\": {},", written);
        Assert.Contains("\n  \"managed\": {},", written);

        // unset (null) members are absent — neither the JSON null token nor the member
        Assert.DoesNotContain("null", written);
        Assert.DoesNotContain("uuid", written);
        Assert.DoesNotContain("formatVersion", written);
        // the config domains are the settings files' members now, not the descriptor's
        Assert.DoesNotContain("\"launch\"", written);

        // the settings record carries them, one level deeper: the launch families
        var settings = JsonSerializer.Serialize(new InstanceSettingsFile(),
            StoreJsonContext.Default.InstanceSettingsFile);
        Assert.Contains("\n  \"launch\": {", settings);
        Assert.Contains("\n    \"java\": {},", settings);
    }

    [Fact]
    public void Explicit_False_Zero_And_Empty_String_Are_Written_As_Set()
    {
        // WhenWritingNull omits only true nulls: a member explicitly set to its
        // neutral value is a recorded choice and must land in the bytes
        var snapshot = new FlintConfigFile
        {
            Memory = new MemoryConfig { MinMemAlloc = 0, MaxMemAlloc = 8, LowMemWarning = false },
            Java = new JavaConfig { JavaPath = "", IgnoreJavaCompatibility = false },
        };
        var written = JsonSerializer.Serialize(snapshot, StoreJsonContext.Default.FlintConfigFile);

        Assert.Contains("\"minMemAlloc\": 0", written);
        Assert.Contains("\"lowMemWarning\": false", written);
        Assert.Contains("\"javaPath\": \"\"", written);
        Assert.Contains("\"ignoreJavaCompatibility\": false", written);
        // an unset member of a set domain stays out (Dirs carries no value here)
        Assert.DoesNotContain("iconsDir", written);

        // the resolved default shape the store persists writes the same way
        var defaults = JsonSerializer.Serialize(FlintConfigFile.Default(),
            StoreJsonContext.Default.FlintConfigFile);
        Assert.Contains("\"requestTimeout\": 60", defaults);
        Assert.Contains("\"showConsole\": false", defaults);
    }

    // ------------------------------------------------------------------- read compat

    [Fact]
    public void Old_Bytes_With_Explicit_Null_Members_Still_Bind()
    {
        // the pre-context write shape carried every unset scalar as an explicit JSON null;
        // absence and null are the same bound state, so those files load unchanged
        var descriptor = JsonSerializer.Deserialize(
            """{"identity":{"uuid":null,"name":"Kept","shortcuts":null}}""",
            StoreJsonContext.Default.InstanceDescriptorFile);

        Assert.NotNull(descriptor);
        Assert.Null(descriptor.Identity.Uuid);
        Assert.Equal("Kept", descriptor.Identity.Name);
        Assert.Null(descriptor.Identity.Shortcuts);

        var state = JsonSerializer.Deserialize(
            """{"stateVersion":1,"lastOfflinePlayerName":null}""",
            StoreJsonContext.Default.LauncherState);

        Assert.NotNull(state);
        Assert.Equal(1, state.StateVersion);
        Assert.Null(state.LastOfflinePlayerName);
    }

    [Fact]
    public void The_PreLayering_Instance_Reader_Binds_The_Legacy_File_Whole()
    {
        // the pre-layering instance.json — descriptor data and instance config in one file.
        // The legacy reader carries every member of that shape (docs/reform/LAYERING.md
        // section 8): it is the ground the instance evolution reads a pre-layering source
        // with, so a member it loses here is a member no migration can carry over.
        var legacy = JsonSerializer.Deserialize(
            """{"identity":{"uuid":"0123456789abcdef0123456789abcdef","name":"Old Shape"},"launch":{"memory":{"minMemAlloc":null,"maxMemAlloc":2048}},"managed":{"isManagedPack":true,"type":"modrinth"},"export":{"name":"Pack","profiler":"jprofiler"},"misc":{"modDownloadLoaders":null,"instanceType":"OneSix","linkedInstances":["dir-one"]}}""",
            StoreJsonContext.Default.LegacyInstanceConfigFile);

        Assert.NotNull(legacy);
        Assert.Equal("0123456789abcdef0123456789abcdef", legacy.Identity.Uuid);
        Assert.Equal("Old Shape", legacy.Identity.Name);
        Assert.Null(legacy.Launch.Memory.MinMemAlloc);
        Assert.Equal(2048, legacy.Launch.Memory.MaxMemAlloc);
        Assert.True(legacy.Managed.IsManagedPack);
        Assert.Equal("modrinth", legacy.Managed.Type);
        Assert.Equal("Pack", legacy.Export.Name);
        Assert.Equal("jprofiler", legacy.Export.Profiler);
        Assert.Null(legacy.Misc.ModDownloadLoaders);
        Assert.Equal("OneSix", legacy.Misc.InstanceType);
        Assert.Equal(["dir-one"], legacy.Misc.LinkedInstances);
    }

    [Fact]
    public void TypedJsonFile_Round_Trips_A_Store_File_Through_The_Context()
    {
        var path = new AbsolutePath(Path.Combine(_dir, "secrets.json"));
        var file = new TypedJsonFile<SecretsFile>(path, StoreJsonContext.Default.SecretsFile);
        file.Save(new SecretsFile
        {
            Secrets = new Dictionary<string, string>(StringComparer.Ordinal) { ["ProxyPass"] = "hunter2" },
        });

        // the store file on disk is indented (secrets.json is a person-edited file too);
        // the secret NAME is a dictionary key — the naming policy never touches keys
        var bytes = path.ReadAllText();
        Assert.Contains("\n  \"stateVersion\": 1,", bytes);
        Assert.Contains("\"ProxyPass\": \"hunter2\"", bytes);
        Assert.DoesNotContain("null", bytes);

        var loaded = new TypedJsonFile<SecretsFile>(path, StoreJsonContext.Default.SecretsFile)
            .LoadOrDefault(() => new SecretsFile());
        Assert.Equal("hunter2", loaded.Secrets["ProxyPass"]);
    }
}
