using System.Collections.Concurrent;
using System.Threading.Channels;
using Synclet.Sync.Core.State;
using Synclet.Sync.Placeholders;
using static Vanara.PInvoke.CldApi;

namespace Synclet.Sync.Windows;

/// <summary>The pin side of the account runtime (<c>SyncAccountRuntime</c>; fakes in tests).</summary>
internal interface IPinTarget
{
    Task PinAsync(string itemId, CancellationToken ct = default);
    void Unpin(string itemId);
    bool IsPinned(string itemId);
    ItemRecord? GetItem(string id);
    IReadOnlyList<ItemRecord> GetChildren(string folderId);
}

/// <summary>
/// Keeps Explorer's pin state and the core's pins (<c>SyncAccountRuntime.PinAsync</c>/<c>Unpin</c>) together:
/// <list type="bullet">
/// <item>"Always keep on this device" (<c>CF_PIN_STATE_PINNED</c>, seen as an attribute change by the watcher) →
/// <c>PinAsync</c>; the runtime then announces the files (ContentNeeded) and they are downloaded. A dehydrated pinned
/// file is queued for download right away.</item>
/// <item>"Free up space" (<c>CF_PIN_STATE_UNPINNED</c>) → <c>Unpin</c>, the clean (in-sync) files of the item are
/// dehydrated, and the pin state goes back to unspecified, so opening the file later downloads it normally instead of
/// freeing it again. A modified file that is not uploaded yet keeps its content. Dehydration happens under an exclusive
/// handle with VERIFY_IN_SYNC: a file open in a program or written meanwhile is left alone.</item>
/// <item>"Free up space" on an item inside a pinned folder: the core's pins cannot exclude a part of a pinned subtree
/// (<c>PinManager</c> has no exclusions), so the ancestor pin is <b>demoted</b>: the pinned ancestor (and every pin on
/// the way down) is unpinned and each sibling along the path is pinned explicitly instead. Everything else stays
/// pinned, the freed item is no longer pinned in the core (no re-download), and in Explorer the folders on the path go
/// back to unspecified while the siblings stay pinned. Siblings are pinned before the ancestors are unpinned. Limit:
/// items added later directly to a demoted folder are not kept on the device.</item>
/// <item>Pins from the app (<see cref="PinAsync"/>, <see cref="Unpin"/>) set the pin state with <c>CfSetPinState</c>;
/// the resulting attribute changes are no-ops here.</item>
/// </list>
/// Decisions are made from the current state (attribute, core pin, hydration), never from the event alone, so
/// repeated or echoed events do nothing. Paths are processed one at a time on a background task.
/// </summary>
public sealed class PinStateBridge : IAsyncDisposable
{
    private readonly IPinTarget _target;
    private readonly LocalState _state;
    private readonly CloudFilesPlaceholders _ph;
    private readonly HydrationQueue _hydrator;
    private readonly ISyncLog _log;
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;

    internal PinStateBridge(IPinTarget target, LocalState state, CloudFilesPlaceholders ph, HydrationQueue hydrator, ISyncLog log)
    {
        _target = target;
        _state = state;
        _ph = ph;
        _hydrator = hydrator;
        _log = log;
        _worker = Task.Run(WorkAsync);
    }

    /// <summary>A path was handled (for tests).</summary>
    internal event Action<string>? Processed;

    /// <summary>The attributes of <paramref name="relPath"/> may have changed (watcher, any thread).</summary>
    public void OnAttributesChanged(string relPath)
    {
        relPath = RelPath.Normalize(relPath);
        if (relPath.Length == 0) return;
        if (_pending.TryAdd(relPath, 0) && !_queue.Writer.TryWrite(relPath)) _pending.TryRemove(relPath, out _);
    }

    /// <summary>Pins an item from the app: core pin, then "Always keep on this device" on its placeholder.</summary>
    public async Task PinAsync(string itemId, CancellationToken ct = default)
    {
        await _target.PinAsync(itemId, ct).ConfigureAwait(false);
        if (_state.GetByItem(itemId) is not { } entry || !_ph.IsPlaceholder(entry.Path)) return;
        _ph.SetPinState(entry.Path, CF_PIN_STATE.CF_PIN_STATE_PINNED, recurse: entry.IsFolder);
    }

    /// <summary>Unpins an item from the app: core unpin, then "Free up space" on its placeholder.</summary>
    public void Unpin(string itemId)
    {
        _target.Unpin(itemId);
        if (_state.GetByItem(itemId) is not { } entry || !_ph.IsPlaceholder(entry.Path)) return;
        _ph.SetPinState(entry.Path, CF_PIN_STATE.CF_PIN_STATE_UNPINNED, recurse: entry.IsFolder);
        OnAttributesChanged(entry.Path); // also without a watcher event
    }

