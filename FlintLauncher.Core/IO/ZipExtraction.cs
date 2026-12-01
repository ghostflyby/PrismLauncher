// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.IO.Compression;
using TruePath;

namespace FlintLauncher.Core.IO;

/// <summary>
/// Extracts one subdirectory of a zip archive. <see cref="ZipFile.ExtractToDirectory(string,string,bool)"/>
/// only extracts whole archives, so the prefix strip lives here.
/// </summary>
internal static class ZipExtraction
{
    /// <summary>Extracts every entry under <paramref name="subdir"/> into <paramref name="target"/>.</summary>
    public static bool TryExtractSubDir(AbsolutePath zipPath, string subdir, string target)
    {
        try
        {
            var prefix = subdir.Replace('\\', '/').TrimStart('/');
            if (prefix.Length == 0)
            {
                ZipFile.ExtractToDirectory(zipPath.Value, target, overwriteFiles: true);
                return true;
            }

            if (!prefix.EndsWith('/'))
            {
                prefix += '/';
            }

            var targetRoot = Path.GetFullPath(target);
            Directory.CreateDirectory(targetRoot);
            using var zip = ZipFile.OpenRead(zipPath.Value);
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
}
