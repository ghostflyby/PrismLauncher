// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Config;
using FlintLauncher.Core.Settings;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Migration;

/// <summary>The instance half of the layout evolution at start (docs/reform/LAYERING.md
/// section 8): every instance directory whose descriptor carries no format version is a
/// pre-layering source, and the pass carries it to the current layout — the descriptor
/// data and the pre-layering configuration of section 3 move to their stores, the game
/// directory settles by a rename, and the descriptor is stamped with the current format
/// version (the marker that closes the directory: <see cref="InstanceDescriptorFile.FormatVersion" />,
/// no decision record — the instance half needs none). It runs at start, before discovery
/// constructs the adapters (a keep-and-soft-reload pass would shadow its files), and it is
/// re-runnable: a directory it did not finish stays unversioned and the next start
/// completes it.</summary>
public static class InstanceLayoutEvolution
{
    /// <summary>What the pass did: how many instance directories evolved, how many failed
    /// (an IO failure on one directory never stops the walk — the next start retries it),
    /// and the legacy values the configuration rules refused.</summary>
    // the counts surface with the migration API/UI; the headless port only composes them
    // ReSharper disable NotAccessedPositionalProperty.Global
    public sealed record Result(int Converted, int Failed, IReadOnlyList<RejectedLegacyValue> Rejected)
    // ReSharper restore NotAccessedPositionalProperty.Global
    {
        public static readonly Result None = new(0, 0, []);
    }

    /// <summary>The instance directories under the roots that still carry an unversioned
    /// descriptor. Discovery is one enumeration of the roots' children — an instance is
    /// found by its instance.json, never by constructing it; a directory that still carries
    /// only the Prism-era instance.cfg is not here (the user-triggered conversion's
    /// material).</summary>
    public static IReadOnlyList<AbsolutePath> EnumeratePending(IEnumerable<AbsolutePath> roots) =>
        [.. InstanceDirs(roots).Where(IsPending)];

