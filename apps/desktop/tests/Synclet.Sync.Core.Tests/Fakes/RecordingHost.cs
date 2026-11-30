using Synclet.Sync.Core.Hosting;

namespace Synclet.Sync.Core.Tests.Fakes;

/// <summary>An <see cref="ISyncHost"/> that records every notification.</summary>
public sealed class RecordingHost : ISyncHost
{
    private readonly object _gate = new();

    public List<IReadOnlyList<SpaceView>> SpaceEvents { get; } = [];
    public List<IReadOnlyList<ItemChange>> ChangeEvents { get; } = [];

    /// <summary>Runs inside <see cref="OnRemoteChanged"/> after recording (e.g. to call back into the mirror).</summary>
    public Action<IReadOnlyList<ItemChange>>? OnChanges { get; set; }

    /// <summary>Raised after every recorded notification (a waiting test re-checks its condition).</summary>
    public event Action? Notified;

    /// <summary>All reported item changes, flattened.</summary>
    public List<ItemChange> Changes
    {
        get { lock (_gate) return ChangeEvents.SelectMany(e => e).ToList(); }
    }

    public void OnSpacesChanged(IReadOnlyList<SpaceView> spaces)
    {
        lock (_gate) SpaceEvents.Add(spaces);
        Notified?.Invoke();
    }

    public void OnRemoteChanged(IReadOnlyList<ItemChange> changes)
    {
        if (changes.Count == 0) throw new InvalidOperationException("OnRemoteChanged with an empty list");
        lock (_gate) ChangeEvents.Add(changes);
        Notified?.Invoke();
        OnChanges?.Invoke(changes);
    }

    public void Clear()
    {
        lock (_gate)
        {
            SpaceEvents.Clear();
            ChangeEvents.Clear();
        }
    }
}
