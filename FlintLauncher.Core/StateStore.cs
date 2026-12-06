// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core;

/// <summary>How a state is read and written. <see cref="Write"/> only writes the path it is
/// given, never the state file itself; the store moves the written file into place.</summary>
/// <typeparam name="T">The state record.</typeparam>
public sealed class StateFormat<T> where T : class
{
    /// <summary>Reads the state; null when the file is missing or does not read as the
    /// record.</summary>
    public required Func<AbsolutePath, Task<T?>> Read { get; init; }

    /// <summary>Writes the state to the given path.</summary>
    public required Func<AbsolutePath, T, Task> Write { get; init; }

    /// <summary>Source-generated JSON; an unreadable file is kept beside itself as
    /// <c>.corrupt</c>.</summary>
    public static StateFormat<T> Json(JsonTypeInfo<T> json) => new()
    {
        Read = async path =>
        {
            var bytes = await DurableFile.ReadAsync(path);
            if (bytes is null)
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize(bytes, json);
            }
            catch (JsonException)
            {
                try
                {
                    // the evidence copy carries the source's mode: an unreadable payload of a
                    // 0600 file (secrets.json) must not become a 0644 copy
                    var evidence = new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Options = FileOptions.Asynchronous,
                    };
                    if (!OperatingSystem.IsWindows())
                    {
                        try
                        {
                            evidence.UnixCreateMode = File.GetUnixFileMode(path.Value);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            // the source vanished or its mode cannot be read: the umask decides
                        }
                    }

                    await using (var stream = new FileStream(path.Value + ".corrupt", evidence))
                    {
                        await stream.WriteAsync(bytes);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                }

                return null;
            }
        },
        Write = (path, state) => File.WriteAllBytesAsync(path.Value, JsonSerializer.SerializeToUtf8Bytes(state, json)),
    };
}

// the store is the factory: the Options infrastructure never creates T itself
/// <summary>One state file and its atomic updates. A store comes from <see cref="CreateAsync"/>
/// and exists once its file was read. <see cref="Current"/> is the state the file last read
/// as and changes only when a write lands or an outside edit is read. Updates run one at a
/// time in the order they were given, on a thread of the store's own; the task an update
/// returns completes when its write is on the storage device. An edit made outside the store
/// is read before an update maps the state; a file that went missing or no longer reads
/// leaves the state as it is, and the next update re-creates it from the state.</summary>
/// <typeparam name="T">The state record.</typeparam>
[UnconditionalSuppressMessage("Trimming", "IL2091",
    Justification = "the store is the registered IOptionsFactory and never activates T")]
public sealed class StateStore<T> : IOptionsFactory<T>, IOptionsChangeTokenSource<T> where T : class
{
    private readonly StateStoreOptions<T> _options;
    private readonly IValidateOptions<T>[] _validators;

    private readonly Channel<Func<CancellationToken, Task>> _queue = Channel.CreateUnbounded<
        Func<CancellationToken, Task>>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private const int Attempts = 3;

    private CancellationTokenSource _changeSource = new();
    private byte[]? _bytes;
    private T _current;
    private int _consumerRunning;
    private int _pending;

    private StateStore(StateStoreOptions<T> options, IValidateOptions<T>[] validators)
    {
        _options = options;
        _validators = validators;
        _current = options.Default();
    }

    /// <summary>Reads the state file and returns the store over it: the state the file
    /// carries is <see cref="Current"/> when the factory returns. A missing file, or one that
    /// does not read as the record, leaves the default in its place.</summary>
    /// <param name="options">The state file, its default and its format.</param>
    /// <param name="validators">The rules a write must not break.</param>
    /// <exception cref="Exception">The read threw; no store exists.</exception>
    public static async Task<StateStore<T>> CreateAsync(
        StateStoreOptions<T> options, IEnumerable<IValidateOptions<T>>? validators = null)
    {
        var store = new StateStore<T>(options, validators?.ToArray() ?? []);
        await store.Enqueue(_ => store.ReadFileAsync(), CancellationToken.None);
        return store;
    }

    private async Task<byte[]?> ReadFileAsync()
    {
        _bytes = await DurableFile.ReadAsync(_options.Path);
        if (await ReadStateAsync() is { } state)
        {
            Land(state);
        }

        return _bytes;
    }

    /// <summary>The state file.</summary>
    public AbsolutePath FilePath => _options.Path;

    /// <summary>The state the file last read as; it changes only when a write lands or an
    /// outside edit is read.</summary>
    public T Current => Volatile.Read(ref _current);

