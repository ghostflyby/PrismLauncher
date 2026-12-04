// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TruePath;

namespace FlintLauncher.Core.Config;

public sealed class InstanceConfigStore
{
    private readonly Lock _lock = new();
    private readonly TypedJsonFile<InstanceConfigFile> _file;
    private readonly FlintValidation _validation;
    private readonly IOptionsMonitor<FlintConfigFile>? _userConfig;
    private readonly ILogger _logger;

    /// <summary>Build (and load) the store for one instance.json. The validation engine and
    /// the logger come from the instance environment (docs/VALIDATION.md section 4.3). A
    /// loaded payload that breaks a rule is kept, and the load logs one warning
    /// (docs/VALIDATION.md section 1: writes refuse, loads keep).</summary>
    public InstanceConfigStore(AbsolutePath instanceRoot, InstanceEnvironment environment)
    {
        ConfigPath = instanceRoot / "instance.json";
        _file = new TypedJsonFile<InstanceConfigFile>(ConfigPath, environment.ConfigInfo);
        _validation = environment.Validation;
        _userConfig = environment.UserConfig;
        _logger = environment.LoggerFactory.CreateLogger<InstanceConfigStore>();

        // raw payload — nulls are the layer
        var loaded = _file.LoadOrDefault(InstanceConfigFile.Default);
        WarnWhenViolating(loaded);
        Current = loaded;
    }

    /// <summary>The instance.json path (the instance layer's only home and write target).</summary>
    public AbsolutePath ConfigPath { get; }

    /// <summary>The raw instance-layer payload (absent members = inherit). Treat as
    /// immutable — mutate through <see cref="Update"/>.</summary>
    public InstanceConfigFile Current { get; private set; }

    /// <summary>The rule check a legacy import runs before it commits: the outcome the
    /// store's own refusal is computed from, for a candidate layer.</summary>
    internal ValidationOutcome Validate(InstanceConfigFile layer) => Rule(layer);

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

    /// <summary>The layer's rules: the member rules of the raw layer, plus the memory pair
    /// rule over the values the layer decides.</summary>
    private ValidationOutcome Rule(InstanceConfigFile layer) =>
        new([.. _validation.Validate(layer).Failures, .. ResolvedMemoryPairFailures(layer)]);

    /// <summary>The memory pair rule over the pair the layer decides — the instance member
    /// when the layer sets it, else the user layer's — for a layer that sets a side: the
    /// instance layer is a raw layer and carries no cross-member rule of its own, but it is
    /// the layer that decides the pair the game is launched with. A layer that sets neither
    /// side decides nothing (the user layer's store rules that pair), and the member rules
    /// are not re-run over an inherited value. The failure is reported on the instance
    /// layer's own member path.</summary>
    private IEnumerable<ValidationFailure> ResolvedMemoryPairFailures(InstanceConfigFile layer)
    {
        var memory = layer.Launch.Memory;
        if (memory.MinMemAlloc is null && memory.MaxMemAlloc is null)
        {
            return [];
        }

        var user = ResolvedUserLayer.Memory;
        if (MemoryConfig.PairFailure(memory.MinMemAlloc ?? user.MinMemAlloc, memory.MaxMemAlloc ?? user.MaxMemAlloc)
            is not { } message)
        {
            return [];
        }

        return
        [
            new ValidationFailure(FlintValidation.CamelCase(
                $"{nameof(InstanceConfigFile.Launch)}.{nameof(InstanceLaunchConfig.Memory)}.{nameof(MemoryConfig.MaxMemAlloc)}"),
                message),
        ];
    }

    /// <summary>The live user layer over the record defaults — the host without a config
    /// store resolves against the defaults alone. CurrentValue is the store's RESOLVED
    /// union of its two files, so this stays one read face however the launcher config is
    /// split on disk, and the merge over the defaults is idempotent for an already
    /// resolved record.</summary>
    private FlintConfigFile ResolvedUserLayer =>
        _userConfig?.CurrentValue is { } user ? FlintConfigFold.MergeOverDefault(user) : FlintConfigFile.Default();

    /// <summary>One warning for a loaded payload that breaks a rule — the data stays (the
    /// load face of docs/VALIDATION.md section 1).</summary>
    private void WarnWhenViolating(InstanceConfigFile loaded)
    {
        var outcome = Rule(loaded);
        if (!outcome.Succeeded)
        {
            _logger.LogWarning(
                "{Path} breaks {Count} configuration rule(s), the values stay: {Failures}",
                ConfigPath.Value,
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
        var introduced = Rule(candidate).Failures
            .Except(Rule(Current).Failures)
            .ToArray();
        if (introduced.Length > 0)
        {
            throw new ValidationFailedException(introduced);
        }
    }
}
