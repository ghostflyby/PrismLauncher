// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: POST /migration/prism and /migration/prism/decline request rules and the checks
// that stay in the handlers. The source rules live on the request records (docs/VALIDATION.md
// section 5.4), the plan query's mode is a ruled string and the POST body's mode an enum
// the body binds: a failure is the section 5.3 invalid_request envelope keyed on the
// member, and the accepted shapes keep their trimmed, case-insensitive matching. The
// guards that stay in the handlers: an UNKNOWN source directory files NO
// decision record (the old "prism" fallback key let a ~/prism-backup style import/decline
// seal the canonical PrismLauncher source's key away), the detected-candidate gate of the
// planning views, and the C++ existing-data protection (Application.cpp:2029/2055
// "Migration was skipped, due to existing data" — post-reform keyed on the config root's
// flint.json; the dry-run preview stays open above the protection).

using System.Net;
using System.Text.Json;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using TruePath;
using Xunit;

namespace FlintLauncher.Tests;

/// <summary>The migration request records' rules, host-free (docs/VALIDATION.md section 8).</summary>
public sealed class MigrationRequestRuleTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public MigrationRequestRuleTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApiValidation();
        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation => _provider.GetRequiredService<FlintValidation>();

    // a fully qualified path named like the canonical Prism launcher directory: the
    // accepted source shape on every OS
    private static string KnownSource() => Path.Combine(Path.GetTempPath(), "PrismLauncher");

    [Fact]
    public void The_Plan_Query_Mode_Matches_Trimmed_Case_Insensitive_And_Takes_Empty_As_The_Default()
    {
        // a query value binds no converter: the rule keeps the matching the POST body's
        // enum reads with (WireEnumBindingTests), and the empty value the default covers
        foreach (var mode in new[] { "cow", " MOVE ", "copy", "" })
        {
            Assert.True(Validation.Validate(new PrismPlanQuery(mode)).Succeeded, mode);
        }

        var failure = Assert.Single(Validation.Validate(new PrismPlanQuery("zip")).Failures);
        Assert.Equal("mode", failure.Member);
    }

    [Fact]
    public void A_Relative_Source_Fails_On_The_Source_Member()
    {
        // the directory name is a known launcher one, so only the parse rule refuses it
        var failure = Assert.Single(
            Validation.Validate(new PrismImportRequest("PrismLauncher", false)).Failures);
        Assert.Equal("source", failure.Member);
    }

    [Fact]
    public void An_Unknown_Launcher_Directory_Fails_On_The_Source_Member()
    {
        // fully qualified, but "prism-backup" is no launcher data directory — the guard
        // that keeps an unrelated directory from sealing a canonical source's key
        var backup = Path.Combine(Path.GetTempPath(), "prism-backup");

        var failure = Assert.Single(
            Validation.Validate(new PrismImportRequest(backup, false)).Failures);
        Assert.Equal("source", failure.Member);

        var decline = Assert.Single(
            Validation.Validate(new PrismDeclineRequest(backup)).Failures);
        Assert.Equal("source", decline.Member);
    }

    [Fact]
    public void The_Accepted_Shapes_Pass()
    {
        // the source is fully qualified and named like a launcher directory
        Assert.True(Validation.Validate(new PrismImportRequest(KnownSource(), false)).Succeeded);
        Assert.True(Validation.Validate(new PrismDeclineRequest(KnownSource())).Succeeded);
        // the decline matches the directory name only: a relative path carrying a known
        // launcher directory's name passes (the decline carries no parse rule)
        Assert.True(Validation.Validate(new PrismDeclineRequest("PrismLauncher")).Succeeded);
    }
}

public class MigrationApiTests
{
    private static string TempRoot() =>
        Path.Combine(Path.GetTempPath(), $"flint-mig-api-{Guid.NewGuid():N}");

