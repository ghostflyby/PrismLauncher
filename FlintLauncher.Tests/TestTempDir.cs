// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using TruePath;

namespace FlintLauncher.Tests;

/// <summary>Owns a throwaway temp directory for one test instance and deletes it on dispose.</summary>
internal sealed class TestTempDir : IDisposable
{
    public TestTempDir(string prefix = "flint-test")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public AbsolutePath AbsolutePath => new(Path);

    public string Child(string name) => System.IO.Path.Combine(Path, name);

    public string Child(string first, string second) => System.IO.Path.Combine(Path, first, second);

    public static implicit operator string(TestTempDir dir) => dir.Path;

    public override string ToString() => Path;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }
}
