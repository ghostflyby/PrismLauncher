// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

namespace FlintLauncher.Core.Validation;

/// <summary>One rule failure: the camelCase member path (<c>"proxy.proxyPort"</c>) and the
/// rule's own message ("The field ProxyPort must be between 0 and 65535.").</summary>
public sealed record ValidationFailure(string Member, string Message);
