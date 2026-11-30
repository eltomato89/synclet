namespace Synclet.Windows.App;

/// <summary>
/// Work for the UI that may arrive before the UI exists (an activation from a second start, a notice while the
/// accounts are read): it is held until <see cref="Open"/> and then handed to the UI dispatcher in order.
/// </summary>
internal sealed class UiQueue(Action<Action> post)
{
    private readonly Lock _lock = new();
    private List<Action>? _pending = [];

    public void Run(Action action)
    {
        lock (_lock)
        {
            if (_pending is not null)
            {
                _pending.Add(action);
                return;
            }
        }
        post(action);
    }

    /// <summary>The UI is there: runs what waited and passes everything later straight on.</summary>
    public void Open()
    {
        List<Action> pending;
        lock (_lock)
        {
            pending = _pending ?? [];
            _pending = null;
        }
        foreach (var action in pending) post(action);
    }
}
