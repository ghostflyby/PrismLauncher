// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Config;
using FlintLauncher.Core.Settings;
using FlintLauncher.Core.Validation;

namespace FlintLauncher.Core.Migration;

/// <summary>The tolerant half of a legacy import (docs/VALIDATION.md section 6): a member
/// the rules refuse goes back to the value it carried before the import — it then inherits
/// its default — and is reported. Only the failures the file did not already carry are the
/// import's to clear: a refusal on a member the import did not change is the user's own
/// value and is left alone.</summary>
internal static class LegacyImportPruning
{
    /// <summary>Prune the user-layer projection. <paramref name="validate"/> rules over the
    /// resolved snapshot, as the store's own refusal does.</summary>
    public static (FlintConfigFile Projected, IReadOnlyList<RejectedLegacyValue> Rejected) UserLayer(
        FlintConfigFile projected, FlintConfigFile before, IniFile ini, string source,
        Func<FlintConfigFile, IEnumerable<ValidationFailure>> validate)
    {
        var rejected = new List<RejectedLegacyValue>();
        var kept = validate(FlintConfigFold.MergeOverDefault(before)).ToHashSet();

        bool Fails(FlintConfigFile snapshot, string member) =>
            validate(FlintConfigFold.MergeOverDefault(snapshot)).Any(failure =>
                failure.Member.Equals(member, StringComparison.OrdinalIgnoreCase) && !kept.Contains(failure));

        // a pass that keeps going drops at least one member, so the table bounds the loop
        for (var pass = 0; pass < LegacyConfigProjection.RecordKeys.Count; pass++)
        {
            var dropped = false;
            foreach (var failure in validate(FlintConfigFold.MergeOverDefault(projected))
                         .Where(failure => !kept.Contains(failure))
                         .GroupBy(static failure => failure.Member, StringComparer.OrdinalIgnoreCase)
                         .Select(static group => group.First()))
            {
                if (LegacyConfigProjection.RowOf(failure.Member) is not { } blamed || !Fails(projected, failure.Member))
                {
                    continue;
                }

                foreach (var row in RowsToDrop(projected, before, blamed, failure.Member, Fails))
                {
                    projected = LegacyConfigProjection.WithMember(projected, row.Domain, row.Member,
                        LegacyConfigProjection.GetMember(before, row.Domain, row.Member));
                    rejected.Add(new RejectedLegacyValue(source, row.Primary,
                        LegacyConfigProjection.TextOf(ini, row), failure.Message));
                    dropped = true;
                }
            }

            if (!dropped)
            {
                break;
            }
        }

        return (projected, rejected);
    }

    /// <summary>The rows whose return to the pre-import value clears the failure: the
    /// member the rule named first, then the other members of its domain the projection
    /// changed, one at a time. A cross-member rule may name a member that is not the
    /// offending one — the memory pair names the maximum whichever side moved — and no
    /// single return may clear it; then the whole changed domain goes back to what the
    /// file carried. Nothing changed in the domain means the failure was never the
    /// import's.</summary>
    private static IReadOnlyList<LegacyConfigKey> RowsToDrop(
        FlintConfigFile projected, FlintConfigFile before, LegacyConfigKey blamed, string member,
        Func<FlintConfigFile, string, bool> fails)
    {
        LegacyConfigKey[] changed = [.. LegacyConfigProjection.RecordKeys
            .Where(row => row.Domain == blamed.Domain && Changed(projected, before, row))
            .OrderBy(row => row == blamed ? 0 : 1)];

        foreach (var row in changed)
        {
            if (!fails(Returned(projected, before, row), member))
            {
                return [row];
            }
        }

        return changed;
    }

    private static FlintConfigFile Returned(FlintConfigFile projected, FlintConfigFile before, LegacyConfigKey row) =>
        LegacyConfigProjection.WithMember(projected, row.Domain, row.Member,
            LegacyConfigProjection.GetMember(before, row.Domain, row.Member));