    /// <summary>Whether a thread of the store is running its jobs right now; one exists only
    /// while jobs wait.</summary>
    internal bool ConsumerIsRunning => Volatile.Read(ref _consumerRunning) != 0;

    /// <summary>Whether the state file was there at the store's last read.</summary>
    public bool Exists => Volatile.Read(ref _bytes) is not null;

    string IOptionsChangeTokenSource<T>.Name => Options.DefaultName;

    /// <summary>Fires when the state on disk changed through the store.</summary>
    public IChangeToken GetChangeToken() =>
        new CancellationChangeToken(Volatile.Read(ref _changeSource).Token);

    /// <inheritdoc />
    T IOptionsFactory<T>.Create(string name)
    {
        if (name != Options.DefaultName)
        {
            throw new ArgumentException($"the state has no named variants (requested '{name}')", nameof(name));
        }

        return Current;
    }

    /// <summary>Maps the current state to the one that replaces it on disk. The function may
    /// run more than once — when the file changes before the result lands — so it must
    /// derive the next state from its argument alone.</summary>
    /// <returns>The state that landed.</returns>
    /// <exception cref="ValidationFailedException">The write introduces a rule violation;
    /// nothing was written.</exception>
    /// <exception cref="IOException">The file changed and does not read as the record, or it
    /// kept changing under the update; nothing was written. When the directory flush fails
    /// after the file was moved into place, the write has landed and the state reflects it —
    /// only its durability is unconfirmed.</exception>
    public Task<T> UpdateAsync(Func<T, T> transform, CancellationToken cancellationToken = default) =>
        Enqueue(async ct =>
        {
            ct.ThrowIfCancellationRequested();
            for (var attempt = 1; ; attempt++)
            {
                await AdoptOutsideEditAsync();
                var next = transform(Current);
                Refuse(next);
                var staging = await StageAsync(next);
                var moved = false;
                try
                {
                    if (await CarriesAsync(staging))
                    {
                        Land(next);
                        return next;
                    }

                    await DurableFile.FsyncAsync(staging);
                    if (!Same(await DurableFile.ReadAsync(FilePath), _bytes))
                    {
                        if (attempt >= Attempts)
                        {
                            throw new IOException(
                                $"{FilePath.Value} kept changing under the update; nothing was written");
                        }

                        continue;
                    }

                    // the move is the point of no return: the state lands before the
                    // directory flush, so a flush failure cannot leave a landed write
                    // reported as "nothing was written"
                    await DurableFile.MoveAsync(staging, FilePath);
                    moved = true;
                    _bytes = await DurableFile.ReadAsync(FilePath);
                    Land(next);
                    await DurableFile.FsyncDirectoryAsync(FilePath.Parent ?? FilePath);
                    return next;
                }
                finally
                {
                    if (!moved)
                    {
                        await DurableFile.TryDeleteAsync(staging);
                    }
                }
            }
        }, cancellationToken);

    /// <summary>Reads an edit made outside the store. A file that does not read as the
    /// record keeps the current state.</summary>
    /// <returns>Whether the state was replaced.</returns>
    public Task<bool> ReloadAsync(CancellationToken cancellationToken = default) =>
        Enqueue(async ct =>
        {
            ct.ThrowIfCancellationRequested();
            var bytes = await DurableFile.ReadAsync(FilePath);
            if (Same(bytes, _bytes))
            {
                return false;
            }

            _bytes = bytes;
            if (await ReadStateAsync() is not { } state)
            {
                return false;
            }

            Land(state);
            return true;
        }, cancellationToken);

    private async Task AdoptOutsideEditAsync()
    {
        var bytes = await DurableFile.ReadAsync(FilePath);
        if (Same(bytes, _bytes))
        {
            return;
        }

        // the unreadable content counts as read: the next update lands over it
        _bytes = bytes;
        if (await ReadStateAsync() is { } state)
        {
            Land(state);
        }
        else if (bytes is not null)
        {
            throw new IOException($"{FilePath.Value} changed and does not read as {typeof(T).Name}; nothing was written");
        }
    }

    private void Refuse(T next)
    {
        List<ValidationFailure>? failures = null;

        if (_options.Validate is { } validate && validate(next, Current) is { } introduced)
        {
            (failures ??= []).AddRange(introduced);
        }

        foreach (var validator in _validators)
        {
            if (validator.Validate(Options.DefaultName, next) is { } outcome && outcome.Failed)
            {
                (failures ??= []).AddRange(outcome.Failures.Select(message => new ValidationFailure(typeof(T).Name, message)));
            }
        }

        if (failures is not null)
        {
            throw new ValidationFailedException(failures);
        }
    }

