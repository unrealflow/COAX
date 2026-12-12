namespace Coax.Desktop.Services.Ui;

/// <summary>
/// Rolling revision store: each captured snapshot advances <see cref="Rev"/> once.
/// The ring keeps the last 50 snapshots so <c>ui.tree { since }</c> can diff from a
/// caller-held cursor. An evicted cursor returns a stale signal instead of a wrong diff.
/// </summary>
internal sealed class UiRevisionStore
{
    private const int Capacity = 50;

    private readonly object _gate = new();
    private readonly LinkedList<(long Rev, UiSnapshot Snapshot)> _ring = new();
    private long _rev;

    public long Rev
    {
        get { lock (_gate) return _rev; }
    }

    public long Record(UiSnapshot snapshot)
    {
        lock (_gate)
        {
            var rev = ++_rev;
            _ring.AddLast((rev, snapshot));
            while (_ring.Count > Capacity) _ring.RemoveFirst();
            return rev;
        }
    }

    /// <summary>Look up the snapshot a caller saw at <paramref name="rev"/>.</summary>
    public UiSnapshot? Find(long rev)
    {
        lock (_gate)
        {
            foreach (var item in _ring)
                if (item.Rev == rev) return item.Snapshot;
        }

        return null;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _ring.Clear();
            _rev = 0;
        }
    }
}
