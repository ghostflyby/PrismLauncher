// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2022 Sefa Eyeoglu <contact@scrumplex.net>
// SPDX-FileCopyrightText: 2023 flowln <flowlnlnln@gmail.com>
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
// Port of the QVariant-ish conversions Prism performs on values coming out of INI files
// (the Qt6 INI reader returns strings for scalars, so typed accessors parse them the way
// QVariant::toBool/toInt would).

using System.Globalization;
using System.Text;

namespace FlintLauncher.Core.Settings;

public static class Variant
{
    public static string AsString(object? value) => value switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        IReadOnlyList<string> list => string.Join(", ", list),
        byte[] bytes => BytesAsText(bytes),
        _ => value.ToString() ?? "",
    };

    public static bool AsBool(object? value) => value switch
    {
        null => false,
        bool b => b,
        // QVariant(QString).toBool(): toLower() then ONLY empty/"0"/"false" are false —
        // everything else ("True"/"2"/"yes") reads true (Qt6 qmetatype.cpp convertToBool).
        // The import gates (Override* keys, state keys) must judge hand-edited cfg strings the
        // way Qt's own reads did, or the gate folding drops instance values Qt kept.
        string s => !(s.Length == 0 || s == "0" || s.Equals("false", StringComparison.OrdinalIgnoreCase)),
        int i => i != 0,
        long l => l != 0,
        _ => false,
    };

    /// <summary>Stringification of @ByteArray values: strict UTF-8 when the bytes form valid
    /// text, otherwise the Latin-1 per-byte form (lossless, no U+FFFD substitution).</summary>
    private static string BytesAsText(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            var sb = new StringBuilder(bytes.Length);
            foreach (var b in bytes)
            {
                sb.Append((char)b);
            }

            return sb.ToString();
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static int AsInt(object? value) => value switch
    {
        null => 0,
        int i => i,
        long l => checked((int)l),
        bool b => b ? 1 : 0,
        string s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0,
        double d => (int)d,
        _ => 0,
    };

    public static long AsLong(object? value) => value switch
    {
        null => 0,
        long l => l,
        int i => i,
        bool b => b ? 1 : 0,
        string s => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0,
        double d => (long)d,
        _ => 0,
    };

    /// <summary>The value as a 32-bit integer, or null when it does not read as one. This is
    /// the read an importer uses: a legacy value it cannot read leaves the member at its
    /// default instead of landing as <see cref="AsInt"/>'s 0.</summary>
    public static int? ReadInt(object? value) => value switch
    {
        int i => i,
        long l => l is >= int.MinValue and <= int.MaxValue ? (int)l : null,
        string s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null,
        _ => null,
    };

    /// <summary>The value as a 64-bit integer, or null when it does not read as one (the
    /// same read as <see cref="ReadInt"/> for a long member).</summary>
    public static long? ReadLong(object? value) => value switch
    {
        long l => l,
        int i => i,
        string s => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null,
        _ => null,
    };

    public static double AsDouble(object? value) => value switch
    {
        null => 0,
        double d => d,
        int i => i,
        long l => l,
        bool b => b ? 1 : 0,
        string s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0,
        _ => 0,
    };

    public static IReadOnlyList<string> AsStringList(object? value) => value switch
    {
        null => [],
        IReadOnlyList<string> list => list,
        IEnumerable<string> en => en.ToList(),
        string s => [s],
        _ => [],
    };

    // ---- IniValue conversion ---------------------------------------------------

    public static object? FromIniValue(IniValue value) => value.ValueKind switch
    {
        IniValue.Kind.String => value.String,
        IniValue.Kind.StringList => value.List,
        IniValue.Kind.ByteArray => value.Bytes,
        IniValue.Kind.Raw => value.String,
        _ => null,
    };

    public static IniValue ToIniValue(object? value) => value switch
    {
        null => IniValue.Invalid,
        IniValue iv => iv,
        string s => IniValue.From(s),
        bool b => IniValue.From(b ? "true" : "false"),
        int i => IniValue.From(i.ToString(CultureInfo.InvariantCulture)),
        long l => IniValue.From(l.ToString(CultureInfo.InvariantCulture)),
        double d => IniValue.From(d.ToString("R", CultureInfo.InvariantCulture)),
        IReadOnlyList<string> list => list.Count == 0 ? IniValue.Invalid : IniValue.From(list.ToList()),
        IEnumerable<string> en => ToIniValue(en.ToList()),
        byte[] bytes => IniValue.From(bytes),
        _ => IniValue.From(value.ToString() ?? ""),
    };
}
