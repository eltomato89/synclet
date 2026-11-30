using Synclet.Sync.Placeholders;

namespace Synclet.Sync.Windows;

/// <summary>
/// Watches the sync root (<see cref="FileSystemWatcher"/>, i.e. ReadDirectoryChangesW) and turns its events into
/// <see cref="LocalChange"/>s for the local change processor. Attribute changes (the same <c>Changed</c> event) also go
/// to the pin bridge, which reads the pin state. A buffer overflow loses events: then the whole tree is scanned.
/// Events of the sync's own operations arrive here too; the processor drops them as echoes.
/// </summary>
public sealed class LocalWatcher : IDisposable
{
    /// <summary>ReadDirectoryChangesW buffer (64 KB is the most a network share accepts; plenty for a local disk).</summary>
    public const int BufferSize = 64 * 1024;

    private readonly WindowsFileSystem _fs;
    private readonly Action<LocalChange> _changed;
    private readonly Action<string> _attributesChanged;
    private readonly Action _rescan;
    private readonly ISyncLog _log;
    private FileSystemWatcher? _watcher;

    /// <param name="changed">Receives each change (on a watcher thread).</param>
    /// <param name="attributesChanged">Receives the path of every <c>Changed</c> event (pin state may have changed).</param>
    /// <param name="rescan">Called when events were lost.</param>
    public LocalWatcher(WindowsFileSystem fs, Action<LocalChange> changed, Action<string> attributesChanged, Action rescan, ISyncLog log)
    {
        _fs = fs;
        _changed = changed;
        _attributesChanged = attributesChanged;
        _rescan = rescan;
        _log = log;
    }

    public void Start()
    {
        if (_watcher is not null) return;
        var watcher = new FileSystemWatcher(_fs.RootPath)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = BufferSize,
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
            _log.Warn("File watcher lost events; scanning the sync folder.", e.GetException());
            _rescan();
        });
        watcher.EnableRaisingEvents = true;
        _watcher = watcher;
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
        if (_watcher is null) return;
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _watcher = null;
    }
}
