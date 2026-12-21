namespace OpenScanner.AIServer.Services;

/// <summary>
/// A one-at-a-time lock whose waiters are served urgent first, then in arrival order. The
/// local model runs one call at a time. A transcript correction takes under a second, and a
/// transcript isn't returned until it is corrected, so corrections go ahead of analysis jobs
/// that can take half a minute.
/// </summary>
public sealed class PriorityGate
{
    private readonly object sync = new();
    private readonly LinkedList<TaskCompletionSource> urgent = new(), normal = new();
    private bool held;

    /// <summary>True when nothing holds the gate.</summary>
    public bool Idle { get { lock (sync) return !held; } }

    /// <summary>Waits for the gate. Call <see cref="Release"/> once it is held.</summary>
    public async Task WaitAsync(bool isUrgent, CancellationToken cancellationToken)
    {
        TaskCompletionSource waiter;
        LinkedListNode<TaskCompletionSource> node;
        lock (sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!held) { held = true; return; }
            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            node = (isUrgent ? urgent : normal).AddLast(waiter);
        }
        using (cancellationToken.Register(() =>
        {
            lock (sync)
            {
                // Still waiting: leave the line. Already handed the gate: keep it; the
                // caller sees the success and releases it as usual.
                if (node.List is null) return;
                node.List.Remove(node);
            }
            waiter.TrySetCanceled(cancellationToken);
        }))
        {
            await waiter.Task;
        }
    }

    /// <summary>Hands the gate to the next waiter, urgent first, or frees it.</summary>
    public void Release()
    {
        lock (sync)
        {
            var next = urgent.First ?? normal.First;
            if (next is null) { held = false; return; }
            next.List!.Remove(next);
            next.Value.TrySetResult();
        }
    }
}
