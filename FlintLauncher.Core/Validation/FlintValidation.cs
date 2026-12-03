// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The one rules runner over the source-generated engine (docs/VALIDATION.md section 4.1):
// every consumer takes this service and never a Microsoft.Extensions.Validation type.

using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Validation;

namespace FlintLauncher.Core.Validation;

/// <summary>Runs the rules declared on an object graph. A singleton: the engine's metadata
/// is fixed when this assembly's <c>AddValidation()</c> runs, and is reached through the
/// container's options pipeline. Consumers see only
/// <see cref="ValidationOutcome"/> and <see cref="ValidationFailure"/> — the engine's own
/// types never cross this boundary.</summary>
public sealed class FlintValidation(IOptions<ValidationOptions> options)
{
    /// <summary>Runs every rule declared on <typeparamref name="T"/> and on the object
    /// graph below it.</summary>
    /// <param name="value">The object graph to rule on. A null graph runs no member rules
    /// and no IValidatableObject rule — only a type-level ValidationAttribute declared on
    /// <typeparamref name="T"/> itself (which the Flint rule vocabulary does not use)
    /// still sees the null and can report.</param>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> resolves to no
    /// validation metadata. The engine skips such types silently, so validating one is a
    /// programming error: mark a root <c>[ValidatableType]</c> that reaches the type (and
    /// make sure the owning assembly's <c>AddValidation()</c> ran).</exception>
    public ValidationOutcome Validate<T>(T value)
    {
        var validationOptions = options.Value;
        if (!validationOptions.TryGetValidatableTypeInfo(typeof(T), out var typeInfo))
        {
            throw new InvalidOperationException(
                $"The type {typeof(T).FullName} carries no validation metadata: mark a root " +
                "[ValidatableType] that reaches it (and run the owning assembly's AddValidation()). " +
                "A type without metadata is never validated and nothing reports it.");
        }

        var context = new ValidateContext { ValidationOptions = validationOptions };
        typeInfo.Validate(value, context);
        return context.ValidationErrors is { } errors
            ? new ValidationOutcome([.. errors.Values.SelectMany(static errorList => errorList)
                .Select(static error => new ValidationFailure(CamelCase(error.Path), error.ErrorMessage))])
            : new ValidationOutcome([]);
    }

    /// <summary>Lower-cases the first letter of every dotted segment — "Proxy.ProxyPort"
    /// becomes "proxy.proxyPort", "Items[0].Kind" becomes "items[0].kind" — the member path
    /// shape the error envelope documents.</summary>
    internal static string CamelCase(string path) =>
        string.Join('.', path.Split('.').Select(JsonNamingPolicy.CamelCase.ConvertName));
}
