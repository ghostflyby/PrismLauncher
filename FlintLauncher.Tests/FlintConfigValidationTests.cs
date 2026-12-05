// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the configuration-record rules (docs/VALIDATION.md section 4.2) — the user layer
// (FlintConfigFile) and the instance layer (InstanceSettingsFile) bind a rule to a set value
// only (unset/null passes), the resolved defaults satisfy every rule, and each failure
// reports its camelCase member path.

using FlintLauncher.Core.Config;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FlintLauncher.Tests;

public class FlintConfigValidationTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public FlintConfigValidationTests()
    {
        var services = new ServiceCollection();
        services.AddFlintValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    // ---------------------------------------------------------------- unset and defaults

    [Fact]
    public void An_All_Unset_User_Layer_Passes_Every_Rule()
    {
        // every scalar null = "not set at this layer": no rule sees a value
        var outcome = Validation.Validate(new FlintConfigFile());

        Assert.True(outcome.Succeeded);
        Assert.Empty(outcome.Failures);
    }

    [Fact]
    public void An_All_Unset_Instance_Layer_Passes_Every_Rule()
    {
        var outcome = Validation.Validate(InstanceSettingsFile.Default());

        Assert.True(outcome.Succeeded);
        Assert.Empty(outcome.Failures);
    }

    [Fact]
    public void The_User_Layer_Defaults_Pass_Every_Rule()
    {
        Assert.True(Validation.Validate(FlintConfigFile.Default()).Succeeded);
    }

    // ----------------------------------------------------------------------------- memory

    [Fact]
    public void Memory_Allocation_Accepts_The_Limits()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Memory = new MemoryConfig { MinMemAlloc = 8, MaxMemAlloc = 1048576 },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void MinMemAlloc_Outside_8_To_1048576_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Memory = new MemoryConfig { MinMemAlloc = 4 },
        });

        Assert.Equal(["memory.minMemAlloc"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void MaxMemAlloc_Outside_8_To_1048576_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Memory = new MemoryConfig { MaxMemAlloc = 1048577 },
        });

        Assert.Equal(["memory.maxMemAlloc"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void MaxMemAlloc_Below_MinMemAlloc_Fails_Once_Both_Are_Set()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Memory = new MemoryConfig { MinMemAlloc = 4096, MaxMemAlloc = 512 },
        });

        Assert.Equal(["memory.maxMemAlloc"], outcome.Failures.Select(static f => f.Member));
    }

    [Theory]
    [InlineData(4096, null)]
    [InlineData(null, 512)]
    public void The_Memory_Pair_Is_Not_Compared_While_One_Side_Is_Unset(int? minimum, int? maximum)
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Memory = new MemoryConfig { MinMemAlloc = minimum, MaxMemAlloc = maximum },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void The_Instance_Layer_Carries_No_Memory_Pair_Rule()
    {
        // the instance layer is a raw layer: it cannot see the values it inherits, so the
        // pair is compared over the resolved user layer only
        var outcome = Validation.Validate(new InstanceSettingsFile
        {
            Launch = new InstanceLaunchConfig
            {
                Memory = new InstanceMemoryConfig { MinMemAlloc = 4096, MaxMemAlloc = 512 },
            },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void Instance_Memory_Accepts_The_Limits()
    {
        var outcome = Validation.Validate(new InstanceSettingsFile
        {
            Launch = new InstanceLaunchConfig
            {
                Memory = new InstanceMemoryConfig { MinMemAlloc = 8, MaxMemAlloc = 1048576 },
            },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void Instance_MinMemAlloc_Outside_8_To_1048576_Fails()
    {
        var outcome = Validation.Validate(new InstanceSettingsFile
        {
            Launch = new InstanceLaunchConfig
            {
                Memory = new InstanceMemoryConfig { MinMemAlloc = 0 },
            },
        });

        Assert.Equal(["launch.memory.minMemAlloc"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void Instance_MaxMemAlloc_Outside_8_To_1048576_Fails()
    {
        var outcome = Validation.Validate(new InstanceSettingsFile
        {
            Launch = new InstanceLaunchConfig
            {
                Memory = new InstanceMemoryConfig { MaxMemAlloc = -512 },
            },
        });

        Assert.Equal(["launch.memory.maxMemAlloc"], outcome.Failures.Select(static f => f.Member));
    }

    // ------------------------------------------------------------------------------ proxy

    [Theory]
    [InlineData("Default")]
    [InlineData("None")]
    [InlineData("HTTP")]
    [InlineData("SOCKS5")]
    public void ProxyType_Accepts_The_Four_Proxy_Modes(string proxyType)
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Proxy = new ProxyConfig { ProxyType = proxyType },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void ProxyType_Outside_The_Value_Set_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Proxy = new ProxyConfig { ProxyType = "gopher" },
        });

        Assert.Equal(["proxy.proxyType"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void ProxyPort_Accepts_The_Boundaries()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Proxy = new ProxyConfig { ProxyPort = 65535 },
        });

        Assert.True(outcome.Succeeded);
        Assert.True(Validation.Validate(new FlintConfigFile
        {
            Proxy = new ProxyConfig { ProxyPort = 0 },
        }).Succeeded);
    }

    [Fact]
    public void ProxyPort_Outside_0_To_65535_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Proxy = new ProxyConfig { ProxyPort = 70000 },
        });

        Assert.Equal(["proxy.proxyPort"], outcome.Failures.Select(static f => f.Member));
    }

    // --------------------------------------------------------------------------- launcher

    [Fact]
    public void NumberOfConcurrentTasks_Of_1_Passes()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Launcher = new LauncherConfig { NumberOfConcurrentTasks = 1 },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void NumberOfConcurrentTasks_Below_1_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Launcher = new LauncherConfig { NumberOfConcurrentTasks = 0 },
        });

        Assert.Equal(["launcher.numberOfConcurrentTasks"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void NumberOfConcurrentDownloads_Of_1_Passes()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Launcher = new LauncherConfig { NumberOfConcurrentDownloads = 1 },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void NumberOfConcurrentDownloads_Below_1_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Launcher = new LauncherConfig { NumberOfConcurrentDownloads = 0 },
        });

        Assert.Equal(["launcher.numberOfConcurrentDownloads"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void NumberOfManualRetries_Of_0_Passes()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Launcher = new LauncherConfig { NumberOfManualRetries = 0 },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void NumberOfManualRetries_Below_0_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Launcher = new LauncherConfig { NumberOfManualRetries = -1 },
        });

        Assert.Equal(["launcher.numberOfManualRetries"], outcome.Failures.Select(static f => f.Member));
    }

    [Theory]
    [InlineData("Name")]
    [InlineData("LastLaunch")]
    [InlineData("Playtime")]
    public void InstSortMode_Accepts_The_Three_Orderings(string sortMode)
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Launcher = new LauncherConfig { InstSortMode = sortMode },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void InstSortMode_Outside_The_Value_Set_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Launcher = new LauncherConfig { InstSortMode = "Size" },
        });

        Assert.Equal(["launcher.instSortMode"], outcome.Failures.Select(static f => f.Member));
    }

    [Theory]
    [InlineData("AskEverytime")]
    [InlineData("PhysicalDir")]
    [InlineData("MetadataOnly")]
    public void InstRenamingMode_Accepts_The_Three_Renaming_Modes(string renamingMode)
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Launcher = new LauncherConfig { InstRenamingMode = renamingMode },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void InstRenamingMode_Outside_The_Value_Set_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Launcher = new LauncherConfig { InstRenamingMode = "Never" },
        });

        Assert.Equal(["launcher.instRenamingMode"], outcome.Failures.Select(static f => f.Member));
    }

    // ------------------------------------------------------------------------ console/window

    [Fact]
    public void ConsoleMaxLines_Accepts_The_Limits()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Console = new ConsoleConfig { ConsoleMaxLines = 10000 },
        });

        Assert.True(outcome.Succeeded);
        Assert.True(Validation.Validate(new FlintConfigFile
        {
            Console = new ConsoleConfig { ConsoleMaxLines = 1000000 },
        }).Succeeded);
    }

    [Fact]
    public void ConsoleMaxLines_Outside_10000_To_1000000_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Console = new ConsoleConfig { ConsoleMaxLines = 100 },
        });

        Assert.Equal(["console.consoleMaxLines"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void Window_Size_Of_1_Passes()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Window = new WindowConfig { MinecraftWinWidth = 1, MinecraftWinHeight = 1 },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void MinecraftWinWidth_Below_1_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Window = new WindowConfig { MinecraftWinWidth = 0 },
        });

        Assert.Equal(["window.minecraftWinWidth"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void MinecraftWinHeight_Below_1_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Window = new WindowConfig { MinecraftWinHeight = 0 },
        });

        Assert.Equal(["window.minecraftWinHeight"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void Instance_Window_Size_Of_1_Passes()
    {
        var outcome = Validation.Validate(new InstanceSettingsFile
        {
            Launch = new InstanceLaunchConfig
            {
                Window = new InstanceWindowConfig { MinecraftWinWidth = 1, MinecraftWinHeight = 1 },
            },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void Instance_Window_Size_Below_1_Fails_Both_Members()
    {
        var outcome = Validation.Validate(new InstanceSettingsFile
        {
            Launch = new InstanceLaunchConfig
            {
                Window = new InstanceWindowConfig { MinecraftWinWidth = 0, MinecraftWinHeight = 0 },
            },
        });

        Assert.Equal(["launch.window.minecraftWinHeight", "launch.window.minecraftWinWidth"],
            outcome.Failures.Select(static f => f.Member).Order());
    }

    // ----------------------------------------------------------------------------- mirror

    [Fact]
    public void Mirror_Overrides_Accept_Absolute_Http_Urls()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Mirror = new MirrorConfig
            {
                MetaUrlOverride = "https://meta.example.com/index",
                ResourceUrlOverride = "http://resources.example.com/assets",
                LegacyFmlLibsUrlOverride = "https://files.example.com/fmllibs",
            },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void Mirror_Overrides_Accept_The_Empty_Reset_Default()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Mirror = new MirrorConfig
            {
                MetaUrlOverride = "",
                ResourceUrlOverride = "",
                LegacyFmlLibsUrlOverride = "",
            },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void MetaUrlOverride_Fails_For_A_Relative_Value()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Mirror = new MirrorConfig { MetaUrlOverride = "meta.example.com/index" },
        });

        Assert.Equal(["mirror.metaUrlOverride"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void ResourceUrlOverride_Fails_For_A_Non_Http_Scheme()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Mirror = new MirrorConfig { ResourceUrlOverride = "ftp://resources.example.com" },
        });

        Assert.Equal(["mirror.resourceUrlOverride"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void LegacyFmlLibsUrlOverride_Fails_For_Text_That_Is_No_Url()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Mirror = new MirrorConfig { LegacyFmlLibsUrlOverride = "not a url" },
        });

        Assert.Equal(["mirror.legacyFmlLibsUrlOverride"], outcome.Failures.Select(static f => f.Member));
    }

    // --------------------------------------------------------------------------------- api

    [Fact]
    public void MsaClientIdOverride_Accepts_A_Uuidv4()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Api = new ApiConfig { MsaClientIdOverride = "1f2e3d4c-5b6a-4c7d-8e9f-0a1b2c3d4e5f" },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void MsaClientIdOverride_Accepts_The_Empty_Value()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Api = new ApiConfig { MsaClientIdOverride = "" },
        });

        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public void MsaClientIdOverride_Fails_Outside_The_Uuidv4_Shape()
    {
        // a version-1 uuid and an uppercase variant nibble both miss the anchored shape
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Api = new ApiConfig { MsaClientIdOverride = "1f2e3d4c-5b6a-1c7d-8e9f-0a1b2c3d4e5f" },
        });

        Assert.Equal(["api.msaClientIdOverride"], outcome.Failures.Select(static f => f.Member));
    }

    [Fact]
    public void PastebinType_Accepts_The_Provider_Indexes()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Api = new ApiConfig { PastebinType = 0 },
        });

        Assert.True(outcome.Succeeded);
        Assert.True(Validation.Validate(new FlintConfigFile
        {
            Api = new ApiConfig { PastebinType = 3 },
        }).Succeeded);
    }

    [Fact]
    public void PastebinType_Outside_0_To_3_Fails()
    {
        var outcome = Validation.Validate(new FlintConfigFile
        {
            Api = new ApiConfig { PastebinType = 4 },
        });

        Assert.Equal(["api.pastebinType"], outcome.Failures.Select(static f => f.Member));
    }
}
