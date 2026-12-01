// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
// SPDX-FileCopyrightText: 2022 flowln <flowlnlnln@gmail.com>
//
// Port of launcher/net/Request.{h,cpp}'s download half plus net/FileSink.h/.cpp and
// net/MetaCacheSink.h/.cpp, fused into one task: the transfer (idle timeout, the transport's
// retry gates, status gate with the truncated error body), the atomic temp-file commit
// (PSaveFile), the download-completion verification (checksum + gate against the finished
// temp file, before the commit), the throttled progress, and the cached plane's
// If-None-Match revalidation with the full etag/Last-Modified/max-age/Age entry bookkeeping
// (the C++ MetaCacheSink::finalizeCache table, 7-day default expiry included).

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Tasks;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Net;

[Flags]
public enum RequestOptions
{
    NoOptions = 0,

    /// <summary>Deliberately unconsumed (C++ Request.cpp's failed-request local fallback
    /// was never ported); carried so the MakeCached call sites read like upstream.</summary>
    AcceptLocalFiles = 1,

    MakeEternal = 2,
    AutoRetry = 4,

    /// <summary>Deliberately unconsumed: the C++ ApiHeaderProxy was host-gated and produced
    /// no headers for the meta/library hosts this flag's call sites download from.</summary>
    AddApiHeaders = 8,
}

