// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace FlintLauncher.Core;

public static class StateStoreServiceCollectionExtensions
{
    /// <summary>Registers the Options read faces over a store that already exists.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2091",
        Justification = "the registered IOptionsFactory is the store and never activates T")]
    public static IServiceCollection AddStateStore<T>(this IServiceCollection services, StateStore<T> store)
        where T : class
    {
        services.AddOptions<T>();
        services.TryAddSingleton(store);
        services.AddSingleton<IOptionsFactory<T>>(_ => store);
        services.AddSingleton<IOptionsChangeTokenSource<T>>(_ => store);
        return services;
    }
}
