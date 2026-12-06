// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Net;

namespace FlintLauncher.Tests;

/// <summary>Shared <see cref="HttpClient"/> factories for tests: the real loopback client,
/// clients over an in-memory transport, and an in-process failing client.</summary>
internal static class TestNet
{
    public static readonly HttpClient Http = NetPrimaryHandler.CreateClient();

    private static readonly HttpClient UnreachableClient = Over(new UnreachableHandler());

    /// <summary>A client over the given in-memory transport with the production retry and
    /// user-agent stack above it.</summary>
    public static HttpClient Over(HttpMessageHandler transport) => new(
        new RetryHandler { InnerHandler = new NetPrimaryHandler(transport) },
        disposeHandler: false)
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>An in-process client whose requests immediately fail with a transport error,
    /// without opening any socket.</summary>
    public static HttpClient Unreachable() => UnreachableClient;

    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException($"Simulated unreachable host: {request.RequestUri}");
    }
}
