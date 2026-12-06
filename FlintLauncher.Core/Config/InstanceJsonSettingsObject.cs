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

public sealed class InstanceJsonSettingsObject : SettingsObject
{
    private readonly IOptionsMonitor<FlintConfigFile>? _userConfig;

    private InstanceJsonSettingsObject(InstanceDescriptorStore descriptor, InstanceSettingsStore settings,
        InstancePlaytimeStore playtime, InstanceEnvironment environment)
    {
        _userConfig = environment.UserConfig;
        DescriptorStore = descriptor;
        SettingsStore = settings;
        PlaytimeStore = playtime;
    }

    /// <summary>Reads the files of an instance root and returns the settings object over
    /// them: instance.json, settings.json with .local/settings.json, and playtime.json.</summary>
    public static async Task<InstanceJsonSettingsObject> CreateAsync(AbsolutePath instanceRoot, InstanceEnvironment environment)
    {
        var descriptor = InstanceDescriptorStore.CreateAsync(instanceRoot, environment);
        var settings = InstanceSettingsStore.CreateAsync(instanceRoot, environment);
        var playtime = InstancePlaytimeStore.CreateAsync(instanceRoot, environment);
        await Task.WhenAll(descriptor, settings, playtime);
        return new InstanceJsonSettingsObject(await descriptor, await settings, await playtime, environment);
    }

    /// <summary>The typed instance.json store (the descriptor's data members).</summary>
    public InstanceDescriptorStore DescriptorStore { get; }

    /// <summary>The typed settings store over settings.json + .local/settings.json (the
    /// instance config, split by the registry's per-key placement).</summary>
    public InstanceSettingsStore SettingsStore { get; }

    /// <summary>The typed playtime.json store (the runtime time trio).</summary>
    public InstancePlaytimeStore PlaytimeStore { get; }

    /// <summary>The live user-layer read face (flint.json) when one is wired, for hosts that
    /// hand the same stack onward — null on bare fixtures.</summary>
    public IOptionsMonitor<FlintConfigFile>? UserConfig => _userConfig;

    /// <summary>The live user layer (flint.json), or the record defaults when the host has no
    /// config store (bare fixtures) — matching the former unset-global behavior.</summary>
    public FlintConfigFile UserLayer => _userConfig?.CurrentValue ?? FlintConfigFile.Default();

    /// <summary>Persists one key to the one file its placement owns: a descriptor key to
    /// instance.json, a Roamable or Local key to the settings file its placement owns, the
    /// runtime time trio to playtime.json. A passthrough key lands in no instance file, and
    /// no store is touched. The first write of any kind lands playtime.json beside the
    /// config.</summary>
    /// <exception cref="InvalidOperationException">The key has no registry entry.</exception>
    protected override async Task ChangeSettingAsync(Setting setting, object? value,
        CancellationToken cancellationToken)
    {
        if (IsStateKey(setting.Id))
        {
            await PlaytimeStore.UpdateAsync(state => ApplyState(state, setting.Id, value), cancellationToken);
            return;
        }

        var entry = InstanceConfigKeys.Resolve(setting.Id) ??
                    // unknown key with no registry entry: refuse loudly rather than silently dropping
                    throw new InvalidOperationException($"unknown instance settings key '{setting.Id}'");
        switch (entry.Placement)
        {
            case InstancePlacement.Descriptor:
                await DescriptorStore.UpdateAsync(current => entry.ApplyDescriptor!(current, value), cancellationToken);
                break;
            case InstancePlacement.Local:
            case InstancePlacement.Roamable:
                await SettingsStore.UpdateAsync(entry.Placement, current => entry.ApplySettings!(current, value),
                    cancellationToken);
                break;
            default:
                return;
        }

        // the trio's home lands beside the config on the first write of any kind
        await PlaytimeStore.EnsureMaterializedAsync();
    }

    protected override Task ResetSettingAsync(Setting setting, CancellationToken cancellationToken) =>
        // the trio's registered default is 0 — a reset zeroes the runtime state
        IsStateKey(setting.Id)
            ? ChangeSettingAsync(setting, 0L, cancellationToken)
            : ChangeSettingAsync(setting, null, cancellationToken);

