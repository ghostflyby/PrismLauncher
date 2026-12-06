// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Runtime.InteropServices;
using TruePath;

namespace FlintLauncher.Core.IO;

/// <summary>File operations that are on the storage device when they complete. The flushes
/// block while they run; a store calls them on its own writer thread.</summary>
internal static partial class DurableFile
{
    /// <summary>The file's bytes; null when it is missing or cannot be read.</summary>
    public static async Task<byte[]?> ReadAsync(AbsolutePath path)
    {
        try
        {
            return await File.ReadAllBytesAsync(path.Value);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Flushes the file's content to the storage device.</summary>
    public static Task FsyncAsync(AbsolutePath path)
    {
        if (OperatingSystem.IsWindows())
        {
            // FlushFileBuffers flushes a handle opened for write only
            using var stream = new FileStream(path.Value, FileMode.Open, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            stream.Flush(flushToDisk: true);
            return Task.CompletedTask;
        }

        var fd = Open(path.Value, ReadOnly);
        if (fd < 0)
        {
            throw new IOException($"cannot open '{path.Value}' to flush it");
        }

        try
        {
            // F_FULLSYNC is macOS-only; elsewhere the call fails and fsync is the baseline
            _ = Fcntl(fd, MacFullSync);
            Check(Fsync(fd), path);
        }
        finally
        {
            Close(fd);
        }

        return Task.CompletedTask;
    }

    /// <summary>Flushes a directory's entries, so a rename into it survives a crash. Windows
    /// has no directory flush: there this does nothing, and <see cref="MoveAsync"/> carries
    /// the rename through to the device instead.</summary>
    public static Task FsyncDirectoryAsync(AbsolutePath directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return Task.CompletedTask;
        }

        var fd = Open(directory.Value, ReadOnly);
        if (fd < 0)
        {
            throw new IOException($"cannot open the directory '{directory.Value}' to flush it");
        }

        try
        {
            Check(Fsync(fd), directory);
        }
        finally
        {
            Close(fd);
        }

        return Task.CompletedTask;
    }

    /// <summary>Moves the file over the target; the platform is told to make the rename
    /// durable where it can.</summary>
    public static Task MoveAsync(AbsolutePath source, AbsolutePath target)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(source.Value, target.Value, overwrite: true);
            return Task.CompletedTask;
        }

        if (!MoveFileEx(source.Value, target.Value, MoveFileReplaceExisting | MoveFileWriteThrough))
        {
            throw new IOException($"cannot move '{source.Value}' over '{target.Value}'");
        }

        return Task.CompletedTask;
    }

    /// <summary>Removes the file when it is there; a failure to remove is not an error.</summary>
    public static Task TryDeleteAsync(AbsolutePath path)
    {
        try
        {
            if (File.Exists(path.Value))
            {
                File.Delete(path.Value);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        return Task.CompletedTask;
    }

    private static void Check(int result, AbsolutePath path)
    {
        if (result != 0)
        {
            throw new IOException($"cannot flush '{path.Value}' to the storage device");
        }
    }

    private const int ReadOnly = 0;
    private const int MacFullSync = 51;

    private const uint MoveFileReplaceExisting = 0x1;
    private const uint MoveFileWriteThrough = 0x8;

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int fd);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int Fcntl(int fd, int command);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial void Close(int fd);

    // MoveFileEx is a header macro; the wide export is the function
    [LibraryImport("kernel32", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string existingFile, string newFile, uint flags);
}
