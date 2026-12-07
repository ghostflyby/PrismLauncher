// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Diagnostics;
using System.Text.Json;
using FlintLauncher.Core;
using FlintLauncher.Core.Auth;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Diagnostics;
using FlintLauncher.Core.Icons;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Launch;
using FlintLauncher.Core.Migration;
using FlintLauncher.Core.Net;
using FlintLauncher.Core.Secrets;
using FlintLauncher.Core.Skins;
using FlintLauncher.Core.State;
using FlintLauncher.Core.Validation;
using FlintLauncher.ExternalApi.AtLauncher;
using FlintLauncher.ExternalApi.Flame;
using FlintLauncher.ExternalApi.Ftb;
using FlintLauncher.ExternalApi.Imgur;
using FlintLauncher.ExternalApi.Modrinth;
using FlintLauncher.ExternalApi.Technic;
using FlintLauncher.Web.Endpoints;
using FlintLauncher.Web.Logging;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.OpenApi;
using FlintLauncher.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using TruePath;

// extension-method log events (HttpLog.Request/Probe) live in the Core Diagnostics namespace

namespace FlintLauncher.Web;

public static class WebHostBuilder
{
    /// <summary>Assembles the host and runs the start-time statements; completes once every
    /// store has read its files and the instance list is loaded — the returned application
    /// serves what is on disk.</summary>
    /// <remarks>An embedding host may pass <paramref name="transport"/> as the innermost HTTP
    /// handler so the shared client routes its traffic elsewhere while the stack above it
    /// (user agent, retries, timeouts) stays in place, and <paramref name="configureWebHost"/>
    /// to customize the underlying <see cref="IWebHostBuilder"/> before the application
    /// builds.</remarks>
    public static async Task<WebApplication> BuildWebApplicationAsync(string[] args,
        ModrinthClient? modrinth = null,
        FlameClient? flame = null,
        TechnicClient? technic = null,
        AtLauncherClient? atlauncher = null,
        FtbClient? ftb = null,
        AuthEndpointsOptions? auth = null,
        FlintPaths? paths = null,
        IReadOnlyList<AbsolutePath>? migrationSourceParents = null,
        HttpMessageHandler? transport = null,
        Action<IWebHostBuilder>? configureWebHost = null)
    {
        // the five-root layout; tests override to point InstallRoot (the jars/ lookup)
        // at a fixture root
        paths ??= ResolveFlintPaths(args);
        // fail-fast: five roots EnsureDir + writable probe; any unusable root refuses
        // startup with its name (no silent degradation, no half-assembled host)
        paths.EnsureUsable();
        // NOTE: the process working directory is NOT touched — every core path is explicit
        // (FlintPaths), so multiple hosts can coexist in one process (integration tests).

        // the API token never touches the disk — host injection (--api-token /
        // FLINT_API_TOKEN) wins, else a process-lifetime token is generated and logged at
        // startup; a pre-reform <dataRoot>/api-token leftover is dead weight and is removed
        ApiAuthService.RemoveLegacyTokenFile(paths.DataRoot);
        var apiAuth = ApiAuthService.Resolve(args);

        var builder = WebApplication.CreateSlimBuilder(args);
        configureWebHost?.Invoke(builder.WebHost);

        // diagnostics channel (Application.cpp:513-528 parity): level from --log-level /
        // FLINT_LOG_LEVEL (default Information), default console provider plus the rolling
        // state-root file; the core services log through this factory by injection
        // (the LaunchFactory / DI)
        builder.Logging.SetMinimumLevel(ResolveLogLevel(args));
        // the rolling file sink opens its writer IN ITS CONSTRUCTOR, so the provider instance
        // exists before the core assembly below — a mid-assembly crash gets its
        // last words into Flint-0.log through the catch around the assembly, instead of dying
        // before any log file write
        // the logs directory is materialized here: when it is unusable (a file occupying
        // the path, unwritable) the host degrades to console-only logging and says so on
        // stderr — the C++ fatal dialog became a diagnosable, non-fatal startup line. The
        // the assembly-crash handler below degrades with it (stderr instead of the
        // file sink), so a broken logs path can never hide a startup failure.
        RollingFileLoggerProvider? fileLogger = null;
        if (MaterializedDirectory.Ensure(paths.LogsDir) is { } logsDir)
        {
            fileLogger = new RollingFileLoggerProvider(logsDir);
            builder.Logging.AddProvider(fileLogger);
        }
        else
        {
            await Console.Error.WriteLineAsync(
                $"Flint: the logs directory '{paths.LogsDir.Value}' is unusable — console-only logging");
        }

        // the validation pipeline and its error-envelope face (docs/VALIDATION.md section
        // 5.2): the two AddValidation() registrations, the ApiErrorService, and the HTTP
        // JSON options (the resolver chain plus section 5.1's declaration-strict options)
        builder.Services.AddApiValidation();

        // machine-readable API surface: source-generated under Native AOT, served
        // unauthenticated next to /healthz as a discovery-plane artifact
        builder.Services.AddOpenApi("v1", ApiOpenApi.Configure);

        // the host owns the persistent client and its configuration carriers: the two
        // handlers hold the proxy/user agent/retries/timeout (the applier writes them), and
        // the client over their chain is what every caller threads through
        var primaryHandler = transport is null
            ? new NetPrimaryHandler()
            : new NetPrimaryHandler(transport);
        var retryHandler = new RetryHandler { InnerHandler = primaryHandler };
        var http = new HttpClient(retryHandler, disposeHandler: false)
        {
            // no total-duration timeout — the request executors carry the RequestTimeout
            // inactivity window instead
            Timeout = Timeout.InfiniteTimeSpan,
        };

        // ------------------------------------------------------------------ core assembly
        // The singletons a C++ Application object would own, built once against the resolved
        // roots. The order IS the dependency graph: platform clients over the shared
        // transport → the watch tenancy and its lock → secrets → state → the migration
        // decision store → the cache ledger → accounts. The container-service-backed roots
        // (config → dir settings → instances → icons/skins — they take FlintValidation and
        // the loggers, which exist only through the container's options pipeline) register
        // as factories and resolve after Build(); the assembly statements then run on the
        // resolved instances, in the same order as before (docs/VALIDATION.md section 4.4).
        // NOTHING here migrates: every migration (the flint-legacy remount, the INI config
        // projection, the instance.cfg conversion) is a user-triggered operation behind the
        // migration endpoints — the host boots on whatever layout it finds.
        InstanceMutationLock instanceLock;
        DirectorySpace watchSpace;
        FileSecretStore secrets;
        LauncherStateStore state;
        MigrationDecisionStore migrationDecisions;
        HttpMetaCache metaCache;
        AccountList accounts;
        ModrinthClient modrinthClient;
        FlameClient flameClient;
        TechnicClient technicClient;
        AtLauncherClient atLauncherClient;
        FtbClient ftbClient;
        ImgurClient imgurClient;
        AuthEndpointsOptions authOptions;
        try
        {
            // platform clients: the injected instances from the host factory, else defaults
            // over the shared client
            modrinthClient = modrinth ?? new ModrinthClient();
            authOptions = auth ?? new AuthEndpointsOptions { Http = http };
            flameClient = flame ?? new FlameClient();
            technicClient = technic ?? new TechnicClient();
            atLauncherClient = atlauncher ?? new AtLauncherClient();
            ftbClient = ftb ?? new FtbClient();
            // the imgur client carries the product's client id from the build configuration
            imgurClient = new ImgurClient(new ImgurClientOptions { ClientId = FlintConfig.Default.ImgurClientId });

            // the watched-directory tenancy: reconciles are serialized through the instance
            // lock — watch events arrive on threadpool threads and must not race endpoint
            // mutations of the instance list
            instanceLock = new InstanceMutationLock();
            watchSpace = new DirectorySpace(action =>
            {
                instanceLock.Wait();
                try
                {
                    action();
                }
                finally
                {
                    instanceLock.Release();
                }
            });

            // secrets: <data>/secrets.json (0600) — the secret trio (ProxyPass,
            // ModrinthToken, FlameKeyOverride) reads and writes here
            secrets = await FileSecretStore.CreateAsync(paths.SecretsFile);

            // state load: launcher-state.json (the migration projection writes state keys
            // into it when the user triggers it)
            state = await LauncherStateStore.CreateAsync(paths.LauncherStateFile);

            // per-source migration decision records: <state>/migration/<source>.json
            migrationDecisions = new MigrationDecisionStore(paths.MigrationDir);

            // the standard base table, registered exactly once before any use; the ledger
            // Load() runs with the other assembly statements after Build — the persisted
            // index restores, so existing entries do not re-download on every run
            metaCache = HttpMetaCache.ForRoots(paths, http);

            // accounts: <data>/accounts.json; the file path and the load run with the other
            // assembly statements after Build (construction is container-independent)
            accounts = new AccountList();
        }
        catch (Exception e)
        {
            // the file sink exists since before the assembly — the failure is diagnosable, not
            // unwritten; in the degraded (console-only) mode the same line goes to stderr.
            // Either way: fail-fast as before (no silent degradation, no half-booted host)
            if (fileLogger is { } sink)
            {
                sink.CreateLogger(LogCategories.Startup).LogError(e,
                    "runtime assembly failed — the process cannot start");
                sink.Dispose();
            }
            else
            {
                await Console.Error.WriteLineAsync(
                    "Flint: runtime assembly failed — the process cannot start: " + e.Message);
            }

            throw;
        }

        builder.Services.AddSingleton(FlintConfig.Default);
        // each assembled service is registered by its own type — a handler depends on the
        // members it uses, each injectable on its own
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(primaryHandler);
        builder.Services.AddSingleton(retryHandler);
        builder.Services.AddSingleton(http);
        // the container-service-backed roots (docs/VALIDATION.md section 4.4): factories
        // that resolve FlintValidation and the loggers from sp — those exist only through
        // the container's options pipeline, so the singletons cannot be built before Build().
        // The config store's files are read asynchronously, so the holder carries the store
        // the registrations below hand out; it is filled once the host is built and the
        // assembly statements read the files
        var configStore = new ConfigStoreHolder();
        builder.Services.AddSingleton(configStore);
        builder.Services.AddSingleton<FlintConfigStore>(sp =>
            sp.GetRequiredService<ConfigStoreHolder>().Store ??
            throw new InvalidOperationException("the config store is read before the host is built"));
        // the Options faces over the same store: the closed registrations win over the
        // host's open-generic ones, so IOptions/IOptionsSnapshot/IOptionsMonitor of the user
        // layer all hand the store's record (no binder, no Activator) and follow its changes
        builder.Services.AddSingleton<IOptionsFactory<FlintConfigFile>>(sp => sp.GetRequiredService<FlintConfigStore>());
        builder.Services.AddSingleton<IOptionsChangeTokenSource<FlintConfigFile>>(sp => sp.GetRequiredService<FlintConfigStore>());
        builder.Services.AddSingleton(sp => sp.GetRequiredService<FlintConfigStore>().Monitor);
        builder.Services.AddSingleton(sp => new ConfiguredDirs(paths, sp.GetRequiredService<FlintConfigStore>().Monitor));
        // the Options faces over the state stores too: IOptions, IOptionsSnapshot and
        // IOptionsMonitor of the state and secret records hand the stores' state and follow
        // its changes
        builder.Services.AddStateStore(state.Store);
        builder.Services.AddSingleton(state);
        builder.Services.AddStateStore(secrets.Store);
        builder.Services.AddSingleton<ISecretStore>(secrets);
        builder.Services.AddSingleton(migrationDecisions);
        builder.Services.AddSingleton(metaCache);
        // instance discovery over <data>/instances; the typed environment carries the user
        // flint.json layer, the validation engine and the loggers the instance-side stores
        // take (their type infos come from Core's StoreJsonContext), and discovered
        // instances also carry the cache, the state store and the launch-pipeline stamp
        builder.Services.AddSingleton(sp =>
        {
            var instanceDirs = MaterializedDirectory.Ensure(paths.InstancesDir)!;
            return new InstanceList(
                [instanceDirs],
                new InstanceEnvironment(
                    sp.GetRequiredService<IOptionsMonitor<FlintConfigFile>>(),
                    sp.GetRequiredService<FlintValidation>(),
                    sp.GetRequiredService<ILoggerFactory>()),
                paths.GroupsFile,
                [paths.InstgroupsFile, instanceDirs.Path / "instgroups.json"],
                storeRoot: paths.StoreRoot,
                metaCache: sp.GetRequiredService<HttpMetaCache>(),
                launcherState: sp.GetRequiredService<LauncherStateStore>());
        });
        builder.Services.AddSingleton(instanceLock);
        // the watch tenancy itself: embedding hosts and tests reconcile it synchronously
        // (Pulse) instead of waiting on watcher timing
        builder.Services.AddSingleton(watchSpace);
        // icon library and local skin library over their dir-kind settings
        builder.Services.AddSingleton(sp => new IconPool(MaterializedDirectory.Ensure(sp.GetRequiredService<ConfiguredDirs>().IconsDir)!));
        builder.Services.AddSingleton(sp => new SkinsLibrary(MaterializedDirectory.Ensure(sp.GetRequiredService<ConfiguredDirs>().SkinsDir)!));
        builder.Services.AddSingleton(accounts);
        builder.Services.AddSingleton(modrinthClient);
        builder.Services.AddSingleton(flameClient);
        builder.Services.AddSingleton(technicClient);
        builder.Services.AddSingleton(atLauncherClient);
        builder.Services.AddSingleton(ftbClient);
        builder.Services.AddSingleton(imgurClient);
        builder.Services.AddSingleton(authOptions);
        builder.Services.AddSingleton<FlintTaskRegistry>();
        builder.Services.AddSingleton<DeviceCodeSessionStore>();
        builder.Services.AddSingleton<JavaScanService>();
        builder.Services.AddSingleton<PrismImportCompletion>();
        // the migration planning gate: the candidates the read/planning endpoints accept
        // (tests inject a sandbox root through migrationSourceParents)
        builder.Services.AddSingleton(new PrismSourceCatalog(
            paths, migrationDecisions, migrationSourceParents ?? PrismSourceDetector.DefaultParents()));
        builder.Services.AddSingleton<NetConfigApplier>();
        builder.Services.AddSingleton<DirSettingsApplier>();
        builder.Services.AddSingleton(apiAuth);
        builder.Services.AddHostedService<AccountRefreshService>();

        // the launch pipeline's composition point (the C++ APPLICATION singleton's launch
        // half): the globals registered above, the logger factory and the config/dirs faces
        // from the app services (they only exist after Build — hence the factory). The
        // launch endpoints inject it.
        builder.Services.AddSingleton(sp => new LaunchFactory(
            paths, sp.GetRequiredService<ILoggerFactory>(), http,
            // the C++ LaunchTask always parses log4j XML events out of the game output
            // (LaunchTask::parseXmlLogs); the port keeps it behind an opt-in gate for
            // pure-core consumers and this host turns it on
            new LaunchOptions(XmlLogParsing: true),
            config: sp.GetRequiredService<FlintConfigStore>().Monitor,
            dirs: sp.GetRequiredService<ConfiguredDirs>(),
            auth: authOptions));

        var app = builder.Build();
        var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();

        // the assembly statements the pre-Build phase could not run: the container-backed
        // singletons only exist after Build, so their resolution and the load/watch wiring
        // run here, in the order it ran before (docs/VALIDATION.md section 4.4) — inside
        // the block that logs and rethrows an assembly failure (fail-fast startup and the
        // startup failure log stay)
        FlintConfigStore config;
        IconPool icons;
        SkinsLibrary skins;
        try
        {
            // the dependency order: config → dir settings → instances (their environment
            // rides the store's monitor) → icons/skins
            config = await FlintConfigStore.CreateAsync(paths.ConfigFile, paths.DataLocalConfigFile,
                app.Services.GetRequiredService<FlintValidation>(),
                loggerFactory.CreateLogger<FlintConfigStore>());
            configStore.Store = config;

            // the launcher's own layout evolves automatically at start
            // (docs/reform/LAYERING.md section 8), before anything reads the config
            // further: no watcher is attached yet (the writes raise no reload echo) and the
            // settings subscription below is built afterwards (its first apply reads the
            // evolved values). A failed pass is a warning, never an assembly failure — the
            // pre-layering layout runs fine, the seal stays unwritten, the INI projection
            // stays gated off, and the next start (or a user-triggered run) retries
            var startupLog = loggerFactory.CreateLogger(LogCategories.Startup);
            try
            {
                foreach (var value in await FlintLayeringEvolution.RunAsync(config, migrationDecisions))
                {
                    startupLog.LogWarning(
                        "the legacy value '{Key}={Value}' of flint.json was not carried over the raw layer, its setting keeps its previous value: {Reason}",
                        value.Key, value.Value, value.Reason);
                }
            }
            catch (Exception e)
            {
                startupLog.LogWarning(e,
                    "the launcher config layout did not evolve to the raw layer; the next start retries");
            }

            app.Services.GetRequiredService<ConfiguredDirs>();
            var instances = app.Services.GetRequiredService<InstanceList>();

            // the instance half of the start evolution (docs/reform/LAYERING.md section 8):
            // every instance directory whose descriptor carries no format version moves to
            // the current layout BEFORE LoadList constructs the adapters — a pass that keeps
            // the already-discovered instances (soft reload, no adapter rebuild) would leave
            // the loaded stores as blank snapshots whose next writes erase the evolved files
            // (a settings write clearing the settings files the evolution landed, an
            // identity write over the version stamp it laid). It runs inside the instance
            // lock and before any watcher is attached (its writes raise no reload echo);
            // one failing directory is logged inside the pass and the start continues — the
            // directory stays unversioned and the next start retries it
            try
            {
                await instanceLock.WaitAsync();
                try
                {
                    var evolved = await InstanceLayoutEvolution.EvolveAsync(instances.InstanceDirs, instances.Environment);
                    foreach (var value in evolved.Rejected)
                    {
                        startupLog.LogWarning(
                            "the legacy value '{Key}' of {Source} was not carried over the settings files, its setting keeps its previous value: {Reason}",
                            value.Key, value.Source, value.Reason);
                    }
                }
                finally
                {
                    instanceLock.Release();
                }
            }
            catch (Exception e)
            {
                startupLog.LogWarning(e,
                    "the instance directories did not evolve to the current layout; the next start retries");
            }

            icons = app.Services.GetRequiredService<IconPool>();
            skins = app.Services.GetRequiredService<SkinsLibrary>();

            // the ledger Load(): the persisted index restores, so existing entries do not
            // re-download on every run
            metaCache.Load();

            await instances.LoadListAsync();
            await instances.EnsureGroupsLoadedAsync();
            // external changes to the instance roots reload the list (coalesced, serialized
            // through the instance lock) instead of waiting for a caller
            instances.AttachWatcher(watchSpace);
            // the same tenancy for flint.json: an external edit reloads the user layer (the
            // store's own writes resolve to the current snapshot and fire nothing)
            config.AttachWatcher(watchSpace);

            icons.AttachWatcher(watchSpace);
            skins.AttachWatcher(watchSpace);
            // a rename/move of a watched root re-points the dir-kind models
            watchSpace.TenantMoved += (oldDir, newDir) =>
            {
                if (oldDir == icons.IconsDir)
                {
                    icons.SetIconsDir(newDir);
                }

                if (oldDir == skins.SkinsDir)
                {
                    skins.SetSkinsDir(newDir);
                }
            };

            // accounts: <data>/accounts.json, autosaved on every change
            accounts.SetListFilePath(paths.AccountsFile, enableAutosave: true);
            accounts.LoadList();
        }
        catch (Exception e)
        {
            // the file sink exists since before the assembly — the failure is diagnosable, not
            // unwritten; in the degraded (console-only) mode the same line goes to stderr.
            // Either way: fail-fast as before (no silent degradation, no half-booted host)
            if (fileLogger is { } sink)
            {
                sink.CreateLogger(LogCategories.Startup).LogError(e,
                    "runtime assembly failed — the process cannot start");
                sink.Dispose();
            }
            else
            {
                await Console.Error.WriteLineAsync(
                    "Flint: runtime assembly failed — the process cannot start: " + e.Message);
            }

            throw;
        }

        // proxy / NumberOfManualRetries / RequestTimeout / UserAgentOverride reach the
        // shared Http stack now, and again on every committed change of the user layer (a
        // /settings write, the import completion, an external edit of flint.json); the
        // dir-kind models re-point the same way. A failing re-apply is logged here — the
        // writer that committed the change is not the place to throw it back into.
        var netConfig = app.Services.GetRequiredService<NetConfigApplier>();
        var dirSettings = app.Services.GetRequiredService<DirSettingsApplier>();
        netConfig.Apply();
        var settingsLog = loggerFactory.CreateLogger(LogCategories.Settings);
        var configSubscription = config.Monitor.OnChange(_ =>
        {
            try
            {
                netConfig.Apply();
                dirSettings.Apply();
            }
            catch (Exception e)
            {
                settingsLog.LogWarning(e, "re-applying the changed settings onto the live services failed");
            }
        });

        // the assembled services with deferred shutdown work: the settings subscription
        // detaches, the watch tenancy stops its watchers, the metacache ledger flushes its
        // pending write (the 30s timer) so shutdown after activity does not cost re-hashes
        // and revalidations on the next start. One callback in this order — the watchers
        // must not fire into a flushed ledger.
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            configSubscription?.Dispose();
            watchSpace.Dispose();
            metaCache.Dispose();
        });

        // a generated token exists only in this process — announce it once at startup
        // (Information, single line) so the host's client can pick it up; nothing is written
        if (apiAuth is { Enabled: true, TokenGenerated: true })
        {
            loggerFactory.CreateLogger(LogCategories.ApiAuth).LogInformation(
                "Flint API token (temporary, process-lifetime): {Token}", apiAuth.Token);
        }

        // resolve the launch factory eagerly — its construction is the last piece of the
        // composition, and failing here beats failing at the first launch request
        _ = app.Services.GetRequiredService<LaunchFactory>();

        // request log, outermost so the status is final (the error middleware below may
        // rewrite it to 500); health probes log at Debug to keep the default view readable
        var httpLog = loggerFactory.CreateLogger(LogCategories.Http);
        app.Use(async (context, next) =>
        {
            var start = Stopwatch.GetTimestamp();
            await next(context);
            var path = context.Request.Path.Value ?? "";
            if (path == "/healthz")
            {
                httpLog.Probe(context.Request.Method, path, context.Response.StatusCode,
                    Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            else
            {
                httpLog.Request(context.Request.Method, path, context.Response.StatusCode,
                    Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        });

        // uniform {"error":{...}} body for unhandled faults
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (Exception ex)
            {
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = 500;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(
                        JsonSerializer.Serialize(
                            new ApiErrorEnvelope(new ErrorResponse("internal_error", ex.Message)),
                            FlintJsonContext.Default.ApiErrorEnvelope));
                }
            }
        });

        // the token gate inside the request log and the error middleware, so a 401 keeps
        // its log line and lands in the envelope on an unhandled fault too; ahead of the
        // endpoints so an unauthenticated request is 401 before any rule runs
        app.UseApiAuth(apiAuth);

        app.MapOpenApi();

        app.MapGet("/healthz", () => Results.Ok(new HealthResponse("ok")))
            .WithTags("Meta")
            .Produces<HealthResponse>();

        var api = app.MapGroup("/api/v1");
        api.MapGet("/info", ([FromServices] FlintConfig activeConfig) => new InfoResponse(
                activeConfig.LauncherDisplayName,
                activeConfig.PrintableVersionString(),
                activeConfig.UserAgent,
                activeConfig.MetaUrl,
                activeConfig.JavaDownloaderEnabled))
            .WithTags("Meta");

        api.MapInstances();
        api.MapLaunch();
        api.MapTasks();
        api.MapAccounts();
        api.MapSkinLibrary(); // the local skin library (apply composes SkinUpload)
        api.MapMisc();
        api.MapModPlatform();
        api.MapInstanceContent();
        api.MapComponents();
        api.MapExport();
        api.MapManagedPack();
        api.MapSettingsAndIcons();
        api.MapMigration();
        api.MapStore(); // the /store completeness derivation surface

        return app;
    }

    /// <summary>Three-layer root resolution. The platform defaults come from FlintPaths
    /// (the single absorption point); a home flag (--home-dir=X / FLINT_HOME) re-anchors all
    /// five roots at X/{config,data,store,cache,state} — the only implicit-derivation site;
    /// a precise flag (--config-dir/--data-dir/--store-dir/--cache-dir/--state-dir, each
    /// with its FLINT_*_DIR env) overrides exactly its own root, zero sibling implication.
    /// Precedence: precise > home > platform default; within a layer CLI beats env, and the
    /// last occurrence of a flag wins. NOTE: --data-dir names the precise data root —
    /// the old "total directory" usage is --home-dir.</summary>
    public static FlintPaths ResolveFlintPaths(string[] args)
    {
        var config = FlintPaths.PlatformDefaultConfigRoot();
        var data = FlintPaths.PlatformDefaultDataRoot();
        var store = FlintPaths.PlatformDefaultStoreRoot();
        var cache = FlintPaths.PlatformDefaultCacheRoot();
        var state = FlintPaths.PlatformDefaultStateRoot();

        var home = FlagValue(args, "--home-dir", "FLINT_HOME");
        if (home is { } homeRoot)
        {
            config = homeRoot / "config";
            data = homeRoot / "data";
            store = homeRoot / "store";
            cache = homeRoot / "cache";
            state = homeRoot / "state";
        }

        AbsolutePath configRoot = FlagValue(args, "--config-dir", "FLINT_CONFIG_DIR") ?? config;
        AbsolutePath dataRoot = FlagValue(args, "--data-dir", "FLINT_DATA_DIR") ?? data;
        AbsolutePath storeRoot = FlagValue(args, "--store-dir", "FLINT_STORE_DIR") ?? store;
        AbsolutePath cacheRoot = FlagValue(args, "--cache-dir", "FLINT_CACHE_DIR") ?? cache;
        AbsolutePath stateRoot = FlagValue(args, "--state-dir", "FLINT_STATE_DIR") ?? state;
        var roots = new FlintPaths()
        {
            ConfigRoot = configRoot,
            DataRoot = dataRoot,
            StoreRoot = storeRoot,
            CacheRoot = cacheRoot,
            StateRoot = stateRoot,
        };

        // home mode records its origin so the flint-legacy probe can find the
        // pre-reform flat files at the home root (the fresh X/data child cannot)
        return roots with
        {
            HomeRoot = home,
        };
    }

    /// <summary>The last occurrence of &lt;flag&gt; &lt;value&gt; / &lt;flag&gt;=&lt;value&gt;
    /// wins, else &lt;envName&gt; when non-empty; the result is made absolute. Null when
    /// neither layer speaks.</summary>
    private static AbsolutePath? FlagValue(string[] args, string flag, string envName)
    {
        string? value = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == flag && i + 1 < args.Length)
            {
                value = args[i + 1];
            }
            else if (args[i].StartsWith(flag + "=", StringComparison.Ordinal))
            {
                value = args[i][(flag.Length + 1)..];
            }
        }

        if (value is null)
        {
            var env = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(env))
            {
                value = env;
            }
        }

        return value is null ? null : new AbsolutePath(Path.GetFullPath(value));
    }

    /// <summary>--log-level &lt;level&gt; (or --log-level=&lt;level&gt;) wins, then
    /// FLINT_LOG_LEVEL, then Information. Accepts the LogLevel names plus the common
    /// aliases info/warn; an unrecognized value falls back to Information silently (the
    /// alternative — refusing to start over a logging flag — hurts more than it helps).</summary>
    public static LogLevel ResolveLogLevel(string[] args)
    {
        string? raw = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--log-level" && i + 1 < args.Length)
            {
                raw = args[i + 1];
            }
            else if (args[i].StartsWith("--log-level=", StringComparison.Ordinal))
            {
                raw = args[i]["--log-level=".Length..];
            }
        }

        raw ??= Environment.GetEnvironmentVariable("FLINT_LOG_LEVEL");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return LogLevel.Information;
        }

        raw = raw.Trim() switch
        {
            "info" or "INFO" => nameof(LogLevel.Information),
            "warn" or "WARN" => nameof(LogLevel.Warning),
            _ => raw.Trim(),
        };
        return Enum.TryParse<LogLevel>(raw, ignoreCase: true, out var level) ? level : LogLevel.Information;
    }

    /// <summary>Carries the config store from the assembly statements to the registrations,
    /// which resolve it only after the host is built.</summary>
    private sealed class ConfigStoreHolder
    {
        public FlintConfigStore? Store { get; set; }
    }
}
