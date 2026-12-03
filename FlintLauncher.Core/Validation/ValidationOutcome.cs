// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

namespace FlintLauncher.Core.Validation;

/// <summary>The result of one <see cref="FlintValidation.Validate{T}"/> run: every rule
/// passed, or the list of rule failures.</summary>
public sealed class ValidationOutcome(IReadOnlyList<ValidationFailure> failures)
{
    /// <summary>Whether every rule of the object graph passed.</summary>
    public bool Succeeded => Failures.Count == 0;

    /// <summary>The rule failures, in the order the engine reported them; empty when the
    /// run succeeded.</summary>
    public IReadOnlyList<ValidationFailure> Failures { get; } = failures;

    /// <summary>Throws when the run failed, so the caller stops before acting on the
    /// value; returns without effect when it succeeded.</summary>
    /// <exception cref="ValidationFailedException">Carries <see cref="Failures"/>.</exception>
    public void ThrowIfFailed()
    {
        if (!Succeeded)
        {
            throw new ValidationFailedException(Failures);
        }
    }
}
