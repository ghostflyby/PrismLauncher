// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The validation engine's HTTP face (docs/VALIDATION.md section 5.2/5.3): AddApiValidation
// runs the two registrations (one per assembly — this one here, the Core one through
// AddFlintValidation), and ApiErrorService turns a HttpValidationProblemDetails into the
// uniform {"error":{...}} envelope while any other problem details fall through to the
// framework's default writer.

using System.Text.Json;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Models;

namespace FlintLauncher.Web.Services;

/// <summary>Writes the error envelope for a failed request: a rule failure or a JSON
/// binding failure arrives as a <see cref="HttpValidationProblemDetails"/> and becomes
/// <c>{"error":{"code":"invalid_request",...,"errors":{...}}}</c>; any other problem
/// details are handed to the registered writers unchanged.</summary>
public sealed class ApiErrorService : IProblemDetailsService
{
    /// <summary>The message a validation failure carries when its problem details name no
    /// title of their own — the title the engine's own problem type defaults to.</summary>
    public const string DefaultTitle = "One or more validation errors occurred.";

    private readonly IProblemDetailsWriter[] _writers;

    public ApiErrorService(IEnumerable<IProblemDetailsWriter> writers) =>
        _writers = [.. writers];

    public async ValueTask WriteAsync(ProblemDetailsContext context)
    {
        var response = context.HttpContext.Response;
        // a started response cannot be rewritten: the status line and the body would throw
        if (response.HasStarted)
        {
            return;
        }

        if (context.ProblemDetails is HttpValidationProblemDetails validation)
        {
            await WriteEnvelopeAsync(response, validation);
            return;
        }

        // not a validation failure: the response status follows the problem, and the
        // framework's writer owns the shape (and may decline)
        if (context.ProblemDetails.Status is { } status)
        {
            response.StatusCode = status;
        }

        foreach (var writer in _writers)
        {
            if (writer.CanWrite(context))
            {
                await writer.WriteAsync(context);
                return;
            }
        }
    }

    private async ValueTask WriteEnvelopeAsync(HttpResponse response, HttpValidationProblemDetails validation)
    {
        response.StatusCode = validation.Status ?? StatusCodes.Status400BadRequest;
        response.ContentType = "application/json";
        await response.WriteAsync(
            JsonSerializer.Serialize(new ApiErrorEnvelope(Envelope(validation)),
                FlintJsonContext.Default.ApiErrorEnvelope),
            response.HttpContext.RequestAborted);
    }

    private static ErrorResponse Envelope(HttpValidationProblemDetails validation) =>
        new("invalid_request",
            string.IsNullOrEmpty(validation.Title) ? DefaultTitle : validation.Title,
            Errors: NormalizedErrors(validation.Errors));

    /// <summary>Normalizes what the failure sources keyed on to the camelCase member paths
    /// the envelope documents: a JSON path ("$.name") loses its root marker, and every
    /// dotted segment lower-cases its first letter ("Name" → "name", "Items[0].Kind" →
    /// "items[0].kind"). Failures that normalize onto the same path merge their messages.</summary>
    private static IReadOnlyDictionary<string, string[]> NormalizedErrors(
        IDictionary<string, string[]> errors)
    {
        var merged = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (key, messages) in errors)
        {
            var path = key.StartsWith("$.", StringComparison.Ordinal) ? key[2..] : key;
            var member = string.Join('.', path.Split('.').Select(JsonNamingPolicy.CamelCase.ConvertName));
            if (!merged.TryGetValue(member, out var list))
            {
                merged[member] = list = [];
            }

            list.AddRange(messages);
        }

        return merged.ToDictionary(static entry => entry.Key, static entry => entry.Value.ToArray());
    }
}

/// <summary>Registration face of the validation pipeline on the service container.</summary>
public static class ApiValidationExtensions
{
    /// <summary>The two <c>AddValidation()</c> registrations — this assembly's own call and
    /// the Core one through <see cref="FlintLauncher.Core.Validation.FlintValidationExtensions.AddFlintValidation"/>
    /// (one registration covers one assembly: with only the Core call present, the request
    /// records carry no metadata and their rules do not run) — the
    /// <see cref="ApiErrorService"/>, and the HTTP JSON options with the declaration-strict
    /// options of section 5.1 (every optional request member carries a default, and the
    /// response records are audited).</summary>
    public static IServiceCollection AddApiValidation(this IServiceCollection services)
    {
        services.AddFlintValidation();
        services.AddValidation();
        services.AddSingleton<ApiErrorService>();
        // ahead of AddProblemDetails so the TryAdd of the framework's own service is a no-op
        services.AddSingleton<IProblemDetailsService>(static sp => sp.GetRequiredService<ApiErrorService>());
        services.AddProblemDetails();
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, FlintJsonContext.Default);
            // a request record is read by its declaration: a member without a default is
            // mandatory, a non-nullable member refuses JSON null — and the same applies
            // while a response is written
            options.SerializerOptions.RespectNullableAnnotations = true;
            options.SerializerOptions.RespectRequiredConstructorParameters = true;
        });
        return services;
    }
}
