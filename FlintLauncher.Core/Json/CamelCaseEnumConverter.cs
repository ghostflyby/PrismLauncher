// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlintLauncher.Core.Json;

/// <summary>Converter for an enum on the wire: the camelCase member name, read trimmed and
/// case-insensitively. An integer, an integer string, an empty string and a name outside the
/// enum are binding failures — the enum's range is the rule.</summary>
public sealed class CamelCaseEnumConverter<TEnum>()
    : JsonStringEnumConverter<TEnum>(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    where TEnum : struct, Enum;
