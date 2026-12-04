// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Migration;
using FlintLauncher.Core.Secrets;
using FlintLauncher.Core.Settings;
using FlintLauncher.Core.State;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Config;

public static class FlintConfigImporter
{
    /// <summary>What the migration did (a host surfaces it). <see cref="ImportedIni"/> is the
    /// chain file that was projected (null = no chain file was found); <see cref="UnreadableIni"/>
    /// is the chain file that exists but could not be parsed — the silent failure this record
    /// exists to surface (a default flint.json starts behind an unreadable INI, which the
    /// user should hear about, not guess); <see cref="Rejected"/> are the values the
    /// configuration rules refused — their members stayed at what they were and the rest of
    /// the file was projected.</summary>
    public sealed record ImportResult(string? ImportedIni, string? UnreadableIni,
        IReadOnlyList<RejectedLegacyValue> Rejected)
    {
        /// <summary>The no-chain-file no-op (normal, not a failure).</summary>
        public static readonly ImportResult Idle = new(null, null, []);
    }

    /// <summary>The INI chain, in preference order (CONFIG §2.4 + the rider: MultiMC's
    /// multimc.cfg and the historical detector name mmc.cfg are both probed).</summary>
    public static readonly IReadOnlyList<string> IniChain =
    [
        "flint.cfg",
        "prismlauncher.cfg",
        "polymc.cfg",
        "multimc.cfg",
        "mmc.cfg",
    ];

    /// <summary>Runtime-state keys: their INI names (recognized, landing in launcher-state).</summary>
    private const string KeyTotalPlayTime = "TotalPlayTime";

    private const string KeyTotalPlayTimeMigrated = "TotalPlayTimeMigrated";
    private const string KeyUserAskedAboutAutomaticJavaDownload = "UserAskedAboutAutomaticJavaDownload";
    private const string KeyLastOfflinePlayerName = "LastOfflinePlayerName";

