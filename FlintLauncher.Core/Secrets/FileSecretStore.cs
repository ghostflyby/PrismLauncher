// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The secret store model: launcher secrets (accounts tokens, proxy
// password, API keys) leave the config world entirely — code reads and writes them by NAME
// through <see cref="ISecretStore"/>, the config format carries no secret fields. The
// transitional backend is <see cref="FileSecretStore"/>: <data-root>/secrets.json, 0600 on
// unix, atomic writes via the TypedJsonFile mechanism. Future backends (Keychain/DPAPI/
// libsecret) implement the same interface without touching the consumers.

using TruePath;

namespace FlintLauncher.Core.Secrets;

/// <summary>Named secret read/write.</summary>
public interface ISecretStore
{
    /// <summary>The stored secret, or null when the name is unknown.</summary>
    string? Get(string name);

    /// <summary>Stores (or replaces) the secret under <paramref name="name"/>; completes when
    /// the write is on disk.</summary>
    Task SetAsync(string name, string value, CancellationToken cancellationToken = default);

    /// <summary>Removes the secret; false when it was not stored.</summary>
    Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Atomic update of the secrets file. <paramref name="transform"/> receives the
    /// secrets stored now — an outside edit since the last read is read first — and may run
    /// more than once when the file changes before the result lands.</summary>
    /// <param name="transform">Maps the stored secrets to the set that replaces them.</param>
    /// <param name="cancellationToken">Cancels the update before it runs.</param>
    Task UpdateAsync(Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> transform,
        CancellationToken cancellationToken = default);
}

/// <summary>The on-disk payload of the transitional backend: one flat name → secret map.
/// Registered in StoreJsonContext with the rest of the TypedJsonFile roots.</summary>
public sealed record SecretsFile
{
    public const int CurrentVersion = 1;

    public int StateVersion { get; init; } = CurrentVersion;

    public Dictionary<string, string> Secrets { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>The transitional file backend: &lt;data-root&gt;/secrets.json, 0600 on unix.</summary>
public sealed class FileSecretStore : ISecretStore
{
    private readonly StateStore<SecretsFile> _store;

    private FileSecretStore(StateStore<SecretsFile> store) => _store = store;

    /// <summary>Reads the secrets file and returns the store over it; a missing file leaves
    /// no secret stored.</summary>
    public static async Task<FileSecretStore> CreateAsync(AbsolutePath filePath)
    {
        var store = await StateStore<SecretsFile>.CreateAsync(new StateStoreOptions<SecretsFile>
        {
            Path = filePath,
            Default = () => new SecretsFile(),
            Format = StateFormat<SecretsFile>.Json(StoreJsonContext.Default.SecretsFile),
            UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        return new FileSecretStore(store);
    }

    /// <summary>The backing file (data-root/secrets.json for the host's instance).</summary>
    public AbsolutePath FilePath => _store.FilePath;

    /// <summary>The store behind this backend: what the Options read faces are registered
    /// over.</summary>
    public StateStore<SecretsFile> Store => _store;

    /// <summary>The stored secret, or null when the name is unknown. An edit made outside the
    /// store is read by the next write.</summary>
    public string? Get(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _store.Current.Secrets.GetValueOrDefault(name);
    }

    /// <inheritdoc />
    public async Task SetAsync(string name, string value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        await UpdateAsync(secrets => new Dictionary<string, string>(secrets, StringComparer.Ordinal) { [name] = value },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var stored = false;
        await _store.UpdateAsync(file =>
        {
            stored = file.Secrets.ContainsKey(name);
            return stored ? file with { Secrets = Without(file.Secrets, name) } : file;
        }, cancellationToken);
        return stored;
    }

    /// <inheritdoc />
    public Task UpdateAsync(Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> transform,
        CancellationToken cancellationToken = default) =>
        _store.UpdateAsync(file => file with
        {
            Secrets = new Dictionary<string, string>(transform(file.Secrets), StringComparer.Ordinal),
        }, cancellationToken);

    private static Dictionary<string, string> Without(IReadOnlyDictionary<string, string> secrets, string name)
    {
        var next = new Dictionary<string, string>(secrets, StringComparer.Ordinal);
        next.Remove(name);
        return next;
    }
}
