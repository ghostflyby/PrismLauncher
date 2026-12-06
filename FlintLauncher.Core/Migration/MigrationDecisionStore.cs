// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The per-source migration decision records: the old "<source>_nomigrate.txt"
// empty marker becomes one auditable JSON file per source,
// <state-root>/migration/<source>.json = { source, decision: imported|declined, at, mode,
// instances, bytes } — the one-shot decision per legacy source survives as an auditable
// record the API can show. Legacy markers found on disk are upgraded in
// place on first sight (read → declined@unknown record → marker deleted), see
// <see cref="DataMigration.Decide"/>.

using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Migration;

/// <summary>One migration decision for one source (the record IS the file).</summary>
public sealed record MigrationDecisionRecord
{
    /// <summary>decision value: the import ran to completion.</summary>
    public const string Imported = "imported";

    /// <summary>decision value: the user declined the import.</summary>
    public const string Declined = "declined";

    /// <summary>The `at` value of records upgraded from a legacy marker: the empty marker
    /// carried no timestamp, so the moment of the original decision is unknown.</summary>
    public const string UnknownAt = "unknown";

    /// <summary>The source key (profile/scheme id: prism/polymc/multimc/flint-legacy) — also
    /// the file name stem.</summary>
    public required string Source { get; init; }

    /// <summary><see cref="Imported"/> or <see cref="Declined"/>.</summary>
    public required string Decision { get; init; }

    /// <summary>ISO-8601 instant of the decision, or <see cref="UnknownAt"/> for upgraded
    /// legacy markers.</summary>
    public required string At { get; init; }

    /// <summary>The import mode of an `imported` decision: "cow" | "move" | "copy"; null
    /// for `declined` (nothing was imported — the member is not written).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; init; }

    /// <summary>Instance count observed for the import (planned basis — the planned figure
    /// is the reproducible one).</summary>
    public long Instances { get; init; }

    /// <summary>Byte total observed for the import (planned basis).</summary>
    public long Bytes { get; init; }
}

/// <summary>Reads and writes the per-source decision records under the state root's
/// migration/ directory; each record file is updated atomically.</summary>
public sealed class MigrationDecisionStore(AbsolutePath migrationDir)
{
    private static readonly StateFormat<MigrationDecisionRecord> Json =
        StateFormat<MigrationDecisionRecord>.Json(StoreJsonContext.Default.MigrationDecisionRecord);

    // what an undecided source carries: no record
    private static readonly MigrationDecisionRecord Undecided = new() { Source = "", Decision = "", At = "" };

    private readonly ConcurrentDictionary<string, Task<StateStore<MigrationDecisionRecord>>> _stores =
        new(StringComparer.Ordinal);

    /// <summary>The directory the per-source record files live in
    /// (&lt;state-root&gt;/migration).</summary>
    public AbsolutePath MigrationDir => migrationDir;

    /// <summary>The record file for one source (&lt;dir&gt;/&lt;source&gt;.json).</summary>
    public AbsolutePath RecordPath(string source) =>
        migrationDir / (SourceFileStem(source) + ".json");

    /// <summary>The stored decision for <paramref name="source"/>, or null when the source is
    /// undecided (a corrupt record counts as undecided — its bytes are kept as
    /// <c>.corrupt</c> beside it).</summary>
    public async Task<MigrationDecisionRecord?> ReadAsync(string source)
    {
        var path = RecordPath(source);
        return path.ExistsFile() ? await Json.Read(path) : null;
    }

    /// <summary>Atomic update of one source's decision record. <paramref name="transform"/>
    /// receives the record the file carries — null while the source is undecided — and may
    /// run more than once when the file changes before the result lands.</summary>
    /// <param name="source">The source the record decides for.</param>
    /// <param name="transform">Maps the stored record to the record that replaces it.</param>
    /// <param name="cancellationToken">Cancels the update before it runs.</param>
    /// <returns>The record that landed, once its write is on disk.</returns>
    /// <exception cref="IOException">The file changed and does not read as the record, or it
    /// could not be written; nothing was written.</exception>
    public async Task<MigrationDecisionRecord> UpdateAsync(string source,
        Func<MigrationDecisionRecord?, MigrationDecisionRecord> transform, CancellationToken cancellationToken = default)
    {
        var path = RecordPath(source);
        var store = await StoreForAsync(source, path);
        return await store.UpdateAsync(
            current => transform(ReferenceEquals(current, Undecided) ? null : current), cancellationToken);
    }

    // a creation that failed is not kept: the next update creates the store again
    private Task<StateStore<MigrationDecisionRecord>> StoreForAsync(string source, AbsolutePath path)
    {
        while (true)
        {
            var created = _stores.GetOrAdd(source, _ => NewStoreAsync(path));
            if (created.IsFaulted && _stores.TryRemove(KeyValuePair.Create(source, created)))
            {
                continue;
            }

            return created;
        }
    }

    private static Task<StateStore<MigrationDecisionRecord>> NewStoreAsync(AbsolutePath path) =>
        StateStore<MigrationDecisionRecord>.CreateAsync(
            new StateStoreOptions<MigrationDecisionRecord> { Path = path, Default = () => Undecided, Format = Json });

    /// <summary>Writes (or replaces) the decision record for its source. The source name must
    /// be a bare file-name stem — the record file lives inside the migration directory.</summary>
    public Task<MigrationDecisionRecord> WriteAsync(MigrationDecisionRecord record) =>
        UpdateAsync(record.Source, _ => record);

    /// <summary>Guard the record file name: sources are fixed vocabulary ids (prism,
    /// polymc, multimc, flint-legacy, …) — anything path-like is refused rather than
    /// escaped into a surprising location.</summary>
    private static string SourceFileStem(string source)
    {
        if (string.IsNullOrEmpty(source) || source.Contains('/') || source.Contains('\\') ||
            source.Contains(Path.DirectorySeparatorChar) || source == "." || source == ".." ||
            source.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"'{source}' is not a valid migration source id", nameof(source));
        }

        return source;
    }
}
