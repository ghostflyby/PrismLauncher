// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The instance settings object over the typed layer stack (the
// SettingsObject shape the instance/launch layer reads through, backed by
// flint.json -> instance.json):
//
//  - READS resolve through the fold per key (InstanceConfigKeys): instance-layer member
//    when set, else the user layer (the live flint.json snapshot), else the registered
//    Setting default (the instance-only keys' defaults).
//  - WRITES land in the instance layer only and persist instance.json atomically (the
//    directory is Flint format already — the manual migration converted any instance.cfg
//    before discovery listed the instance).
//  - The runtime time trio (lastLaunchTime/lastTimePlayed/totalTimePlayed) routes to
//    playtime.json, never to the config.
//  - The Override* gates are DERIVED: reading computes "any family member set"; writing
//    false clears the family. The passthrough pair reads the user layer and drops
//    instance-side writes.
//
// This replaces the IniSettingsObject instance.cfg store (the INI write path is gone)
// and, together with the typed user stack, retires the FlintConfigSettings adapter.

using FlintLauncher.Core.Settings;
using Microsoft.Extensions.Options;
using TruePath;

namespace FlintLauncher.Core.Config;

public sealed class InstanceJsonSettingsObject(AbsolutePath instanceRoot, InstanceEnvironment environment) : SettingsObject
{
    private readonly IOptionsMonitor<FlintConfigFile>? _userConfig = environment.UserConfig;

    /// <summary>The typed instance.json store (dual-track marker + write target).</summary>
    public InstanceConfigStore ConfigStore { get; } = new(instanceRoot, environment);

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
                ConfigStore.Update(current => Apply(setting.Id, current, value));
                // the trio's home lands beside the config on the first write of any kind
                PlaytimeStore.EnsureMaterialized();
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

        ConfigStore.Update(current => Apply(setting.Id, current, null));
        PlaytimeStore.EnsureMaterialized();
    }

    /// <summary>One store commit for every config-backed write of the batch: the candidate
    /// layer carries them all, so the rules see the batch as a whole and a refusal
    /// persists nothing — the time trio included, whose per-key writes follow the commit.</summary>
    public override void SetMany(IEnumerable<(Setting Setting, object? Value)> writes)
    {
        var batch = writes.ToArray();
        var layer = batch.Where(static write => !IsStateKey(write.Setting.Id))
            .Where(static write => !Equals(write.Setting.Get(), write.Value))
            .ToArray();
        if (layer.Length > 0)
        {
            ConfigStore.Update(current => layer.Aggregate(current,
                (payload, write) => Apply(write.Setting.Id, payload, write.Value)));
            PlaytimeStore.EnsureMaterialized();
        }

        foreach (var (setting, value) in batch.Where(static write => IsStateKey(write.Setting.Id)))
        {
            setting.Set(value);
        }

        foreach (var (setting, value) in layer)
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

        return entry.Get(UserLayer, ConfigStore.Current);
    }

    public override void SuspendSave() { }

    public override void ResumeSave() { }

    private static bool IsStateKey(string id) =>
        id is "lastLaunchTime" or "lastTimePlayed" or "totalTimePlayed";

    private static InstanceConfigFile Apply(string key, InstanceConfigFile current, object? value) =>
        InstanceConfigKeys.Resolve(key) is { } entry
            ? entry.Apply(current, value)
            : // unknown key with no registry entry: refuse loudly rather than silently dropping
            throw new InvalidOperationException($"unknown instance settings key '{key}'");
}
