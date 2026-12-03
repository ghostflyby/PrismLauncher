// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace FlintLauncher.Core.Validation;

/// <summary>Enum-like rule: the member's value must be one of the declared set. Passes on
/// <see langword="null"/> — an unset member carries no value to rule on, which
/// <see cref="AllowedValuesAttribute"/> cannot express (it fails on null). On a sequence
/// other than a string, every element must be one of the set and a <see langword="null"/>
/// element fails.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class OneOfAttribute(params string[] values)
    : ValidationAttribute(DefaultErrorMessage)
{
    private const string DefaultErrorMessage = "The field {0} must be one of: {1}.";

    /// <summary>The accepted values.</summary>
    public string[] Values { get; } = values ?? throw new ArgumentNullException(nameof(values));

    /// <summary>Leading and trailing whitespace of a value is ignored.</summary>
    public bool Trim { get; init; }

    /// <summary>A value matches its declared spelling's case-insensitively. Off, the match
    /// is ordinal.</summary>
    public bool IgnoreCase { get; init; }

    /// <summary>An empty value — whitespace-only under <see cref="Trim"/> — passes as
    /// unset.</summary>
    public bool AllowEmpty { get; init; }

    /// <summary>Null passes; a value outside the set (or a non-string member value) fails,
    /// and so does a sequence with one such element.</summary>
    public override bool IsValid(object? value)
    {
        if (value is null)
        {
            return true;
        }

        if (value is IEnumerable sequence and not string)
        {
            foreach (var element in sequence)
            {
                if (!Matches(element))
                {
                    return false;
                }
            }

            return true;
        }

        return Matches(value);
    }

    private bool Matches(object? value)
    {
        if (value is not string text)
        {
            return false;
        }

        if (Trim)
        {
            text = text.Trim();
        }

        if (AllowEmpty && text.Length == 0)
        {
            return true;
        }

        return Array.Exists(Values, candidate => string.Equals(candidate, text,
            IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    /// <summary>Fills the two message slots: the member name and the quoted value list.</summary>
    public override string FormatErrorMessage(string name) =>
        string.Format(CultureInfo.CurrentCulture, ErrorMessageString, name,
            string.Join(", ", Values.Select(static v => $"'{v}'")));
}
