using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Synclet.Windows.App;

/// <summary>
/// One app per Windows user: the mutex <c>Local\Synclet-&lt;SID&gt;</c>. A second start signals the named event
/// <c>&lt;mutex&gt;-activate</c> and exits; the first raises <see cref="Activated"/> (it shows its window). While the first
/// shuts down it no longer listens (<see cref="StopListening"/>): a start in that time waits for the mutex
/// (<see cref="WaitAcquire"/>) and becomes the next first instance, so a restart is never lost.
/// </summary>
internal sealed partial class SingleInstance : IDisposable
{
    /// <summary>How long a start waits for an instance that is shutting down (it stops its hosts, at most ~60 s).</summary>
    public static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(70);

    private const int AsfwAny = -1;

    private readonly Mutex _mutex;
    private readonly Lock _lock = new();
    private EventWaitHandle? _activate;
    private RegisteredWaitHandle? _wait;
    private bool _disposed;

    private SingleInstance(Mutex mutex, string name)
    {
        _mutex = mutex;
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(name));
        _wait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) => OnActivate(), null, Timeout.Infinite, executeOnlyOnce: false);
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
    public static SingleInstance? TryAcquire(string name) => Acquire(name, TimeSpan.Zero);

    /// <summary>Waits up to <paramref name="wait"/> for a running instance to end, then becomes the first; null on timeout.</summary>
    public static SingleInstance? WaitAcquire(string name, TimeSpan wait) => Acquire(name, wait);

    private static SingleInstance? Acquire(string name, TimeSpan wait)
    {
        var mutex = new Mutex(initiallyOwned: false, name);
        bool owned;
        try
        {
            owned = mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            owned = true; // the previous instance ended without releasing it
        }
        if (!owned)
        {
            mutex.Dispose();
            return null;
        }
        try
        {
            return new SingleInstance(mutex, name);
        }
        catch
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Asks the running instance to show its window; it may bring itself to the front (AllowSetForegroundWindow).
    /// Retries for <paramref name="wait"/>: the first may still be creating its event. False when no instance
    /// answered (none, or it is shutting down).
    /// </summary>
    public static bool SignalExisting(string name, TimeSpan? wait = null)
    {
        var until = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            if (EventWaitHandle.TryOpenExisting(EventName(name), out var handle))
            {
                using (handle)
                {
                    AllowSetForegroundWindow(AsfwAny);
                    handle.Set();
                }
                return true;
            }
            if (DateTime.UtcNow > until) return false;
            Thread.Sleep(100);
        }
    }

    /// <summary>Shutting down: a new start no longer gets an answer and waits for the mutex instead.</summary>
    public void StopListening()
    {
        lock (_lock)
        {
            _wait?.Unregister(null);
            _wait = null;
            _activate?.Dispose();
            _activate = null;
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
        StopListening();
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

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