    /// <summary>Evolve every pending instance directory under the roots. Idempotent (the
    /// version gate closes each directory as it finishes); a failing directory is counted,
    /// logged and the walk continues — one bad directory never stops a start.</summary>
    public static async Task<Result> EvolveAsync(IEnumerable<AbsolutePath> roots, InstanceEnvironment environment)
    {
        var logger = environment.LoggerFactory.CreateLogger(typeof(InstanceLayoutEvolution).FullName!);
        var converted = 0;
        var failed = 0;
        var rejected = new List<RejectedLegacyValue>();
        foreach (var dir in EnumeratePending(roots))
        {
            try
            {
                if (await EvolveOneAsync(dir, environment, rejected))
                {
                    converted++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                                          or System.Security.SecurityException or NotSupportedException
                                          or ArgumentException or ValidationFailedException)
            {
                failed++;
                logger.LogWarning(e,
                    "{InstanceDir} did not evolve to the current layout; the next start retries it",
                    dir.Value);
            }
        }

        return new Result(converted, failed, rejected);
    }

    /// <summary>Evolve one pre-layering instance directory. The stores load first (the loaded
    /// playtime store absorbs a pre-layering instance-state.json — the only
    /// store write that happens before the commits below, and its guard keeps a retry from
    /// clobbering the seed it laid), the legacy configuration lands in the settings files
    /// by placement, the game directory settles by a rename, and the descriptor saves last
    /// — instance.json is the legacy source this pass reads, and the store that shares its
    /// path saves after every store that source feeds (docs/reform/LAYERING.md section 8).
    /// A value the rules refuse is not carried over and lands in <paramref name="rejected" />.
    /// A directory whose source bytes exist but do not read as the pre-layering record
    /// throws: the stamp never closes a directory over configuration the pass could not
    /// read, so the directory stays pending for a repaired source. Returns false when the
    /// directory is not pending.</summary>
    public static async Task<bool> EvolveOneAsync(AbsolutePath instanceDir, InstanceEnvironment environment,
        ICollection<RejectedLegacyValue>? rejected = null)
    {
        if (!IsPending(instanceDir))
        {
            return false;
        }

        // the trio has no further commit in this pass: the handle is awaited for its
        // legacy absorb only, which lands before the commits below
        var playtime = new InstancePlaytimeStore(instanceDir, environment);
        var settings = new InstanceSettingsStore(instanceDir, environment);
        var descriptor = new InstanceDescriptorStore(instanceDir, environment);
        await settings.Loaded;
        await playtime.Loaded;

        // the pre-layering source is the descriptor itself — unless an ordinary write
        // already rewrote it at the slim shape, in which case the source survives as the
        // store's evidence copy beside it and that copy is what still carries the config
        var sourcePath = descriptor.PreLayeringSourcePath.ExistsFile()
            ? descriptor.PreLayeringSourcePath
            : descriptor.FilePath;
        var source = new TypedJsonFile<LegacyInstanceConfigFile>(sourcePath,
            StoreJsonContext.Default.LegacyInstanceConfigFile).LoadOrNull();
        if (source is null)
        {
            // the bytes are there but read as nothing: a parse failure leaves the .corrupt
            // evidence copy beside them, and the config they carry would land nowhere —
            // the stamp must not close the directory over them, so it stays pending, the
            // failure surfaces in the pass's result, and a repaired source completes at
            // the next start
            throw new IOException(
                $"{sourcePath.Value} does not read as the pre-layering instance source; the directory stays pending");
        }

        var rawRoamable = await settings.RawRoamableAsync();
        var rawLocal = await settings.RawLocalAsync();
        var (layer, refused) = LegacyImportPruning.SettingsLayer(SettingsLayer(source), new IniFile(),
            instanceDir.Value,
            // the prune rules the candidate the write lands — the settings files' payloads
            // with the legacy fill — not the bare layer: a legacy value that only combines
            // with a carried value into a rule violation is pruned and reported here, where
            // ruling the bare layer would pass it and the write below would refuse it on
            // every start
            candidate => settings.Validate(WriteCandidate(rawRoamable, rawLocal, candidate)).Failures);
        foreach (var value in refused)
        {
            rejected?.Add(value);
        }

        var (roamableCandidate, localCandidate) = settings.Split(layer);
        if (AnySet(roamableCandidate) || AnySet(localCandidate))
        {
            // a legacy value never replaces a value that is set (docs/reform/
            // LAYERING.md section 8): the candidate lands only where the file's own
            // member is unset
            await settings.UpdateAsync(InstancePlacement.Local,
                local => FillUnset(local, localCandidate, InstancePlacement.Local));
            await settings.UpdateAsync(InstancePlacement.Roamable,
                roamable => FillUnset(roamable, roamableCandidate, InstancePlacement.Roamable));
        }

        // an all-unset candidate commits nothing — a fresh instance has no
        // settings.json until its first write (docs/reform/LAYERING.md section 8)

        LegacyInstanceConversion.SettleGameDirectory(instanceDir, environment.LoggerFactory);

        // the data members the slim descriptor binds are already Current's; the two members
        // the pre-layering bytes carry under misc cannot bind (they moved to the descriptor
        // root), so the legacy source fills them where they are unset — and the stamp
        // closes the directory in the same write
        await descriptor.UpdateAsync(current => current with
        {
            InstanceType = current.InstanceType ?? source.Misc.InstanceType,
            LinkedInstances = current.LinkedInstances ?? source.Misc.LinkedInstances,
            FormatVersion = InstanceDescriptorFile.CurrentVersion,
        });

        return true;
    }

    private static bool IsPending(AbsolutePath dir)
    {
        var descriptorPath = dir / "instance.json";
        if (!descriptorPath.ExistsFile())
        {
            return false;
        }

        // the descriptor read tolerates a pre-layering file's members it does not bind
        // (the serializer skips them) — the one question is whether the bytes carry the
        // version stamp
        return new TypedJsonFile<InstanceDescriptorFile>(descriptorPath,
                   StoreJsonContext.Default.InstanceDescriptorFile)
            .LoadOrNull() is { } descriptor && descriptor.FormatVersion is null;
    }

    /// <summary>The pre-layering configuration of a legacy instance.json, as the settings
    /// record serves it: the launch families are the same record domain, the misc members
    /// keep their names, and the profiler comes out of the legacy export record.</summary>
    private static InstanceSettingsFile SettingsLayer(LegacyInstanceConfigFile legacy) => new()
    {
        Launch = legacy.Launch,
        Console = legacy.Misc.Console,
        GameTime = legacy.Misc.GameTime,
        CloseAfterLaunch = legacy.Misc.CloseAfterLaunch,
        QuitAfterGameStop = legacy.Misc.QuitAfterGameStop,
        OnlineFixes = legacy.Misc.OnlineFixes,
        ModDownloadLoaders = legacy.Misc.ModDownloadLoaders,
        JoinServerOnLaunch = legacy.Misc.JoinServerOnLaunch,
        JoinServerOnLaunchAddress = legacy.Misc.JoinServerOnLaunchAddress,
        JoinWorldOnLaunch = legacy.Misc.JoinWorldOnLaunch,
        UseAccountForInstance = legacy.Misc.UseAccountForInstance,
        InstanceAccountId = legacy.Misc.InstanceAccountId,
        CountGameTime = legacy.Misc.CountGameTime,
        GlobalDataPacksEnabled = legacy.Misc.GlobalDataPacksEnabled,
        GlobalDataPacksPath = legacy.Misc.GlobalDataPacksPath,
        UseLatestMinecraftVersion = legacy.Misc.UseLatestMinecraftVersion,
        UseLatestMinecraftVersionType = legacy.Misc.UseLatestMinecraftVersionType,
        Profiler = legacy.Export.Profiler,
    };

    /// <summary>Whether a raw candidate carries anything — the registry is the single
    /// member map, so a candidate it reads as all-unset is blank.</summary>
    private static bool AnySet(InstanceSettingsFile candidate)
    {
        var bare = InstanceDescriptorFile.Default();
        return InstanceConfigKeys.All.Any(entry =>
            entry.Placement is InstancePlacement.Roamable or InstancePlacement.Local &&
            entry.IsSet(candidate, bare));
    }

    /// <summary>The candidate's values land on a payload's unset members only; a member the
    /// file already carries keeps the file's value.</summary>
    private static InstanceSettingsFile FillUnset(InstanceSettingsFile payload, InstanceSettingsFile candidate,
        InstancePlacement placement)
    {
        var bare = InstanceDescriptorFile.Default();
        foreach (var entry in InstanceConfigKeys.All)
        {
            if (entry.Placement != placement ||
                entry.IsSet(payload, bare) || !entry.IsSet(candidate, bare))
            {
                continue;
            }

            payload = entry.ApplySettings!(payload, entry.Get(FlintConfigFile.Default(), candidate, bare));
        }

        return payload;
    }

    /// <summary>The candidate a settings write lands for a legacy fill: each file's
    /// payload with the legacy candidate filled into its unset members, folded — the same
    /// shape <see cref="InstanceSettingsStore.UpdateAsync" /> rules. The import prune rules it
    /// with the store, so a legacy value that only combines with a carried value into a
    /// rule violation is pruned and reported by the prune instead of refusing the write on
    /// every start.</summary>
    private static InstanceSettingsFile WriteCandidate(InstanceSettingsFile? rawRoamable,
        InstanceSettingsFile? rawLocal, InstanceSettingsFile candidate) =>
        InstanceSettingsStore.Fold(
            FillUnset(rawRoamable ?? new InstanceSettingsFile(), candidate,
                InstancePlacement.Roamable),
            FillUnset(rawLocal ?? new InstanceSettingsFile(), candidate,
                InstancePlacement.Local));

    private static IEnumerable<AbsolutePath> InstanceDirs(IEnumerable<AbsolutePath> roots)
    {
        foreach (var root in roots)
        {
            if (!root.ExistsDirectory())
            {
                continue;
            }

            foreach (var entry in Directory.EnumerateDirectories(root.Value))
            {
                yield return new AbsolutePath(entry);
            }
        }
    }
}
