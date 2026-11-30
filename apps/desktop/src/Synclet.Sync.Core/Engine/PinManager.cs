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
/// <see cref="ExpandPinsAsync"/> calls <see cref="MirrorSync.ListChildrenAsync"/> and waits for the network, so it
/// should not run inside an <see cref="ISyncHost"/> callback: those run outside the mirror's locks (a nested listing
/// would not deadlock) but one at a time, so a slow call there delays every later notification. Collect the
/// changes in the callback and process them afterwards (the runtime does so on its own worker). Files of a newly
/// listed folder are not reported as changes by the mirror (the listing is the answer), which is why <see cref="ExpandPinsAsync"/>
/// returns them itself. The listings <see cref="ExpandPinsAsync"/> performs may themselves produce host changes
/// (items that moved here); no second round is needed, because it walks the whole new subtree itself and returns
/// every file in it. Call <see cref="CompletePinsAsync"/> once at startup: it finishes interrupted
/// <see cref="PinAsync"/> calls and listings that never happened. Pinned files that are already known are available through <see cref="PinnedFiles"/>.
/// <para>
/// Exclusions cut a part out of a pinned subtree ("free up space" on an item inside a pinned folder): the folder stays
/// pinned, so files added to it later are kept on the device, while the excluded item and everything below it are not.
/// For any item the nearest pin or exclusion on the way up (the item itself first) decides. <see cref="Exclude"/>
/// clears the pins and exclusions below the item; pinning an excluded item lifts its exclusion; an exclusion that no
/// pin covers any more (its pin was removed, or the item moved out of it) is dropped.
/// </para>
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
    /// <remarks>
    /// An excluded item loses its exclusion; if a pinned ancestor then covers it again, no pin of its own is stored
    /// (it is kept through the ancestor, as before it was excluded). Pinning a folder also lifts every exclusion
    /// below it: the whole subtree is kept, as Windows' recursive "Always keep on this device" marks it.
    /// </remarks>
    public async Task PinAsync(string itemId, CancellationToken ct = default)
    {
        var item = _db.GetItem(itemId);
        if (item is null)
        {
            // A space root is not stored before its first listing; listing it stores it (or throws if it is no root).
            await _sync.ListChildrenAsync(itemId, ct).ConfigureAwait(false);
            item = _db.GetItem(itemId) ?? throw new InvalidOperationException($"Item {itemId} is not part of the mirror.");
        }
        _db.RunInTransaction(() =>
        {
            var excluded = _db.GetExclusions().Contains(item.Id, StringComparer.Ordinal);
            _db.Include(item.Id);
            if (item.IsFolder)
                foreach (var below in _db.GetExclusions())
                    if (IsBelow(below, item.Id)) _db.Include(below);
            if (!excluded || !IsPinned(item.Id)) _db.Pin(item.Id, item.SpaceId);
        });
        if (item.IsFolder) await WalkAsync(item.Id, collectAll: false, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the pin of the item. Stored records and downloaded content stay. Only a pin set on this very item is
    /// removed: unpinning a child of a pinned folder changes nothing while an ancestor stays pinned
    /// (<see cref="IsPinned"/> remains true; <see cref="Exclude"/> takes it out). Exclusions below the item that no
    /// other pin covers any more are removed with the pin, so pinning it again starts afresh.
    /// </summary>
    public void Unpin(string itemId) => _db.RunInTransaction(() =>
    {
        _db.Unpin(itemId);
        SyncExclusions();
    });

    /// <summary>
    /// Takes the item and its subtree off the device: pins on the item and below it are removed and, if a pinned
    /// ancestor still covers the item, an exclusion is recorded, so the ancestor stays pinned for everything else
    /// (including items added later). Exclusions below the item become redundant and are removed. Afterwards
    /// <see cref="IsPinned"/> is false for the item and every descendant. Unknown ids only lose their pin.
    /// </summary>
    public void Exclude(string itemId) => _db.RunInTransaction(() =>
    {
        foreach (var pin in _db.GetPins())
            if (pin == itemId || IsBelow(pin, itemId)) _db.Unpin(pin);
        foreach (var excluded in _db.GetExclusions())
            if (excluded == itemId || IsBelow(excluded, itemId)) _db.Include(excluded);
        if (_db.GetItem(itemId) is { } item && IsPinned(itemId)) _db.Exclude(itemId, item.SpaceId);
    });

    /// <summary>
    /// Removes the exclusion of the item (only its own, not one of an ancestor): it is pinned again if a pinned
    /// ancestor covers it. Lists and fetches nothing; <see cref="PinAsync"/> does both and lifts the exclusion as well.
    /// </summary>
    public void Include(string itemId) => _db.Include(itemId);

    /// <summary>
    /// True when the nearest pin or exclusion on the item or its ancestors (the item first) is a pin, i.e. the item
    /// or an ancestor is pinned and no exclusion lies in between.
    /// </summary>
    public bool IsPinned(string itemId)
    {
        return IsPinned(itemId, LoadPins());
    }

    private PinSet LoadPins() => new(
        _db.GetPins().ToHashSet(StringComparer.Ordinal), _db.GetExclusions().ToHashSet(StringComparer.Ordinal));

    private bool IsPinned(string itemId, PinSet set)
    {
        if (set.Pins.Count == 0 || set.Excluded.Contains(itemId)) return false;
        if (set.Pins.Contains(itemId)) return true;
        var ancestors = _db.GetAncestors(itemId);
        for (var i = ancestors.Count - 1; i >= 0; i--) // nearest first
        {
            if (set.Excluded.Contains(ancestors[i].Id)) return false;
            if (set.Pins.Contains(ancestors[i].Id)) return true;
        }
        return false;
    }

    /// <summary>
    /// The ids of <paramref name="ids"/> that are pinned now (<see cref="IsPinned"/>), in order. For results computed
    /// earlier: an <see cref="Exclude"/> or <see cref="Unpin"/> meanwhile must not trigger a download.
    /// </summary>
    public IReadOnlyList<string> WherePinned(IEnumerable<string> ids)
    {
        var set = LoadPins();
        return ids.Where(id => IsPinned(id, set)).ToList();
    }

    private bool IsBelow(string id, string ancestorId) => _db.GetAncestors(id).Any(a => a.Id == ancestorId);

    /// <summary>All stored files that are pinned directly or through a pinned ancestor (and not excluded), ordered by id.</summary>
    public IReadOnlyList<ItemRecord> PinnedFiles()
    {
        var excluded = _db.GetExclusions().ToHashSet(StringComparer.Ordinal);
        var files = new Dictionary<string, ItemRecord>(StringComparer.Ordinal);
        foreach (var pin in _db.GetPins())
        {
            if (_db.GetItem(pin) is not { } root) continue;
            var stack = new Stack<ItemRecord>([root]);
            while (stack.TryPop(out var item))
            {
                if (!item.IsFolder) files[item.Id] = item;
                else
                    foreach (var child in _db.GetChildren(item.Id))
                        if (!excluded.Contains(child.Id)) stack.Push(child); // a pin below an exclusion is its own root
            }
        }
        return files.Values.OrderBy(f => f.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Ids of the files in <paramref name="changes"/> whose content the platform must fetch: new files, files with a
    /// new <c>version</c> and files moved into a pin from outside (or out of an exclusion), each pinned and not excluded. Renames and moves within a pin
    /// need nothing. New content from a local change (<see cref="ItemChange.Local"/>: this client's own write, e.g. an
    /// uploaded file) needs nothing either: the platform holds it already; a local move of a file into a pin from
    /// outside does (the file may be dehydrated). Files of newly listed folders are not part of the changes, see
    /// <see cref="ExpandPinsAsync"/>.
    /// </summary>
    public IReadOnlyList<string> FilesNeedingContent(IReadOnlyList<ItemChange> changes)
    {
        var result = new List<string>();
        var pins = LoadPins();
        foreach (var c in changes)
        {
            if (c.New is not { IsFolder: false } file || !IsPinned(file.Id, pins)) continue;
            var newContent = c.Old is null || ContentChanged(c.Old, file);
            // A local write's new content is on disk already; a local move into the pin may still be dehydrated.
            if (c.Local && newContent) continue;
            if (newContent || !WasPinned(c.Old!, pins)) result.Add(file.Id);
        }
        return result;
    }

    /// <summary>
    /// Completes the pins after remote changes: every folder of <paramref name="changes"/> that is (now) pinned and
    /// not listed yet is listed together with its subfolders, and a folder moved into a pin from outside is walked
    /// as a whole. Returns the ids of the files found that way (they need content; not part of the changes).
    /// Pins follow items that moved to another space. Must not be called from a host callback (see the
    /// class remarks).
    /// </summary>
    public async Task<IReadOnlyList<string>> ExpandPinsAsync(IReadOnlyList<ItemChange> changes, CancellationToken ct = default)
    {
        SyncPinSpaces();
        SyncExclusions();
        var pins = LoadPins();
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in changes)
        {
            if (c.New is not { IsFolder: true } now || !IsPinned(now.Id, pins) || !seen.Add(now.Id)) continue;
            if (_db.GetItem(now.Id) is not { } current) continue;
            var entered = c.Old is null || !WasPinned(c.Old, pins);
            if (entered || !current.Listed) await WalkAsync(now.Id, entered, found, ct).ConfigureAwait(false);
        }
        return found.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Finishes what interrupted or never happened: lists every unlisted folder below every pin (not below an
    /// exclusion) and returns all pinned files (the platform skips the ones it already holds). Call once at startup.
    /// </summary>
    public async Task<IReadOnlyList<string>> CompletePinsAsync(CancellationToken ct = default)
    {
        SyncPinSpaces();
        SyncExclusions();
        foreach (var pin in _db.GetPins())
            if (_db.GetItem(pin) is not { IsFolder: false })
                await WalkAsync(pin, false, null, ct).ConfigureAwait(false);
        return PinnedFiles().Select(f => f.Id).ToList();
    }

    /// <summary>
    /// A cross-space move keeps ids but changes the space of the item and its descendants; the pin rows carry the
    /// space, so every pin (on the moved item or any descendant) is re-assigned to its item's current space.
    /// </summary>
    private void SyncPinSpaces()
    {
        foreach (var id in _db.GetPins())
            if (_db.GetItem(id) is { } item && !_db.GetPins(item.SpaceId).Contains(id, StringComparer.Ordinal))
                _db.Pin(id, item.SpaceId);
    }

    /// <summary>
    /// Exclusions follow their items like pins (<see cref="SyncPinSpaces"/>); one that no pin covers any more (its
    /// item left the mirror, moved out of the pinned subtree, or the pin was removed) is dropped.
    /// </summary>
    private void SyncExclusions() => _db.RunInTransaction(() =>
    {
        var set = LoadPins();
        foreach (var id in set.Excluded)
        {
            if (_db.GetItem(id) is not { ParentId: { } parentId } item || !IsPinned(parentId, set))
            {
                _db.Include(id);
                continue;
            }
            if (!_db.GetExclusions(item.SpaceId).Contains(id, StringComparer.Ordinal)) _db.Exclude(id, item.SpaceId);
        }
    });

    /// <summary>Drops the pins and exclusions of removed items (the mirror already deletes both with their items).</summary>
    public void OnRemoved(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            _db.Unpin(id);
            _db.Include(id);
        }
    }

    /// <summary>
    /// Lists the folder and every subfolder (a folder that left the mirror meanwhile is skipped). Files are collected (into <paramref name="found"/> when given) when
    /// <paramref name="collectAll"/> or when their folder was not listed before this walk.
    /// </summary>
    private async Task WalkAsync(string folderId, bool collectAll, List<string>? found, CancellationToken ct)
    {
        var excluded = _db.GetExclusions().ToHashSet(StringComparer.Ordinal);
        var queue = new Queue<(string Id, bool CollectAll)>([(folderId, collectAll)]);
        while (queue.TryDequeue(out var entry))
        {
            var wasListed = _db.GetItem(entry.Id) is { Listed: true };
            var collect = entry.CollectAll || !wasListed;
            // Listed folders are enumerated locally; only unlisted ones (or an unstored space root) hit the server.
            IReadOnlyList<ItemRecord> children;
            try
            {
                children = wasListed
                    ? _db.GetChildren(entry.Id)
                    : await _sync.ListChildrenAsync(entry.Id, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (_db.GetItem(entry.Id) is null)
            {
                // Left the mirror meanwhile (deleted, or moved below a folder that is not listed): nothing to complete.
                continue;
            }
            foreach (var child in children)
            {
                if (excluded.Contains(child.Id)) continue; // not kept: neither listed nor fetched (a pin below walks itself)
                if (child.IsFolder) queue.Enqueue((child.Id, collect));
                else if (collect) found?.Add(child.Id);
            }
        }
    }

    private bool WasPinned(ItemRecord old, PinSet set) =>
        !set.Excluded.Contains(old.Id) && (set.Pins.Contains(old.Id) || (old.ParentId is { } parent && IsPinned(parent, set)));

    /// <summary>The pinned and the excluded ids, loaded once per call.</summary>
    private readonly record struct PinSet(HashSet<string> Pins, HashSet<string> Excluded);

    private static bool ContentChanged(ItemRecord old, ItemRecord now) =>
        old.Version is null || now.Version is null ? old.ContentEtag != now.ContentEtag : old.Version != now.Version;
}
