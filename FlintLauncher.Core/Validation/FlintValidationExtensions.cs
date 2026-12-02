// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using Microsoft.Extensions.DependencyInjection;

namespace FlintLauncher.Core.Validation;

/// <summary>Registration face of the validation engine on the service container.</summary>
public static class FlintValidationExtensions
{
    /// <summary>Runs this assembly's <c>AddValidation()</c> call — the source generator
    /// attaches the assembly's metadata at this call site, and one registration covers one
    /// assembly — and registers <see cref="FlintValidation"/> as a singleton reached
    /// through the options pipeline.</summary>
    public static IServiceCollection AddFlintValidation(this IServiceCollection services)
    {
        services.AddValidation();
        services.AddSingleton<FlintValidation>();
        return services;
    }
}