    /// <summary>Run the projection. Returns what happened: the projected INI path, the
    /// unreadable INI path, the values the rules refused, or <see cref="ImportResult.Idle"/>
    /// when no chain file was found (a fresh install — the config files are not written
    /// until a real value lands). The caller gates the pass on the launcher-layout
    /// evolution's seal: the merge signal is the raw layer's absence, and a still-resolved
    /// flint.json would read every materialized default as set.</summary>
    public static ImportResult Import(FlintPaths paths, FlintConfigStore config,
        ISecretStore secrets, LauncherStateStore state)
    {
        if (FindChainFile(paths) is not { } iniPath)
        {
            return ImportResult.Idle;
        }

        var ini = new IniFile();
        if (!ini.LoadFile(iniPath))
        {
            // the INI exists but cannot be parsed: flint.json stays default — report it
            // instead of dying silently (the INI is kept on disk; reads are JSON only)
            return new ImportResult(null, iniPath.Value, []);
        }

        // an explicit INI statement of the automatic-java pair beats the derived default
        var sawExplicitSwitch = LegacyConfigProjection.Find(ini, "AutomaticJavaSwitch", []) is not null;
        var sawExplicitDownload = LegacyConfigProjection.Find(ini, "AutomaticJavaDownload", []) is not null;
        var playtime = ReadPlaytimeFile(paths);

        // ---- the secret trio → the store, verbatim strings, under the PRIMARY name --------
        // a stored secret is newer intent — the INI never overwrites one
        foreach (var (key, aliases) in LegacyConfigProjection.SecretKeys)
        {
            if (LegacyConfigProjection.Find(ini, key, aliases) is { } value &&
                string.IsNullOrEmpty(secrets.Get(key)) &&
                Variant.AsString(Variant.FromIniValue(value)) is { Length: > 0 } secret)
            {
                secrets.Set(key, secret);
            }
        }

        // ---- the pseudo-config keys → launcher-state.json (current wins per member) -------
        var chainTotalPlayTime = FindLong(ini, KeyTotalPlayTime);
        var chainPlaytimeMigrated = FindBool(ini, KeyTotalPlayTimeMigrated);
        var userAskedAboutAutomaticJavaDownload = FindBool(ini, KeyUserAskedAboutAutomaticJavaDownload) ?? false;
        var lastOfflinePlayerName = FindString(ini, KeyLastOfflinePlayerName) ?? "";
        var sawStateKeys = chainTotalPlayTime is not null || chainPlaytimeMigrated is not null
                           || userAskedAboutAutomaticJavaDownload
                           || lastOfflinePlayerName.Length != 0;

        // merge: per member, the playtime probe outranks the in-chain fallback, and a value
        // the launcher already recorded outranks both
        var playtimeTotal = playtime?.Total ?? chainTotalPlayTime ?? 0;
        var playtimeMigrated = playtime?.Migrated ?? chainPlaytimeMigrated ?? false;
        if (sawStateKeys || playtime is not null)
        {
            state.Update(current => current with
            {
                Playtime = new PlaytimeState
                {
                    Total = current.Playtime.Total != 0 ? current.Playtime.Total : playtimeTotal,
                    Migrated = playtimeMigrated || current.Playtime.Migrated,
                },
                UserAskedAboutAutomaticJavaDownload = userAskedAboutAutomaticJavaDownload ||
                                                      current.UserAskedAboutAutomaticJavaDownload,
                LastOfflinePlayerName = current.LastOfflinePlayerName is { Length: > 0 } lastRecorded
                    ? lastRecorded
                    : lastOfflinePlayerName,
            });
        }

        // read-modify-write INSIDE one store commit: both raw payloads are read from the
        // disk (the files are the source the pass recovers — an in-memory snapshot that a
        // failed save left ahead of the files must not shadow them) and the dual raw
        // candidates computed under the store's mutation lock, so a settings write landing
        // mid-migration is already in the files the projection reads instead of being
        // reverted by a wholesale replace. A projected value the rules refuse is dropped
        // from the projection and reported — the rest still lands. The commit rides the
        // store's ordinary write path (the placement split decides which file each value
        // lands in) even when nothing was recognized — materializing the values is this
        // pass's own conclusion
        var rejected = new List<RejectedLegacyValue>();
        ((FlintConfigFile Roamable, FlintConfigFile Local) Split,
            IReadOnlyList<RejectedLegacyValue> Refused)? computed = null;
        config.Update(
            _ =>
            {
                computed = ComputeCommit(config.RawRoamable() ?? new FlintConfigFile(),
                    config.RawLocal() ?? new FlintConfigFile(),
                    ini, iniPath.Value, sawExplicitSwitch, sawExplicitDownload, config);
                return computed!.Value.Split.Roamable;
            },
            _ => computed!.Value.Split.Local);
        rejected.AddRange(computed!.Value.Refused);
        return new ImportResult(iniPath.Value, null, rejected);
    }

