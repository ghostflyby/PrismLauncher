// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Core.Config;

/// <summary>The instance.json store: the descriptor's data members only (identity, type,
/// managed pack, linked instances, export metadata — docs/reform/LAYERING.md sections 3
/// and 4) and its format version stamp (section 8). The instance config lives beside it,
/// in the settings store over settings.json / .local/settings.json; a pre-layering file
/// (no format version in the bytes) still loads and its config members simply stay
/// unread — and survive beside the file when a write rewrites it (see
/// <see cref="PreservePreLayeringSource"/>), until the instance evolution carries them
/// over.</summary>
public sealed class InstanceDescriptorStore
{
    private readonly Lock _lock = new();
    private readonly TypedJsonFile<InstanceDescriptorFile> _file;
    private readonly FlintValidation _validation;
    private readonly ILogger _logger;
    private readonly AbsolutePath _preLayeringEvidencePath;

    // stamp-on-first-write: set when the store is constructed over a directory whose
    // instance.json does not exist yet — a fresh instance's descriptor or a staging
    // conversion's — and spent by the first write that creates the file. A store over an
    // existing file never stamps implicitly: the file may be a pre-layering descriptor
    // whose config members are not migrated yet, and an ordinary identity write must not
    // mislabel the directory as migrated (the instance evolution owns that stamp).
    private bool _stampOnFirstWrite;

    /// <summary>Build (and load) the store for one instance.json. The validation engine and
    /// the logger come from the instance environment (docs/VALIDATION.md section 4.3). A
    /// loaded payload that breaks a rule is kept, and the load logs one warning
    /// (docs/VALIDATION.md section 1: writes refuse, loads keep).</summary>
    public InstanceDescriptorStore(AbsolutePath instanceRoot, InstanceEnvironment environment)
    {
        FilePath = instanceRoot / "instance.json";
        _file = new TypedJsonFile<InstanceDescriptorFile>(FilePath, StoreJsonContext.Default.InstanceDescriptorFile);
        _validation = environment.Validation;
        _logger = environment.LoggerFactory.CreateLogger<InstanceDescriptorStore>();
        _preLayeringEvidencePath = new AbsolutePath(FilePath.Value + ".pre-layering");
        _stampOnFirstWrite = !FilePath.ExistsFile();

        // raw payload — nulls are the layer
        var loaded = _file.LoadOrDefault(InstanceDescriptorFile.Default);
        WarnWhenViolating(loaded);
        Current = loaded;
    }

    /// <summary>The instance.json path (the descriptor's only home and write target).</summary>
    public AbsolutePath FilePath { get; }

    /// <summary>The path beside the descriptor where a pre-layering source survives its own
    /// rewrite (see <see cref="PreservePreLayeringSource" />) — the instance evolution reads
    /// its legacy configuration from there when an ordinary write got to the descriptor
    /// first, and from the descriptor itself otherwise.</summary>
    public AbsolutePath PreLayeringSourcePath => _preLayeringEvidencePath;

    /// <summary>The raw descriptor payload (absent members = not set). Treat as
    /// immutable — mutate through <see cref="Update"/>.</summary>
    public InstanceDescriptorFile Current { get; private set; }

    /// <summary>The descriptor's rules: the member rules of the record.</summary>
    internal ValidationOutcome Validate(InstanceDescriptorFile layer) => _validation.Validate(layer);

    /// <summary>Stamp the payload with the current descriptor format version and persist —
    /// the explicit form of the stamp the write path also lands on its own: a store
    /// constructed over a missing instance.json stamps the file its first
    /// <see cref="Update" /> creates (a fresh instance's descriptor, a conversion's
    /// materialized one), and the instance evolution stamps an existing pre-layering
    /// descriptor by setting the version in its closing <see cref="Update" />.</summary>
    public void StampCurrentVersion()
    {
        Update(descriptor => descriptor with { FormatVersion = InstanceDescriptorFile.CurrentVersion });
    }

    /// <summary>Apply <paramref name="mutate"/> to the payload and persist immediately. A
    /// write that introduces a rule violation is refused before anything is swapped or
    /// persisted: the exception carries the failures the write introduces, and the payload
    /// and the file keep their previous content (docs/VALIDATION.md section 1). A violation
    /// the loaded payload already carried stays advisory — the store stays writable, so
    /// the violation can also be repaired through it. A store constructed over a missing
    /// instance.json stamps its first write (the file it creates carries the current
    /// descriptor format version), and a write over a pre-layering file preserves the
    /// file's source beside it first.</summary>
    /// <exception cref="ValidationFailedException">The write introduces a rule violation;
    /// nothing was written.</exception>
    /// <exception cref="IOException">The pre-layering source could not be preserved; the
    /// write did not happen and the file keeps its content.</exception>
    public void Update(Func<InstanceDescriptorFile, InstanceDescriptorFile> mutate)
    {
        lock (_lock)
        {
            var candidate = mutate(Current);
            if (_stampOnFirstWrite)
            {
                candidate = candidate with { FormatVersion = InstanceDescriptorFile.CurrentVersion };
            }

            ThrowIfIntroducesViolations(candidate);
            PreservePreLayeringSource();
            Current = candidate;
            _file.Save(Current);
            // spent by the write that landed: a refused or failed first write leaves the
            // stamp for the write that creates the file
            _stampOnFirstWrite = false;
        }
    }

    /// <summary>The source of an unversioned descriptor survives its own rewrite: a write
    /// over a pre-layering file re-serializes the slim record, and the members it does not
    /// bind (the instance config of the pre-layering layout, docs/reform/LAYERING.md
    /// section 8) would be destroyed before the evolution that carries them over has run.
    /// The first write over such a file therefore copies it beside itself — the evidence
    /// convention of the .corrupt copies — and the evolution reads that copy as the
    /// pre-layering source when the live descriptor has already been rewritten. The copy
    /// is taken once (a later write sees the slim shape and must not replace the fuller
    /// evidence) and is never deleted: read-and-migrate keeps its leftovers in place.</summary>
    /// <exception cref="IOException">The copy could not be taken; the caller's write is
    /// refused so the source is never destroyed without its evidence.</exception>
    private void PreservePreLayeringSource()
    {
        // Current is the payload the on-disk file was loaded into: a version stamp means
        // the current shape (no pre-layering members to lose), a missing file means this
        // store's first write creates one
        if (Current.FormatVersion is not null || !FilePath.ExistsFile() || _preLayeringEvidencePath.ExistsFile())
        {
            return;
        }

        File.Copy(FilePath.Value, _preLayeringEvidencePath.Value, overwrite: false);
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

    /// <summary>The refusal check of every write: the candidate is validated against the
    /// rules, and the failures the current payload does not already carry are the write's
    /// own — they refuse it. A violation inherited from the loaded payload is not the
    /// write's doing: refusing it would lock the store (every later candidate carries the
    /// same violation — the uuid write in instance construction included) against the
    /// write's design in docs/VALIDATION.md section 1, where kept loads stay usable and
    /// repairable.</summary>
    /// <exception cref="ValidationFailedException">Carries only the failures the write
    /// introduces.</exception>
    private void ThrowIfIntroducesViolations(InstanceDescriptorFile candidate)
    {
        var introduced = Validate(candidate).Failures
            .Except(Validate(Current).Failures)
            .ToArray();
        if (introduced.Length > 0)
        {
            throw new ValidationFailedException(introduced);
        }
    }
}
