// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Globalization;
using System.Security;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Secrets;
using FlintLauncher.Core.State;
using FlintLauncher.Core.Validation;
using TruePath;

namespace FlintLauncher.Core.Migration;

/// <summary>The manual flint migration: what is pending, and the one run that clears it.</summary>
public static class FlintMigration
{
    /// <summary>The decision-record source of the launcher-layout evolution (sealed by the
    /// start pass and the manual run; the INI projection is pending only behind it — its
    /// merge signal is the raw layer's absence, which a still-resolved flint.json cannot
    /// speak).</summary>
    public const string LayeringSourceName = "flint-layering";

    /// <summary>The decision-record source of the config projection half (the remount half
    /// files under the flint-legacy profile; the instance half needs no record — a converted
    /// directory carries instance.json and never converts again).</summary>
    public const string ConfigSourceName = "flint-config";

    /// <summary>What a run would do. Each half is pending on its own signal: the remount on
    /// an undecided legacy layout, the config projection on an undecided INI chain file
    /// behind the layout evolution's seal, the instance conversion on any cfg-only
    /// instance directory. An instance directory whose instance.json carries no format
    /// version is not in this view: it is the start evolution's material
    /// (<see cref="InstanceLayoutEvolution" />), which runs before discovery on its own.</summary>
    public sealed record Candidates(
        AbsolutePath? LegacyRoot,
        bool RemountDecided,
        AbsolutePath? IniChainFile,
        int PendingInstances)
    {
        public bool Any =>
            (LegacyRoot is not null && !RemountDecided) || IniChainFile is not null || PendingInstances > 0;
    }

    /// <summary>What the run did (one entry per half; a half that threw reports its idle
    /// outcome — the next run retries it).</summary>
    // the half-results surface with the migration API/UI; the headless port only
    // composes them
    // ReSharper disable NotAccessedPositionalProperty.Global
    public sealed record Result(
        FlintLegacyMigration.Result Remount,
        FlintConfigImporter.ImportResult Config,
        LegacyInstanceConversion.Result Instances,
        IReadOnlyList<RejectedLegacyValue> EvolutionRejected)
    // ReSharper restore NotAccessedPositionalProperty.Global
    {
        public static readonly Result None = new(
            FlintLegacyMigration.Result.Skipped, FlintConfigImporter.ImportResult.Idle,
            LegacyInstanceConversion.Result.None, []);
    }

    public static async Task<Candidates> DetectAsync(FlintPaths paths, MigrationDecisionStore? decisions,
        IEnumerable<AbsolutePath> instanceRoots)
    {
        // the INI chain is pending only once the layout evolution has sealed: without the
        // seal the projection would run over a still-resolved flint.json, read every
        // materialized default as set and drop every INI value — the candidate view does
        // not propose a half the run would skip
        var chainPending = decisions is not null && await decisions.ReadAsync(LayeringSourceName) is not null
                           && await decisions.ReadAsync(ConfigSourceName) is null;
        return new Candidates(
            FlintLegacyMigrationProfile.LegacySourceRoot(paths),
            decisions is not null && await decisions.ReadAsync(FlintLegacyMigrationProfile.ProfileName) is not null,
            chainPending ? FlintConfigImporter.FindChainFile(paths) : null,
            LegacyInstanceConversion.Pending(instanceRoots).Count);
    }

    /// <summary>Run every half, in dependency order: the layout evolves first (the
    /// projection's merge signal is its product), the remount probes the config root the
    /// evolution settled, the INI projection runs behind the evolution's seal, the
    /// instance conversion sweeps the directories. A half's failure never stops the
    /// others; the evolution, the projection and the remount seal their decision records
    /// only over a pass that completed.</summary>
    public static async Task<Result> RunAllAsync(FlintPaths paths, MigrationDecisionStore? decisions,
        FlintConfigStore config, ISecretStore secrets, LauncherStateStore state,
        IEnumerable<AbsolutePath> instanceRoots, InstanceEnvironment environment)
    {
        IReadOnlyList<RejectedLegacyValue> evolutionRejected = [];
        await TryHalfAsync(async () => evolutionRejected = await FlintLayeringEvolution.RunAsync(config, decisions));

        var remount = await TryHalfAsync(() => FlintLegacyMigration.ExecuteIfNeededAsync(paths, decisions),
            FlintLegacyMigration.Result.Skipped);

        // the projection half is gated on the evolution's seal: an evolution half the
        // TryHalf swallowed left no record, and projecting onto the still-resolved file
        // would read every materialized default as set — not one INI value would land,
        // while the seal below would bury them for good
        var configResult = decisions is null || await decisions.ReadAsync(LayeringSourceName) is null
            ? FlintConfigImporter.ImportResult.Idle
            : await TryHalfAsync(async () =>
            {
                var import = await FlintConfigImporter.ImportAsync(paths, config, secrets, state);
                if (import.ImportedIni is not null)
                {
                    await SealConfigDecisionAsync(decisions);
                }

                return import;
            }, FlintConfigImporter.ImportResult.Idle);

        var instances = await TryHalfAsync(() => LegacyInstanceConversion.ConvertAsync(instanceRoots, environment),
            LegacyInstanceConversion.Result.None);
        return new Result(remount, configResult, instances, evolutionRejected);
    }

    /// <summary>Seal the launcher-layout evolution's one-shot record over a pass that
    /// completed (an idle completion over a fresh layout seals too — the layout is the raw
    /// pair already, and the seal is what unblocks the INI projection).</summary>
    public static async Task SealLayeringDecisionAsync(MigrationDecisionStore? decisions)
    {
        if (decisions is null)
        {
            return;
        }

        try
        {
            await decisions.WriteAsync(new MigrationDecisionRecord
            {
                Source = LayeringSourceName,
                Decision = MigrationDecisionRecord.Imported,
                At = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture),
                Mode = "projected",
            });
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException
                                      or SecurityException or NotSupportedException)
        {
            // a failed seal write re-proposes the pass — an honest no-op, not a failure
        }
    }

    /// <summary>Seal the config projection's one-shot record over a projection that ran
    /// (RunAll and the prism import completion both seal — the chain file stays on disk, so
    /// without the record the candidate view would propose the projection forever).</summary>
    public static async Task SealConfigDecisionAsync(MigrationDecisionStore? decisions)
    {
        if (decisions is null)
        {
            return;
        }

        try
        {
            await decisions.WriteAsync(new MigrationDecisionRecord
            {
                Source = ConfigSourceName,
                Decision = MigrationDecisionRecord.Imported,
                At = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture),
                Mode = "projected",
            });
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException
                                      or SecurityException or NotSupportedException)
        {
            // a failed seal write re-proposes the pass — an honest no-op, not a failure
        }
    }

    private static async Task<T> TryHalfAsync<T>(Func<Task<T>> half, T idle) where T : class
    {
        try
        {
            return await half();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
                                      or SecurityException or NotSupportedException
                                      or ArgumentException or InvalidOperationException
                                      or ValidationFailedException)
        {
            // one bad half (an unreadable INI, a locked store file, a projection write the
            // config rules refuse) must not strand the others: the run reports the idle
            // outcome for this half and continues
            return idle;
        }
    }

    /// <summary>The evolution half has no outcome to report — its failure speaks through
    /// the missing seal, which keeps the projection half gated off until a run completes
    /// it.</summary>
    private static async Task TryHalfAsync(Func<Task> half)
    {
        try
        {
            await half();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
                                      or SecurityException or NotSupportedException
                                      or ArgumentException or InvalidOperationException
                                      or ValidationFailedException)
        {
        }
    }
}
