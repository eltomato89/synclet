using Avalonia.Threading;

namespace Synclet.Desktop.UI.Services;

/// <summary>Runs view model updates on the UI thread (immediately in tests).</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

/// <summary>Runs the action at once on the calling thread (tests, and code already on the UI thread).</summary>
public sealed class ImmediateDispatcher : IUiDispatcher
{
    public static readonly ImmediateDispatcher Instance = new();

    public void Post(Action action) => action();
}

/// <summary>Avalonia's UI thread.</summary>
public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public static readonly AvaloniaUiDispatcher Instance = new();

    public void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}
