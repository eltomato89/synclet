using Synclet.Sync.Placeholders;

namespace Synclet.Sync.Windows;

/// <summary>
/// Watches the sync root (<see cref="FileSystemWatcher"/>, i.e. ReadDirectoryChangesW) and turns its events into
/// <see cref="LocalChange"/>s for the local change processor. Attribute changes (the same <c>Changed</c> event) also go
/// to the pin bridge, which reads the pin state. A buffer overflow loses events: then the whole tree is scanned. After any
/// other error Windows reports nothing more: the watcher is created again (tried after <see cref="RetryDelay"/>, doubling
/// up to <see cref="MaxRetryDelay"/>), then the tree is scanned.
/// Events of the sync's own operations arrive here too; the processor drops them as echoes.
/// </summary>
public sealed class LocalWatcher : IDisposable
{
    /// <summary>ReadDirectoryChangesW buffer (64 KB is the most a network share accepts; plenty for a local disk).</summary>
    public const int BufferSize = 64 * 1024;

    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);

    private readonly int _bufferSize;
    private readonly WindowsFileSystem _fs;
    private readonly Action<LocalChange> _changed;
    private readonly Action<string> _attributesChanged;
    private readonly Action _rescan;
    private readonly ISyncLog _log;
    private readonly object _lock = new();
    private FileSystemWatcher? _watcher;
    private bool _disposed;

    /// <param name="changed">Receives each change (on a watcher thread).</param>
    /// <param name="attributesChanged">Receives the path of every <c>Changed</c> event (pin state may have changed).</param>
    /// <param name="rescan">Called when events were lost.</param>
    public LocalWatcher(WindowsFileSystem fs, Action<LocalChange> changed, Action<string> attributesChanged, Action rescan, ISyncLog log,
        int bufferSize = BufferSize)
    {
        _bufferSize = bufferSize;
        _fs = fs;
        _changed = changed;
        _attributesChanged = attributesChanged;
        _rescan = rescan;
        _log = log;
    }

    public void Start()
    {
        lock (_lock)
            if (_watcher is null && !_disposed) _watcher = Create();
    }

    private FileSystemWatcher Create()
    {
        var watcher = new FileSystemWatcher(_fs.RootPath)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = _bufferSize,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                | NotifyFilters.Size | NotifyFilters.Attributes | NotifyFilters.CreationTime,
        };
        watcher.Created += (_, e) => Guard(() => Emit(LocalChangeKind.Created, e.FullPath));
        watcher.Deleted += (_, e) => Guard(() => Emit(LocalChangeKind.Deleted, e.FullPath));
        watcher.Changed += (_, e) => Guard(() =>
        {
            if (_fs.ToRelPath(e.FullPath) is not { Length: > 0 } rel) return;
            _changed(new LocalChange(LocalChangeKind.Changed, rel));
            _attributesChanged(rel);
        });
        watcher.Renamed += (_, e) => Guard(() =>
        {
            var from = _fs.ToRelPath(e.OldFullPath);
            var to = _fs.ToRelPath(e.FullPath);
            if (to is { Length: > 0 } && from is { Length: > 0 }) _changed(new LocalChange(LocalChangeKind.Renamed, to, from));
            else if (to is { Length: > 0 }) _changed(new LocalChange(LocalChangeKind.Created, to));
            else if (from is { Length: > 0 }) _changed(new LocalChange(LocalChangeKind.Deleted, from));
        });
        watcher.Error += (_, e) => Guard(() =>
        {
            if (e.GetException() is InternalBufferOverflowException overflow)
            {
                _log.Warn("File watcher lost events; scanning the sync folder.", overflow);
                _rescan();
                return;
            }
            _log.Warn("The file watcher stopped; it is started again.", e.GetException());
            _ = Task.Run(() => RecreateAsync(watcher));
        });
        try
        {
            watcher.EnableRaisingEvents = true;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
        return watcher;
    }

    /// <summary>Replaces the <paramref name="failed"/> watcher; the scan follows, so nothing between the two is missed.</summary>
    private async Task RecreateAsync(FileSystemWatcher failed)
    {
        lock (_lock)
        {
            if (_disposed || _watcher != failed) return; // replaced already (one failure can raise several errors)
            failed.Dispose();
            _watcher = null;
        }
        for (var delay = RetryDelay; ; delay = delay * 2 < MaxRetryDelay ? delay * 2 : MaxRetryDelay)
        {
            try
            {
                lock (_lock)
                {
                    if (_disposed) return;
                    _watcher = Create();
                }
                break;
            }
            catch (Exception ex)
            {
                _log.Warn($"Starting the file watcher failed; tried again in {delay.TotalSeconds:0} s.", ex);
            }
            await Task.Delay(delay).ConfigureAwait(false);
        }
        _log.Info("The file watcher runs again; scanning the sync folder.");
        Guard(_rescan);
    }

    private void Emit(LocalChangeKind kind, string fullPath)
    {
        if (_fs.ToRelPath(fullPath) is { Length: > 0 } rel) _changed(new LocalChange(kind, rel));
    }

    private void Guard(Action work)
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            _log.Error("Handling a file watcher event failed.", ex);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            if (_watcher is null) return;
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }
}
