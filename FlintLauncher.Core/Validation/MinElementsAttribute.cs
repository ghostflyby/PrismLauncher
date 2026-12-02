// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace FlintLauncher.Core.Validation;

/// <summary>Collection rule: the value has at least <see cref="Minimum"/> elements. Passes
/// on <see langword="null"/> — absence is declared, not ruled. The stock
/// <see cref="MinLengthAttribute"/> says the same but is annotated
/// <c>RequiresUnreferencedCode</c>, which the native AOT publish refuses.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class MinElementsAttribute(int minimum) : ValidationAttribute(DefaultErrorMessage)
{
    private const string DefaultErrorMessage = "The field {0} must contain at least {1} element(s).";

    /// <summary>The smallest element count that passes.</summary>
    public int Minimum { get; } = minimum >= 0 ? minimum : throw new ArgumentOutOfRangeException(nameof(minimum));

    /// <summary>Null passes; a value that is not a sequence, or a shorter one, fails.</summary>
    public override bool IsValid(object? value)
    {
        if (value is null)
        {
            return true;
        }

        if (value is not IEnumerable collection)
        {
            return false;
        }

        var count = 0;
        foreach (var _ in collection)
        {
            count++;
        }

        return count >= Minimum;
    }

    /// <summary>Fills the two message slots: the member name and the minimum.</summary>
    public override string FormatErrorMessage(string name) =>
        string.Format(CultureInfo.CurrentCulture, ErrorMessageString, name, Minimum);
}
