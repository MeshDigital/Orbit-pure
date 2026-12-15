using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SLSKDONET.Services;

/// <summary>
/// One outgoing search at a time, first come first served, except that a search the user is watching
/// goes ahead of queued automatic ones. Each turn can take 10 s or more, so without this a typed search
/// would wait behind every queued track.
/// </summary>
public sealed class SearchSlot
{
    private readonly object _gate = new();
    private readonly LinkedList<TaskCompletionSource> _waiting = new();
    private LinkedListNode<TaskCompletionSource>? _lastInteractive;
    private bool _taken;

    /// <summary>Waits for the slot. Call <see cref="Release"/> exactly once after this completes.</summary>
    public async Task WaitAsync(bool interactive, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LinkedListNode<TaskCompletionSource> node;
        lock (_gate)
        {
            if (!_taken)
            {
                _taken = true;
                return;
            }

            node = new(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (!interactive) _waiting.AddLast(node);
            else
            {
                if (_lastInteractive == null) _waiting.AddFirst(node);
                else _waiting.AddAfter(_lastInteractive, node);
                _lastInteractive = node;
            }
        }

        var registration = ct.Register(() =>
        {
            lock (_gate)
            {
                if (node.List == null) return; // already handed the slot
                Remove(node);
            }
            node.Value.TrySetCanceled(ct);
        });
        // Taking the slot must not depend on the caller's thread being free: until it is, the slot
        // would be taken by a search that isn't running.
        await using (registration.ConfigureAwait(false))
            await node.Value.Task.ConfigureAwait(false);
    }

    public void Release()
    {
        TaskCompletionSource next;
        lock (_gate)
        {
            if (_waiting.First is not { } first)
            {
                _taken = false;
                return;
            }
            Remove(first);
            next = first.Value;
        }
        next.TrySetResult();
    }

    private void Remove(LinkedListNode<TaskCompletionSource> node)
    {
        // Interactive searches are all at the front, so the one before the last is interactive too.
        if (node == _lastInteractive) _lastInteractive = node.Previous;
        _waiting.Remove(node);
    }
}