    private static bool Changed(FlintConfigFile projected, FlintConfigFile before, LegacyConfigKey row) =>
        !Equals(LegacyConfigProjection.GetMember(projected, row.Domain, row.Member),
            LegacyConfigProjection.GetMember(before, row.Domain, row.Member));

    /// <summary>Prune an imported settings layer against the failures of an empty layer.
    /// The layer has no pre-import values to fall back on, so the keys it sets go back to
    /// inheriting one at a time — the member the rule named first — until one clears the
    /// failure; when no single key clears it, the keys of the named member's gate family
    /// that the layer carries go back together. A failure nothing clears is left in place —
    /// the store's write then refuses the layer, and the directory is reported as a failed
    /// conversion. The descriptor keys are not pruned: none of them carries a rule.</summary>
    public static (InstanceSettingsFile Layer, IReadOnlyList<RejectedLegacyValue> Rejected) SettingsLayer(
        InstanceSettingsFile layer, IniFile ini, string source,
        Func<InstanceSettingsFile, IEnumerable<ValidationFailure>> validate)
    {
        var rejected = new List<RejectedLegacyValue>();
        var kept = validate(InstanceSettingsFile.Default()).ToHashSet();
        var keys = InstanceConfigKeys.All
            .Where(candidate => candidate.Placement is InstancePlacement.Roamable or InstancePlacement.Local)
            .Where(candidate => !InstanceConfigKeys.GateIniSpellings.ContainsKey(candidate.Key))
            .ToArray();

        bool Fails(InstanceSettingsFile candidate, string member) =>
            validate(candidate).Any(failure =>
                failure.Member.Equals(member, StringComparison.OrdinalIgnoreCase) && !kept.Contains(failure));

        // a pass that keeps going resets at least one key, so the key count bounds the loop
        for (var pass = 0; pass < keys.Length; pass++)
        {
            var dropped = false;
            foreach (var failure in validate(layer)
                         .Where(failure => !kept.Contains(failure))
                         .GroupBy(static failure => failure.Member, StringComparer.OrdinalIgnoreCase)
                         .Select(static group => group.First()))
            {
                if (!Fails(layer, failure.Member))
                {
                    continue;
                }

                var named = failure.Member[(failure.Member.LastIndexOf('.') + 1)..];
                var set = keys.Where(candidate => candidate.IsSet(layer, InstanceDescriptorFile.Default()))
                    .OrderBy(candidate => string.Equals(candidate.Key, named, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ToArray();
                var owner = set.FirstOrDefault(candidate => !Fails(candidate.ApplySettings!(layer, null), failure.Member));
                foreach (var key in owner is not null ? [owner] : FamilyOf(set, named))
                {
                    layer = key.ApplySettings!(layer, null);
                    rejected.Add(new RejectedLegacyValue(source, key.Key, TextOf(ini, key.Key), failure.Message));
                    dropped = true;
                }
            }

            if (!dropped)
            {
                break;
            }
        }

        return (layer, rejected);
    }

    /// <summary>The gate family of the key the failure's member path names ("…
    /// maxMemAlloc" names MaxMemAlloc, of the OverrideMemory family): the keys that inherit
    /// together. None when the path names none of the set keys, or the named key has no
    /// family.</summary>
    private static IReadOnlyList<InstanceKeyEntry> FamilyOf(IReadOnlyList<InstanceKeyEntry> set, string named)
    {
        var key = set.FirstOrDefault(candidate =>
            string.Equals(candidate.Key, named, StringComparison.OrdinalIgnoreCase));
        return key?.GateKey is { } gate
            ? [.. set.Where(entry => entry.GateKey == gate)]
            : [];
    }

    /// <summary>The text a key carries in the file; "" when the file does not carry it.</summary>
    private static string TextOf(IniFile ini, string key) =>
        LegacyConfigProjection.Find(ini, key, []) is { } value
            ? Variant.AsString(Variant.FromIniValue(value))
            : "";
}
