// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2023-2024 Trial97 <alexandru.tripon97@gmail.com>
//
// Port of launcher/java/download/ArchiveDownloadTask.{h,cpp}: download a JDK archive (optionally
// checksum-verified) and extract it into the target folder with the first top-level directory
// stripped (ExtractZipTask semantics: "jdk-17.0.9/..." lands directly in the final path).
//
// Deviations from the C++ original:
//  - Upstream goes through the meta cache (APPLICATION->metacache()->resolveEntry("java", ...))
//    + Net::Request::makeCached. The port takes an optional HttpMetaCache: when one is supplied
//    the same resolveEntry("java", <filename>) + MakeCached flow is used, otherwise the archive
//    downloads to a temporary file that is removed after extraction.

using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Net;
using FlintLauncher.Core.Tasks;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Java.Download;

public static class ArchiveDownloadTask
{
    /// <summary>Downloads the archive and extracts it into <c>finalPath</c>. Returning is
    /// success; any other exception is a failure whose message is the reason.
    /// <paramref name="progress"/> null runs without reporting.</summary>
    public static async Task DownloadAsync(Uri url, AbsolutePath finalPath, HttpClient http,
        CancellationToken cancellationToken, IProgress<TaskProgress>? progress = null,
        string checksumType = "", string checksumHash = "", HttpMetaCache? cache = null)
    {
        // JRE found ! download the zip

        AbsolutePath fullPath;
        HttpDownloadTask action;
        var tempDownload = false;
        if (cache is not null)
        {
            var entry = cache.ResolveEntry("java", FileName(url));
            action = HttpDownloadTask.Cached(cache, url, entry);
            fullPath = entry.GetFullPath();
        }
        else
        {
            string a1 = $"flint-java-{Guid.NewGuid():N}-{FileName(url)}";
            fullPath = Temporary.CreateTempFolder() / a1;
            action = HttpDownloadTask.ToFile(url, fullPath, http);
            tempDownload = true;
        }

        if (checksumHash.Length != 0 && checksumType.Length != 0)
        {
            action.RequireChecksum(HashType(checksumType), checksumHash);
        }

        try
        {
            await action.DownloadAsync(progress, cancellationToken).ConfigureAwait(false);

            ExtractJava(fullPath.Value, finalPath);
        }
        finally
        {
            if (tempDownload && fullPath.ExistsFile())
            {
                try
                {
                    fullPath.Delete();
                }
                catch (IOException)
                {
                    // best effort cleanup of the scratch download
                }
            }
        }
    }

    private static void ExtractJava(string input, AbsolutePath finalPath)
    {
        // determine which top-level folder to strip (C++: files[0].split('/').value(0));
        // null = unreadable archive, "" = readable but empty
        var firstFolder = FirstTopLevelFolder(input);
        if (firstFolder is null)
        {
            throw new InvalidOperationException(IsTarGz(input)
                ? "Unable to open supplied archive file."
                : "Unable to open supplied zip file.");
        }

        if (firstFolder.Length == 0)
        {
            throw new InvalidOperationException(IsTarGz(input)
                ? "No files were found in the supplied archive file."
                : "No files were found in the supplied zip file.");
        }

        List<string>? extracted;
        if (IsTarGz(input))
        {
            extracted = ExtractTarGzFile(input, finalPath.Value, firstFolder, out var error);
            if (extracted is null)
            {
                throw new InvalidOperationException(error);
            }

            if (extracted.Count == 0)
            {
                throw new InvalidOperationException("No files were found in the supplied archive file.");
            }
        }
        else
        {
            if (!ExtractZipSubDir(input, firstFolder, finalPath.Value))
            {
                throw new InvalidOperationException("Unable to open supplied zip file.");
            }
        }
    }