    /// <summary>The trio's mapping runs inside the playtime store's update: an edit made
    /// outside the process since the last read is adopted first, so the accumulated value is
    /// not computed over a stale snapshot.</summary>
    public override async Task<bool> UpdateValueAsync(string id, Func<object?, object?> transform,
        CancellationToken cancellationToken = default)
    {
        if (!IsStateKey(id))
        {
            return await base.UpdateValueAsync(id, transform, cancellationToken);
        }

        if (GetSetting(id) is not { } setting)
        {
            return false;
        }

        object? next = null;
        await PlaytimeStore.UpdateAsync(state =>
        {
            next = transform(StateValue(state, id));
            return ApplyState(state, id, next);
        }, cancellationToken);
        EmitSettingChanged(setting, next);
        return true;
    }

    // the settings files commit in the pass order: .local first, the roaming file last
    private static readonly InstancePlacement[] SettingsOrder = [InstancePlacement.Local, InstancePlacement.Roamable];

    /// <summary>Applies the writes file by file — playtime.json, the settings files,
    /// instance.json last (docs/reform/LAYERING.md section 8) — each as the one update
    /// carrying its whole share: a rule that refuses one value of a file lands none of that
    /// file's. A refused file stops the batch there; the files before it stay written.
    /// <see cref="SettingsObject.SettingChanged"/> is raised once per setting whose value
    /// landed; a write equal to the current value is none.</summary>
    /// <exception cref="InvalidOperationException">A key has no registry entry.</exception>
    /// <exception cref="ValidationFailedException">A file's update introduces a rule
    /// violation; that file and the ones after it are not written.</exception>
    public override async Task SetManyAsync(
        IEnumerable<(Setting Setting, object? Value)> writes, CancellationToken cancellationToken = default)
    {
        var changed = writes.Where(write => !Equals(write.Setting.Get(), write.Value)).ToArray();
        var trio = changed.Where(write => IsStateKey(write.Setting.Id)).ToArray();
        var files = changed.Where(write => !IsStateKey(write.Setting.Id))
            .Select(write => (write.Setting, write.Value,
                Entry: InstanceConfigKeys.Resolve(write.Setting.Id) ??
                        // unknown key with no registry entry: refuse loudly rather than silently dropping
                        throw new InvalidOperationException($"unknown instance settings key '{write.Setting.Id}'")))
            .ToArray();

        if (trio.Length != 0)
        {
            await PlaytimeStore.UpdateAsync(state => trio.Aggregate(state,
                (current, write) => ApplyState(current, write.Setting.Id, write.Value)), cancellationToken);
            Landed(trio);
        }

        foreach (var placement in SettingsOrder)
        {
            if (files.Where(file => file.Entry.Placement == placement).ToArray() is not { Length: > 0 } share)
            {
                continue;
            }

            await SettingsStore.UpdateAsync(placement, current => share.Aggregate(current,
                (payload, file) => file.Entry.ApplySettings!(payload, file.Value)), cancellationToken);
            await PlaytimeStore.EnsureMaterializedAsync();
            Landed(share.Select(file => (file.Setting, file.Value)));
        }

        if (files.Where(file => file.Entry.Placement == InstancePlacement.Descriptor).ToArray()
            is { Length: > 0 } descriptor)
        {
            await DescriptorStore.UpdateAsync(current => descriptor.Aggregate(current,
                (payload, file) => file.Entry.ApplyDescriptor!(payload, file.Value)), cancellationToken);
            await PlaytimeStore.EnsureMaterializedAsync();
            Landed(descriptor.Select(file => (file.Setting, file.Value)));
        }
    }

    private void Landed(IEnumerable<(Setting Setting, object? Value)> writes)
    {
        foreach (var (setting, value) in writes)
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

    /// <summary>The trio's home: one of its three values on the playtime record.</summary>
    private static InstancePlaytimeFile ApplyState(InstancePlaytimeFile state, string id, object? value) =>
        id switch
        {
            "lastLaunchTime" => state with { LastLaunchTime = Variant.AsLong(value) },
            "lastTimePlayed" => state with { LastTimePlayed = Variant.AsLong(value) },
            _ => state with { TotalTimePlayed = Variant.AsLong(value) },
        };

    /// <summary>The trio's value on the playtime record, for the update's transform.</summary>
    private static object StateValue(InstancePlaytimeFile state, string id) =>
        id switch
        {
            "lastLaunchTime" => state.LastLaunchTime,
            "lastTimePlayed" => state.LastTimePlayed,
            _ => state.TotalTimePlayed,
        };

    private static bool IsStateKey(string id) =>
        id is "lastLaunchTime" or "lastTimePlayed" or "totalTimePlayed";
}
