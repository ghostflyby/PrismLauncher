// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The instance settings object over the typed store set (the SettingsObject shape the
// instance/launch layer reads through, backed by flint.json -> settings.json +
// .local/settings.json + instance.json + playtime.json):
//
//  - READS resolve through the fold per key (InstanceConfigKeys): instance-layer member
//    when set, else the user layer (the live flint.json snapshot), else the registered
//    Setting default (the instance-only keys' defaults). The instance layer is the merged
//    settings view for the config keys, the descriptor record for the data keys.
//  - WRITES route by the registry's placement (docs/reform/LAYERING.md section 3): a
//    descriptor key persists to instance.json, a Roamable/Local key to the settings file
//    its placement owns, and a passthrough key lands nowhere (the console buffer pair is
//    global-only).
//  - The runtime time trio (lastLaunchTime/lastTimePlayed/totalTimePlayed) routes to
//    playtime.json, never to the config.
//  - The Override* gates are DERIVED: reading computes "any family member set"; writing
//    false clears the family — one commit, in the one file the family lives in.
//
// This replaces the IniSettingsObject instance.cfg store (the INI write path is gone)
// and, together with the typed user stack, retires the FlintConfigSettings adapter.

using FlintLauncher.Core.Settings;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Options;
using TruePath;

namespace FlintLauncher.Core.Config;

public sealed class InstanceJsonSettingsObject(AbsolutePath instanceRoot, InstanceEnvironment environment) : SettingsObject
{
    private readonly IOptionsMonitor<FlintConfigFile>? _userConfig = environment.UserConfig;

    /// <summary>The typed instance.json store (the descriptor's data members).</summary>
    public InstanceDescriptorStore DescriptorStore { get; } = new(instanceRoot, environment);

    /// <summary>The typed settings store over settings.json + .local/settings.json (the
    /// instance config, split by the registry's per-key placement).</summary>
    public InstanceSettingsStore SettingsStore { get; } = new(instanceRoot, environment);

    /// <summary>The typed playtime.json store (the runtime time trio).</summary>
    public InstancePlaytimeStore PlaytimeStore { get; } = new(instanceRoot, environment);

    /// <summary>The live user-layer read face (flint.json) when one is wired, for hosts that
    /// hand the same stack onward — null on bare fixtures.</summary>
    public IOptionsMonitor<FlintConfigFile>? UserConfig => _userConfig;

    /// <summary>The live user layer (flint.json), or the record defaults when the host has no
    /// config store (bare fixtures) — matching the former unset-global behavior.</summary>
    public FlintConfigFile UserLayer => _userConfig?.CurrentValue ?? FlintConfigFile.Default();

    protected override void ChangeSetting(Setting setting, object? value)
    {
        switch (setting.Id)
        {
            case "lastLaunchTime":
                PlaytimeStore.Update(s => s with { LastLaunchTime = Variant.AsLong(value) });
                break;
            case "lastTimePlayed":
                PlaytimeStore.Update(s => s with { LastTimePlayed = Variant.AsLong(value) });
                break;
            case "totalTimePlayed":
                PlaytimeStore.Update(s => s with { TotalTimePlayed = Variant.AsLong(value) });
                break;
            default:
                if (Commit(setting.Id, value))
                {
                    // the trio's home lands beside the config on the first write of any kind
                    PlaytimeStore.EnsureMaterialized();
                }

                break;
        }
    }

    protected override void ResetSetting(Setting setting)
    {
        if (IsStateKey(setting.Id))
        {
            // the trio's registered default is 0 — a reset zeroes the runtime state
            ChangeSetting(setting, 0L);
            return;
        }

        if (Commit(setting.Id, null))
        {
            PlaytimeStore.EnsureMaterialized();
        }
    }

