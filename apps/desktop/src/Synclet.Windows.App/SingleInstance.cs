using System.Security.Principal;

namespace Synclet.Windows.App;

/// <summary>
/// One app per Windows user: the mutex <c>Local\Synclet-&lt;SID&gt;</c>. A second start signals the named event
/// <c>&lt;mutex&gt;-activate</c> and exits; the first raises <see cref="Activated"/> (it shows its window).
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly RegisteredWaitHandle _wait;
    private bool _disposed;

    private SingleInstance(Mutex mutex, EventWaitHandle activate)
    {
        _mutex = mutex;
        _activate = activate;
        _wait = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => OnActivate(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>The second start asked for the window (raised on a thread pool thread).</summary>
    public event Action? Activated;

    /// <summary><c>Local\Synclet-&lt;SID&gt;</c> of the current user.</summary>
    public static string DefaultName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $@"Local\Synclet-{identity.User?.Value ?? Environment.UserName}";
    }

    private static string EventName(string name) => name + "-activate";

    /// <summary>The instance when this process is the first; null when another one runs.</summary>
    public static SingleInstance? TryAcquire(string name)
    {
        var mutex = new Mutex(initiallyOwned: true, name, out var first);
        if (!first)
        {
            mutex.Dispose();
            return null;
        }
        try
        {
            return new SingleInstance(mutex, new EventWaitHandle(false, EventResetMode.AutoReset, EventName(name)));
        }
        catch
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Asks the running instance to show its window. Retries briefly: the first may still be creating its event.
    /// False when no instance answered.
    /// </summary>
    public static bool SignalExisting(string name, TimeSpan? wait = null)
    {
        var until = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            if (EventWaitHandle.TryOpenExisting(EventName(name), out var handle))
            {
                using (handle) handle.Set();
                return true;
            }
            if (DateTime.UtcNow > until) return false;
            Thread.Sleep(100);
        }
    }

    private void OnActivate()
    {
        try
        {
            Activated?.Invoke();
        }
        catch
        {
            // A failing handler must not end the wait.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wait.Unregister(null);
        _activate.Dispose();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Released on another thread than the one that acquired it: closing the handle frees it as well.
        }
        _mutex.Dispose();
    }
}
