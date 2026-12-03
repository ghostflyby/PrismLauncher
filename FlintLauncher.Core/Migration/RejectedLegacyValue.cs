// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

namespace FlintLauncher.Core.Migration;

/// <summary>A legacy value the configuration rules refused. The import left the member at
/// what it was before (it inherits its default) and imported everything else; the record
/// names the legacy file, the key as the file spells it, the value as the file carried it,
/// and the rule that refused it.</summary>
public sealed record RejectedLegacyValue(string Source, string Key, string Value, string Reason);
