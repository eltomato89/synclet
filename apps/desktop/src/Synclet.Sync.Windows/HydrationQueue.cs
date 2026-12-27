using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Synclet.Sync.Windows;

/// <summary>
/// Downloads files in the background (<c>CfHydratePlaceholder</c>, which Windows serves through the provider's own
/// FETCH_DATA): pinned files that are new or got a new version. Never runs inside a Cloud Files callback or under the
/// engine lock. A path queued twice before it ran is hydrated once; a folder or an already hydrated file is skipped.
/// A path that does not exist yet (its listing is still being answered) and a failed download are tried again after
/// <see cref="RetryDelay"/> (doubling), <see cref="Attempts"/> times in all; then <see cref="Failed"/> is raised (the host asks for it again later, see
/// <see cref="Synclet.Sync.Placeholders.DownloadRetries"/>).
/// </summary>
internal sealed class HydrationQueue : IAsyncDisposable
{
    public const int Attempts = 3;
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly CloudFilesPlaceholders _ph;
    private readonly WindowsFileSystem _fs;
    private readonly ISyncLog _log;
    private readonly Channel<(string Path, int Attempt)> _queue = Channel.CreateUnbounded<(string, int)>();
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _workers;
    private volatile bool _stopping;

    public HydrationQueue(WindowsFileSystem fs, CloudFilesPlaceholders ph, ISyncLog log, int workers = 2)
    {
        _fs = fs;
        _ph = ph;
        _log = log;
        _workers = Enumerable.Range(0, workers).Select(_ => Task.Run(WorkAsync)).ToArray();
    }

    /// <summary>A path finished (hydrated, skipped or given up); for tests.</summary>
    internal event Action<string>? Done;

    /// <summary>The content of a path is on this device (downloaded now or before).</summary>
    public event Action<string>? Succeeded;

    /// <summary>A download was given up after <see cref="Attempts"/> tries: (path, last error, or null when the file never appeared).</summary>
    public event Action<string, Exception?>? Failed;

    public void Enqueue(string relPath) => Enqueue(relPath, 1);

    private void Enqueue(string relPath, int attempt)
    {
        if (_stopping) return;
        if (_pending.TryAdd(relPath, 0) && !_queue.Writer.TryWrite((relPath, attempt))) _pending.TryRemove(relPath, out _);
    }

    /// <summary>Accepts no more paths; queued ones and pending retries are dropped.</summary>
    public void Complete()
    {
        _stopping = true;
        _queue.Writer.TryComplete();
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task WorkAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (_queue.Reader.TryRead(out var work))
            {
                _pending.TryRemove(work.Path, out _);
                if (_stopping) continue;
                Exception? error = null;
                var retry = false;
                try
                {
                    var full = _fs.ToFullPath(work.Path);
                    if (!Directory.Exists(full))
                    {
                        if (!File.Exists(full)) retry = true;
                        else if (_ph.IsDehydrated(work.Path))
                        {
                            _ph.Hydrate(work.Path);
                            _log.Info($"Downloaded: {work.Path}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    error = ex;
                    retry = true;
                    _log.Warn($"Downloading {work.Path} failed (attempt {work.Attempt}).", ex);
                }
                if (retry && work.Attempt < Attempts && !_stopping)
                {
                    Retry(work.Path, work.Attempt + 1);
                    continue;
                }
                if (retry && !_stopping) Raise(() => Failed?.Invoke(work.Path, error));
                if (!retry) Raise(() => Succeeded?.Invoke(work.Path));
                Raise(() => Done?.Invoke(work.Path));
            }
        }
    }

    private void Retry(string path, int attempt)
    {
        var delay = RetryDelay * (1 << (attempt - 2));
        _ = Task.Delay(delay, _stop.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) Enqueue(path, attempt);
        }, TaskScheduler.Default);
    }

    private void Raise(Action handler)
    {
        try
        {
            handler();
        }
        catch (Exception ex)
        {
            _log.Warn("Hydration event handler failed.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Complete();
        await Task.WhenAll(_workers).ConfigureAwait(false);
    }
}
