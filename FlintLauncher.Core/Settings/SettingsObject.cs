// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// This file incorporates work covered by the following copyright and
// permission notice:
//
//     Copyright 2013-2021 MultiMC Contributors
//
//     Licensed under the Apache License, Version 2.0 (the "License");
//     you may not use this file except in compliance with the License.
//     You may obtain a copy of the License at
//
//         http://www.apache.org/licenses/LICENSE-2.0
//
//     Unless required by applicable law or agreed to in writing, software
//     distributed under the License is distributed on an "AS IS" BASIS,
//     WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
//     See the License for the specific language governing permissions and
//     limitations under the License.
//
// Port of launcher/settings/SettingsObject.{h,cpp} (the registration/Get/Set surface).
//
// The only production backing store is the typed layer stack
// (Core.Config.InstanceJsonSettingsObject: flint.json -> instance.json). The C++
// RegisterOverride/RegisterPassthrough machinery has no counterpart here — the gates
// degenerate to "instance-layer member is non-null".

namespace FlintLauncher.Core.Settings;

public abstract class SettingsObject
{
    private readonly Dictionary<string, Setting> _settings = new(StringComparer.Ordinal);

    public event Action<Setting, object?>? SettingChanged;

    public event Action<Setting>? SettingReset;

    protected bool SuspendSaveFlag { get; set; }

    protected bool DoSaveFlag { get; set; }

    public Setting? RegisterSetting(IReadOnlyList<string> synonyms, object? defVal = null)
    {
        if (synonyms.Count == 0 || Contains(synonyms[0]))
        {
            return null;
        }

        var setting = new Setting(synonyms, defVal) { Storage = this };
        _settings[setting.Id] = setting;
        return setting;
    }

    public Setting? RegisterSetting(string id, object? defVal = null) => RegisterSetting([id], defVal);

    public Setting? GetSetting(string id) => _settings.GetValueOrDefault(id);

    public Setting? GetOrRegisterSetting(string id, object? defVal = null) =>
        Contains(id) ? GetSetting(id) : RegisterSetting(id, defVal);

    public object? Get(string id) => GetSetting(id)?.Get();

    /// <summary>Stores <paramref name="value"/> under <paramref name="id"/>; completes when
    /// the write is on disk.</summary>
    /// <returns>Whether the id is registered.</returns>
    public async Task<bool> SetAsync(string id, object? value, CancellationToken cancellationToken = default)
    {
        if (GetSetting(id) is not { } setting)
        {
            return false;
        }

        await setting.SetAsync(value, cancellationToken);
        return true;
    }

    /// <summary>Applies the writes in order, raising <see cref="SettingChanged"/> once per
    /// setting whose value changed. A refused value stops the batch there; the settings
    /// before it stay written.</summary>
    public virtual async Task SetManyAsync(
        IEnumerable<(Setting Setting, object? Value)> writes, CancellationToken cancellationToken = default)
    {
        foreach (var (setting, value) in writes)
        {
            await setting.SetAsync(value, cancellationToken);
        }
    }

    /// <summary>Stores the registered default under <paramref name="id"/>; completes when the
    /// write is on disk.</summary>
    public Task ResetAsync(string id, CancellationToken cancellationToken = default) =>
        GetSetting(id)?.ResetAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>Maps the setting's stored value through <paramref name="transform"/> and stores
    /// the result; completes when the write is on disk. A storage whose update can run the
    /// mapping over its own state overrides this (the playtime file does), so an edit made
    /// outside the process between the read and the write is not overwritten.</summary>
    /// <returns>Whether the id is registered.</returns>
    public virtual async Task<bool> UpdateValueAsync(string id, Func<object?, object?> transform,
        CancellationToken cancellationToken = default)
    {
        if (GetSetting(id) is not { } setting)
        {
            return false;
        }

        await setting.SetAsync(transform(setting.Get()), cancellationToken);
        return true;
    }

    public bool Contains(string id) => _settings.ContainsKey(id);

    public virtual async Task<bool> ReloadAsync(CancellationToken cancellationToken = default)
    {
        foreach (var setting in _settings.Values)
        {
            await setting.SetAsync(setting.Get(), cancellationToken);
        }

        return true;
    }

    internal async Task WriteAsync(Setting setting, object? value, CancellationToken cancellationToken)
    {
        await ChangeSettingAsync(setting, value, cancellationToken);
        EmitSettingChanged(setting, value);
    }

    internal async Task ResetValueAsync(Setting setting, CancellationToken cancellationToken)
    {
        await ResetSettingAsync(setting, cancellationToken);
        SettingReset?.Invoke(setting);
    }

    /// <summary>Raises <see cref="SettingChanged"/> for a setting whose value landed.</summary>
    internal void EmitSettingChanged(Setting setting, object? value) => SettingChanged?.Invoke(setting, value);

    /// <summary>Persists the new value of a setting that changed; completes when the write is
    /// on disk.</summary>
    protected abstract Task ChangeSettingAsync(Setting setting, object? value, CancellationToken cancellationToken);

    /// <summary>Persists the registered default of a setting; completes when the write is on
    /// disk.</summary>
    protected abstract Task ResetSettingAsync(Setting setting, CancellationToken cancellationToken);

    internal abstract object? RetrieveValue(Setting setting);

    public abstract void SuspendSave();

    public abstract void ResumeSave();
}
