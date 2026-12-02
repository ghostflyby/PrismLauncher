// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace FlintLauncher.Core.Validation;

/// <summary>Enum-like rule: the member's value must be one of the declared set, matched
/// ordinally and case-sensitively. Passes on <see langword="null"/> — an unset member
/// carries no value to rule on, which <see cref="AllowedValuesAttribute"/> cannot express
/// (it fails on null).</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class OneOfAttribute(params string[] values)
    : ValidationAttribute(DefaultErrorMessage)
{
    private const string DefaultErrorMessage = "The field {0} must be one of: {1}.";

    /// <summary>The accepted values.</summary>
    public string[] Values { get; } = values ?? throw new ArgumentNullException(nameof(values));

    /// <summary>Null passes; a value outside the set (or a non-string member value) fails.</summary>
    public override bool IsValid(object? value) =>
        value is null || (value is string text && Array.IndexOf(Values, text) >= 0);

    /// <summary>Fills the two message slots: the member name and the quoted value list.</summary>
    public override string FormatErrorMessage(string name) =>
        string.Format(CultureInfo.CurrentCulture, ErrorMessageString, name,
            string.Join(", ", Values.Select(static v => $"'{v}'")));
}
