// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Config;
using FlintLauncher.Core.Settings;
using FlintLauncher.Core.Validation;

namespace FlintLauncher.Core.Migration;

/// <summary>The tolerant half of a legacy import (docs/VALIDATION.md section 6): a member
/// the rules refuse goes back to the value it carried before the import — it then inherits
/// its default — and is reported. A refusal on a member the import did not change is the
/// user's own value and is left alone.</summary>
internal static class LegacyImportPruning
{
    /// <summary>Prune the user-layer projection. <paramref name="validate"/> rules over the
    /// resolved snapshot, as the store's own refusal does.</summary>
    public static (FlintConfigFile Projected, IReadOnlyList<RejectedLegacyValue> Rejected) UserLayer(
        FlintConfigFile projected, FlintConfigFile before, IniFile ini, string source,
        Func<FlintConfigFile, IEnumerable<ValidationFailure>> validate)
    {
        var rejected = new List<RejectedLegacyValue>();

        // a pass that refuses something drops at least one member, so the table bounds the loop
        for (var pass = 0; pass < LegacyConfigProjection.RecordKeys.Count; pass++)
        {
            var dropped = false;
            foreach (var failure in validate(FlintConfigFold.MergeOverDefault(projected)))
            {
                if (LegacyConfigProjection.RowOf(failure.Member) is not { } row)
                {
                    continue;
                }

                var previous = LegacyConfigProjection.GetMember(before, row.Domain, row.Member);
                if (Equals(LegacyConfigProjection.GetMember(projected, row.Domain, row.Member), previous))
                {
                    continue;
                }

                projected = LegacyConfigProjection.WithMember(projected, row.Domain, row.Member, previous);
                rejected.Add(new RejectedLegacyValue(source, row.Primary,
                    LegacyConfigProjection.TextOf(ini, row), failure.Message));
                dropped = true;
            }

            if (!dropped)
            {
                break;
            }
        }

        return (projected, rejected);
    }

    /// <summary>Prune an imported instance layer. The member a failure names is found by
    /// resetting each imported key in turn: the one whose reset clears the failure owns the
    /// member. A failure no key clears is left in place — the store's write then refuses the
    /// layer, and the directory is reported as a failed conversion.</summary>
    public static (InstanceConfigFile Layer, IReadOnlyList<RejectedLegacyValue> Rejected) InstanceLayer(
        InstanceConfigFile layer, IniFile ini, string source,
        Func<InstanceConfigFile, IEnumerable<ValidationFailure>> validate)
    {
        var rejected = new List<RejectedLegacyValue>();
        foreach (var failure in validate(layer).GroupBy(static f => f.Member, StringComparer.OrdinalIgnoreCase)
                     .ToDictionary(static group => group.Key, static group => group.First().Message))
        {
            var member = failure.Key;
            var entry = InstanceConfigKeys.All.FirstOrDefault(candidate =>
                !InstanceConfigKeys.GateIniSpellings.ContainsKey(candidate.Key)
                && candidate.IsSet(layer)
                && !validate(candidate.Apply(layer, null)).Any(other =>
                    string.Equals(other.Member, member, StringComparison.OrdinalIgnoreCase)));
            if (entry is null)
            {
                continue;
            }

            layer = entry.Apply(layer, null);
            rejected.Add(new RejectedLegacyValue(source, entry.Key, TextOf(ini, entry.Key), failure.Value));
        }

        return (layer, rejected);
    }

    /// <summary>The text a key carries in the file; "" when the file does not carry it.</summary>
    private static string TextOf(IniFile ini, string key) =>
        LegacyConfigProjection.Find(ini, key, []) is { } value
            ? Variant.AsString(Variant.FromIniValue(value))
            : "";
}
