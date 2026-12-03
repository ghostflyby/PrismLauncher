// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

namespace FlintLauncher.Core.Config;

/// <summary>The JSON shape a settings key's value takes. A scalar key declares none.</summary>
public enum SettingsJsonShape
{
    /// <summary>A JSON object whose values are all strings (the custom environment).</summary>
    Map,

    /// <summary>A JSON array whose elements are all strings.</summary>
    StringList,

    /// <summary>A JSON array of shortcut objects: a string <c>name</c>, a string
    /// <c>filePath</c> and an integer <c>target</c> from 0 to 2.</summary>
    Shortcuts,
}