    /// <summary>Writes the state beside the file, the access mode applied before the content
    /// is.</summary>
    private async Task<AbsolutePath> StageAsync(T state)
    {
        var directory = FilePath.Parent ??
                        throw new InvalidOperationException($"'{FilePath.Value}' sits at the filesystem root");
        directory.CreateDirectory();
        var staging = directory / $"{FilePath.FileName}.{Guid.NewGuid():N}.tmp";
        var placeholderOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            placeholderOptions.UnixCreateMode = _options.UnixFileMode;
        }

        await using (new FileStream(staging.Value, placeholderOptions))
        {
        }

        try
        {
            await _options.Format.Write(staging, state);
            return staging;
        }
        catch
        {
            await DurableFile.TryDeleteAsync(staging);
            throw;
        }
    }

    private async Task<bool> CarriesAsync(AbsolutePath staging)
    {
        var written = await DurableFile.ReadAsync(staging);
        return Same(written, _bytes)
               || (_bytes is null && !_options.MaterializeDefault
                                  && Same(written, await RenderAsync(_options.Default())));
    }

    private async Task<byte[]?> RenderAsync(T state)
    {
        var staging = await StageAsync(state);
        try
        {
            return await DurableFile.ReadAsync(staging);
        }
        finally
        {
            await DurableFile.TryDeleteAsync(staging);
        }
    }

    private async Task<T?> ReadStateAsync() =>
        await _options.Format.Read(FilePath) is { } state ? _options.Evolve?.Invoke(state) ?? state : null;

    private void Land(T state)
    {
        Volatile.Write(ref _current, state);
        Interlocked.Exchange(ref _changeSource, new CancellationTokenSource()).Cancel();
    }

    private Task<TResult> Enqueue<TResult>(Func<CancellationToken, Task<TResult>> job, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue(async _ =>
        {
            try
            {
                completion.TrySetResult(await job(cancellationToken));
            }
            catch (Exception e)
            {
                completion.TrySetException(e);
            }
        });
        return completion.Task;
    }

    // the job is counted once it is queued: the count is what the ending consumer re-checks
    private void Queue(Func<CancellationToken, Task> job)
    {
        _queue.Writer.TryWrite(job);
        Interlocked.Increment(ref _pending);
        StartConsumer();
    }

    // one job at a time, in the order they are given. The consumer exists only while jobs
    // wait: it ends once the queue is drained, and the next job starts another, so an idle
    // store keeps no thread. The flag admits one consumer at a time; a job enqueued while
    // the last consumer is ending is caught by the pending count after the flag is released.
    private void StartConsumer()
    {
        if (Interlocked.CompareExchange(ref _consumerRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            new Thread(Consume) { IsBackground = true, Name = $"{typeof(T).Name} state store" }.Start();
        }
        catch
        {
            Interlocked.Exchange(ref _consumerRunning, 0);
            throw;
        }
    }

    private void Consume()
    {
        try
        {
            while (_queue.Reader.TryRead(out var job))
            {
                try
                {
                    job(CancellationToken.None).GetAwaiter().GetResult();
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _consumerRunning, 0);
            if (Volatile.Read(ref _pending) != 0)
            {
                StartConsumer();
            }
        }
    }

    private static bool Same(byte[]? left, byte[]? right) =>
        left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);
}

/// <summary>The options of a <see cref="StateStore{T}"/>.</summary>
public sealed class StateStoreOptions<T> where T : class
{
    /// <summary>The state file.</summary>
    public required AbsolutePath Path { get; init; }

    /// <summary>The state while the file is missing.</summary>
    public required Func<T> Default { get; init; }

    /// <summary>How the state is read and written.</summary>
    public required StateFormat<T> Format { get; init; }

    /// <summary>Upgrades a state read from an older file.</summary>
    public Func<T?, T?>? Evolve { get; init; }

    /// <summary>The rules a write must not break: the failures it introduces over the current
    /// state, or none.</summary>
    public Func<T, T, IEnumerable<ValidationFailure>?>? Validate { get; init; }

    /// <summary>The mode of the state file on unix.</summary>
    public UnixFileMode? UnixFileMode { get; init; }

    /// <summary>Whether the default state is written over a missing file.</summary>
    public bool MaterializeDefault { get; init; } = true;
}
