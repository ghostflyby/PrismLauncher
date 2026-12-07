// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.ExternalApi.Modrinth;

namespace FlintLauncher.Tests;

/// <summary>Provides an unreachable <see cref="ModrinthClient"/> pair for suites that do not
/// exercise Modrinth endpoints or verify transport-failure propagation.</summary>
internal static class TestModrinthApi
{
    /// <summary>An API wired to an in-process failing transport so any request fails
    /// immediately without touching the network.</summary>
    public static (ModrinthClient Client, HttpClient Http) Unreachable() =>
        (new ModrinthClient(new ModrinthClientOptions { BaseUrl = "http://unreachable.invalid/" }),
            TestNet.Unreachable());
}
