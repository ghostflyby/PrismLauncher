// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace FlintLauncher.Core.Validation;

/// <summary>URL rule: the value is an absolute URL of one of the declared schemes. Null,
/// blank and a URL of another scheme fail; <see cref="AllowEmpty"/> declares a blank value
/// unset instead. <see cref="Trim"/> follows the consumer: the download-server overrides
/// are trimmed before a client is built on them, an import source is parsed as it
/// arrives.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class AbsoluteUrlAttribute(params string[] schemes) : ValidationAttribute(DefaultErrorMessage)
{
    private const string DefaultErrorMessage = "The field {0} must be an absolute {1} URL.";

    /// <summary>The accepted schemes, in the message's order.</summary>
    public string[] Schemes { get; } = schemes is { Length: > 0 }
        ? schemes
        : throw new ArgumentException("at least one scheme is required", nameof(schemes));

    /// <summary>Leading and trailing whitespace of the value is ignored.</summary>
    public bool Trim { get; init; }

    /// <summary>A null, empty or whitespace-only value passes as unset.</summary>
    public bool AllowEmpty { get; init; }

    /// <summary>A string that names an absolute URL of an accepted scheme passes; anything
    /// else fails.</summary>
    public override bool IsValid(object? value)
    {
        if (value is null)
        {
            return AllowEmpty;
        }

        if (value is not string text)
        {
            return false;
        }

        if (Trim)
        {
            text = text.Trim();
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return AllowEmpty;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
               Array.Exists(Schemes, scheme => string.Equals(scheme, uri.Scheme, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Fills the two message slots: the member name and the scheme list ("http/https").</summary>
    public override string FormatErrorMessage(string name) =>
        string.Format(CultureInfo.CurrentCulture, ErrorMessageString, name, string.Join("/", Schemes));
}
