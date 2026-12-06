// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Strongly-typed JSON file infrastructure: one instance per file, load-or-
// default, atomic write, and a stateVersion evolution hook. Consumers (launcher-state.json,
// migration/*.json, playtime.json, flint.json, instance.json) pass the
// source-generated JsonTypeInfo<T> from StoreJsonContext — reflection-based serialization
// never enters the picture (Native AOT red line: a missing root registration is a runtime
// failure, not a compile error).

using System.Diagnostics.CodeAnalysis;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core;

/// <summary>Marker for state records persisted with a <c>stateVersion</c> discriminator (
/// launcher-state.json, playtime.json). The property must be serialized so the
/// evolution gate can read the on-disk version.</summary>
public interface IStateVersioned
{
    int StateVersion { get; }
}

/// <summary>A single strongly-typed JSON file. Not thread-safe: callers own serialization
/// (the composition root keeps one writer per domain, plus the instance-mutation lock for
/// the instance-side files).</summary>
public sealed class TypedJsonFile<T>(AbsolutePath filePath, JsonTypeInfo<T> typeInfo)
    where T : class
{
    public AbsolutePath FilePath { get; } = filePath;

    /// <summary>load-or-default: a missing (or unreadable/corrupt) file yields the factory
    /// default. A corrupt payload is preserved next to the file as <c>&lt;name&gt;.corrupt</c>
    /// (previous backup replaced) — defaulting must not silently destroy the evidence.
    ///
    /// <paramref name="mergeWithDefault"/> is the record-merge helper (fold shape):
    /// it receives the loaded record and folds it over a fresh default so members added
    /// since the file was written take their current default — with-expressions only, no
    /// reflection, e.g. <c>loaded => loaded with { NewField = loaded.NewField }</c> when the
    /// default already lives in the record's property initializer.</summary>
    public T LoadOrDefault(Func<T> defaultFactory, Func<T, T>? mergeWithDefault = null)
    {
        var value = TryLoad(out var loaded) ? loaded : defaultFactory();
        return mergeWithDefault is null ? value : mergeWithDefault(value);
    }

    /// <summary>Load, or null when the file is missing/unreadable/corrupt. The corrupt-file
    /// evidence handling matches <see cref="LoadOrDefault"/>; callers that model "absent"
    /// as null (the migration decision store) use this instead of a null-returning factory.</summary>
    public T? LoadOrNull() => TryLoad(out var loaded) ? loaded : null;

    /// <summary>The file's bytes as they lie, or null when the file is missing or cannot be
    /// read: the fingerprint a store compares the payload of a save against, so a write that
    /// changes nothing leaves the file alone.</summary>
    public byte[]? ReadBytesOrNull()
    {
        try
        {
            return File.ReadAllBytes(FilePath.Value);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
                                  or SecurityException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Atomic write: serialize to a temp file in the target directory, then rename
    /// over the target (rename-within-directory is atomic on all supported filesystems).
    /// Missing parent directories are created. On unix, <paramref name="unixFileMode"/> is
    /// applied to the temp file BEFORE the payload is written so restrictive payloads
    /// (accounts/secrets, 0600) never appear world-readable, not even transiently. No
    /// fsync: the guarantee is rename atomicity, matching the C++ QSaveFile behavior this
    /// replaces.</summary>
    public void Save(T value, UnixFileMode? unixFileMode = null)
    {
        var directory = FilePath.Parent
                        ?? throw new InvalidOperationException(
                            $"typed file '{FilePath.Value}' sits at the filesystem root");
        directory.CreateDirectory();

        var temp = directory / (FilePath.FileName + $".tmp-{Guid.NewGuid():N}");
        try
        {
            using (var stream = temp.Create())
            {
                // narrow the permissions BEFORE the payload is written: the temp file lives
                // for the duration of the serialize, and a 0600 payload (accounts/secrets)
                // must never be world-readable even for that window
                if (unixFileMode is { } mode && !OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(temp.Value, mode);
                }

                JsonSerializer.Serialize(stream, value, typeInfo);
            }

            temp.Move(FilePath, overwrite: true);
        }
        finally
        {
            if (temp.ExistsFile())
            {
                try
                {
                    temp.Delete();
                }
                catch (IOException)
                {
                    // the rename either took the temp with it or the next Save cleans up
                }
            }
        }
    }

    private bool TryLoad([NotNullWhen(true)] out T? value)
    {
        value = null;
        if (!FilePath.ExistsFile())
        {
            return false;
        }

        string json;
        try
        {
            json = File.ReadAllText(FilePath.Value);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
                                      or SecurityException or NotSupportedException)
        {
            return false;
        }

        try
        {
            value = JsonSerializer.Deserialize(json, typeInfo);
            return value is not null;
        }
        catch (JsonException)
        {
            try
            {
                File.Copy(FilePath.Value, FilePath.Value + ".corrupt", overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                                          or SecurityException or NotSupportedException)
            {
                // the backup is best-effort; the default still applies
            }

            return false;
        }
    }
}

/// <summary>The stateVersion evolution half of the infrastructure (shared
/// it). <see cref="TypedJsonFileVersioning.LoadEvolved{U}"/> gates the caller's migration function
/// on the on-disk version vs the current default's version — the current default record IS
/// the schema version, so the caller never states the number twice.</summary>
public static class TypedJsonFileVersioning
{
    /// <summary>Load with evolution: a missing/corrupt file yields
    /// <paramref name="currentDefault"/> untouched; a payload whose StateVersion equals the
    /// default's is returned as-is; anything else (older schema, or a newer schema from a
    /// downgrade) is handed to <paramref name="evolve"/>(onDiskVersion, payload) which owns
    /// both the upgrade and the downgrade policy. <paramref name="mergeWithDefault"/>, when
    /// given, folds EVERY loaded payload over the current defaults BEFORE the gate (the
    /// fold shape: members absent from an older/partial payload take their property
    /// defaults) — this is the single stateVersion gate; do not fork a second one.</summary>
    public static TU LoadEvolved<TU>(this TypedJsonFile<TU> file, Func<TU> currentDefault,
        Func<int, TU, TU> evolve, Func<TU, TU>? mergeWithDefault = null)
        where TU : class, IStateVersioned
    {
        var latest = currentDefault();
        var loaded = file.LoadOrDefault(() => latest, mergeWithDefault);
        return Gate(loaded, latest, evolve);
    }

    /// <summary>The <see cref="LoadEvolved"/> gate for a caller that models an absent
    /// payload as null (the playtime store's legacy absorb): null when the file is
    /// missing/unreadable/corrupt — the caller keeps waiting instead of landing the
    /// default — otherwise the payload after the same single gate.</summary>
    public static TU? LoadEvolvedOrNull<TU>(this TypedJsonFile<TU> file, Func<TU> currentDefault,
        Func<int, TU, TU> evolve)
        where TU : class, IStateVersioned
    {
        var loaded = file.LoadOrNull();
        return loaded is null ? null : Gate(loaded, currentDefault(), evolve);
    }

    // the one version comparison: equal versions pass, anything else (older schema, or a
    // newer schema from a downgrade) belongs to the caller's migration function
    private static TU Gate<TU>(TU loaded, TU latest, Func<int, TU, TU> evolve)
        where TU : class, IStateVersioned =>
        loaded.StateVersion == latest.StateVersion ? loaded : evolve(loaded.StateVersion, loaded);
}