    /// <summary>
    /// The first path component of the archive's first entry; null when the archive cannot be
    /// read, empty when it holds no entries.
    /// </summary>
    private static string? FirstTopLevelFolder(string input)
    {
        if (IsTarGz(input))
        {
            var names = ListTarGzFile(input, out _);
            return names is null ? null : names.Count == 0 ? "" : FirstComponent(names[0]);
        }

        try
        {
            using var zip = ZipFile.OpenRead(input);
            var entries = zip.Entries;
            if (entries.Count == 0)
            {
                return "";
            }

            return FirstComponent(entries[0].FullName.Replace('\\', '/'));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>QString::split('/', Qt::SkipEmptyParts).value(0).</summary>
    private static string FirstComponent(string name)
    {
        var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length != 0 ? parts[0] : name;
    }

    private static bool IsTarGz(string path)
    {
        Span<byte> magic = stackalloc byte[2];
        try
        {
            using var stream = File.OpenRead(path);
            return stream.Read(magic) == 2 && magic[0] == 0x1f && magic[1] == 0x8b;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Lists every entry name of a tar.gz archive; null when unreadable.</summary>
    private static List<string>? ListTarGzFile(string archivePath, out string error)
    {
        try
        {
            using var source = File.OpenRead(archivePath);
            using var gzip = new GZipStream(source, CompressionMode.Decompress);
            using var reader = new TarReader(gzip, leaveOpen: true);
            var names = new List<string>();
            while (reader.GetNextEntry() is { } entry)
            {
                names.Add(entry.Name);
            }

            error = "";
            return names;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            error = $"Unable to read tar.gz archive {archivePath}: {e.Message}";
            return null;
        }
    }

    /// <summary>Extracts a tar.gz archive, stripping <paramref name="stripFirstComponent"/>.</summary>
    private static List<string>? ExtractTarGzFile(string archivePath, string targetDir,
        string stripFirstComponent, out string error)
    {
        try
        {
            using var source = File.OpenRead(archivePath);
            using var gzip = new GZipStream(source, CompressionMode.Decompress);
            return ExtractTar(gzip, targetDir, stripFirstComponent, out error);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            error = $"Unable to read tar.gz archive {archivePath}: {e.Message}";
            return null;
        }
    }

    private static List<string>? ExtractTar(Stream stream, string targetDir, string stripFirstComponent,
        out string error)
    {
        error = "";
        var extracted = new List<string>();
        var targetRoot = Path.GetFullPath(targetDir);
        Directory.CreateDirectory(targetRoot);

        var prefix = stripFirstComponent.Replace('\\', '/').TrimStart('/');
        if (!prefix.EndsWith('/'))
        {
            prefix += '/';
        }

        using var reader = new TarReader(stream, leaveOpen: true);
        while (reader.GetNextEntry() is { } entry)
        {
            var name = entry.Name.Replace('\\', '/');
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var relative = name[prefix.Length..].TrimStart('/');
            if (relative.Length == 0)
            {
                continue;
            }

            var destination = Path.GetFullPath(Path.Combine(targetRoot, relative));
            var within = Path.GetRelativePath(targetRoot, destination);
            if (Path.IsPathRooted(within) || within == ".." ||
                within.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                within.StartsWith("../", StringComparison.Ordinal))
            {
                FileOps.RemoveFiles(extracted);
                error = $"Extracting {relative} was cancelled, because it was effectively outside of the target path {targetRoot}";
                return null;
            }

            if (!ExtractTarEntry(entry, destination, extracted, out error))
            {
                FileOps.RemoveFiles(extracted);
                return null;
            }
        }

        return extracted;
    }

    private static bool ExtractTarEntry(TarEntry entry, string destination, List<string> extracted,
        out string error)
    {
        error = "";
        try
        {
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(destination);
                    extracted.Add(destination);
                    return true;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                {
                    var parent = Path.GetDirectoryName(destination);
                    if (parent is not null)
                    {
                        Directory.CreateDirectory(parent);
                    }

                    using (var output = File.Create(destination))
                    {
                        entry.DataStream?.CopyTo(output);
                    }

                    if (!OperatingSystem.IsWindows() && (entry.Mode & AnyExecute) != 0)
                    {
                        File.SetUnixFileMode(destination,
                            File.GetUnixFileMode(destination) | UnixFileMode.UserExecute |
                            UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                    }

                    extracted.Add(destination);
                    return true;
                }
                case TarEntryType.SymbolicLink:
                {
                    if (File.Exists(destination) || Directory.Exists(destination))
                    {
                        return true;
                    }

                    try
                    {
                        var parent = Path.GetDirectoryName(destination);
                        if (parent is not null)
                        {
                            Directory.CreateDirectory(parent);
                        }

                        File.CreateSymbolicLink(destination, entry.LinkName);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // best effort like the manifest link handling; never fatal
                    }

                    extracted.Add(destination);
                    return true;
                }
                case TarEntryType.HardLink:
                {
                    var sourcePath = new AbsolutePath(Path.GetDirectoryName(destination) ?? "") / entry.LinkName;
                    if (sourcePath.ExistsFile())
                    {
                        FileOps.EnsureFilePathExists(new AbsolutePath(destination));
                        File.Copy(sourcePath.Value, destination, overwrite: true);
                        extracted.Add(destination);
                    }

                    return true;
                }
                default:
                    return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException)
        {
            error = $"Failed to extract entry {destination}: {e.Message}";
            return false;
        }
    }

    private const UnixFileMode AnyExecute =
        UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    /// <summary>Extracts one top-level subtree of a zip into <paramref name="target"/>.</summary>
    private static bool ExtractZipSubDir(string zipPath, string subdir, string target)
    {
        try
        {
            var prefix = subdir.Replace('\\', '/').TrimStart('/');
            if (prefix.Length == 0)
            {
                ZipFile.ExtractToDirectory(zipPath, target, overwriteFiles: true);
                return true;
            }

            if (!prefix.EndsWith('/'))
            {
                prefix += '/';
            }

            var targetRoot = Path.GetFullPath(target);
            Directory.CreateDirectory(targetRoot);
            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (!name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var relative = name[prefix.Length..];
                if (relative.Length == 0)
                {
                    continue;
                }

                var destination = Path.GetFullPath(Path.Combine(targetRoot, relative));
                var within = Path.GetRelativePath(targetRoot, destination);
                if (Path.IsPathRooted(within) || within == ".." ||
                    within.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                    within.StartsWith("../", StringComparison.Ordinal))
                {
                    return false;
                }

                if (relative.EndsWith('/'))
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                var parent = Path.GetDirectoryName(destination);
                if (parent is not null)
                {
                    Directory.CreateDirectory(parent);
                }

                entry.ExtractToFile(destination, overwrite: true);
            }

            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string FileName(Uri url)
    {
        // QUrl::fileName() keeps the file name without the query part
        var path = url.AbsolutePath;
        var idx = path.LastIndexOf('/');
        var name = idx >= 0 ? path[(idx + 1)..] : path;
        return name.Length != 0 ? name : "java-archive";
    }

    private static HashAlgorithmName HashType(string checksumType) =>
        checksumType == "sha256" ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1;
}