    /// <summary>A synthetic Prism-family source with importable content, named like a real
    /// launcher directory under <paramref name="root"/>. Carries a whitelisted DIRECTORY that
    /// Flint does not pre-create at startup (mods/ — unlike instances/icons, which the host
    /// assembly creates and the import therefore reports as DestinationExists per its
    /// idempotent top-level skip semantics) plus the config file.</summary>
    private static string MakePrismSource(string root, string dirName = "PrismLauncher",
        string configFile = "prismlauncher.cfg")
    {
        var source = Path.Combine(root, dirName);
        Directory.CreateDirectory(Path.Combine(source, "instances", "one"));
        File.WriteAllText(Path.Combine(source, "instances", "one", "instance.cfg"), "InstanceType=OneSix\n");
        Directory.CreateDirectory(Path.Combine(source, "mods", "a"));
        File.WriteAllText(Path.Combine(source, "mods", "a", "mod.jar"), "jar");
        File.WriteAllText(Path.Combine(source, configFile), "k=v");
        return source;
    }

    /// <summary>The decision record for the CANONICAL Prism source key (the one the
    /// detector files the PrismLauncher directory under) — the record an unrelated
    /// directory's import/decline must never create.</summary>
    private static string PrismRecordPath(FlintApiHost host) =>
        Path.Combine(host.HomeDir, "state", "migration", "prism.json");

    private static string ErrorCode(HttpResponseMessage response)
    {
        var json = JsonDocument.Parse(response.Content.ReadAsStream()).RootElement;
        var code = json.GetProperty("error").GetProperty("code").GetString();
        Assert.NotNull(code);
        return code;
    }

