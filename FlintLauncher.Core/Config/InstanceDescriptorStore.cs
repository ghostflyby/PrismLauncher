// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.IO;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using TruePath;

namespace FlintLauncher.Core.Config;

/// <summary>The instance.json store: the descriptor's data members only (identity, type,
/// managed pack, linked instances, export metadata — docs/reform/LAYERING.md sections 3
/// and 4) and its format version stamp (section 8). The instance config lives beside it,
/// in the settings store over settings.json / .local/settings.json; a pre-layering file
/// (no format version in the bytes) still loads and its config members simply stay
/// unread — and survive beside the file when a write rewrites it (see
/// <see cref="PreservePreLayeringSourceAsync"/>), until the instance evolution carries them
/// over.</summary>
public sealed class InstanceDescriptorStore
{
    private readonly StateStore<InstanceDescriptorFile> _store;
    private readonly FlintValidation _validation;
    private readonly ILogger _logger;
    private readonly AbsolutePath _preLayeringEvidencePath;
    private readonly Task _loaded;

    /// <summary>Builds the store for one instance.json; the validation engine and the logger
    /// come from the instance environment (docs/VALIDATION.md section 4.3). A loaded payload
    /// that breaks a rule is kept, and one warning is logged once the file was read
    /// (docs/VALIDATION.md section 1: writes refuse, loads keep).</summary>
    public InstanceDescriptorStore(AbsolutePath instanceRoot, InstanceEnvironment environment)
    {
        FilePath = instanceRoot / "instance.json";
        _validation = environment.Validation;
        _logger = environment.LoggerFactory.CreateLogger<InstanceDescriptorStore>();
        _preLayeringEvidencePath = new AbsolutePath(FilePath.Value + ".pre-layering");

        var json = StateFormat<InstanceDescriptorFile>.Json(StoreJsonContext.Default.InstanceDescriptorFile);
        _store = new StateStore<InstanceDescriptorFile>(new StateStoreOptions<InstanceDescriptorFile>
        {
            Path = FilePath,
            Default = InstanceDescriptorFile.Default,
            Format = new StateFormat<InstanceDescriptorFile>
            {
                Read = json.Read,
                Write = async (staging, state) =>
                {
                    await PreservePreLayeringSourceAsync(json.Read);
                    await json.Write(staging, state);
                },
            },
            Validate = (candidate, current) => IntroducedFailures(candidate, current) is { Length: > 0 } failures
                ? failures
                : null,
        });
        _loaded = WarnWhenLoadedAsync();
    }

    /// <summary>The instance.json path (the descriptor's only home and write target).</summary>
    public AbsolutePath FilePath { get; }

    /// <summary>The path beside the descriptor where a pre-layering source survives its own
    /// rewrite (see <see cref="PreservePreLayeringSourceAsync" />) — the instance evolution
    /// reads its legacy configuration from there when an ordinary write got to the descriptor
    /// first, and from the descriptor itself otherwise.</summary>
    public AbsolutePath PreLayeringSourcePath => _preLayeringEvidencePath;

    /// <summary>The raw descriptor payload (absent members = not set). Treat as
    /// immutable — mutate through <see cref="UpdateAsync"/>.</summary>
    public InstanceDescriptorFile Current => _store.Current;

    /// <summary>Completes when the store has read its file the first time and a kept rule
    /// violation was warned about.</summary>
    public Task Loaded => _loaded;

    /// <summary>The descriptor's rules: the member rules of the record.</summary>
    internal ValidationOutcome Validate(InstanceDescriptorFile layer) => _validation.Validate(layer);

    /// <summary>Stamp the payload with the current descriptor format version and write
    /// it.</summary>
    public Task<InstanceDescriptorFile> StampCurrentVersionAsync() =>
        UpdateAsync(descriptor => descriptor with { FormatVersion = InstanceDescriptorFile.CurrentVersion });

    /// <summary>Atomic update of the file. <paramref name="transform"/> receives the payload
    /// the file carries — an outside edit since the last read is read first — and may run
    /// more than once when the file changes before the result lands. A write that introduces
    /// a rule violation is refused (docs/VALIDATION.md section 1). A store constructed over
    /// a missing instance.json stamps its first write, and a write over a pre-layering file
    /// preserves the file's source beside it first.</summary>
    /// <returns>The payload that landed, once its write is on disk.</returns>
    /// <exception cref="ValidationFailedException">The write introduces a rule violation;
    /// nothing was written.</exception>
    /// <exception cref="IOException">The file changed and does not read as the record, the
    /// pre-layering source could not be preserved, or the write did not land; nothing was
    /// written.</exception>
    public Task<InstanceDescriptorFile> UpdateAsync(
        Func<InstanceDescriptorFile, InstanceDescriptorFile> transform, CancellationToken cancellationToken = default) =>
        // whether this is the file's first write is known inside the queue, after its read
        _store.UpdateAsync(
            current => _store.Exists
                ? transform(current)
                : transform(current) with { FormatVersion = InstanceDescriptorFile.CurrentVersion },
            cancellationToken);

    /// <summary>The source of an unversioned descriptor survives its own rewrite: a write
    /// over a pre-layering file re-serializes the slim record, and the members it does not
    /// bind (the instance config of the pre-layering layout, docs/reform/LAYERING.md
    /// section 8) would be destroyed before the evolution that carries them over has run.
    /// The first write over such a file therefore copies it beside itself — the evidence
    /// convention of the .corrupt copies — and the evolution reads that copy as the
    /// pre-layering source when the live descriptor has already been rewritten. The copy
    /// is taken once and is never deleted: read-and-migrate keeps its leftovers in
    /// place.</summary>
    /// <exception cref="IOException">The copy could not be taken; the write is refused so
    /// the source is never destroyed without its evidence.</exception>
    private async Task PreservePreLayeringSourceAsync(Func<AbsolutePath, Task<InstanceDescriptorFile?>> read)
    {
        if (await DurableFile.ReadAsync(FilePath) is not { } source ||
            await DurableFile.ReadAsync(_preLayeringEvidencePath) is not null)
        {
            return;
        }

        // a version stamp means the current shape: no pre-layering members to lose
        if (await read(FilePath) is { FormatVersion: not null })
        {
            return;
        }

        await File.WriteAllBytesAsync(_preLayeringEvidencePath.Value, source);
    }

    private async Task WarnWhenLoadedAsync()
    {
        try
        {
            await _store.Loaded;
            WarnWhenViolating(Current);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "{Path} could not be read", FilePath.Value);
        }
    }

    /// <summary>One warning for a loaded payload that breaks a rule — the data stays (the
    /// load face of docs/VALIDATION.md section 1).</summary>
    private void WarnWhenViolating(InstanceDescriptorFile loaded)
    {
        var outcome = Validate(loaded);
        if (!outcome.Succeeded)
        {
            _logger.LogWarning(
                "{Path} breaks {Count} configuration rule(s), the values stay: {Failures}",
                FilePath.Value,
                outcome.Failures.Count,
                string.Join("; ", outcome.Failures.Select(static f => $"{f.Member}: {f.Message}")));
        }
    }

    /// <summary>The failures a write introduces: those the current payload does not already
    /// carry. A violation inherited from the loaded payload is not the write's doing —
    /// refusing it would lock the store against the design in docs/VALIDATION.md section 1,
    /// where kept loads stay usable and repairable.</summary>
    private ValidationFailure[] IntroducedFailures(InstanceDescriptorFile candidate, InstanceDescriptorFile current) =>
        Validate(candidate).Failures.Except(Validate(current).Failures).ToArray();
}
