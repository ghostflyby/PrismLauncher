// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using TruePath;

namespace FlintLauncher.Core.Config;

/// <summary>The instance.json store: the descriptor's data members only (identity, type,
/// managed pack, linked instances, export metadata — docs/reform/LAYERING.md sections 3
/// and 4). The instance config of the pre-layering record lives beside it now, in the
/// settings store over settings.json / .local/settings.json; the descriptor record keeps
/// the pre-layering shape until the slimming pass, so a pre-layering file still loads and
/// its config members simply stay unread.</summary>
public sealed class InstanceDescriptorStore
{
    private readonly Lock _lock = new();
    private readonly TypedJsonFile<InstanceConfigFile> _file;
    private readonly FlintValidation _validation;
    private readonly ILogger _logger;

    /// <summary>Build (and load) the store for one instance.json. The validation engine and
    /// the logger come from the instance environment (docs/VALIDATION.md section 4.3). A
    /// loaded payload that breaks a rule is kept, and the load logs one warning
    /// (docs/VALIDATION.md section 1: writes refuse, loads keep).</summary>
    public InstanceDescriptorStore(AbsolutePath instanceRoot, InstanceEnvironment environment)
    {
        FilePath = instanceRoot / "instance.json";
        _file = new TypedJsonFile<InstanceConfigFile>(FilePath, StoreJsonContext.Default.InstanceConfigFile);
        _validation = environment.Validation;
        _logger = environment.LoggerFactory.CreateLogger<InstanceDescriptorStore>();

        // raw payload — nulls are the layer
        var loaded = _file.LoadOrDefault(InstanceConfigFile.Default);
        WarnWhenViolating(loaded);
        Current = loaded;
    }

    /// <summary>The instance.json path (the descriptor's only home and write target).</summary>
    public AbsolutePath FilePath { get; }

    /// <summary>The raw descriptor payload (absent members = not set). Treat as
    /// immutable — mutate through <see cref="Update"/>.</summary>
    public InstanceConfigFile Current { get; private set; }

    /// <summary>The descriptor's rules: the member rules of the record (the config members
    /// it still carries included, until the slimming pass retires them).</summary>
    internal ValidationOutcome Validate(InstanceConfigFile layer) => _validation.Validate(layer);

    /// <summary>Apply <paramref name="mutate"/> to the payload and persist immediately. A
    /// write that introduces a rule violation is refused before anything is swapped or
    /// persisted: the exception carries the failures the write introduces, and the payload
    /// and the file keep their previous content (docs/VALIDATION.md section 1). A violation
    /// the loaded payload already carried stays advisory — the store stays writable, so
    /// the violation can also be repaired through it.</summary>
    /// <exception cref="ValidationFailedException">The write introduces a rule violation;
    /// nothing was written.</exception>
    public void Update(Func<InstanceConfigFile, InstanceConfigFile> mutate)
    {
        lock (_lock)
        {
            var candidate = mutate(Current);
            ThrowIfIntroducesViolations(candidate);
            Current = candidate;
            _file.Save(Current);
        }
    }

    /// <summary>One warning for a loaded payload that breaks a rule — the data stays (the
    /// load face of docs/VALIDATION.md section 1).</summary>
    private void WarnWhenViolating(InstanceConfigFile loaded)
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
    private void ThrowIfIntroducesViolations(InstanceConfigFile candidate)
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
