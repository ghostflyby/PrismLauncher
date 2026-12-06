// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests for the instance.json descriptor store: the format version stamp (docs/reform/
// LAYERING.md section 8) and the stamp-on-first-write boundary — a store constructed over
// a missing instance.json stamps the file its first write creates (a fresh instance's
// descriptor, a staging conversion's), and a store over an existing file never stamps
// implicitly, so an ordinary identity write cannot mislabel a pre-layering directory as
// migrated. Only the instance evolution stamps an existing descriptor — its closing write
// sets the version through Update, of which StampCurrentVersion is the explicit form. A
// write over a pre-layering file preserves its source beside it
// (instance.json.pre-layering): the slim record binds none of the pre-layering members,
// and they must survive until the evolution carries them over.

using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class InstanceDescriptorStoreTests : IDisposable
{
    private readonly AbsolutePath _root =
        new(Path.Combine(Path.GetTempPath(), $"flint-instdesc-{Guid.NewGuid():N}"));

    public InstanceDescriptorStoreTests() => _root.CreateDirectory();

    public void Dispose()
    {
        try
        {
            _root.DeleteDirectoryRecursively();
        }
        catch (DirectoryNotFoundException) { }
    }

    private InstanceDescriptorStore NewStore() =>
        // the fixture's synchronous gateway: the file is read when the store is returned
        InstanceDescriptorStore.CreateAsync(_root,
            new InstanceEnvironment(null, TestValidation.Validation, NullLoggerFactory.Instance))
            .GetAwaiter().GetResult();

    private static InstanceDescriptorFile FileOf(AbsolutePath path) =>
        JsonSerializer.Deserialize(path.ReadAllText(), StoreJsonContext.Default.InstanceDescriptorFile)
        ?? throw new InvalidOperationException($"'{path.Value}' did not parse");

    // ------------------------------------------------------------- the format version stamp

    [Fact]
    public async Task A_Fresh_Store_Stamps_The_Current_Version_On_Its_First_Write()
    {
        var store = NewStore();
        Assert.Null(store.Current.FormatVersion);

        // the first write of a fresh instance's identity creates instance.json — at the
        // current descriptor version, with no further ceremony at the call site
        await store.UpdateAsync(current => current with
        {
            Identity = current.Identity with { Uuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Name = "Fresh" },
        });

        var written = FileOf(store.FilePath);
        Assert.Equal(InstanceDescriptorFile.CurrentVersion, written.FormatVersion);
        Assert.Equal("Fresh", written.Identity.Name);
        Assert.Equal(InstanceDescriptorFile.CurrentVersion, store.Current.FormatVersion);

        // the stamp is spent: a later write keeps the file at its version without re-stamping
        await store.UpdateAsync(current => current with { Identity = current.Identity with { Notes = "again" } });
        Assert.Equal(InstanceDescriptorFile.CurrentVersion, FileOf(store.FilePath).FormatVersion);
    }

    [Fact]
    public async Task A_Store_Over_An_Existing_File_Never_Stamps_On_An_Ordinary_Write()
    {
        // a pre-layering descriptor: identity data, config members beside it, no version
        await (_root / "instance.json").WriteAllTextAsync(
            """{"identity":{"name":"Old"},"launch":{"memory":{"maxMemAlloc":2048}},"misc":{"instanceType":"OneSix"}}""");

        var store = NewStore();
        Assert.Null(store.Current.FormatVersion);

        // the identity writes of daily use (rename, icon, uuid regeneration) must not mark
        // the directory as migrated — the config members are not carried over yet, and a
        // stamped file would tell the instance evolution there is nothing left to read
        await store.UpdateAsync(current => current with { Identity = current.Identity with { Name = "Renamed" } });

        var written = FileOf(store.FilePath);
        Assert.Null(written.FormatVersion);
        Assert.Equal("Renamed", written.Identity.Name);
    }

    [Fact]
    public async Task An_Ordinary_Write_Over_A_PreLayering_File_Preserves_The_Source_Beside_It()
    {
        // the slim record binds none of the pre-layering members, so the rewrite of an
        // identity write would destroy the instance config and the misc data the instance
        // evolution has to migrate — the source survives beside the file instead
        // (docs/reform/LAYERING.md section 8: a pass reads the pre-layering instance.json
        // as the descriptor data and the instance config of section 3)
        const string source = """{"identity":{"name":"Old"},"launch":{"memory":{"maxMemAlloc":2048}},"misc":{"instanceType":"OneSix","linkedInstances":["dir-one"]}}""";
        await (_root / "instance.json").WriteAllTextAsync(source);

        var store = NewStore();
        await store.UpdateAsync(current => current with { Identity = current.Identity with { Name = "Renamed" } });

        // the live file is the slim shape now, and the source sits beside it whole
        var evidencePath = _root / "instance.json.pre-layering";
        Assert.True(evidencePath.ExistsFile());
        Assert.Equal(source, await evidencePath.ReadAllTextAsync());
        Assert.Equal("Renamed", FileOf(store.FilePath).Identity.Name);
    }

    // an existing descriptor whose bytes cannot be read is not "missing": replacing it would
    // destroy the pre-layering config without the evidence copy, and the format stamp would
    // close the directory as already migrated
    [Fact]
    public async Task An_Unreadable_Descriptor_Is_Not_Replaced_Without_Its_Evidence()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // posix chmod-based negative case
        }

        const string source = """{"identity":{"name":"Old"},"misc":{"instanceType":"OneSix"}}""";
        var filePath = _root / "instance.json";
        await filePath.WriteAllTextAsync(source);
        var store = NewStore();

        var mode = File.GetUnixFileMode(filePath.Value);
        File.SetUnixFileMode(filePath.Value, UnixFileMode.None);
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                store.UpdateAsync(current => current with { Identity = current.Identity with { Name = "Renamed" } }));
        }
        finally
        {
            File.SetUnixFileMode(filePath.Value, mode);
        }

        // the source survived and no evidence copy was needed (nothing was written)
        Assert.Equal(source, await filePath.ReadAllTextAsync());
        Assert.False((_root / "instance.json.pre-layering").ExistsFile());
    }

    [Fact]
    public async Task The_PreLayering_Source_Copy_Is_Taken_Once_And_Never_Degraded()
    {
        // the first copy holds the full pre-layering shape; the writes after it see the
        // slim shape and must not replace the fuller evidence with itself
        const string source = """{"identity":{"name":"Old"},"launch":{"memory":{"maxMemAlloc":2048}},"misc":{"instanceType":"OneSix"}}""";
        await (_root / "instance.json").WriteAllTextAsync(source);

        var store = NewStore();
        await store.UpdateAsync(current => current with { Identity = current.Identity with { Name = "Renamed" } });
        await store.UpdateAsync(current => current with { Identity = current.Identity with { Notes = "again" } });

        // a store constructed over the already-rewritten file writes without touching it
        var reloaded = NewStore();
        await reloaded.UpdateAsync(current => current with { Identity = current.Identity with { IconKey = "new-icon" } });

        Assert.Equal(source, await (_root / "instance.json.pre-layering").ReadAllTextAsync());
    }

    [Fact]
    public async Task A_Fresh_Or_Versioned_Descriptor_Takes_No_Source_Copy()
    {
        // a store whose first write creates the file has no source to preserve
        await NewStore().UpdateAsync(current => current with { Identity = current.Identity with { Name = "Fresh" } });
        Assert.False((_root / "instance.json.pre-layering").ExistsFile());

        // neither has a file at the current shape: every member it carries is bound
        await (_root / "instance.json").WriteAllTextAsync("""{"formatVersion":1,"identity":{"name":"Current"}}""");
        await NewStore().UpdateAsync(current => current with { Identity = current.Identity with { Notes = "kept" } });
        Assert.False((_root / "instance.json.pre-layering").ExistsFile());
    }

    [Fact]
    public async Task StampCurrentVersion_Stamps_A_PreLayering_Descriptor_And_Keeps_Its_Data()
    {
        const string source = """{"identity":{"name":"Old"},"misc":{"instanceType":"OneSix"}}""";
        await (_root / "instance.json").WriteAllTextAsync(source);

        var store = NewStore();
        await store.StampCurrentVersionAsync();

        var written = FileOf(store.FilePath);
        Assert.Equal(InstanceDescriptorFile.CurrentVersion, written.FormatVersion);
        Assert.Equal("Old", written.Identity.Name);
        // the explicit stamp rides the same rewrite: the pre-layering source survives it
        Assert.True((_root / "instance.json.pre-layering").ExistsFile());
        Assert.Equal(source, await (_root / "instance.json.pre-layering").ReadAllTextAsync());
    }

    // ------------------------------------------------------- the pre-layering read posture

    [Fact]
    public async Task A_PreLayering_Config_Payload_Loads_Unread_And_Silent()
    {
        // the slim descriptor reads its own members only; the config members of a
        // pre-layering file are simply not its members, and they bind no rule at the load
        var sink = new TestLogSink();
        var factory = LoggerFactory.Create(builder => builder.AddProvider(sink));
        await (_root / "instance.json").WriteAllTextAsync("""{"launch":{"memory":{"minMemAlloc":4}}}""");
        try
        {
            var store = await InstanceDescriptorStore.CreateAsync(_root,
                new InstanceEnvironment(null, TestValidation.Validation, factory));

            Assert.Null(store.Current.FormatVersion);
            Assert.DoesNotContain(sink.Entries,
                entry => entry.Category == typeof(InstanceDescriptorStore).FullName!);
        }
        finally
        {
            factory.Dispose();
        }
    }
}
