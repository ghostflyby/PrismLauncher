// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Text;
using FlintLauncher.ExternalApi.Paste;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace FlintLauncher.Tests;

public sealed class PeripheralStubServer : IWebHostStub<PeripheralStubServer>
{
    private static readonly string[] Hosts =
    [
        "api.imgur.com",
        "mclo.gs",
        "hastebin.com",
        ..PasteClient.Types.Select(type => new Uri(type.DefaultBase).Host),
    ];

    public static void MapEndpoints(IEndpointRouteBuilder endpoints, Func<PeripheralStubServer> current) =>
        endpoints.Map("/{**path}", ctx => current().HandleAsync(ctx)).RequireHost(Hosts);
    private readonly Lock _recordLock = new();

    public List<CapturedRequest> Requests { get; } = [];

    /// <summary>Response factory: status code, body text, reason phrase. Default 200 "{}".</summary>
    public Func<CapturedRequest, (int Status, string Body, string Reason)>? Responder { get; set; }

    /// <summary>The last recorded request for a path, or null.</summary>
    public CapturedRequest? Request(string path)
    {
        lock (_recordLock)
        {
            return Requests.LastOrDefault(r => r.Path == path);
        }
    }

    internal async Task HandleAsync(HttpContext ctx)
    {
        var body = await TestHttp.ReadBodyAsync(ctx.Request);
        var recorded = new CapturedRequest(
            ctx.Request.Method,
            ctx.Request.Path.Value ?? "",
            TestHttp.Headers(ctx.Request),
            body);
        lock (_recordLock)
        {
            Requests.Add(recorded);
        }

        var (status, responseBody, reason) = Responder?.Invoke(recorded) ?? (200, "{}", "OK");
        await TestHttp.WriteAsync(ctx.Response, status, responseBody, reason: reason);
    }
}

internal static class StubPeripheralExtensions
{
    /// <summary>Configures the peripheral stub on the official Imgur and paste-provider
    /// hosts over <see cref="Microsoft.AspNetCore.TestHost.TestServer"/>.</summary>
    public static PeripheralStubServer UsePeripheralStub(this IWebHostBuilder builder)
    {
        var stub = new PeripheralStubServer();
        builder.UseStubEndpoints(endpoints => PeripheralStubServer.MapEndpoints(endpoints, () => stub));
        return stub;
    }
}

public sealed record CapturedRequest(
    string Method,
    string Path,
    Dictionary<string, string> Headers,
    byte[] Body)
{
    public string BodyAsString => Encoding.UTF8.GetString(Body);
}

/// <summary>Multipart inspection helpers: split a body into parts and find ours by field
/// name — the framing itself belongs to MultipartFormDataContent, not to these
/// tests.</summary>
internal static class MultipartAssertions
{
    public static string BoundaryFromContentType(string contentType)
    {
        var marker = "boundary=";
        var index = contentType.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, "no boundary in Content-Type: " + contentType);
        var boundary = contentType[(index + marker.Length)..];
        // MultipartFormDataContent quotes the boundary in the Content-Type
        return boundary.Trim('"');
    }

    /// <summary>The payload of the part with the given form field name, null when no such
    /// part.</summary>
    public static byte[]? Field(List<(string[] Headers, byte[] Payload)> parts, string name)
    {
        foreach (var (headers, payload) in parts)
        {
            foreach (var header in headers)
            {
                // Content-Disposition: form-data; name=<name> — MultipartFormDataContent
                // writes the name unquoted
                var marker = "name=";
                var index = header.IndexOf(marker, StringComparison.Ordinal);
                if (index < 0)
                {
                    continue;
                }

                var token = header[(index + marker.Length)..].Split(';')[0].Trim().Trim('"');
                if (token == name)
                {
                    return payload;
                }
            }
        }

        return null;
    }

    /// <summary>Splits a multipart body into (headers, payload) parts between the boundary markers.</summary>
    public static List<(string[] Headers, byte[] Payload)> SplitParts(byte[] body, string boundary)
    {
        var delimiter = Encoding.Latin1.GetBytes("--" + boundary);
        var parts = new List<(string[], byte[])>();
        var index = IndexOf(body, delimiter, 0);
        Assert.True(index >= 0, "boundary not found in body");
        while (true)
        {
            var lineEnd = IndexOf(body, "\r\n"u8.ToArray(), index);
            Assert.True(lineEnd >= 0, "malformed boundary line");
            var boundaryLine = Encoding.Latin1.GetString(body[index..lineEnd]);
            if (boundaryLine == "--" + boundary + "--")
            {
                break;
            }

            // headers until an empty line
            var payloadStart = lineEnd + 2;
            var headerLines = new List<string>();
            while (true)
            {
                var eol = IndexOf(body, "\r\n"u8.ToArray(), payloadStart);
                Assert.True(eol >= 0, "unterminated headers");
                var line = Encoding.Latin1.GetString(body[payloadStart..eol]);
                payloadStart = eol + 2;
                if (line.Length == 0)
                {
                    break;
                }

                headerLines.Add(line);
            }

            var nextBoundary = IndexOf(body, delimiter, payloadStart);
            Assert.True(nextBoundary >= 0, "missing closing boundary");
            var payload = body[payloadStart..(nextBoundary - 2)]; // strip the trailing CRLF
            parts.Add((headerLines.ToArray(), payload));
            index = nextBoundary;
        }

        return parts;
    }

    public static int IndexOf(byte[] haystack, byte[] needle, int start)
    {
        for (var i = start; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }
}
