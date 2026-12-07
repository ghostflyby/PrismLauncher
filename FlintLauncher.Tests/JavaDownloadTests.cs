// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FlintLauncher.Core.Java.Download;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using TruePath;
using Xunit;

namespace FlintLauncher.Tests;

public class JavaDownloadTests : IDisposable
{
    private const int Mode0755 = 0b111101101; // 0o755
    private const int Mode0644 = 0b110100100; // 0o644

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"flint-java-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private string TempPath(string name) => Path.Combine(_dir, name);

    private static string Sha1(byte[] data) => Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();

    // ------------------------------------------------------------------ archive (zip)

    [Fact]
    public async Task ArchiveDownloadTask_ExtractsZip_StrippingTopLevelFolder()
    {
        Directory.CreateDirectory(_dir);
        var zipPath = TempPath("jdk.zip");
        // synthetic "jdk" zip built with System.IO.Compression; the tree mirrors a macOS
        // JDK archive whose every path sits under one top-level folder
        var sourceDir = TempPath("jdk-src/jdk-17.0.9");
        Directory.CreateDirectory(Path.Combine(sourceDir, "Contents/Home/bin"));
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "Contents/Home/bin/java"), "java-binary");
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "release"), "JAVA_VERSION=\"17.0.9\"");
        await ZipFile.CreateFromDirectoryAsync(TempPath("jdk-src"), zipPath, CompressionLevel.Optimal,
            includeBaseDirectory: false);

        var zipBytes = await File.ReadAllBytesAsync(zipPath);
        await using var app = await TestStubBuilderExtensions.StartStubAppAsync(e => e.MapGet("/jdk-17.0.9.zip", () => Results.Bytes(zipBytes)));
        using var client = app.GetTestClient();

        var finalPath = TempPath("install-zip");
        var task = ArchiveDownloadTask.DownloadAsync(new Uri($"{TestStubBuilderExtensions.DefaultBaseUrl}/jdk-17.0.9.zip"), new AbsolutePath(finalPath),
            client, CancellationToken.None);
        await task;
        Assert.Equal("java-binary", await File.ReadAllTextAsync(Path.Combine(finalPath, "Contents/Home/bin/java")));
        Assert.Equal("JAVA_VERSION=\"17.0.9\"", await File.ReadAllTextAsync(Path.Combine(finalPath, "release")));
    }

    [Fact]
    public async Task ArchiveDownloadTask_FailsOnChecksumMismatch()
    {
        Directory.CreateDirectory(_dir);
        var body = "not-a-jdk-at-all"u8.ToArray();
        await using var app = await TestStubBuilderExtensions.StartStubAppAsync(e => e.MapGet("/jdk.zip", () => Results.Bytes(body)));
        using var client = app.GetTestClient();

        var finalPath = TempPath("install-bad-sha");
        var task = ArchiveDownloadTask.DownloadAsync(new Uri($"{TestStubBuilderExtensions.DefaultBaseUrl}/jdk.zip"), new AbsolutePath(finalPath),
            client, CancellationToken.None, checksumType: "sha1", checksumHash: new string('0', 40));
        await Assert.ThrowsAnyAsync<Exception>(() => task);
        Assert.Empty(Directory.Exists(finalPath) ? Directory.GetFileSystemEntries(finalPath) : []);
    }

    // -------------------------------------------------------------- archive (tar.gz)

    [Fact]
    public async Task ArchiveDownloadTask_ExtractsTarGz_PreservingLayoutAndExecBits()
    {
        Directory.CreateDirectory(_dir);
        var tarGz = BuildTarGz(
            ("jdk-17.0.9/", null, '5', Mode0755, ""),
            ("jdk-17.0.9/Contents/Home/bin/java", "java-binary-bytes"u8.ToArray(), '0', Mode0755, ""),
            ("jdk-17.0.9/Contents/Home/release", "JAVA_VERSION=\"17.0.9\""u8.ToArray(), '0', Mode0644, ""),
            ("jdk-17.0.9/Contents/Home/lib/", null, '5', Mode0755, ""),
            ("jdk-17.0.9/Contents/Home/bin/javac", null, '2', Mode0755, "java"));

        await using var app = await TestStubBuilderExtensions.StartStubAppAsync(e => e.MapGet("/jdk-17.0.9.tar.gz", () => Results.Bytes(tarGz)));
        using var client = app.GetTestClient();

        var finalPath = TempPath("install-tgz");
        var task = ArchiveDownloadTask.DownloadAsync(new Uri($"{TestStubBuilderExtensions.DefaultBaseUrl}/jdk-17.0.9.tar.gz"), new AbsolutePath(finalPath),
            client, CancellationToken.None);
        await task;
        Assert.Equal("java-binary-bytes", await File.ReadAllTextAsync(Path.Combine(finalPath, "Contents/Home/bin/java")));
        Assert.Equal("JAVA_VERSION=\"17.0.9\"", await File.ReadAllTextAsync(Path.Combine(finalPath, "Contents/Home/release")));
        Assert.True(Directory.Exists(Path.Combine(finalPath, "Contents/Home/lib")));
        // exec bit from the tar mode
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(Path.Combine(finalPath, "Contents/Home/bin/java"));
            Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
            var nonExec = File.GetUnixFileMode(Path.Combine(finalPath, "Contents/Home/release"));
            Assert.False(nonExec.HasFlag(UnixFileMode.UserExecute));
            // the symlink entry became a symlink pointing at the raw target
            var link = new FileInfo(Path.Combine(finalPath, "Contents/Home/bin/javac"));
            Assert.True(link.LinkTarget is not null, "javac must be a symlink");
            Assert.Equal("java", link.LinkTarget);
        }
    }

    [Fact]
    public async Task ArchiveDownloadTask_RefusesTarEntriesEscapingTarget()
    {
        Directory.CreateDirectory(_dir);
        var tarGz = BuildTarGz(("../../escaped.txt", "pwned"u8.ToArray(), '0', Mode0644, ""));

        await using var app = await TestStubBuilderExtensions.StartStubAppAsync(e => e.MapGet("/slip.tar.gz", () => Results.Bytes(tarGz)));
        using var client = app.GetTestClient();

        var finalPath = TempPath("slip-out");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ArchiveDownloadTask.DownloadAsync(new Uri($"{TestStubBuilderExtensions.DefaultBaseUrl}/slip.tar.gz"),
                new AbsolutePath(finalPath), client, CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(_dir, "escaped.txt")));
        Assert.Empty(Directory.Exists(finalPath) ? Directory.GetFileSystemEntries(finalPath) : []);
    }

    // ----------------------------------------------------------------- manifest

    [Fact]
    public async Task ManifestDownloadTask_InstallsFilesLinksAndDirectories()
    {
        Directory.CreateDirectory(_dir);
        var javaBytes = "#!/bin/sh\necho java"u8.ToArray();
        var releaseBytes = "release-info"u8.ToArray();
        var manifestJson = $$"""
                             {
                               "files": {
                                 "bin/": {"type": "directory"},
                                 "bin/java": {
                                   "type": "file",
                                   "executable": true,
                                   "downloads": {
                                     "raw": {
                                       "url": "{{TestStubBuilderExtensions.DefaultBaseUrl}}/files/java",
                                       "sha1": "{{Sha1(javaBytes)}}"
                                     }
                                   }
                                 },
                                 "bin/javac": {"type": "link", "target": "java"},
                                 "lib/": {"type": "directory"},
                                 "release": {
                                   "type": "file",
                                   "executable": false,
                                   "downloads": {
                                     "raw": {
                                       "url": "{{TestStubBuilderExtensions.DefaultBaseUrl}}/files/release",
                                       "sha1": ""
                                     }
                                   }
                                 }
                               }
                             }
                             """;
        await using var app = await TestStubBuilderExtensions.StartStubAppAsync(e =>
        {
            e.MapGet("/manifest", () => Results.Text(manifestJson, "application/json"));
            e.MapGet("/files/java", () => Results.Bytes(javaBytes));
            e.MapGet("/files/release", () => Results.Bytes(releaseBytes));
        });
        using var client = app.GetTestClient();

        var finalPath = TempPath("install-manifest");
        var task = ManifestDownloadTask.DownloadAsync(new Uri($"{TestStubBuilderExtensions.DefaultBaseUrl}/manifest"), new AbsolutePath(finalPath),
            client, CancellationToken.None);
        await task;
        Assert.Equal(Encoding.UTF8.GetString(javaBytes), await File.ReadAllTextAsync(Path.Combine(finalPath, "bin/java")));
        Assert.Equal("release-info", await File.ReadAllTextAsync(Path.Combine(finalPath, "release")));
        Assert.True(Directory.Exists(Path.Combine(finalPath, "bin")));
        Assert.True(Directory.Exists(Path.Combine(finalPath, "lib")));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(Path.Combine(finalPath, "bin/java"));
            Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
            var link = new FileInfo(Path.Combine(finalPath, "bin/javac"));
            Assert.True(link.LinkTarget is not null, "javac must be a symlink");
            Assert.Equal("java", link.LinkTarget);
        }
    }

    [Fact]
    public async Task ManifestDownloadTask_FailsWhenManifestChecksumMismatch()
    {
        Directory.CreateDirectory(_dir);
        await using var app = await TestStubBuilderExtensions.StartStubAppAsync(e => e.MapGet("/manifest", () => Results.Text("""{"files":{}}""", "application/json")));
        using var client = app.GetTestClient();

        var finalPath = TempPath("install-manifest-bad");
        var task = ManifestDownloadTask.DownloadAsync(new Uri($"{TestStubBuilderExtensions.DefaultBaseUrl}/manifest"), new AbsolutePath(finalPath),
            client, CancellationToken.None, checksumType: "sha1", checksumHash: new string('1', 40));
        await Assert.ThrowsAnyAsync<Exception>(() => task);
    }

    [Fact]
    public async Task ManifestDownloadTask_FailsWhenFileChecksumMismatch()
    {
        Directory.CreateDirectory(_dir);
        var manifestJson = $$"""
                             {
                               "files": {
                                 "bin/java": {
                                   "type": "file",
                                   "executable": true,
                                   "downloads": {
                                     "raw": {
                                       "url": "{{TestStubBuilderExtensions.DefaultBaseUrl}}/files/java",
                                       "sha1": "{{new string('9', 40)}}"
                                     }
                                   }
                                 }
                               }
                             }
                             """;
        await using var app = await TestStubBuilderExtensions.StartStubAppAsync(e =>
        {
            e.MapGet("/manifest", () => Results.Text(manifestJson, "application/json"));
            e.MapGet("/files/java", () => Results.Text("wrong-bytes"));
        });
        using var client = app.GetTestClient();

        var finalPath = TempPath("install-manifest-badfile");
        var task = ManifestDownloadTask.DownloadAsync(new Uri($"{TestStubBuilderExtensions.DefaultBaseUrl}/manifest"), new AbsolutePath(finalPath),
            client, CancellationToken.None);
        await Assert.ThrowsAnyAsync<Exception>(() => task);
    }

    // ---------------------------------------------------------------- symlink task

    [Fact]
    public async Task SymlinkTask_LinksContentsHomeIntoTarget()
    {
        var target = TempPath("symlink-target");
        var home = Path.Combine(target, "Contents", "Home");
        Directory.CreateDirectory(Path.Combine(home, "bin"));
        Directory.CreateDirectory(Path.Combine(home, "lib"));
        await File.WriteAllTextAsync(Path.Combine(home, "bin/java"), "java-binary");
        await File.WriteAllTextAsync(Path.Combine(home, "lib/native.dylib"), "dylib");
        await File.WriteAllTextAsync(Path.Combine(home, "release"), "JAVA_VERSION=17");

        SymlinkTask.Run(new AbsolutePath(target));
        if (OperatingSystem.IsWindows())
        {
            return; // symlink creation needs privileges on Windows; the C++ path is macOS-gated too
        }

        Assert.True(Directory.Exists(Path.Combine(target, "bin")));
        Assert.Equal("java-binary", await File.ReadAllTextAsync(Path.Combine(target, "bin", "java")));
        Assert.Equal("dylib", await File.ReadAllTextAsync(Path.Combine(target, "lib", "native.dylib")));
        Assert.Equal("JAVA_VERSION=17", await File.ReadAllTextAsync(Path.Combine(target, "release")));
    }

    [Fact]
    public async Task SymlinkTask_SucceedsWhenBinPathAlreadyThere_AndFailsWithoutContentsHome()
    {
        var target = TempPath("symlink-flat");
        Directory.CreateDirectory(Path.Combine(target, "bin"));
        await File.WriteAllTextAsync(Path.Combine(target, "bin/java"), "java-binary");

        SymlinkTask.Run(new AbsolutePath(target));

        var emptyDir = TempPath("symlink-empty");
        Directory.CreateDirectory(emptyDir);
        var failure = Assert.ThrowsAny<Exception>(() => SymlinkTask.Run(new AbsolutePath(emptyDir)));
        Assert.Contains("Failed to find Java binary path", failure.Message);
    }

    // ------------------------------------------------------------------- helpers

    private static byte[] BuildTarGz(params (string Name, byte[]? Data, char TypeFlag, int Mode, string LinkTarget)[] entries)
    {
        using var tar = new MemoryStream();
        foreach (var (name, data, typeFlag, mode, linkTarget) in entries)
        {
            tar.Write(BuildTarHeader(name, typeFlag, mode, data?.Length ?? 0, linkTarget));
            if (data is { Length: > 0 })
            {
                tar.Write(data);
                var padding = (512 - data.Length % 512) % 512;
                if (padding > 0)
                {
                    tar.Write(new byte[padding]);
                }
            }
        }

        tar.Write(new byte[1024]); // two zero blocks end the archive
        using var gz = new MemoryStream();
        tar.Position = 0;
        using (var compressor = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true))
        {
            tar.CopyTo(compressor);
        }

        return gz.ToArray();
    }

    private static byte[] BuildTarHeader(string name, char typeFlag, int mode, long size, string linkTarget)
    {
        var header = new byte[512];
        Encoding.ASCII.GetBytes(name).CopyTo(header, 0);
        WriteOctalField(header, 100, 8, mode);
        WriteOctalField(header, 108, 8, 0); // uid
        WriteOctalField(header, 116, 8, 0); // gid
        WriteOctalField(header, 124, 12, size);
        WriteOctalField(header, 136, 12, 0); // mtime
        for (var i = 148; i < 156; i++)
        {
            header[i] = (byte)' '; // checksum placeholder
        }

        header[156] = (byte)typeFlag;
        Encoding.ASCII.GetBytes(linkTarget).CopyTo(header, 157);
        Encoding.ASCII.GetBytes("ustar\0").CopyTo(header, 257);
        Encoding.ASCII.GetBytes("00").CopyTo(header, 263);
        // classic checksum layout: 6 octal digits, NUL, space (the reader ignores it, but keep
        // the header realistic)
        var raw = Convert.ToString(header.Sum(b => (long)b), 8).PadLeft(6, '0');
        Encoding.ASCII.GetBytes(raw).CopyTo(header, 148);
        header[154] = 0;
        header[155] = (byte)' ';
        return header;
    }

    private static void WriteOctalField(byte[] header, int offset, int count, long value)
    {
        // (count - 1) octal digits + NUL terminator
        var text = Convert.ToString(value, 8).PadLeft(count - 1, '0');
        Encoding.ASCII.GetBytes(text).CopyTo(header, offset);
        header[offset + count - 1] = 0;
    }
}