    private static async Task AssertInvalidRequestAsync(HttpResponseMessage response, string member)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.True(error.GetProperty("errors").TryGetProperty(member, out var messages),
            $"'{member}' is missing from the failures: {error.GetProperty("errors").GetRawText()}");
        Assert.NotEmpty(messages.EnumerateArray());
    }

    // ------------------------------------------------------------- unknown-source guard

    // the finding's exact scenario: declining ~/prism-backup must not write the "prism"
    // record — that key IS the canonical PrismLauncher source's decision record
    [Fact]
    public async Task Decline_Unknown_Source_Is_Rejected_And_Writes_No_Record()
    {
        await using var host = await FlintApiHost.StartAsync();
        var backup = Path.Combine(TempRoot(), "prism-backup");
        Directory.CreateDirectory(backup);

        var response = await host.PostAsync("/api/v1/migration/prism/decline", new { source = backup });

        // the known-directory rule lives on PrismDeclineRequest: the refusal is the
        // invalid_request envelope keyed on the member, and no record is written
        await AssertInvalidRequestAsync(response, "source");
        Assert.False(File.Exists(PrismRecordPath(host)));
    }

    // the guard matches on the KNOWN directory names — a real Prism directory still declines
    [Fact]
    public async Task Decline_Known_Source_Still_Writes_The_Record()
    {
        await using var host = await FlintApiHost.StartAsync();
        var source = MakePrismSource(TempRoot());

        var response = await host.PostAsync("/api/v1/migration/prism/decline", new { source });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(PrismRecordPath(host)));
        Assert.Equal("prism", record.RootElement.GetProperty("source").GetString());
        Assert.Equal("declined", record.RootElement.GetProperty("decision").GetString());
    }

    // the decline record write is best-effort (like the C++ setDoNotMigrate,
    // Application.cpp:2015-2026): a state root that cannot take the record must still
    // return 204 — the worst case is the source being re-proposed, the honest undecided
    // semantic — never a 500
    [Fact]
    public async Task Decline_With_Unwritable_State_Root_Still_Returns_NoContent()
    {
        await using var host = await FlintApiHost.StartAsync();
        // a FILE occupies the migration records directory, so the endpoint's store Write throws
        var migrationDir = Path.Combine(host.HomeDir, "state", "migration");
        if (Directory.Exists(migrationDir))
        {
            Directory.Delete(migrationDir, recursive: true);
        }

        await File.WriteAllTextAsync(migrationDir, "a file blocks the migration records directory");
        var source = MakePrismSource(TempRoot());

        var response = await host.PostAsync("/api/v1/migration/prism/decline", new { source });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Import_Unknown_Source_Is_Rejected_Including_Its_DryRun()
    {
        await using var host = await FlintApiHost.StartAsync();
        var backup = Path.Combine(TempRoot(), "prism-backup");
        // even WITH whitelisted content, the directory name is not a known launcher
        Directory.CreateDirectory(backup);
        await File.WriteAllTextAsync(Path.Combine(backup, "prismlauncher.cfg"), "k=v");

        foreach (var dryRun in new[] { true, false })
        {
            var response = await host.PostAsync("/api/v1/migration/prism",
                new { source = backup, mode = "copy", dryRun });

            await AssertInvalidRequestAsync(response, "source");
        }

        Assert.False(File.Exists(PrismRecordPath(host)));
    }

    // a known-launcher-named source that does not exist is not found, for the real import
    // and the dry-run preview alike, before anything runs
    [Fact]
    public async Task Import_Of_A_Missing_Source_Is_Not_Found()
    {
        await using var host = await FlintApiHost.StartAsync();
        var missing = Path.Combine(TempRoot(), "PrismLauncher");

        foreach (var dryRun in new[] { true, false })
        {
            var response = await host.PostAsync("/api/v1/migration/prism",
                new { source = missing, mode = "copy", dryRun });

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("source_not_found", ErrorCode(response));
        }
    }

    // ---------------------------------------------- the request records' contracts (5.3/5.4)

    // the mode is an enum the body binds (WireEnumBindingTests): an off-set mode is the
    // invalid_request envelope keyed on the member, refused before the handler runs
    [Fact]
    public async Task An_Unknown_Mode_Is_Invalid_Request_On_The_Mode_Member()
    {
        await using var host = await FlintApiHost.StartAsync();
        var source = MakePrismSource(TempRoot());

        var response = await host.PostAsync("/api/v1/migration/prism",
            new { source, mode = "zip", dryRun = false });

        await AssertInvalidRequestAsync(response, "mode");
    }

    // the source's parse rule lives on PrismImportRequest: a relative path is refused even
    // when its directory name is a known launcher one
    [Fact]
    public async Task A_Relative_Source_Is_Invalid_Request_On_The_Source_Member()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/migration/prism",
            new { source = "PrismLauncher", mode = "copy", dryRun = false });

        await AssertInvalidRequestAsync(response, "source");
    }

    // the mode is read trimmed and case-insensitively, the matching it had under its rule
    [Fact]
    public async Task The_Mode_Keeps_Its_Trimmed_Case_Insensitive_Matching()
    {
        var root = TempRoot();
        var source = MakePrismSource(root);
        await using var host = await FlintApiHost.StartAsync(
            migrationSourceParents: [new AbsolutePath(root)]);

        var response = await host.PostAsync("/api/v1/migration/prism",
            new { source, mode = " MOVE ", dryRun = true });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // the decline matches the directory name only (parity with the pre-migration guard): no
    // fully-qualified rule was added to it, so a relative path carrying a known launcher
    // directory's name still files its record under that launcher's key
    [Fact]
    public async Task A_Relative_Source_Still_Declines_When_The_Directory_Name_Is_Known()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/migration/prism/decline",
            new { source = "PrismLauncher" });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(PrismRecordPath(host)));
        Assert.Equal("prism", record.RootElement.GetProperty("source").GetString());
    }

    // ------------------------------------------------- the existing-data protection (C++)

    [Fact]
    public async Task Import_Into_Target_With_Own_Config_Is_Conflict()
    {
        await using var host = await FlintApiHost.StartAsync();
        var source = MakePrismSource(TempRoot());
        Directory.CreateDirectory(Path.Combine(host.HomeDir, "config"));
        await File.WriteAllTextAsync(Path.Combine(host.HomeDir, "config", "flint.json"), "{}");

        var response = await host.PostAsync("/api/v1/migration/prism",
            new { source, mode = "copy", dryRun = false });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("target_has_own_config", ErrorCode(response));
        // nothing moved, nothing recorded
        Assert.False(File.Exists(Path.Combine(host.DataDir, "prismlauncher.cfg")));
        Assert.False(Directory.Exists(Path.Combine(host.DataDir, "mods")));
        Assert.False(File.Exists(PrismRecordPath(host)));
    }

    // the dry-run PREVIEW stays open above the protection — it is read-only planning, and
    // like /plan it accepts only DETECTED candidates (the sandbox parents make the fixture
    // source detectable)
    [Fact]
    public async Task DryRun_Preview_Still_Plans_Above_The_Protection()
    {
        var root = TempRoot();
        var source = MakePrismSource(root);
        await using var host = await FlintApiHost.StartAsync(
            migrationSourceParents: [new AbsolutePath(root)]);
        Directory.CreateDirectory(Path.Combine(host.HomeDir, "config"));
        await File.WriteAllTextAsync(Path.Combine(host.HomeDir, "config", "flint.json"), "{}");

        var response = await host.PostAsync("/api/v1/migration/prism",
            new { source, mode = "copy", dryRun = true });

        response.EnsureSuccessStatusCode();
        var plan = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.True(plan.GetProperty("dryRun").GetBoolean());
        Assert.True(plan.GetProperty("totalFiles").GetInt64() > 0);
    }

    // ------------------------------------------------------- the plan query's mode (5.4)

    [Fact]
    public async Task Plan_Unknown_Mode_Is_InvalidRequest()
    {
        await using var host = await FlintApiHost.StartAsync();

        // the mode rule runs ahead of the handler, so a source no candidate gate would
        // admit still reaches it
        var plan = await host.GetAsync("/api/v1/migration/prism/plan?source=/nowhere&mode=zip");
        await AssertInvalidRequestAsync(plan, "mode");
    }

    // a query value binds no converter: an empty one still takes the parameter's default,
    // where the POST body's enum refuses an empty string (WireEnumBindingTests)
    [Fact]
    public async Task Plan_An_Empty_Mode_Is_The_Omitted_One()
    {
        var root = TempRoot();
        var source = MakePrismSource(root);
        await using var host = await FlintApiHost.StartAsync(
            migrationSourceParents: [new AbsolutePath(root)]);
        var planUrl = $"/api/v1/migration/prism/plan?source={Uri.EscapeDataString(source)}";

        var empty = await host.GetAsync($"{planUrl}&mode=");
        var omitted = await host.GetAsync(planUrl);

        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.Equal(await omitted.Content.ReadAsStringAsync(), await empty.Content.ReadAsStringAsync());
    }

    // ------------------------------------------- the planning probe gate (CodeQL cs/path-injection)

    // the plan view and the dry-run preview enumerate a directory's full inventory — a raw
    // path there was an arbitrary-directory probe primitive (CodeQL cs/path-injection, high);
    // both now accept only detected candidates
    [Fact]
    public async Task Plan_NonCandidate_Is_Rejected()
    {
        var root = TempRoot();
        var source = MakePrismSource(root);
        // the host scans DIFFERENT parents, so the source exists but is not a candidate
        var otherRoot = TempRoot();
        await using var host = await FlintApiHost.StartAsync(
            migrationSourceParents: [new AbsolutePath(otherRoot)]);

        var plan = await host.GetAsync($"/api/v1/migration/prism/plan?source={Uri.EscapeDataString(source)}&mode=copy");
        Assert.Equal(HttpStatusCode.BadRequest, plan.StatusCode);
        Assert.Equal("invalid_source", ErrorCode(plan));

        var dryRun = await host.PostAsync("/api/v1/migration/prism",
            new { source, mode = "copy", dryRun = true });
        Assert.Equal(HttpStatusCode.BadRequest, dryRun.StatusCode);
        Assert.Equal("invalid_source", ErrorCode(dryRun));
    }

    [Fact]
    public async Task Plan_A_Candidate_Plans_The_Inventory()
    {
        var root = TempRoot();
        var source = MakePrismSource(root);
        await using var host = await FlintApiHost.StartAsync(
            migrationSourceParents: [new AbsolutePath(root)]);

        var plan = await host.GetAsync($"/api/v1/migration/prism/plan?source={Uri.EscapeDataString(source)}&mode=copy");

        Assert.Equal(HttpStatusCode.OK, plan.StatusCode);
        var body = JsonDocument.Parse(await plan.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(source, body.GetProperty("source").GetString());
        Assert.Equal("Copy", body.GetProperty("mode").GetString());
        Assert.True(body.GetProperty("totalFiles").GetInt64() > 0);

        var candidates = await host.GetAsync("/api/v1/migration/prism/candidates");
        Assert.Equal(HttpStatusCode.OK, candidates.StatusCode);
        Assert.True(JsonDocument.Parse(await candidates.Content.ReadAsStringAsync())
            .RootElement.GetArrayLength() > 0);
    }

    // the guard must not over-reject: a FRESH target still imports to completion, and the
    // decision record lands under the actual source name
    [Fact]
    public async Task Import_Into_Fresh_Target_Still_Runs()
    {
        await using var host = await FlintApiHost.StartAsync();
        var source = MakePrismSource(TempRoot());

        var response = await host.PostAsync("/api/v1/migration/prism",
            new { source, mode = "copy", dryRun = false });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var taskId = accepted.GetProperty("taskId").GetString();
        Assert.NotNull(taskId);
        await host.WaitForTaskStateAsync(taskId, "succeeded", TimeSpan.FromSeconds(30));
        // the import ran to completion: whitelisted files and un-shadowed directories landed
        // at the data root, and the decision record sealed under the ACTUAL source name
        Assert.True(File.Exists(Path.Combine(host.DataDir, "prismlauncher.cfg")));
        Assert.True(File.Exists(Path.Combine(host.DataDir, "mods", "a", "mod.jar")));
        Assert.True(File.Exists(PrismRecordPath(host)));
        // the terminal hook may still be RUNNING when the state flips (the emit sets the
        // state before invoking the synchronous subscribers) — and that hook writes into the
        // home tree (flint.json, launcher-state.json) that the `await using` dispose's
        // recursive Directory.Delete would race with ("Directory not empty"). The reload of
        // the instance list is the hook's LAST step, so wait for it before the scope ends.
        await WaitUntilAsync(async () =>
        {
            var instances = await GetJsonAsync(host, "/api/v1/instances");
            return instances.EnumerateArray().Any(instance => instance.GetProperty("id").GetString() == "one");
        }, TimeSpan.FromSeconds(15), "the fresh-target import's instance reload");
    }

    // ------------------------------------------------ single-pass completion (sort+reload)

    // Synthetic accounts.json in the upstream v3 layout (AccountListTests carries the full
    // one; this is the minimal offline shape the loader accepts).
    private static string OfflineAccountsJson(string profileName) => $$"""
                                                                       {
                                                                           "accounts": [
                                                                               {
                                                                                   "profile": {
                                                                                       "capes": [],
                                                                                       "id": "cb7ecbf7173e39428f9fb92995eab3d0",
                                                                                       "name": "{{profileName}}",
                                                                                       "skin": { "id": "", "url": "", "variant": "" }
                                                                                   },
                                                                                   "type": "Offline",
                                                                                   "ygg": { "token": "0" }
                                                                               }
                                                                           ],
                                                                           "formatVersion": 3
                                                                       }
                                                                       """;

    private static async Task<JsonElement> GetJsonAsync(FlintApiHost host, string path)
    {
        using var document = JsonDocument.Parse(
            await (await host.GetAsync(path)).Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    /// <summary>Poll <paramref name="probe"/> until it returns true (the import-finished hook
    /// runs inside the task's terminal event, but the API may report the terminal state a
    /// moment BEFORE the hook subscribers complete — the state flips first, then the
    /// synchronous handlers run).</summary>
    private static async Task WaitUntilAsync(Func<bool> probe, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (probe())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.True(probe(), $"timed out waiting for {what}");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> probe, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await probe())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.True(await probe(), $"timed out waiting for {what}");
    }

    // the import-finished hook must complete the single pass — the import lands
    // prismlauncher.cfg + accounts.json at the data root, but the consumers (the INI
    // importer, AccountList.LoadList) ran at STARTUP, before any import existed. Without
    // the in-hook re-sort the imported settings/secrets/state keys/accounts stay invisible
    // until a restart — and a user writing any setting first would create flint.json and
    // seal the INI away forever behind the one-shot guard.
    [Fact]
    public async Task Import_Finish_Sorts_The_Ini_And_Reloads_Accounts_In_The_Same_Session()
    {
        await using var host = await FlintApiHost.StartAsync();
        var source = Path.Combine(TempRoot(), "PrismLauncher");
        Directory.CreateDirectory(Path.Combine(source, "instances", "one"));
        await File.WriteAllTextAsync(Path.Combine(source, "instances", "one", "instance.cfg"),
            "InstanceType=OneSix\n");
        Directory.CreateDirectory(Path.Combine(source, "assets", "objects", "aa"));
        await File.WriteAllTextAsync(Path.Combine(source, "assets", "objects", "aa", "blob"), "asset");
        await File.WriteAllTextAsync(Path.Combine(source, "accounts.json"), OfflineAccountsJson("ImportedOne"));
        // the recognized INI key set: record domain + secret trio + state keys
        await File.WriteAllTextAsync(Path.Combine(source, "prismlauncher.cfg"), """
                                                                                [General]
                                                                                ConfigVersion=1.3
                                                                                ProxyAddr=proxy.corp
                                                                                ProxyPort=3128
                                                                                ProxyPass=hunter2
                                                                                ModrinthToken=mr-token
                                                                                TotalPlayTime=123456
                                                                                TotalPlayTimeMigrated=true
                                                                                LastOfflinePlayerName=OfflineOne
                                                                                """);

        var response = await host.PostAsync("/api/v1/migration/prism",
            new { source, mode = "copy", dryRun = false });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var taskId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("taskId").GetString();
        Assert.NotNull(taskId);
        await host.WaitForTaskStateAsync(taskId, "succeeded", TimeSpan.FromSeconds(60));

        // the remount half (already the pre-fix behavior, kept as the pass's first step):
        // the landed assets moved from the data root onto the store root. Poll, same
        // flip-before-hook reason — and the move is one atomic TryMoveDirectory rename on
        // the same volume, so the store blob's appearance also proves the data-root copy
        // is gone (the assert below is deterministic once the poll passes).
        await WaitUntilAsync(
            () => File.Exists(Path.Combine(host.HomeDir, "store", "assets", "objects", "aa", "blob")),
            TimeSpan.FromSeconds(15), "the import's remount");
        Assert.False(Directory.Exists(Path.Combine(host.DataDir, "assets")));

        // the sort half, SAME SESSION: /settings serves the imported values from the
        // live stores — the record domain through Config.Current, the secret through the
        // ISecretStore (no restart in between). The task state flips BEFORE the synchronous
        // hook subscribers complete (see WaitUntilAsync), so poll for the first imported
        // value: ImportIfNeeded sorts every key in ONE synchronous pass and writes the
        // flint.json seal + the state file before it returns, so ProxyAddr going live also
        // proves those two landed.
        await WaitUntilAsync(async () =>
        {
            var settings = await GetJsonAsync(host, "/api/v1/settings");
            return settings.GetProperty("groups").GetProperty("proxy")
                .GetProperty("ProxyAddr").GetString() == "proxy.corp";
        }, TimeSpan.FromSeconds(15), "the imported ProxyAddr in the live stores");
        var settings = await GetJsonAsync(host, "/api/v1/settings");
        Assert.Equal(3128,
            settings.GetProperty("groups").GetProperty("proxy").GetProperty("ProxyPort").GetInt32());
        Assert.Equal("mr-token",
            settings.GetProperty("groups").GetProperty("api").GetProperty("ModrinthToken").GetString());

        // the import wrote its values (the one-shot seal) and the secrets stayed OUT of
        // the config files — the chain's config keys are all non-roaming, so they landed
        // in .local/flint.json
        var configText = await File.ReadAllTextAsync(Path.Combine(host.HomeDir, "data", ".local", "flint.json"));
        Assert.DoesNotContain("hunter2", configText);
        Assert.DoesNotContain("mr-token", configText);

        // the state keys landed in launcher-state.json
        var stateText = await File.ReadAllTextAsync(Path.Combine(host.HomeDir, "state", "launcher-state.json"));
        Assert.Contains("OfflineOne", stateText);
        Assert.Contains("123456", stateText);

        // the imported accounts are live in the same session — Accounts.LoadList runs AFTER
        // the sort inside the same hook, so it needs its own poll (same flip-before-hook
        // reason as above)
        await WaitUntilAsync(async () =>
        {
            var accounts = await GetJsonAsync(host, "/api/v1/accounts");
            return accounts.EnumerateArray().Any(account => account.GetProperty("name").GetString() == "ImportedOne");
        }, TimeSpan.FromSeconds(15), "the imported accounts in the same session");

        // and the reloaded instance list discovered the imported instance too — this is the
        // hook's LAST step, so its observability is also what makes the dispose below safe
        await WaitUntilAsync(async () =>
        {
            var instances = await GetJsonAsync(host, "/api/v1/instances");
            return instances.EnumerateArray().Any(instance => instance.GetProperty("id").GetString() == "one");
        }, TimeSpan.FromSeconds(15), "the imported instance in the same session");
    }

    // abort is a terminal state like any other — the C++ task emitted finished() after
    // emitAborted() (Task.cpp:133-146), so a cancelled import ran the same completion. The
    // port dropped finished(); before the Aborted subscription an aborted import left the
    // already-transferred assets stranded at the data root (remount never ran) and never
    // reloaded the instance list. Whitelist order: assets (dir) → instances (dir) →
    // libraries (dir) → top-level FILES — so once the instances item has landed the walk is
    // guaranteed to still be running inside the libraries bulk, and both observables below
    // are guaranteed to have landed when the abort fires.
    [Fact]
    public async Task Import_Aborted_MidFlight_Still_Completes_The_Single_Pass()
    {
        await using var host = await FlintApiHost.StartAsync();
        var source = Path.Combine(TempRoot(), "PrismLauncher");
        Directory.CreateDirectory(Path.Combine(source, "assets", "objects", "aa"));
        await File.WriteAllTextAsync(Path.Combine(source, "assets", "objects", "aa", "blob"), "asset");
        Directory.CreateDirectory(Path.Combine(source, "instances", "reloadme"));
        await File.WriteAllTextAsync(Path.Combine(source, "instances", "reloadme", "instance.cfg"),
            "InstanceType=OneSix\n");
        // the bulk keeps the per-file transfer walk busy past the abort round-trip
        for (var dir = 0; dir < 200; dir++)
        {
            Directory.CreateDirectory(Path.Combine(source, "libraries", "bulk", $"d{dir}"));
            for (var file = 0; file < 100; file++)
            {
                await File.WriteAllTextAsync(Path.Combine(source, "libraries", "bulk", $"d{dir}", $"f{file}"), "x");
            }
        }

        var response = await host.PostAsync("/api/v1/migration/prism",
            new { source, mode = "copy", dryRun = false });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var taskId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("taskId").GetString();
        Assert.NotNull(taskId);

        // wait for the instances item to have landed while the bulk walk is still going
        var instanceLanded = Path.Combine(host.DataDir, "instances", "reloadme", "instance.cfg");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!File.Exists(instanceLanded))
        {
            Assert.True(DateTime.UtcNow < deadline, "the import never landed instances/reloadme");
            await Task.Delay(50);
        }

        var abort = await host.PostAsync($"/api/v1/tasks/{taskId}/abort", new { });
        Assert.True(abort.StatusCode == HttpStatusCode.NoContent,
            $"abort returned {abort.StatusCode} — the import finished before the abort landed");

        await host.WaitForTaskStateAsync(taskId, "aborted", TimeSpan.FromSeconds(30));

        // the terminal hook ran on the aborted path: the remount moved the landed assets
        // off the data root onto the store root (idempotent, safe on a partial import)…
        await WaitUntilAsync(
            () => File.Exists(Path.Combine(host.HomeDir, "store", "assets", "objects", "aa", "blob")),
            TimeSpan.FromSeconds(15), "the aborted import's remount");
        // …and the reload half made the already-landed instance visible in the same session
        await WaitUntilAsync(async () =>
        {
            var instances = await GetJsonAsync(host, "/api/v1/instances");
            return instances.EnumerateArray().Any(instance => instance.GetProperty("id").GetString() == "reloadme");
        }, TimeSpan.FromSeconds(15), "the aborted import's instance reload");
    }
}
