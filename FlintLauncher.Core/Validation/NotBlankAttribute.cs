// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.ComponentModel.DataAnnotations;

namespace FlintLauncher.Core.Validation;

/// <summary>String rule: the value carries a non-whitespace character. Null, empty and
/// whitespace-only all fail — <see cref="RequiredAttribute"/> accepts a whitespace-only
/// string and <see cref="RegularExpressionAttribute"/> full-matches its pattern, so neither
/// expresses it.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class NotBlankAttribute() : ValidationAttribute(DefaultErrorMessage)
{
    private const string DefaultErrorMessage = "The field {0} must not be blank.";

    /// <summary>A string with a non-whitespace character passes; anything else fails.</summary>
    public override bool IsValid(object? value) =>
        value is string text && !string.IsNullOrWhiteSpace(text);
}
