// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

namespace FlintLauncher.Core.Validation;

/// <summary>Carries the failures of a failed run; thrown by
/// <see cref="ValidationOutcome.ThrowIfFailed"/>. The message repeats the member paths and
/// rule messages, the <see cref="Failures"/> list is the structured face of the same run.</summary>
public sealed class ValidationFailedException(IReadOnlyList<ValidationFailure> failures)
    : Exception(BuildMessage(failures))
{
    /// <summary>The rule failures of the run.</summary>
    public IReadOnlyList<ValidationFailure> Failures { get; } = failures;

    private static string BuildMessage(IReadOnlyList<ValidationFailure> failures) =>
        failures.Count == 0
            ? "One or more validation errors occurred."
            : $"One or more validation errors occurred: {string.Join("; ",
                failures.Select(static f => $"{f.Member}: {f.Message}"))}";
}