    /// <summary>One store commit for every config-backed write of the batch: both
    /// candidates (settings, descriptor) carry their whole share of the batch and are
    /// validated before anything is written — a refusal persists nothing. The commits then
    /// run in the order every instance pass keeps: playtime first, the settings files next,
    /// instance.json last (docs/reform/LAYERING.md section 8: the store that shares its
    /// path with a legacy source saves after the stores it feeds).</summary>
    public override void SetMany(IEnumerable<(Setting Setting, object? Value)> writes)
    {
        var batch = writes.ToArray();
        var trio = batch.Where(static write => IsStateKey(write.Setting.Id)).ToArray();
        var config = batch.Where(static write => !IsStateKey(write.Setting.Id))
            .Where(static write => !Equals(write.Setting.Get(), write.Value))
            .ToArray();
        var entries = config.Select(static write => (
                write.Setting, write.Value,
                Entry: InstanceConfigKeys.Resolve(write.Setting.Id) ??
                       throw new InvalidOperationException($"unknown instance settings key '{write.Setting.Id}'")))
            .ToArray();

        if (entries.Length > 0)
        {
            RefuseIfBatchIntroducesViolations(entries);
        }

        foreach (var (setting, value) in trio)
        {
            setting.Set(value);
        }

        if (entries.Length > 0)
        {
            SettingsStore.Update(
                roamable => entries.Aggregate(roamable, (payload, write) =>
                    write.Entry.Placement == InstancePlacement.Roamable
                        ? write.Entry.ApplySettings!(payload, write.Value)
                        : payload),
                local => entries.Aggregate(local, (payload, write) =>
                    write.Entry.Placement == InstancePlacement.Local
                        ? write.Entry.ApplySettings!(payload, write.Value)
                        : payload));
            DescriptorStore.Update(current => entries.Aggregate(current, (payload, write) =>
                write.Entry.Placement == InstancePlacement.Descriptor
                    ? write.Entry.ApplyDescriptor!(payload, write.Value)
                    : payload));
            PlaytimeStore.EnsureMaterialized();
        }

        foreach (var (setting, value, _) in entries)
        {
            EmitSettingChanged(setting, value);
        }
    }

    internal override object? RetrieveValue(Setting setting)
    {
        if (IsStateKey(setting.Id))
        {
            return setting.Id switch
            {
                "lastLaunchTime" => PlaytimeStore.Current.LastLaunchTime,
                "lastTimePlayed" => PlaytimeStore.Current.LastTimePlayed,
                _ => PlaytimeStore.Current.TotalTimePlayed,
            };
        }

        if (InstanceConfigKeys.Resolve(setting.Id) is not { } entry)
        {
            return null; // registered but unmapped would be a registry gap — Setting falls back
        }

        return entry.Get(UserLayer, SettingsStore.Current, DescriptorStore.Current);
    }

    public override void SuspendSave() { }

    public override void ResumeSave() { }

    /// <summary>The placement-routed write of one key. Returns false for a passthrough key:
    /// nothing lands in any instance file, and no store is touched.</summary>
    /// <exception cref="InvalidOperationException">The key has no registry entry.</exception>
    private bool Commit(string key, object? value)
    {
        var entry = InstanceConfigKeys.Resolve(key) ??
                    // unknown key with no registry entry: refuse loudly rather than silently dropping
                    throw new InvalidOperationException($"unknown instance settings key '{key}'");
        switch (entry.Placement)
        {
            case InstancePlacement.Descriptor:
                DescriptorStore.Update(current => entry.ApplyDescriptor!(current, value));
                break;
            case InstancePlacement.Local:
                SettingsStore.Update(roamable => roamable, current => entry.ApplySettings!(current, value));
                break;
            case InstancePlacement.Roamable:
                SettingsStore.Update(current => entry.ApplySettings!(current, value), local => local);
                break;
            default:
                return false;
        }

        return true;
    }

    /// <summary>The batch's refusal check: each store's candidate is judged against the
    /// failures its current payload already carries, and only the failures the batch
    /// introduces refuse it — the same contract a single keyed write keeps
    /// (docs/VALIDATION.md section 1).</summary>
    /// <exception cref="ValidationFailedException">Carries the failures the batch
    /// introduces across both stores; nothing was written.</exception>
    private void RefuseIfBatchIntroducesViolations(
        IReadOnlyList<(Setting Setting, object? Value, InstanceKeyEntry Entry)> entries)
    {
        var settingsCandidate = SettingsStore.Current;
        var descriptorCandidate = DescriptorStore.Current;
        foreach (var write in entries)
        {
            switch (write.Entry.Placement)
            {
                case InstancePlacement.Descriptor:
                    descriptorCandidate = write.Entry.ApplyDescriptor!(descriptorCandidate, write.Value);
                    break;
                case InstancePlacement.Local or InstancePlacement.Roamable:
                    settingsCandidate = write.Entry.ApplySettings!(settingsCandidate, write.Value);
                    break;
            }
        }

        var introduced = SettingsStore.Validate(settingsCandidate).Failures
            .Except(SettingsStore.Validate(SettingsStore.Current).Failures)
            .Concat(DescriptorStore.Validate(descriptorCandidate).Failures
                .Except(DescriptorStore.Validate(DescriptorStore.Current).Failures))
            .ToArray();
        if (introduced.Length > 0)
        {
            throw new ValidationFailedException(introduced);
        }
    }

    private static bool IsStateKey(string id) =>
        id is "lastLaunchTime" or "lastTimePlayed" or "totalTimePlayed";
}
