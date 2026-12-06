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
// Port of launcher/settings/Setting.{h,cpp}. QVariant becomes object? with Variant helpers.

namespace FlintLauncher.Core.Settings;

public class Setting(IReadOnlyList<string> synonyms, object? defVal = null)
{
    /// <summary>All config-file keys this setting answers to, in order of preference.</summary>
    public IReadOnlyList<string> ConfigKeys => synonyms;

    public string Id => synonyms[0];

    public virtual object? Default { get; } = defVal;

    internal SettingsObject? Storage { get; init; }

    public virtual object? Get()
    {
        var storage = Storage;
        if (storage is null)
        {
            return Default;
        }

        var test = storage.RetrieveValue(this);
        return test is null ? Default : test;
    }

    /// <summary>Stores <paramref name="value"/> in place of the current one when they differ;
    /// completes when the write is on disk.</summary>
    public virtual Task SetAsync(object? value, CancellationToken cancellationToken = default) =>
        Equals(Get(), value) ? Task.CompletedTask
            : Storage?.WriteAsync(this, value, cancellationToken) ?? Task.CompletedTask;

    /// <summary>Stores the registered default; completes when the write is on disk.</summary>
    public virtual Task ResetAsync(CancellationToken cancellationToken = default) =>
        Storage?.ResetValueAsync(this, cancellationToken) ?? Task.CompletedTask;
}