    /// <summary>The projection commit for one pair of raw payloads: the raw union (local
    /// wins — a value set in either file beats the INI, docs/reform/LAYERING.md section 8;
    /// a fresh install seeds the all-unset record, so an INI value lands on the raw member
    /// that carries nothing) takes the INI values on the unset members, the automatic-java
    /// pair re-derives over the raw semantics, the rules prune the candidate's resolved
    /// union, and the store's split turns the pruned union into the dual raw candidate the
    /// commit writes.</summary>
    private static ((FlintConfigFile Roamable, FlintConfigFile Local) Split,
        IReadOnlyList<RejectedLegacyValue> Refused) ComputeCommit(
        FlintConfigFile roamableRaw, FlintConfigFile localRaw, IniFile ini, string source,
        bool sawExplicitSwitch, bool sawExplicitDownload, FlintConfigStore config)
    {
        var before = FlintConfigFold.Merge(roamableRaw, localRaw);
        var projected = LegacyConfigProjection.Project(before, ini);

        // re-derive the automatic-java defaults the way the C++ did (Application.cpp:768-770
        // evaluates `JavaPath is empty` AFTER the INI loads and registers the pair with that
        // per-key default): a cfg that pinned JavaPath while staying silent on the pair must
        // NOT leave the pair unset — the resolved union would fall back to the records'
        // unconditional true and the auto-java machinery would override the user's pinned
        // JVM on the next launch (BaseInstance consults the switch with `?? true`). An
        // explicit false (an INI key or a set raw member) wins for itself.
        if (!string.IsNullOrEmpty(projected.Java.JavaPath))
        {
            if (!sawExplicitSwitch && projected.Java.AutomaticJavaSwitch is null or true)
            {
                projected = projected with { Java = projected.Java with { AutomaticJavaSwitch = false } };
            }

            if (!sawExplicitDownload && projected.Java.AutomaticJavaDownload is null or true)
            {
                projected = projected with { Java = projected.Java with { AutomaticJavaDownload = false } };
            }
        }

        var (pruned, refused) = LegacyImportPruning.UserLayer(
            projected, before, ini, source, snapshot => config.Validate(snapshot).Failures);
        return (config.Split(pruned), refused);
    }

    private static long? FindLong(IniFile ini, string key) =>
        LegacyConfigProjection.Find(ini, key, []) is { } value
            ? Variant.AsLong(Variant.FromIniValue(value))
            : null;

    private static bool? FindBool(IniFile ini, string key) =>
        LegacyConfigProjection.Find(ini, key, []) is { } value
            ? Variant.AsBool(Variant.FromIniValue(value))
            : null;

    private static string? FindString(IniFile ini, string key) =>
        LegacyConfigProjection.Find(ini, key, []) is { } value
            ? Variant.AsString(Variant.FromIniValue(value))
            : null;

    /// <summary>The first existing chain file: the config root (the new authoritative home)
    /// wins over the pre-reform flat data root, chain order as declared.</summary>
    public static AbsolutePath? FindChainFile(FlintPaths paths)
    {
        foreach (var dir in new[] { paths.ConfigRoot, paths.DataRoot })
        {
            foreach (var name in IniChain)
            {
                var candidate = new AbsolutePath(dir) / name;
                if (candidate.ExistsFile())
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>The playtime pair: which of TotalPlayTime/TotalPlayTimeMigrated carried a
    /// usable value (either member may be absent — a half-populated playtime.cfg merges
    /// member-by-member with the in-chain fallback).</summary>
    private sealed record PlaytimePair(long? Total, bool? Migrated);

    /// <summary>The C++ playtime home: <c>&lt;data-root&gt;/playtime.cfg</c> (the relative
    /// name the C++ INISettingsObject opened against the chdir'd data root), read with the
    /// same QSettings codec as the chain. Unreadable or key-less file → null (the probe is
    /// silent, exactly like the C++ defaults of 0/false behind a missing file).</summary>
    private static PlaytimePair? ReadPlaytimeFile(FlintPaths paths)
    {
        AbsolutePath file = paths.DataRoot / "playtime.cfg";
        if (!file.ExistsFile())
        {
            return null;
        }

        var ini = new IniFile();
        if (!ini.LoadFile(file))
        {
            return null;
        }

        long? total = null;
        if (ini.GetValueOrDefault("TotalPlayTime") is { ValueKind: not IniValue.Kind.Invalid } totalValue)
        {
            total = Variant.AsLong(Variant.FromIniValue(totalValue));
        }

        bool? migrated = null;
        if (ini.GetValueOrDefault("TotalPlayTimeMigrated") is { ValueKind: not IniValue.Kind.Invalid } migratedValue)
        {
            migrated = Variant.AsBool(Variant.FromIniValue(migratedValue));
        }

        return total is null && migrated is null ? null : new PlaytimePair(total, migrated);
    }
}