public sealed class HttpDownloadTask(
    Uri url,
    HttpClient http,
    AbsolutePath target,
    RequestOptions options = RequestOptions.NoOptions)
{
    private (HashAlgorithmName Algorithm, byte[] Expected)? _checksum;
    private Func<AbsolutePath, bool>? _verify;
    private bool _md5Bookkeeping;
    private string? _downloadedMd5Hex;
    private AbsolutePath? _tempFile;
    private bool _wroteAnyData;

    /// <summary>Why the last helper returned false; <see cref="Fail"/> throws it.</summary>
    private string _failReason = "";

    internal HttpMetaCache? MetaCache { get; init; }

    internal MetaEntry? CachedEntry { get; init; }

    /// <summary>The MakeEternal flag forwarded to the cache bookkeeping.</summary>
    private bool IsEternal => options.HasFlag(RequestOptions.MakeEternal);

    public Uri Url { get; } = url;

    public AbsolutePath Target => target;

    /// <summary>Requires the downloaded body to hash to <paramref name="expectedHex"/>
    /// (hex, case-insensitive) under <paramref name="algorithm"/>. Checked against the
    /// completed temp file before it is committed to <see cref="Target"/>.</summary>
    public void RequireChecksum(HashAlgorithmName algorithm, string expectedHex)
    {
        _checksum = (algorithm,
            expectedHex.Length == 0 ? [] : Convert.FromHexString(expectedHex));
    }

    /// <summary>The byte-array overload (expected hashes that arrived as raw bytes).</summary>
    public void RequireChecksum(HashAlgorithmName algorithm, byte[]? expected)
    {
        _checksum = (algorithm, expected ?? []);
    }

    /// <summary>Registers a post-download gate run against the completed temp file before
    /// the commit; false fails the transfer, so rejected bodies never reach
    /// <see cref="Target"/> (or, on the cached plane, the ledger).</summary>
    public void Verify(Func<AbsolutePath, bool> gate) => _verify = gate;

    /// <summary>Port of Net::Request::makeCached: the cached plane — the transfer writes the
    /// entry's file, revalidates with the entry's etag and re-registers the entry after
    /// success. The downloaded body's MD5 is recorded in the entry (bookkeeping only, the
    /// former sink's no-expected-value md5 node).</summary>
    public static HttpDownloadTask Cached(HttpMetaCache cache, Uri url, MetaEntry entry,
        RequestOptions options = RequestOptions.NoOptions, HttpClient? http = null)
    {
        var task = new HttpDownloadTask(url, http ?? cache.Http,
            entry.GetFullPath(), options | RequestOptions.AcceptLocalFiles)
        {
            MetaCache = cache,
            CachedEntry = entry,
            _md5Bookkeeping = true,
        };
        return task;
    }

    /// <summary>Port of Net::Request::makeFile.</summary>
    public static HttpDownloadTask ToFile(Uri url, AbsolutePath path, HttpClient http,
        RequestOptions options = RequestOptions.NoOptions) =>
        new(url, http, path, options);

    private static byte[] HashFile(AbsolutePath path, HashAlgorithmName algorithm)
    {
        using var stream = path.OpenRead();
        return algorithm == HashAlgorithmName.MD5
            ? MD5.HashData(stream)
            : CryptographicOperations.HashData(algorithm, stream);
    }

    // ---------------------------------------------------------------- execution

    /// <summary>Runs the download. Returning is success; a thrown fault carries the reason.
    /// <paramref name="progress"/> null runs without reporting. The instance is single-use:
    /// it owns the temp file and validator state of one transfer.</summary>
    public async Task DownloadAsync(IProgress<TaskProgress>? progress, CancellationToken cancellationToken)
    {
        // RequestTimeout port (QNetworkReply::setTransferTimeout): an inactivity window, not
        // a total duration. The transport's retry gate arms the window for the send; every
        // chunk read below renews it, so a steady transfer runs unbounded and only a real
        // stall fails.
        using var message = new HttpRequestMessage(HttpMethod.Get, Url);
        using var window = new RetryHandler.Window(cancellationToken);

        try
        {
            if (!InitTarget())
            {
                Fail(_failReason);
            }

            if (CachedEntry is { } entry && !entry.IsStale && (HasTargetData() || entry.Md5Sum is { Length: > 0 }))
            {
                if (entry.Etag is { Length: > 0 } etag)
                {
                    message.Headers.TryAddWithoutValidation("If-None-Match", etag);
                }
            }

            message.Options.Set(RetryHandler.ManualRetryOption, true);
            message.Options.Set(RetryHandler.AutoRetryOption, options.HasFlag(RequestOptions.AutoRetry));
            message.Options.Set(RetryHandler.TimeoutSourceOption, window);

            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead,
                window.Token).ConfigureAwait(false);

            var statusCode = (int)response.StatusCode;
            if (statusCode == 304 && HasTargetData())
            {
                // not modified: local data is still valid — finalize without writing
                if (!FinalizeTarget(statusCode, response.Headers))
                {
                    Fail(_failReason);
                }

                return;
            }

            if (statusCode is not 200 and not 201 and not 202 and not 203 and not 206)
            {
                var body = "";
                try
                {
                    body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (IOException) { }

                if (body.Length > FlintHttp.MaxErrorBodyLength)
                {
                    body = body[..FlintHttp.MaxErrorBodyLength];
                }

                Fail($"HTTP status {statusCode} for {Url}\n{body}");
            }

            // stream the body into the temp file with throttled progress
            var totalBytes = response.Content.Headers.ContentLength ?? -1;
            var receivedBytes = 0L;
            var lastProgressTime = Stopwatch.StartNew();
            var buffer = new byte[64 * 1024];
            await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                while (true)
                {
                    window.Progress();
                    var read = await stream.ReadAsync(buffer, window.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    if (!WriteChunk(buffer[..read]))
                    {
                        Fail(_failReason);
                    }

                    receivedBytes += read;
                    // throttle progress emission a bit, like the C++ downloadProgress path
                    if (lastProgressTime.ElapsedMilliseconds > 100 || receivedBytes == totalBytes)
                    {
                        lastProgressTime.Restart();
                        progress?.Report(new TaskProgress(receivedBytes, totalBytes));
                    }
                }
            }

            if (!FinalizeTarget(statusCode, response.Headers))
            {
                Fail(_failReason);
            }
        }
        catch (OperationCanceledException) when (window.TimedOut)
        {
            // our inactivity timer fired mid-transfer (the header phase is covered by the
            // transport's manual-retry gate via the option above; this late conversion is
            // the failure surface — a stalled body fails after one window)
            CancelWriting();
            Fail(window.TimeoutMessage);
        }
        catch (Exception)
        {
            // a network error or user abort must not leave the temp file behind (the C++
            // sink's abort deleted it too)
            CancelWriting();
            throw;
        }
    }

    /// <summary>Abandons the transfer and throws <paramref name="reason"/>; never returns, so
    /// the callers rely on it instead of a following early exit.</summary>
    [DoesNotReturn]
    private void Fail(string reason)
    {
        CancelWriting();
        throw new InvalidOperationException(reason);
    }

    // ------------------------------------------------------- target plumbing (the sinks)

    private bool HasTargetData()
    {
        var info = new FileInfo(target.Value);
        return info.Exists && info.Length != 0;
    }

    private bool InitTarget()
    {
        if (!FileOps.EnsureFilePathExists(target))
        {
            _failReason = "Could not create folder for " + target;
            return false;
        }

        _wroteAnyData = false;
        _tempFile = target.Parent is { } parent
            ? parent / (target.FileName + ".flint-tmp")
            : new AbsolutePath(target.Value + ".flint-tmp");
        try
        {
            _tempFile.Value.Create().Dispose();
        }
        catch (IOException e)
        {
            _failReason = $"Could not open {target} for writing: {e.Message}";
            _tempFile = null;
            return false;
        }

        return true;
    }

    private bool WriteChunk(byte[] data)
    {
        if (_tempFile is not { } tempFile)
        {
            _failReason = "Writing into a closed file sink";
            return false;
        }

        try
        {
            using var stream = tempFile.Open(FileMode.Append, FileAccess.Write);
            stream.Write(data);
        }
        catch (IOException e)
        {
            _failReason = $"Failed writing into {target}: {e.Message}";
            CancelWriting();
            _wroteAnyData = false;
            return false;
        }

        _wroteAnyData = true;
        return true;
    }

    private bool FinalizeTarget(int statusCode, System.Net.Http.Headers.HttpResponseHeaders headers)
    {
        // this leaves out 304 Not Modified
        var gotFile = statusCode is 200 or 203;

        // if we wrote any data to the save file, we commit it to the real file; a proper
        // file response is committed even when it was empty
        if (gotFile || _wroteAnyData)
        {
            if (_tempFile is { } tempFile)
            {
                // download-complete verification: the BCL one-shot hash of the finished
                // temp file, checked (plus any registered gate) before the commit — a
                // rejected body never reaches the target or the ledger. An IO error in
                // this phase is a transfer failure like any other, not a crash.
                try
                {
                    if (_checksum is { } checksum && checksum.Expected.Length > 0)
                    {
                        var actual = HashFile(tempFile, checksum.Algorithm);
                        if (!checksum.Expected.AsSpan().SequenceEqual(actual))
                        {
                            _failReason = $"Checksum mismatch for {target}";
                            return false;
                        }
                    }

                    if (_verify is { } gate && !gate(tempFile))
                    {
                        _failReason = "Failed to finalize validators";
                        return false;
                    }

                    if (_md5Bookkeeping && _wroteAnyData)
                    {
                        _downloadedMd5Hex =
                            Convert.ToHexStringLower(HashFile(tempFile, HashAlgorithmName.MD5));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _failReason = $"Failed to verify {target}: {e.Message}";
                    CancelWriting();
                    return false;
                }

                try
                {
                    tempFile.Move(target, overwrite: true);
                }
                catch (IOException e)
                {
                    _failReason = $"Failed to commit changes to {target}: {e.Message}";
                    CancelWriting();
                    return false;
                }

                _tempFile = null;
            }
        }

        // snapshot before CancelWriting zeroes the flag: the cache bookkeeping needs to
        // know whether THIS transfer wrote (the old sink order zeroed first, so the md5
        // bookkeeping never fired — the new regression test pins the fix)
        var wroteAnyData = _wroteAnyData;
        CancelWriting();
        FinalizeCacheEntry(headers, wroteAnyData);
        return true;
    }

    /// <summary>Port of MetaCacheSink::finalizeCache (the cached plane's bookkeeping): md5
    /// only when data was written, etag/last-modified/max-age/Age, then UpdateEntry. Always
    /// succeeds; a no-op for plain file targets.</summary>
    private void FinalizeCacheEntry(System.Net.Http.Headers.HttpResponseHeaders headers,
        bool wroteAnyData)
    {
        if (CachedEntry is not { } entry)
        {
            return;
        }

        string Header(string name) => headers.TryGetValues(name, out var values)
            ? string.Join(", ", values)
            : "";

        if (wroteAnyData && _downloadedMd5Hex is { } md5Sum)
        {
            entry.Md5Sum = md5Sum;
        }

        entry.Etag = Header("ETag");

        var lastModified = Header("Last-Modified");
        if (lastModified.Length > 0)
        {
            entry.RemoteChangedTimestamp = lastModified;
        }

        entry.LocalChangedTimestamp = target.ExistsFile()
            ? new DateTimeOffset(target.GetLastWriteTimeUtc()).ToUnixTimeMilliseconds()
            : 0;

        if (IsEternal)
        {
            entry.IsEternal = true;
        }
        else
        {
            var cacheControl = Header("Cache-Control");
            var match = Regex.Match(cacheControl, "max-age=([0-9]+)");
            if (match.Success)
            {
                entry.MaxAge = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            }
            else
            {
                var expiresHeader = Header("Expires");
                if (expiresHeader.Length > 0
                    && DateTimeOffset.TryParse(expiresHeader, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var expires))
                {
                    entry.MaxAge = expires.ToUnixTimeSeconds() - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                }
                else
                {
                    // MetaCacheSink.cpp: #define MAX_TIME_TO_EXPIRE 1 * 7 * 24 * 60 * 60
                    entry.MaxAge = 7 * 24 * 60 * 60;
                }
            }
        }

        entry.CurrentAge = long.TryParse(Header("Age"), out var age) ? age : 0;

        entry.IsStale = false;
        MetaCache?.UpdateEntry(entry);
    }

    private void CancelWriting()
    {
        if (_tempFile is { } tempFile)
        {
            try
            {
                tempFile.Delete();
            }
            catch (IOException) { }

            _tempFile = null;
        }

        _wroteAnyData = false;
    }
}
