// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Shared test double for the user layer (flint.json): a REAL FlintConfigStore over a
// throwaway file, seeded with the same values the former in-memory SettingsObject stub
// registered — so the tests' expectations keep holding. StubSet is a typed store Set (it
// persists like production; the importer's write path is the same).
//
// the instance layer reads this store as the user layer of its instance.json stack, so
// the double converts implicitly to the InstanceEnvironment the instance ctors take (type
// infos from Core's StoreJsonContext).

using System.Collections.Concurrent;
using FlintLauncher.Core;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Migration;
using FlintLauncher.Core.State;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TruePath;

namespace FlintLauncher.Tests;

internal sealed class TestGlobalSettings
{
    public FlintConfigStore Store { get; }

    public TestGlobalSettings()
    {
        Store = CreateStore();
        // the same seed set the former in-memory stub registered (the tests' expectations
        // were written against these — deliberately NOT the production defaults)
        StubSet("ShowGameTime", true);
        StubSet("RecordGameTime", true);
        StubSet("PreLoadCommand", "");
        StubSet("PreLaunchCommand", "");
        StubSet("WrapperCommand", "");
        StubSet("PostExitCommand", "");
        StubSet("ShowConsole", false);
        StubSet("AutoCloseConsole", false);
        StubSet("ShowConsoleOnError", false);
        StubSet("LogPrePostOutput", true);
        StubSet("ConsoleMaxLines", 100000);
        StubSet("ConsoleOverflowStop", false);
        StubSet("JavaPath", "java");
        StubSet("JvmArgs", "");
        StubSet("IgnoreJavaCompatibility", false);
        // NOTE: the java probe quintet is NOT seeded — launcher-state.json owns it
        StubSet("LaunchMaximized", false);
        StubSet("MinecraftWinWidth", 854);
        StubSet("MinecraftWinHeight", 480);
        StubSet("MinMemAlloc", 512);
        StubSet("MaxMemAlloc", 4096);
        StubSet("LowMemWarning", true);
        StubSet("UseNativeOpenAL", false);
        StubSet("CustomOpenALPath", "");
        StubSet("UseNativeGLFW", false);
        StubSet("CustomGLFWPath", "");
        StubSet("UseNativeSDL", false);
        StubSet("CustomSDLPath", "");
        StubSet("EnableFeralGamemode", false);
        StubSet("EnableMangoHud", false);
        StubSet("UseDiscreteGpu", false);
        StubSet("UseZink", false);
        StubSet("CloseAfterLaunch", false);
        StubSet("QuitAfterGameStop", false);
        StubSet("OnlineFixes", false);
        StubSet("Env", "{}");
        StubSet("AutomaticJavaSwitch", false);
    }

    /// <summary>A typed store.Set (persists to the throwaway flint.json, like production).</summary>
    public void StubSet(string key, object? value) => Store.Set(key, value);

    /// <summary>The instance-layer environment over this store (the typed stack).</summary>
    public InstanceEnvironment Environment => new(Store.Monitor,
        StoreJsonContext.Default.InstanceConfigFile, StoreJsonContext.Default.InstancePlaytimeFile,
        TestValidation.Validation, NullLoggerFactory.Instance);

    public static implicit operator InstanceEnvironment(TestGlobalSettings settings) => settings.Environment;

    /// <summary>The bare-fixture instance list over one instances directory: this store as
    /// the user layer, a throwaway groups file beside the instances, no cache and no state
    /// store. The one construction the platform import tests share, so a new InstanceList
    /// dependency lands here once.</summary>
    public InstanceList BareInstanceList(string instancesDir) =>
        new(
            [MaterializedDirectory.Ensure(new AbsolutePath(instancesDir))!],
            Environment,
            new AbsolutePath(instancesDir) / ".test-groups.json",
            []);

    /// <summary>A throwaway user-layer store (fresh flint.json pair at the record defaults).</summary>
    public static FlintConfigStore CreateStore()
    {
        var dir = Temporary.SystemTempDirectory() / $"flint-user-{Guid.NewGuid():N}";
        return new(dir / "flint.json", dir / ".local" / "flint.json",
            StoreJsonContext.Default.FlintConfigFile, TestValidation.Validation,
            NullLoggerFactory.Instance.CreateLogger<FlintConfigStore>());
    }
}

/// <summary>The container-built validation face for fixtures that construct the typed
/// stores directly: FlintValidation has no lazily created default (docs/VALIDATION.md
/// section 1), so the helper runs AddFlintValidation on a throwaway ServiceCollection and
/// resolves the singleton once per process.</summary>
internal static class TestValidation
{
    private static readonly ServiceProvider Provider = BuildProvider();

    public static FlintValidation Validation { get; } = Provider.GetRequiredService<FlintValidation>();

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddFlintValidation();
        return services.BuildServiceProvider();
    }
}

/// <summary>The typed instance environment over NO user store (record defaults — the bare
/// fixture form) for tests that construct instances directly.</summary>
internal static class TestInstanceEnvironment
{
    public static InstanceEnvironment Default(FlintConfigStore? user = null) => new(user?.Monitor,
        StoreJsonContext.Default.InstanceConfigFile, StoreJsonContext.Default.InstancePlaytimeFile,
        TestValidation.Validation, NullLoggerFactory.Instance);
}

/// <summary>What the manual migration does to cfg-only instance directories — fixtures run
/// it after writing instance.cfg so the fixture mirrors a migrated install (discovery lists
/// instance.json directories only; nothing reads the cfg at load time anymore).</summary>
internal static class TestLegacyConversion
{
    public static LegacyInstanceConversion.Result Convert(AbsolutePath instancesRoot) =>
        LegacyInstanceConversion.Convert([instancesRoot], TestInstanceEnvironment.Default());

    public static bool ConvertOne(AbsolutePath instanceDir) =>
        LegacyInstanceConversion.ConvertOne(instanceDir, TestInstanceEnvironment.Default());
}

/// <summary>A throwaway launcher-state store (the real one over a temp file) for tests that
/// wire <c>InstanceList.LauncherState</c> — the playtime hook since the settings
/// keys. Created dirs are swept at process exit (tests get no per-store Dispose hook — the
/// store is handed straight to the instance list).</summary>
internal static class TestLauncherState
{
    private static readonly ConcurrentBag<string> Dirs = [];
    private static bool _sweepRegistered;

    public static LauncherStateStore Create()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-state-{Guid.NewGuid():N}");
        lock (Dirs)
        {
            if (!_sweepRegistered)
            {
                _sweepRegistered = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    foreach (var d in Dirs)
                    {
                        try
                        {
                            Directory.Delete(d, recursive: true);
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                };
            }
        }

        Dirs.Add(dir);
        return new(new AbsolutePath(Path.Combine(dir, "launcher-state.json")),
            StoreJsonContext.Default.LauncherState);
    }
}
