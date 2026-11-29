namespace Synclet.Sync.Core.Engine;

/// <summary>
/// Per-key debounce: <see cref="Touch"/> (re)arms a key, which fires once no touch came for <c>quiet</c>, but at
/// the latest <c>max</c> after its first touch (a file that is written continuously still gets uploaded). After
/// firing, the next touch starts over. <c>fire</c> runs on a timer thread (or in <see cref="Touch"/> when a key is
/// touched at its max deadline), outside the internal lock. An exception of <c>fire</c> goes to <c>onError</c>
/// (an unhandled exception in a timer callback would end the process).
/// </summary>
public sealed class Debouncer<TKey> : IDisposable where TKey : notnull
{
    private sealed class Entry
    {
        public required DateTimeOffset First;
        public required DateTimeOffset Due;
        public ITimer? Timer;
    }

    private readonly TimeSpan _quiet;
    private readonly TimeSpan _max;
    private readonly TimeProvider _time;
    private readonly Action<TKey> _fire;
    private readonly Action<Exception>? _onError;
    private readonly Dictionary<TKey, Entry> _entries;
    private readonly object _gate = new();
    private bool _disposed;

    public Debouncer(TimeSpan quiet, TimeSpan max, TimeProvider time, Action<TKey> fire, Action<Exception>? onError = null,
        IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, quiet);
        _quiet = quiet;
        _max = max;
        _time = time;
        _fire = fire;
        _onError = onError;
        _entries = new Dictionary<TKey, Entry>(comparer);
    }

    /// <summary>Keys touched but not fired yet.</summary>
    public int Pending
    {
        get { lock (_gate) return _entries.Count; }
    }

    public void Touch(TKey key)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var now = _time.GetUtcNow();
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new Entry { First = now, Due = now + _quiet };
                _entries[key] = entry;
                // Created under the lock: a callback for this entry blocks until the timer field is set.
                entry.Timer = _time.CreateTimer(_ => OnTimer(key, entry), null, _quiet, Timeout.InfiniteTimeSpan);
                return;
            }
            var limit = entry.First + _max;
            entry.Due = now + _quiet < limit ? now + _quiet : limit;
            if (entry.Due > now)
            {
                entry.Timer!.Change(entry.Due - now, Timeout.InfiniteTimeSpan);
                return;
            }
            // Touched at (or after) the max deadline: fire now, outside the lock.
            _entries.Remove(key);
            entry.Timer!.Dispose();
        }
        Fire(key);
    }

    private void OnTimer(TKey key, Entry entry)
    {
        lock (_gate)
        {
            // A callback that raced with a re-arm or a newer entry of the same key does nothing.
            if (_disposed || !_entries.TryGetValue(key, out var current) || current != entry) return;
            var early = entry.Due - _time.GetUtcNow();
            if (early > TimeSpan.Zero)
            {
                // Raced with a Touch that moved the deadline, or the clock ticked differently: wait for the rest.
                entry.Timer!.Change(early, Timeout.InfiniteTimeSpan);
                return;
            }
            _entries.Remove(key);
            entry.Timer!.Dispose();
        }
        Fire(key);
    }

    private void Fire(TKey key)
    {
        try
        {
            _fire(key);
        }
        catch (Exception e)
        {
            try { _onError?.Invoke(e); } catch { /* nothing left to report to */ }
        }
    }

    /// <summary>Drops every pending key without firing.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var e in _entries.Values) e.Timer?.Dispose();
            _entries.Clear();
        }
    }
}
