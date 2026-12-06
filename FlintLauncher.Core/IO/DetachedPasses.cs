// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

namespace FlintLauncher.Core.IO;

/// <summary>The passes a synchronous callback started detached: counted, so that a caller
/// who can wait waits for them.</summary>
internal sealed class DetachedPasses
{
    private readonly object _gate = new();
    private TaskCompletionSource _idle = NewIdle();
    private int _running;

    /// <summary>Completes once no pass that already started is still running.</summary>
    public Task IdleAsync()
    {
        lock (_gate)
        {
            return _running == 0 ? Task.CompletedTask : _idle.Task;
        }
    }

    /// <summary>Runs <paramref name="pass"/> detached; a failure goes to
    /// <paramref name="failed"/> and to nobody else.</summary>
    public void Run(Func<Task> pass, Action<Exception>? failed = null)
    {
        lock (_gate)
        {
            if (_running == 0)
            {
                _idle = NewIdle();
            }

            _running++;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await pass();
            }
            catch (Exception e)
            {
                failed?.Invoke(e);
            }
            finally
            {
                lock (_gate)
                {
                    if (--_running == 0)
                    {
                        _idle.TrySetResult();
                    }
                }
            }
        });
    }

    private static TaskCompletionSource NewIdle() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
