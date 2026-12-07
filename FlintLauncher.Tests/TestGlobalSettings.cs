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
        Store = CreateStore(Seeded());
    }

    // the same seed set the former in-memory stub registered (the tests' expectations were
    // written against these — deliberately NOT the production defaults); the java probe
    // quintet is NOT seeded — launcher-state.json owns it
    private static readonly (string Key, object? Value)[] Seeds =
    [
        ("ShowGameTime", true),
        ("RecordGameTime", true),
        ("PreLoadCommand", ""),
        ("PreLaunchCommand", ""),
        ("WrapperCommand", ""),
        ("PostExitCommand", ""),
        ("ShowConsole", false),
        ("AutoCloseConsole", false),
        ("ShowConsoleOnError", false),
        ("LogPrePostOutput", true),
        ("ConsoleMaxLines", 100000),
        ("ConsoleOverflowStop", false),
        ("JavaPath", "java"),
        ("JvmArgs", ""),
        ("IgnoreJavaCompatibility", false),
        ("LaunchMaximized", false),
        ("MinecraftWinWidth", 854),
        ("MinecraftWinHeight", 480),
        ("MinMemAlloc", 512),
        ("MaxMemAlloc", 4096),
        ("LowMemWarning", true),
        ("UseNativeOpenAL", false),
        ("CustomOpenALPath", ""),
        ("UseNativeGLFW", false),
        ("CustomGLFWPath", ""),
        ("UseNativeSDL", false),
        ("CustomSDLPath", ""),
        ("EnableFeralGamemode", false),
        ("EnableMangoHud", false),
        ("UseDiscreteGpu", false),
        ("UseZink", false),
        ("CloseAfterLaunch", false),
        ("QuitAfterGameStop", false),
        ("OnlineFixes", false),
        ("Env", "{}"),
        ("AutomaticJavaSwitch", false),
    ];

    private static FlintConfigFile Seeded() => SeededSnapshot(Seeds);

    /// <summary>The record defaults with <paramref name="seeds"/> applied key by key, as
    /// typed writes would land them.</summary>
    internal static FlintConfigFile SeededSnapshot(IEnumerable<(string Key, object? Value)> seeds)
    {
        var snapshot = FlintConfigFile.Default();
        foreach (var (key, value) in seeds)
        {
            snapshot = FlintConfigKeys.Resolve(key)!.Apply(snapshot, value);
        }

        return snapshot;
    }

    /// <summary>A typed store write (persists to the throwaway flint.json, like production).</summary>
    public Task StubSetAsync(string key, object? value) => Store.SetAsync(key, value);

    /// <summary>The instance-layer environment over this store (the typed stack).</summary>
    public InstanceEnvironment Environment => new(Store.Monitor,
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

    /// <summary>Creates <c>&lt;root&gt;/instances</c> and returns a bare <see cref="InstanceList"/> over it.</summary>
    public InstanceList BareInstancesUnder(string root)
    {
        var instancesDir = Path.Combine(root, "instances");
        Directory.CreateDirectory(instancesDir);
        return BareInstanceList(instancesDir);
    }

    /// <summary>A throwaway user-layer store: a fresh flint.json pair at the record defaults,
    /// or — given a seed — the seed landed as the two files of its placements before the
    /// store reads them.</summary>
    public static async Task<FlintConfigStore> CreateStoreAsync(FlintConfigFile? seed = null)
    {
        var dir = Temporary.SystemTempDirectory() / $"flint-user-{Guid.NewGuid():N}";
        var roamable = dir / "flint.json";
        var local = dir / ".local" / "flint.json";
        if (seed is not null)
        {
            var (roamableFile, localFile) = Splitter.Split(seed);
            new TypedJsonFile<FlintConfigFile>(roamable, StoreJsonContext.Default.FlintConfigFile).Save(roamableFile);
            new TypedJsonFile<FlintConfigFile>(local, StoreJsonContext.Default.FlintConfigFile).Save(localFile);
        }

        return await FlintConfigStore.CreateAsync(roamable, local, TestValidation.Validation,
            NullLoggerFactory.Instance.CreateLogger<FlintConfigStore>());
    }

    /// <summary>The synchronous gateway for fixtures whose constructor cannot await: the
    /// store is read when this returns.</summary>
    public static FlintConfigStore CreateStore(FlintConfigFile? seed = null) =>
        CreateStoreAsync(seed).GetAwaiter().GetResult();

    // Split is the store's own; it reads nothing, so one blank store serves every seed
    private static readonly FlintConfigStore Splitter = CreateStore();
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
        TestValidation.Validation, NullLoggerFactory.Instance);
}

/// <summary>What the manual migration does to cfg-only instance directories — fixtures run
/// it after writing instance.cfg so the fixture mirrors a migrated install (discovery lists
/// instance.json directories only; nothing reads the cfg at load time anymore).</summary>
internal static class TestLegacyConversion
{
    public static Task<LegacyInstanceConversion.Result> ConvertAsync(AbsolutePath instancesRoot) =>
        LegacyInstanceConversion.ConvertAsync([instancesRoot], TestInstanceEnvironment.Default());

    public static Task<bool> ConvertOneAsync(AbsolutePath instanceDir) =>
        LegacyInstanceConversion.ConvertOneAsync(instanceDir, TestInstanceEnvironment.Default());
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
        // the fixture's synchronous gateway: the read completes before the store is handed out
        return LauncherStateStore.CreateAsync(new AbsolutePath(Path.Combine(dir, "launcher-state.json")))
            .GetAwaiter().GetResult();
    }
}
