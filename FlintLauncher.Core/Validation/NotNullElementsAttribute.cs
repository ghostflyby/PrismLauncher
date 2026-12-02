// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Collections;
using System.ComponentModel.DataAnnotations;

namespace FlintLauncher.Core.Validation;

/// <summary>Collection rule: none of the value's elements is null. Passes on
/// <see langword="null"/> — absence is declared, not ruled. It is the only thing that
/// refuses a null element: the source-generated JSON metadata carries no element
/// nullability, so the binder accepts one, and the engine skips a null element instead of
/// ruling it. A string is a sequence of its own and passes.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class NotNullElementsAttribute() : ValidationAttribute(DefaultErrorMessage)
{
    private const string DefaultErrorMessage = "The field {0} must not contain a null element.";

    /// <summary>Null passes; a value that is not a sequence, or a sequence holding a null
    /// element, fails.</summary>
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

        foreach (var element in collection)
        {
            if (element is null)
            {
                return false;
            }
        }

        return true;
    }
}
