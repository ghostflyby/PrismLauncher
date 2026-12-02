// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Small JSON helpers shared by the endpoints (AOT-safe: explicit nodes).

using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;

namespace FlintLauncher.Web.Endpoints;

/// <summary>Uniform {"error":{"code","message"}} bodies.</summary>
public static class ApiJson
{
    public static IResult Error(string code, string message, int statusCode) =>
        Results.Json(new ApiErrorEnvelope(new ErrorResponse(code, message)),
            FlintJsonContext.Default.ApiErrorEnvelope, statusCode: statusCode);

    /// <summary>The invalid_request envelope for a rule run a handler caught
    /// (ValidationFailedException): the failures grouped per member path, the shape the
    /// validation pipeline itself writes.</summary>
    public static IResult Error(IReadOnlyList<ValidationFailure> failures) =>
        Results.Json(
            new ApiErrorEnvelope(new ErrorResponse("invalid_request", ApiErrorService.DefaultTitle,
                Errors: failures.GroupBy(static failure => failure.Member, StringComparer.Ordinal)
                    .ToDictionary(static group => group.Key,
                        static group => group.Select(static failure => failure.Message).ToArray()))),
            FlintJsonContext.Default.ApiErrorEnvelope, statusCode: 400);

    public static IResult NotFound(string code, string message) => Error(code, message, 404);

    public static IResult Conflict(string code, string message) => Error(code, message, 409);
}
