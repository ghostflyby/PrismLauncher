// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Core-level coverage tests: the C++-aligned config defaults (the record
// property defaults are the single source, read through the typed flint.json store; the
// batch retired the SettingsObject adapter view), the
// LaunchTask.parseXmlLogs wiring (LogParser behind the LaunchOptions.XmlLogParsing gate),
// the Http proxy/timeout hook application (NetConfigApplier) and the meta-cache eviction the
// DELETE /api/v1/meta-cache endpoint delegates to.

using System.Security.Cryptography;
using FlintLauncher.Core.Auth;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Launch;
using FlintLauncher.Core.Net;
using FlintLauncher.Core.Secrets;
using FlintLauncher.Core.Settings;
using FlintLauncher.ExternalApi.Flame;
using FlintLauncher.ExternalApi.Modrinth;
using FlintLauncher.ExternalApi.Paste;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TruePath;
using TruePath.SystemIo;
using Xunit;

namespace FlintLauncher.Tests;

public class CoverageFixCoreTests
{
    /// <summary>A fresh typed store over a temp flint.json: the resolved fold IS the record
    /// defaults, so the store's Get() observations are exactly the single-source defaults
    /// (the same key names the C++ registered).</summary>
    private static FlintConfigStore NewStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        // the fixture's synchronous gateway: the files are read when the store is returned
        return FlintConfigStore.CreateAsync(new AbsolutePath(Path.Combine(dir, "flint.json")),
            new AbsolutePath(Path.Combine(dir, ".local", "flint.json")), TestValidation.Validation,
            NullLoggerFactory.Instance.CreateLogger<FlintConfigStore>()).GetAwaiter().GetResult();
    }

    // ---------------------------------------------------------------- defaults

    [Fact]
    public async Task Global_Defaults_Match_Cpp_RegisterSettings()
    {
        var store = NewStore();

        // console (C++: ShowConsoleOnError/ConsoleOverflowStop true)
        Assert.True(Variant.AsBool(store.Get("ShowConsoleOnError")));
        Assert.True(Variant.AsBool(store.Get("ConsoleOverflowStop")));
        Assert.Equal(100000, Variant.AsInt(store.Get("ConsoleMaxLines")));
        // java (C++ default is the empty path; the automatic-java switches derive from it)
        Assert.Equal("", Variant.AsString(store.Get("JavaPath")));
        Assert.True(Variant.AsBool(store.Get("AutomaticJavaSwitch")));
        Assert.True(Variant.AsBool(store.Get("AutomaticJavaDownload")));
        Assert.False(Variant.AsBool(store.Get("IgnoreJavaWizard")));
        // the flag itself is an instance key (docs/reform/LAYERING.md section 3) — never
        // a launcher setting
        Assert.Null(FlintConfigKeys.Resolve("AutomaticJava"));
        // the runtime-state keys (UserAskedAboutAutomaticJavaDownload, the java probe
        // quintet, LastOfflinePlayerName, TotalPlayTime*) are NOT settings anymore —
        // launcher-state.json owns them (see LauncherStateStoreTests)
        Assert.Null(FlintConfigKeys.Resolve("UserAskedAboutAutomaticJavaDownload"));
        Assert.Null(FlintConfigKeys.Resolve("JavaSignature"));
        Assert.Null(FlintConfigKeys.Resolve("TotalPlayTime"));
        Assert.Null(FlintConfigKeys.Resolve("LastOfflinePlayerName"));
        // the secret trio is not a config member — the wire serves it from the store
        Assert.True(FlintConfigKeys.IsSecret("ProxyPass"));
        Assert.True(FlintConfigKeys.IsSecret("ModrinthToken"));
        Assert.True(FlintConfigKeys.IsSecret("FlameKeyOverride"));
        // memory (LowMemWarning true, MaxMemAlloc = defaultMaxJvmMem; PermGen died with
        // the Java <8 support floor)
        Assert.Equal(512, Variant.AsInt(store.Get("MinMemAlloc")));
        Assert.Equal(MemoryConfig.DefaultMaxMemAlloc, Variant.AsInt(store.Get("MaxMemAlloc")));
        Assert.Null(FlintConfigKeys.Resolve("PermGen"));
        Assert.True(Variant.AsBool(store.Get("LowMemWarning")));
        // network (NumberOfManualRetries/RequestTimeout/Proxy*)
        Assert.Equal(10, Variant.AsInt(store.Get("NumberOfConcurrentTasks")));
        Assert.Equal(6, Variant.AsInt(store.Get("NumberOfConcurrentDownloads")));
        Assert.Equal(1, Variant.AsInt(store.Get("NumberOfManualRetries")));
        Assert.Equal(60, Variant.AsInt(store.Get("RequestTimeout")));
        Assert.Equal("None", Variant.AsString(store.Get("ProxyType")));
        Assert.Equal("127.0.0.1", Variant.AsString(store.Get("ProxyAddr")));
        Assert.Equal(8080, Variant.AsInt(store.Get("ProxyPort")));
        Assert.Equal("", Variant.AsString(store.Get("ProxyUser")));
        // mirrors / overrides
        Assert.Equal("", Variant.AsString(store.Get("MetaURLOverride")));
        Assert.Equal("", Variant.AsString(store.Get("ResourceURLOverride")));
        Assert.Equal("", Variant.AsString(store.Get("LegacyFMLLibsURLOverride")));
        Assert.Equal("", Variant.AsString(store.Get("MSAClientIDOverride")));
        Assert.Equal("", Variant.AsString(store.Get("UserAgentOverride")));
        // folders (CentralModsDir is unregistered — the lookup resolves to null)
        Assert.Null(FlintConfigKeys.Resolve("CentralModsDir"));
        Assert.Equal("icons", Variant.AsString(store.Get("IconsDir")));
        Assert.Equal("skins", Variant.AsString(store.Get("SkinsDir")));
        Assert.Equal("java", Variant.AsString(store.Get("JavaDir")));
        Assert.False(string.IsNullOrEmpty(Variant.AsString(store.Get("DownloadsDir"))));
        // game time / modpack flow switches
        Assert.True(Variant.AsBool(store.Get("ShowGameTime")));
        Assert.True(Variant.AsBool(store.Get("ShowGlobalGameTime")));
        Assert.True(Variant.AsBool(store.Get("RecordGameTime")));
        Assert.True(Variant.AsBool(store.Get("DownloadGameFilesDuringInstanceCreation")));
        Assert.False(Variant.AsBool(store.Get("ModDependenciesDisabled")));
        Assert.False(Variant.AsBool(store.Get("SkipModpackUpdatePrompt")));
        Assert.False(Variant.AsBool(store.Get("ShowModIncompat")));
        // paste defaults (registerSettings "HACK" block: mclo.gs)
        Assert.Equal((int)PasteType.Mclogs, Variant.AsInt(store.Get("PastebinType")));
        Assert.Equal("", Variant.AsString(store.Get("PastebinCustomAPIBase")));

        // every registry key resolves (FlintConfigKeys) and the store round-trips a write
        // into the file its placement owns (LowMemWarning is machine-bound memory)
        await store.SetAsync("LowMemWarning", false);
        Assert.False(Variant.AsBool(store.Get("LowMemWarning")));
        Assert.True(store.LocalFilePath.ExistsFile());
        var reloaded = await FlintConfigStore.CreateAsync(store.FilePath, store.LocalFilePath, TestValidation.Validation,
            NullLoggerFactory.Instance.CreateLogger<FlintConfigStore>());
        Assert.NotNull(reloaded.Current.Memory.LowMemWarning);
        Assert.False(reloaded.Current.Memory.LowMemWarning.Value);
    }

    [Fact]
    public async Task DefaultMaxMemAlloc_Follows_The_SysInfo_Formula()
    {
        // SysInfo::defaultMaxJvmMem: total < 6 GiB -> total/1.5, else 4096; the port falls
        // back to 4096 when the RAM size is unknown
        var totalRam = HardwareInfo.TotalRamMiB();
        var expected = totalRam == 0 ? 4096 : totalRam < 6144UL ? (int)(totalRam / 1.5) : 4096;
        Assert.Equal(expected, MemoryConfig.DefaultMaxMemAlloc);
        Assert.InRange(MemoryConfig.DefaultMaxMemAlloc, 1, 4096);
    }

    // ------------------------------------------------------------ parseXmlLogs

    [Fact]
    public async Task XmlParsing_Disabled_Appends_Game_Lines_Raw()
    {
        // the gate is per-pipeline now (LaunchOptions.XmlLogParsing — the Web host turns it
        // on in the factory it builds), so the "off" behavior is the default fixture task
        using var fixture = new LaunchFixture();
        var instance = await fixture.CreateInstance();
        var task = fixture.CreateTask(instance);

        var xmlEvent = """
                       <log4j:event logger="net.minecraft" timestamp="1700000000" level="INFO" thread="Server thread"><log4j:Message>raw path</log4j:Message></log4j:event>
                       """;
        task.OnLogLine(xmlEvent, MessageLevel.StdOut);

        Assert.Contains(task.GetLogModel().Entries, e => e.Line == xmlEvent);
    }

    [Fact]
    public async Task XmlParsing_Enabled_Structures_Log4j_Events_And_Keeps_Plain_Lines()
    {
        using var fixture = new LaunchFixture();
        var instance = await fixture.CreateInstance();
        var task = fixture.CreateTask(instance, xmlLogParsing: true);

        task.OnLogLine("""
                       <log4j:event logger="net.minecraft.server" timestamp="1700000000" level="INFO" thread="Server thread"><log4j:Message>hello xml world</log4j:Message></log4j:event>
                       """, MessageLevel.StdOut);
        task.OnLogLine("plain game line", MessageLevel.StdOut);
        task.OnLogLine("launcher side line");

        var entries = task.GetLogModel().Entries;
        // the structured entry: [HH:mm:ss] [thread/LEVEL] [logger]: message, level from the event
        Assert.Contains(entries, e => e.Level == MessageLevel.Info &&
                                      e.Line.Contains("[Server thread/INFO] [net.minecraft.server]: hello xml world"));
        // plain lines stay separate entries (each line parses on its own)
        Assert.Contains(entries, e => e.Line == "plain game line");
        Assert.Contains(entries, e => e.Line == "launcher side line");
        // the raw XML did not leak into the model
        Assert.DoesNotContain(entries, e => e.Line.Contains("<log4j:event"));
    }

    [Fact]
    public async Task XmlParsing_Parse_Error_Falls_Back_To_Plain_Text()
    {
        using var fixture = new LaunchFixture();
        var instance = await fixture.CreateInstance();
        var task = fixture.CreateTask(instance, xmlLogParsing: true);

        // missing the required logger attribute -> parse error entry, line re-parsed plain
        task.OnLogLine("""
                       <log4j:event timestamp="1700000000" level="INFO"><log4j:Message>no logger</log4j:Message></log4j:event>
                       """, MessageLevel.StdOut);

        var entries = task.GetLogModel().Entries;
        Assert.Contains(entries, e => e.Level == MessageLevel.Error &&
                                      e.Line.StartsWith("[Log4j Parse Error]"));
    }

    // --------------------------------------------------- net config application

    [Fact]
    public async Task NetConfigApplier_Applies_Proxy_Retries_Timeout_And_Ua()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), $"flint-netcfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        try
        {
            // the host's own handler pair — private to this host, nothing process-wide to
            // restore
            var primary = new NetPrimaryHandler();
            var retry = new RetryHandler { InnerHandler = primary };

            var config = await FlintConfigStore.CreateAsync(new AbsolutePath(Path.Combine(dataDir, "flint.json")),
                new AbsolutePath(Path.Combine(dataDir, ".local", "flint.json")), TestValidation.Validation,
                NullLoggerFactory.Instance.CreateLogger<FlintConfigStore>());
            var secrets = await FileSecretStore.CreateAsync(new AbsolutePath(Path.Combine(dataDir, "secrets.json")));
            await config.SetAsync("ProxyType", "HTTP");
            await config.SetAsync("ProxyAddr", "10.1.2.3");
            await config.SetAsync("ProxyPort", 8118);
            await config.SetAsync("NumberOfManualRetries", 4);
            await config.SetAsync("RequestTimeout", 120);
            await config.SetAsync("UserAgentOverride", "Flint-NetCfg-Agent/9.9");

            new NetConfigApplier(config.Monitor, secrets, primary, retry,
                new ModrinthClient(), new FlameClient(), new AuthEndpointsOptions()).Apply();

            Assert.Equal(("HTTP", "10.1.2.3", 8118, "", ""), primary.Proxy);
            Assert.Equal(4, retry.MaxManualRetries);
            Assert.Equal(TimeSpan.FromSeconds(120), retry.RequestTimeout);
            Assert.Equal("Flint-NetCfg-Agent/9.9", primary.UserAgent);
        }
        finally
        {
            try
            {
                Directory.Delete(dataDir, recursive: true);
            }
            catch (DirectoryNotFoundException) { }
        }
    }

    [Fact]
    public async Task SetProxy_Bumps_The_Proxy_Version_Only_On_A_Proxy_Change()
    {
        var primary = new NetPrimaryHandler();
        primary.UserAgent = "Flint-Idempotent/1.0";
        var version = primary.ProxyVersion;
        // an identical proxy tuple -> no version bump (the transport keeps its handler, so
        // the connection pool survives a settings re-apply)
        primary.UserAgent = "Flint-Idempotent/2.0";
        Assert.Equal(version, primary.ProxyVersion);
        // a proxy change advances the version the transport swaps on
        primary.SetProxy("HTTP", "10.0.0.1", 8080, "", "");
        Assert.Equal(version + 1, primary.ProxyVersion);
    }

    // ------------------------------------------------------- meta cache eviction

    [Fact]
    public async Task MetaCache_EvictAll_Drops_Entries_And_Cached_Files()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flint-evict-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new HttpMetaCache(new AbsolutePath(Path.Combine(dir, "metacache.json")));
            cache.AddBase("general", new AbsolutePath(Path.Combine(dir, "cache")));
            Directory.CreateDirectory(Path.Combine(dir, "cache"));
            var file = Path.Combine(dir, "cache", "thing.bin");
            File.WriteAllBytes(file, [1, 2, 3]);

            var entry = new MetaEntry
            {
                BaseId = "general",
                RelativePath = "thing.bin",
                Md5Sum = Convert.ToHexString(MD5.HashData(await File.ReadAllBytesAsync(file)))
                    .ToLowerInvariant(),
            };
            entry.IsStale = false;
            Assert.True(cache.UpdateEntry(entry));
            Assert.NotNull(cache.GetEntry("general", "thing.bin"));

            Assert.True(cache.EvictAll());
            Assert.Null(cache.GetEntry("general", "thing.bin"));
            Assert.False(File.Exists(file));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (DirectoryNotFoundException) { }
        }
    }
}
