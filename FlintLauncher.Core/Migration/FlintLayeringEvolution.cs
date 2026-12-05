// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Config;
using FlintLauncher.Core.Settings;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Migration;

/// <summary>The launcher's own layout evolution (docs/reform/LAYERING.md section 8): the
/// pre-layering flint.json — one resolved file whose every member is materialized — becomes
/// the raw pair of explicit values. It runs at start and waits for no user decision, and it
/// is re-runnable: a pass interrupted before its seal finds an unsettled layout and
/// completes what the first run left.</summary>
public static class FlintLayeringEvolution
{
    /// <summary>Evolve the two launcher config files to the raw layer, then seal the
    /// flint-layering record. The payloads are replaced whole, member by member never
    /// merged: both current payloads pass the resolved-shape reader (a member equal to its
    /// record default reads as unset — a materialized default is legacy source, not a
    /// choice), and the replacement is <c>new roamable = the roamable file's explicit
    /// set</c>, <c>new local = the local file's explicit set ∪ the roamable file's explicit
    /// values at local positions</c>. The local file is authoritative: a member it already
    /// carries keeps its value, the roamable copy only fills a member the local position
    /// lacks. The commit rides the store's ordinary write path, so flint.json — the file
    /// that shares its path with the legacy source — is saved last. The values the rules
    /// refuse drop back to the unset state and are reported (docs/VALIDATION.md section 6)
    /// — without the drop, the commit would refuse and the seal would never land. A failed
    /// pass leaves everything to the next start: the caller catches, the seal stays
    /// unwritten, and the INI projection stays gated off. A config file that exists but
    /// does not read as a layer throws: the pass has no source for its values and must not
    /// replace them, so the layout stays pending. Returns the values that were
    /// dropped.</summary>
    /// <exception cref="IOException">A config file exists and does not read as a layer;
    /// nothing was written and the seal stays unwritten.</exception>
    public static IReadOnlyList<RejectedLegacyValue> Run(FlintConfigStore config,
        MigrationDecisionStore? decisions)
    {
        // the seal is the one-shot gate: a record means the layout is the raw pair already
        if (decisions?.Read(FlintMigration.LayeringSourceName) is not null)
        {
            return [];
        }

        // the raw payloads are read and the dual candidates computed under the store's
        // mutation lock, so a settings write landing mid-pass is already in the files the
        // reader sees instead of being reverted by the wholesale replace. Both payloads
        // come from the disk (the files are the layout the pass recovers): an in-memory
        // snapshot that a failed save left ahead of the files must not shadow them
        IReadOnlyList<RejectedLegacyValue> rejected = [];
        (FlintConfigFile Roamable, FlintConfigFile Local)? commit = null;
        config.Update(
            _ =>
            {
                ThrowWhenUnreadable(config.FilePath, config.RawRoamable());
                ThrowWhenUnreadable(config.LocalFilePath, config.RawLocal());
                (commit, rejected) = ComputeCommit(config.RawRoamable() ?? new FlintConfigFile(),
                    config.RawLocal() ?? new FlintConfigFile(), config);
                return commit.Value.Roamable;
            },
            _ => commit!.Value.Local);
        FlintMigration.SealLayeringDecision(decisions);
        return rejected;
    }

    /// <summary>A file whose bytes are there but read as nothing — unreadable, or not the
    /// JSON the record binds — is not a missing layer: the pass has no source for its
    /// values, and replacing the file would drop them. The next start runs again; a corrupt
    /// file is rewritten by the store's own next write, as it is without the pass.</summary>
    /// <exception cref="IOException">The file exists and does not read as a layer.</exception>
    private static void ThrowWhenUnreadable(AbsolutePath path, FlintConfigFile? payload)
    {
        if (payload is null && path.ExistsFile())
        {
            throw new IOException($"{path.Value} does not read as a config layer; the layout stays pending");
        }
    }

    /// <summary>The evolution commit for one pair of raw payloads: the reader strips every
    /// member that sits at its record default, the replacement routes the survivors by
    /// placement, the rules prune the candidate's resolved union against the view the
    /// files served before, and a refused member leaves its payload.</summary>
    private static ((FlintConfigFile Roamable, FlintConfigFile Local) Payloads,
        IReadOnlyList<RejectedLegacyValue> Rejected) ComputeCommit(
        FlintConfigFile roamableRaw, FlintConfigFile localRaw, FlintConfigStore config)
    {
        var (roamable, local) = Evolve(roamableRaw, localRaw);
        var candidate = FlintConfigFold.Fold(roamable, local);
        var (pruned, rejected) = LegacyImportPruning.UserLayer(
            candidate, config.Current, new IniFile(), "flint.json",
            snapshot => config.Validate(snapshot).Failures);

        // the pruning reset the refused members on the resolved view; on the raw payloads
        // the same reset is the member leaving its file — the commit replaces both, so the
        // value the resolved view served (the default behind the dropped one) is what the
        // fold serves again
        foreach (var row in LegacyConfigProjection.RecordKeys)
        {
            if (Equals(LegacyConfigProjection.GetMember(pruned, row.Domain, row.Member),
                    LegacyConfigProjection.GetMember(candidate, row.Domain, row.Member)))
            {
                continue;
            }

            if (row.Placement == ConfigPlacement.Local)
            {
                local = LegacyConfigProjection.WithMember(local, row.Domain, row.Member, null);
            }
            else
            {
                roamable = LegacyConfigProjection.WithMember(roamable, row.Domain, row.Member, null);
            }
        }

        return ((roamable, local), rejected);
    }

    /// <summary>The whole-payload replacement: every projection row is judged explicit
    /// against its record default in its source file (a raw payload's members all pass —
    /// unless one explicitly carries the default value, which the safe side reads as
    /// unset), and lands in the payload of its placement; a local-position member set in
    /// both files keeps the local file's value.</summary>
    internal static (FlintConfigFile Roamable, FlintConfigFile Local) Evolve(
        FlintConfigFile roamableSource, FlintConfigFile localSource)
    {
        FlintConfigFile roamable = new(), local = new();
        foreach (var row in LegacyConfigProjection.RecordKeys)
        {
            switch (row.Placement)
            {
                case ConfigPlacement.Roamable when
                    LegacyConfigProjection.IsExplicit(roamableSource, row.Domain, row.Member):
                    roamable = CopyMember(roamable, row, roamableSource);
                    break;
                case ConfigPlacement.Local:
                    // the local file is authoritative: a member it already set keeps its
                    // value, and the roamable copy — the pre-layering resolved file
                    // materialized every member — only fills a member the local file lacks
                    if (LegacyConfigProjection.IsExplicit(localSource, row.Domain, row.Member))
                    {
                        local = CopyMember(local, row, localSource);
                    }
                    else if (LegacyConfigProjection.IsExplicit(roamableSource, row.Domain, row.Member))
                    {
                        local = CopyMember(local, row, roamableSource);
                    }

                    break;
            }
        }

        return (roamable, local);
    }

    private static FlintConfigFile CopyMember(FlintConfigFile target, LegacyConfigKey row,
        FlintConfigFile source) =>
        LegacyConfigProjection.WithMember(target, row.Domain, row.Member,
            LegacyConfigProjection.GetMember(source, row.Domain, row.Member));
}
