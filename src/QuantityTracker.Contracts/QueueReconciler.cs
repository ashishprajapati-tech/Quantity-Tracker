namespace QuantityTracker.Contracts;

public enum ReconcileOutcome
{
    /// <summary>The item was new and is now in the pending view.</summary>
    Added,
    /// <summary>Already known (duplicate delivery) or already processed: nothing changed.</summary>
    Ignored,
    /// <summary>Applied, but one or more earlier sequence numbers have not been seen: fetch changes after <see cref="QueueReconciler.LastSequence"/>.</summary>
    GapDetected,
    /// <summary>No snapshot loaded yet: load one first.</summary>
    NeedsSnapshot,
}

/// <summary>
/// Client-side view of the FCFS queue that only ever trusts the server's sequence numbers.
/// <list type="bullet">
/// <item>Pending items are kept sorted by sequence, never by arrival order of notifications.</item>
/// <item>Duplicate notifications are ignored; a "processed" notice that overtakes its "committed" notice is remembered so the
/// late "committed" one cannot resurrect the item.</item>
/// <item><see cref="LastSequence"/> is the contiguous high-water mark: every sequence ≤ it has been accounted for. A notification
/// beyond LastSequence + 1 reveals a gap, and the caller reconciles against the database (GET changes after LastSequence).</item>
/// </list>
/// Not thread-safe: use from one thread (the UI thread).
/// </summary>
public sealed class QueueReconciler
{
    private readonly SortedList<long, QueueItemDto> _pending = new();
    /// <summary>Sequences seen beyond a gap (not yet contiguous).</summary>
    private readonly SortedSet<long> _ahead = new();
    /// <summary>Processed sequences not yet seen as committed (out-of-order delivery).</summary>
    private readonly HashSet<long> _processedEarly = new();

    public bool IsInitialized { get; private set; }
    public long LastSequence { get; private set; }
    public bool HasGap => _ahead.Count > 0;
    public IReadOnlyList<QueueItemDto> Pending => new System.Collections.ObjectModel.ReadOnlyCollection<QueueItemDto>(_pending.Values);
    public int Count => _pending.Count;
    public long PendingQuantity => _pending.Values.Sum(i => (long)i.Quantity);

    /// <summary>Replaces everything with an authoritative snapshot (initial load, reconnect).</summary>
    public void LoadSnapshot(QueueSnapshotDto snapshot)
    {
        _pending.Clear();
        _ahead.Clear();
        _processedEarly.Clear();
        foreach (var item in snapshot.Items)
            if (IsPending(item)) _pending[item.Sequence] = item;
        LastSequence = snapshot.LastSequence;
        IsInitialized = true;
    }

    /// <summary>A "committed" notification. Returns where the item was inserted (or -1).</summary>
    public (ReconcileOutcome Outcome, int Index) ApplyCommitted(QueueItemDto item)
    {
        if (!IsInitialized) return (ReconcileOutcome.NeedsSnapshot, -1);
        if (item.Sequence <= LastSequence || _ahead.Contains(item.Sequence))
        {
            // Already accounted for. It may still be a pending item the view lacks only if it was never inserted, which
            // cannot happen for sequences ≤ LastSequence (they came from a snapshot/changes or were applied here).
            return (ReconcileOutcome.Ignored, -1);
        }

        var index = -1;
        if (_processedEarly.Remove(item.Sequence) || !IsPending(item))
        {
            // processed before we saw it committed: account for the number but do not show it
        }
        else
        {
            _pending[item.Sequence] = item;
            index = _pending.IndexOfKey(item.Sequence);
        }

        if (item.Sequence == LastSequence + 1)
        {
            LastSequence = item.Sequence;
            while (_ahead.Remove(LastSequence + 1)) LastSequence++;
            return (_ahead.Count > 0 ? ReconcileOutcome.GapDetected : index >= 0 ? ReconcileOutcome.Added : ReconcileOutcome.Ignored, index);
        }

        _ahead.Add(item.Sequence);
        return (ReconcileOutcome.GapDetected, index);
    }

    /// <summary>A "processed" (Done) notification. Returns the index the item was removed from (or -1).</summary>
    public int ApplyProcessed(long sequence)
    {
        var index = _pending.IndexOfKey(sequence);
        if (index >= 0)
        {
            _pending.RemoveAt(index);
            return index;
        }
        if (sequence > LastSequence && !_ahead.Contains(sequence)) _processedEarly.Add(sequence);
        return -1;
    }

    /// <summary>
    /// Applies an authoritative "changes after X" result: every submission with sequence in (X, changes.LastSequence], any status.
    /// Afterwards the view is contiguous up to changes.LastSequence.
    /// </summary>
    public void ApplyChanges(QueueSnapshotDto changes)
    {
        if (!IsInitialized)
        {
            LoadSnapshot(changes);
            return;
        }
        foreach (var item in changes.Items)
        {
            if (IsPending(item))
            {
                if (!_processedEarly.Remove(item.Sequence)) _pending[item.Sequence] = item;
            }
            else
            {
                _pending.Remove(item.Sequence);
                _processedEarly.Remove(item.Sequence);
            }
        }
        if (changes.LastSequence > LastSequence) LastSequence = changes.LastSequence;
        _ahead.RemoveWhere(s => s <= LastSequence);
        while (_ahead.Remove(LastSequence + 1)) LastSequence++;
    }

    public bool Contains(long sequence) => _pending.ContainsKey(sequence);

    private static bool IsPending(QueueItemDto item) => string.Equals(item.Status, "Pending", StringComparison.OrdinalIgnoreCase);
}
