using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Synclet.Sync.Windows;

/// <summary>
/// Downloads files in the background (<c>CfHydratePlaceholder</c>, which Windows serves through the provider's own
/// FETCH_DATA): pinned files that are new or got a new version. Never runs inside a Cloud Files callback or under the
/// engine lock. A path queued twice before it ran is hydrated once; a path that is gone, not a file or already
/// hydrated is skipped.
/// </summary>
internal sealed class HydrationQueue : IAsyncDisposable
{
    private readonly CloudFilesPlaceholders _ph;
    private readonly WindowsFileSystem _fs;
    private readonly ISyncLog _log;
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.Ordinal);
    private readonly Task[] _workers;

    public HydrationQueue(WindowsFileSystem fs, CloudFilesPlaceholders ph, ISyncLog log, int workers = 2)
    {
        _fs = fs;
        _ph = ph;
        _log = log;
        _workers = Enumerable.Range(0, workers).Select(_ => Task.Run(WorkAsync)).ToArray();
    }

    /// <summary>A path finished (hydrated, skipped or failed); for tests.</summary>
    internal event Action<string>? Done;

    public void Enqueue(string relPath)
    {
        if (_pending.TryAdd(relPath, 0) && !_queue.Writer.TryWrite(relPath)) _pending.TryRemove(relPath, out _);
    }

    /// <summary>Accepts no more paths; queued ones are dropped once the workers see the completion.</summary>
    public void Complete()
    {
        _stopping = true;
        _queue.Writer.TryComplete();
    }

    private volatile bool _stopping;

    private async Task WorkAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (_queue.Reader.TryRead(out var path))
            {
                _pending.TryRemove(path, out _);
                try
                {
                    if (_stopping) continue;
                    if (!File.Exists(_fs.ToFullPath(path)) || !_ph.IsDehydrated(path)) continue;
                    _ph.Hydrate(path);
                    _log.Info($"Downloaded: {path}");
                }
                catch (Exception ex)
                {
                    _log.Warn($"Downloading {path} failed.", ex);
                }
                finally
                {
                    try
                    {
                        Done?.Invoke(path);
                    }
                    catch (Exception ex)
                    {
                        _log.Warn("Hydration Done handler failed.", ex);
                    }
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Complete();
        await Task.WhenAll(_workers).ConfigureAwait(false);
    }
}
