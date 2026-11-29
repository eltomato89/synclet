using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Core.Engine;

/// <summary>
/// "Always keep on this device": tracks which items are pinned and which files therefore need content. The platform
/// downloads; this class only decides what. Unpinning evicts nothing.
/// </summary>
/// <remarks>
/// A pin on a folder (or space root) covers its whole subtree, so every folder below it must be listed, otherwise
/// the mirror would not store its children. <see cref="PinAsync"/> lists the subtree once. For folders that appear
/// later the runtime MUST, after every <c>MirrorSync.DrainAsync</c> (and every listing that reported changes), do:
/// <code>
/// var files = pins.FilesNeedingContent(changes);                  // new files / new versions under a pin
/// files = files.Union(await pins.ExpandPinsAsync(changes, ct));   // lists new pinned folders, returns their files
/// pins.OnRemoved(removedIds);                                     // ids of changes with New == null
/// </code>
/// <see cref="ExpandPinsAsync"/> calls <see cref="MirrorSync.ListChildrenAsync"/>, which needs the mirror's lock, so
/// it should not run inside an <see cref="ISyncHost"/> callback: today those fire while the mirror's lock is held
/// (a nested call would deadlock); a later MirrorSync version runs them outside the lock, where it would be allowed.
/// This class does not depend on either: collect the changes in the callback and call it after
/// <c>DrainAsync</c> returned, which is valid under both contracts. Files of a newly listed folder are not
/// reported as changes by the mirror (the listing is the answer), which is why <see cref="ExpandPinsAsync"/>
/// returns them itself. Pinned files that are already known are available through <see cref="PinnedFiles"/>.
/// </remarks>
public sealed class PinManager
{
    private readonly MirrorSync _sync;
    private readonly SyncStateDb _db;

    public PinManager(MirrorSync sync, SyncStateDb db)
    {
        _sync = sync;
        _db = db;
    }

    /// <summary>
    /// Pins a space root, folder or file. Folders are listed recursively (every subfolder is loaded and marked
    /// listed). The pin is stored first, so an interrupted listing can be completed with
    /// <see cref="ExpandPinsAsync"/> or by pinning again.
    /// </summary>
    public async Task PinAsync(string itemId, CancellationToken ct = default)
    {
        var item = _db.GetItem(itemId);
        if (item is null)
        {
            // A space root is not stored before its first listing; listing it stores it (or throws if it is no root).
            await _sync.ListChildrenAsync(itemId, ct).ConfigureAwait(false);
            item = _db.GetItem(itemId) ?? throw new InvalidOperationException($"Item {itemId} is not part of the mirror.");
        }
        _db.Pin(item.Id, item.SpaceId);
        if (item.IsFolder) await WalkAsync(item.Id, collectAll: false, null, ct).ConfigureAwait(false);
    }

    /// <summary>Removes the pin of the item. Stored records and downloaded content stay.</summary>
    public void Unpin(string itemId) => _db.Unpin(itemId);

    /// <summary>True when the item or one of its ancestors is pinned.</summary>
    public bool IsPinned(string itemId)
    {
        var pins = _db.GetPins().ToHashSet(StringComparer.Ordinal);
        if (pins.Count == 0) return false;
        return pins.Contains(itemId) || _db.GetAncestors(itemId).Any(a => pins.Contains(a.Id));
    }

    /// <summary>All stored files that are pinned directly or through a pinned ancestor, ordered by id.</summary>
    public IReadOnlyList<ItemRecord> PinnedFiles()
    {
        var files = new Dictionary<string, ItemRecord>(StringComparer.Ordinal);
        foreach (var pin in _db.GetPins())
        {
            if (_db.GetItem(pin) is not { } root) continue;
            var stack = new Stack<ItemRecord>([root]);
            while (stack.TryPop(out var item))
            {
                if (!item.IsFolder) files[item.Id] = item;
                else
                    foreach (var child in _db.GetChildren(item.Id)) stack.Push(child);
            }
        }
        return files.Values.OrderBy(f => f.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Ids of the files in <paramref name="changes"/> whose content the platform must fetch: new files, files with a
    /// new <c>version</c> and files moved into a pin from outside, each below a pin. Renames and moves within a pin
    /// need nothing. Files of newly listed folders are not part of the changes, see <see cref="ExpandPinsAsync"/>.
    /// </summary>
    public IReadOnlyList<string> FilesNeedingContent(IReadOnlyList<ItemChange> changes)
    {
        var result = new List<string>();
        foreach (var c in changes)
        {
            if (c.New is not { IsFolder: false } file || !IsPinned(file.Id)) continue;
            if (c.Old is null || ContentChanged(c.Old, file) || !WasPinned(c.Old)) result.Add(file.Id);
        }
        return result;
    }

    /// <summary>
    /// Completes the pins after remote changes: every folder of <paramref name="changes"/> that is (now) pinned and
    /// not listed yet is listed together with its subfolders, and a folder moved into a pin from outside is walked
    /// as a whole. Returns the ids of the files found that way (they need content; not part of the changes).
    /// Pins of items that moved to another space follow them. Must not be called from a host callback (see the
    /// class remarks).
    /// </summary>
    public async Task<IReadOnlyList<string>> ExpandPinsAsync(IReadOnlyList<ItemChange> changes, CancellationToken ct = default)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in changes)
        {
            if (c.New is not { } now) continue;
            if (c.Old is { } old && old.SpaceId != now.SpaceId && _db.GetPins().Contains(now.Id, StringComparer.Ordinal))
                _db.Pin(now.Id, now.SpaceId);
            if (!now.IsFolder || !IsPinned(now.Id) || !seen.Add(now.Id)) continue;
            var entered = c.Old is null || !WasPinned(c.Old);
            await WalkAsync(now.Id, entered, found, ct).ConfigureAwait(false);
        }
        return found;
    }

    /// <summary>Drops the pins of removed items (the mirror already deletes pins with their items).</summary>
    public void OnRemoved(IEnumerable<string> ids)
    {
        foreach (var id in ids) _db.Unpin(id);
    }

    /// <summary>
    /// Lists the folder and every subfolder. Files are collected (into <paramref name="found"/> when given) when
    /// <paramref name="collectAll"/> or when their folder was not listed before this walk.
    /// </summary>
    private async Task WalkAsync(string folderId, bool collectAll, List<string>? found, CancellationToken ct)
    {
        var queue = new Queue<(string Id, bool CollectAll)>([(folderId, collectAll)]);
        while (queue.TryDequeue(out var entry))
        {
            var wasListed = _db.GetItem(entry.Id) is { Listed: true };
            var collect = entry.CollectAll || !wasListed;
            foreach (var child in await _sync.ListChildrenAsync(entry.Id, ct).ConfigureAwait(false))
            {
                if (child.IsFolder) queue.Enqueue((child.Id, collect));
                else if (collect) found?.Add(child.Id);
            }
        }
    }

    private bool WasPinned(ItemRecord old) =>
        _db.GetPins().Contains(old.Id, StringComparer.Ordinal) || (old.ParentId is { } parent && IsPinned(parent));

    private static bool ContentChanged(ItemRecord old, ItemRecord now) =>
        old.Version is null || now.Version is null ? old.ContentEtag != now.ContentEtag : old.Version != now.Version;
}