    private async Task WorkAsync()
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out var path))
                {
                    _pending.TryRemove(path, out _);
                    try
                    {
                        await ProcessAsync(path, _stop.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        if (!_stop.IsCancellationRequested) _log.Warn($"Applying the pin state of {path} failed.", ex);
                    }
                    finally
                    {
                        RaiseProcessed(path);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
    }

    private void RaiseProcessed(string path)
    {
        try
        {
            Processed?.Invoke(path);
        }
        catch (Exception ex)
        {
            _log.Warn("Pin Processed handler failed.", ex);
        }
    }

    private async Task ProcessAsync(string path, CancellationToken ct)
    {
        if (_state.Get(path) is not { ItemId: { } id } entry) return; // local-only or unknown: nothing to pin
        switch (_ph.GetPinState(path))
        {
            case CF_PIN_STATE.CF_PIN_STATE_PINNED:
                if (!_target.IsPinned(id))
                {
                    _log.Info($"Always keep on this device: {path}");
                    await _target.PinAsync(id, ct).ConfigureAwait(false);
                }
                if (!entry.IsFolder && _ph.IsDehydrated(path)) _hydrator.Enqueue(path);
                break;
            case CF_PIN_STATE.CF_PIN_STATE_UNPINNED:
                _log.Info($"Free up space: {path}");
                if (_target.IsPinned(id))
                {
                    _target.Unpin(id);
                    if (_target.IsPinned(id)) await DemoteAncestorPinAsync(id, ct).ConfigureAwait(false);
                }
                foreach (var e in _state.Subtree(path))
                    if (e is { IsFolder: false, ItemId: { } fileId })
                    {
                        if (fileId != id && _target.IsPinned(fileId)) _target.Unpin(fileId);
                        FreeUp(e);
                    }
                // Done: later opens download as usual (an unpinned file would be freed again right away).
                _ph.SetPinState(path, CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED, recurse: entry.IsFolder);
                break;
        }
    }

    /// <summary>
    /// <paramref name="itemId"/> is pinned through an ancestor: replaces the pins on its ancestors by explicit pins on
    /// the siblings along the path (see the class summary).
    /// </summary>
    private async Task DemoteAncestorPinAsync(string itemId, CancellationToken ct)
    {
        var path = new List<string> { itemId }; // the item and its ancestors, nearest first
        for (var item = _target.GetItem(itemId); item?.ParentId is { } parentId; item = _target.GetItem(parentId))
            path.Add(parentId);
        var top = path.FindLastIndex(_target.IsPinned); // the highest pinned ancestor
        if (top <= 0) return;
        // Siblings first, ancestors after: a cancel in between leaves more pinned than wanted, never less.
        for (var i = top; i >= 1; i--)
            foreach (var sibling in _target.GetChildren(path[i]))
            {
                if (sibling.Id == path[i - 1]) continue;
                await _target.PinAsync(sibling.Id, ct).ConfigureAwait(false); // a direct pin, also while still inherited
                SetPinState(sibling.Id, CF_PIN_STATE.CF_PIN_STATE_PINNED);
            }
        for (var i = 1; i <= top; i++)
        {
            _target.Unpin(path[i]);
            SetPinState(path[i], CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED);
        }
        _log.Info($"Pin of {path[top]} replaced by pins on the siblings of {itemId}'s path.");
    }

    private void SetPinState(string itemId, CF_PIN_STATE state)
    {
        if (_state.GetByItem(itemId) is not { } e) return;
        try
        {
            if (_ph.IsPlaceholder(e.Path)) _ph.SetPinState(e.Path, state);
        }
        catch (Exception ex)
        {
            _log.Warn($"Setting the pin state of {e.Path} failed.", ex);
        }
    }

    /// <summary>
    /// After lost watcher events: every tracked item whose attributes say pinned or unpinned is checked again.
    /// </summary>
    public void RescanAll()
    {
        var folders = new Stack<string>([""]);
        while (folders.TryPop(out var folder))
            foreach (var e in _state.Children(folder))
            {
                if (e.IsFolder) folders.Push(e.Path);
                if (e.ItemId is null) continue;
                try
                {
                    if (_ph.GetPinState(e.Path) is CF_PIN_STATE.CF_PIN_STATE_PINNED or CF_PIN_STATE.CF_PIN_STATE_UNPINNED)
                        OnAttributesChanged(e.Path);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Reading the pin state of {e.Path} failed.", ex);
                }
            }
    }

    /// <summary>Dehydrates a file if it holds exactly the synced content (checked again under an exclusive handle).</summary>
    private void FreeUp(StateEntry e)
    {
        try
        {
            if (!_ph.IsPlaceholder(e.Path) || _ph.IsDehydrated(e.Path)) return;
            if (!_ph.Dehydrate(e.Path, e.LocalMtime, e.LocalSize))
                _log.Info($"Not freed (changed locally, not uploaded yet): {e.Path}");
        }
        catch (Exception ex)
        {
            // Open in a program or not in sync: it stays as it is.
            _log.Warn($"Freeing up {e.Path} failed.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _stop.CancelAsync().ConfigureAwait(false);
        await _worker.ConfigureAwait(false);
        _stop.Dispose();
    }
}
