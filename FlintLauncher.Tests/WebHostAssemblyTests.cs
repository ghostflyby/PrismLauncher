// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Assembly-sequence diagnostics ("logger early, every later step
// diagnosable"): a core-assembly crash must reach the state-root file sink — the
// rolling file provider opens its writer in its own constructor, BEFORE the core
// assembly, so the WebHostBuilder catch can write the failure into Flint-0.log before
// rethrowing (fail-fast preserved, but the last words are on disk). The start evolution
// rides the same sequence: it turns a pre-layering flint.json into the raw pair before
// anything reads the config further, and its failure is a warning, never an assembly
// failure.

using System.Text.Json;
using FlintLauncher.Web;
using Xunit;

namespace FlintLauncher.Tests;

public class WebHostAssemblyTests
{
    [Fact]
    public void Runtime_Assembly_Crash_Is_Diagnosable_In_The_File_Log()
    {
        var home = Path.Combine(Path.GetTempPath(), $"flint-crash-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "data"));

            // a FILE occupying the instances-directory anchor makes the assembly's
            // materialization fail (EnsureFolderPathExists yields null) — the crash must be
            // written to the file sink before the exception re-emerges
            File.WriteAllText(Path.Combine(home, "data", "instances"), "occupied by a file");

            var crash = Record.Exception(() =>
                WebHostBuilder.BuildWebApplication(["--home-dir", home]));

            Assert.NotNull(crash); // fail-fast preserved: no half-assembled host, no silent start
            // the crash-path provider is never disposed, so its writer holds the file —
            // the read must opt into the writer's sharing or windows refuses the open
            using var logStream = new FileStream(Path.Combine(home, "state", "logs", "Flint-0.log"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var logReader = new StreamReader(logStream);
            var log = logReader.ReadToEnd();
            Assert.Contains("runtime assembly failed", log);
            Assert.Contains("NullReferenceException", log);
        }
        finally
        {
            try
            {
                Directory.Delete(home, recursive: true);
            }
            catch (DirectoryNotFoundException) { }
        }
    }

    [Fact]
    public void The_Start_Evolution_Turns_A_Resolved_FlintJson_Into_The_Raw_Pair()
    {
        var home = Path.Combine(Path.GetTempPath(), $"flint-evolve-host-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "config"));
            Directory.CreateDirectory(Path.Combine(home, "data"));
            // the pre-layering layout: one resolved flint.json (materialized defaults plus
            // the explicit overlays), no non-roaming file yet
            File.WriteAllText(Path.Combine(home, "config", "flint.json"),
                """{"launcher":{"requestTimeout":120},"memory":{"minMemAlloc":2048},"console":{"showConsole":true}}""");

            using var app = WebHostBuilder.BuildWebApplication(
                ["--home-dir", home, "--urls", "http://127.0.0.1:0"]);

            // the first start produces the raw pair: the explicit roamable members stay,
            // the explicit non-roaming members moved to their placement, nothing
            // materialized
            var roamable = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(home, "config", "flint.json"))).RootElement;
            Assert.Equal(120, roamable.GetProperty("launcher").GetProperty("requestTimeout").GetInt32());
            Assert.True(roamable.GetProperty("console").GetProperty("showConsole").GetBoolean());
            Assert.False(roamable.GetProperty("window").EnumerateObject().Any());
            var local = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(home, "data", ".local", "flint.json"))).RootElement;
            Assert.Equal(2048, local.GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
            Assert.False(local.GetProperty("memory").TryGetProperty("maxMemAlloc", out _));
            // the seal stands (the INI projection's unlock condition)
            Assert.True(File.Exists(Path.Combine(home, "state", "migration", "flint-layering.json")));
        }
        finally
        {
            try
            {
                Directory.Delete(home, recursive: true);
            }
            catch (DirectoryNotFoundException) { }
        }
    }

    [Fact]
    public void A_Failed_Start_Evolution_Is_A_Warning_The_Host_Still_Starts_And_The_Next_Start_Retries()
    {
        var home = Path.Combine(Path.GetTempPath(), $"flint-evolve-fail-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "config"));
            Directory.CreateDirectory(Path.Combine(home, "data", ".local"));
            File.WriteAllText(Path.Combine(home, "config", "flint.json"),
                """{"memory":{"minMemAlloc":2048}}""");
            // a directory occupies the non-roaming file's path: the evolution's local
            // save (the first save of the commit) throws — the transient IO shape
            Directory.CreateDirectory(Path.Combine(home, "data", ".local", "flint.json"));

            // the host still starts: the evolution failure is a logged warning, never an
            // assembly failure — the pre-layering layout runs fine
            using var app = WebHostBuilder.BuildWebApplication(
                ["--home-dir", home, "--urls", "http://127.0.0.1:0"]);

            using var logStream = new FileStream(Path.Combine(home, "state", "logs", "Flint-0.log"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var logReader = new StreamReader(logStream);
            Assert.Contains("did not evolve", logReader.ReadToEnd());

            // the layout is untouched and unsealed — the next start retries
            Assert.Equal("""{"memory":{"minMemAlloc":2048}}""",
                File.ReadAllText(Path.Combine(home, "config", "flint.json")));
            Assert.False(File.Exists(Path.Combine(home, "state", "migration", "flint-layering.json")));

            Directory.Delete(Path.Combine(home, "data", ".local", "flint.json"));
            using var second = WebHostBuilder.BuildWebApplication(
                ["--home-dir", home, "--urls", "http://127.0.0.1:0"]);
            Assert.Equal(2048, JsonDocument.Parse(
                    File.ReadAllText(Path.Combine(home, "data", ".local", "flint.json"))).RootElement
                .GetProperty("memory").GetProperty("minMemAlloc").GetInt32());
            Assert.True(File.Exists(Path.Combine(home, "state", "migration", "flint-layering.json")));
        }
        finally
        {
            try
            {
                Directory.Delete(home, recursive: true);
            }
            catch (DirectoryNotFoundException) { }
        }
    }
}
