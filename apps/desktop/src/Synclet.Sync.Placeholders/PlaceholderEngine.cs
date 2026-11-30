using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.Naming;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Placeholders;

/// <summary>
/// Remote to local: keeps the placeholders below the sync root equal to the account's mirror. The sync root holds one
/// folder per space (<see cref="SpaceView.DisplayName"/>, identity = the space's root id). Folders are populated on
/// demand (<see cref="Populate"/>, Windows' FETCH_PLACEHOLDERS); afterwards exactly the populated folders are
/// maintained:
/// <list type="bullet">
/// <item>new item → placeholder (dehydrated); renamed/moved → moved, content stays;</item>
/// <item>new <c>version</c> of a clean file → dehydrated (pinned files are then announced via <see cref="ContentNeeded"/>);
/// a locally modified (dirty) file is left alone, its upload resolves the conflict;</item>
/// <item>removed → deleted, except dirty files and folders holding them: those become regular local-only items
/// (<see cref="UnsyncedLocalPaths"/>) that are uploaded as new ones;</item>
/// <item>moved into a folder that is not populated → handled like removed (it reappears when that folder is populated).</item>
/// </list>
/// Server names are mapped to Windows names with <see cref="WindowsNames.ToLocal"/>; a name that is still taken by a
/// sibling (case-insensitive) gets <c>" (&lt;last 6 chars of the id&gt;)"</c> before its extension. Placeholders of
/// read-only spaces are read-only. A file is dirty when its local mtime or size differs from the remembered values.
/// </summary>
/// <remarks>
/// Thread-safe: callbacks and <see cref="PopulateAsync"/> are serialized by one lock. The lock is never held while the
/// server is asked: <see cref="PopulateAsync"/> first lists the folder (warming the mirror), then reads the stored
/// children under the lock, so a change committed in between is either part of that read or delivered afterwards.
/// Provider calls run under the lock (see <see cref="IPlaceholderProvider"/>). Each change is applied on its own: a
/// failure is reported through <see cref="ApplyFailed"/> and the rest of the batch continues.
/// <see cref="ContentNeeded"/> and <see cref="ApplyFailed"/> are raised after the lock was released.
/// <para>
/// Local to remote (<see cref="LocalChangeProcessor"/>) shares the lock and the state. Every provider call is first
/// registered in <see cref="Echoes"/>, so the events Windows reports for it are not taken for user changes. A local
/// file being uploaded as a new item is <i>claimed</i>: a remote item that would get its name is not given a
/// placeholder until the upload adopted the local file (or gave up), so the upload's own echo does not create a
/// second copy next to the file. An item with a pending local move (<see cref="LocalState.PendingMove"/>: its file was
/// renamed or moved while it was uploaded) is not moved or renamed by remote changes until the processor sent the move.
/// </para>
/// </remarks>
public sealed class PlaceholderEngine : ISyncHost
{
    private const int TagLength = 6;

    private readonly ILocalFileSystem _fs;
    private readonly IPlaceholderProvider _ph;
    private readonly LocalState _state;
    private readonly IAccountView _runtime;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    /// <summary>Read-only state per space id as last applied to its tree (unknown after a start: applied once).</summary>
    private readonly Dictionary<string, bool> _appliedReadOnly = new(StringComparer.Ordinal);
    /// <summary>Claimed local paths (new local items being uploaded) → ids of remote items skipped for them.</summary>
    private readonly Dictionary<string, List<string>> _claims = new(StringComparer.Ordinal);

    public PlaceholderEngine(ILocalFileSystem fs, IPlaceholderProvider placeholders, LocalState state, IAccountView runtime,
        TimeProvider? time = null)
    {
        _fs = fs;
        _state = state;
        _runtime = runtime;
        _time = time ?? TimeProvider.System;
        Echoes = new LocalEchoes(_time);
        _ph = new EchoMarkingPlaceholders(placeholders, Echoes);
    }

    /// <summary>Paths the sync is changing itself; their file system events are echoes, not user changes.</summary>
    public LocalEchoes Echoes { get; }

    /// <summary>
    /// A pinned file got a new version and was dehydrated, or is new: fetch its content. Argument: the local path. For
    /// files returned by <see cref="PopulateAsync"/> it is raised before Windows created them, so the handler must
    /// queue the hydration rather than run it synchronously.
    /// </summary>
    public event Action<string>? ContentNeeded;

    /// <summary>A change could not be applied locally (file locked, access denied, any other error). Arguments: item id, the error.</summary>
    public event Action<string, Exception>? ApplyFailed;

    /// <summary>
    /// A remote rename or move of an item was not applied because its pending local move wins (see
    /// <see cref="LocalState.PendingMove"/>). Argument: the local path. Raised after the lock was released.
    /// </summary>
    public event Action<string>? LocalMoveWins;

    /// <summary>The spaces were applied (<see cref="OnSpacesChanged"/>); raised after the lock was released.</summary>
    public event Action<IReadOnlyList<SpaceView>>? SpacesApplied;

    /// <summary>Applies the runtime's current spaces (call once at startup; later updates arrive as callbacks).</summary>
    public void RefreshSpaces() => OnSpacesChanged(_runtime.GetSpaceViews());

    /// <summary>
    /// The children of <paramref name="folderId"/> (a space root or a folder that has a placeholder) that need a new
    /// placeholder, with mapped names. Their state is remembered and the folder is maintained from now on. Children
    /// that already exist locally (e.g. moved here) are updated in place and not returned. The folder is listed on the
    /// server (if needed) before the engine lock is taken.
    /// </summary>
    public async Task<IReadOnlyList<PlaceholderInfo>> PopulateAsync(string folderId, CancellationToken ct = default)
    {
        if (_state.GetByItem(folderId) is not { IsFolder: true })
            throw new InvalidOperationException($"Folder {folderId} has no local placeholder.");
        await _runtime.ListChildrenAsync(folderId, ct).ConfigureAwait(false);

        var batch = new Batch();
        var result = new List<PlaceholderInfo>();
        try
        {
            lock (_lock)
            {
                var folder = _state.GetByItem(folderId);
                if (folder is not { IsFolder: true })
                    throw new InvalidOperationException($"Folder {folderId} has no local placeholder.");
                var children = _runtime.GetChildren(folderId);
                var readOnly = ReadOnlySpaces();

                _state.SetPopulated(folder.Path, true);
                batch.Populating = folder.Path;
                var listed = children.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
                // An item with a pending local move is here because the user put it here; its move is not sent yet.
                foreach (var stale in _state.Children(folder.Path).Where(e =>
                             e.ItemId is not null && !listed.Contains(e.ItemId) && _state.PendingMove(e.ItemId) is null))
                    Guard(stale.ItemId!, batch, () => RemoveLocal(stale.Path, batch));

                // Known items first, so they keep their names; then the new ones.
                foreach (var child in children.Where(c => _state.GetByItem(c.Id) is not null))
                    Guard(child.Id, batch, () => ApplyUpsert(null, child, readOnly, batch));
                foreach (var child in children.Where(c => _state.GetByItem(c.Id) is null))
                    Guard(child.Id, batch, () =>
                    {
                        if (SkipClaimed(folder.Path, child)) return;
                        var (info, entry) = Plan(folder, child, readOnly, batch);
                        _state.Upsert(entry); // Windows creates it from the result
                        _state.MarkUnconfirmed(child.Id);
                        result.Add(info);
                        if (!child.IsFolder && _runtime.IsPinned(child.Id)) batch.ContentNeeded.Add(entry.Path);
                    });
            }
        }
        finally
        {
            Raise(batch);
        }
        return result;
    }

    /// <summary>
    /// Synchronous <see cref="PopulateAsync"/> for a FETCH_PLACEHOLDERS callback thread. Blocks while the folder is
    /// listed, but never while holding the engine lock. <paramref name="ct"/> carries the callback's cancel/timeout.
    /// </summary>
    public IReadOnlyList<PlaceholderInfo> Populate(string folderId, CancellationToken ct = default) =>
        PopulateAsync(folderId, ct).GetAwaiter().GetResult();

    /// <summary>Local-only paths (kept after a remote delete) that must be uploaded as new items, ordered by path.</summary>
    public IReadOnlyList<string> UnsyncedLocalPaths() => _state.UnsyncedPaths();

    /// <summary>
    /// Windows created the placeholders <see cref="PopulateAsync"/> returned (TRANSFER_PLACEHOLDERS succeeded). Until
    /// then a missing one is not a local delete.
    /// </summary>
    public void ConfirmCreated(IEnumerable<string> itemIds)
    {
        foreach (var id in itemIds) _state.Confirm(id);
    }

    /// <summary>
    /// Windows did not create some (or all) of the placeholders <see cref="PopulateAsync"/> returned for
    /// <paramref name="folderId"/> (TRANSFER_PLACEHOLDERS failed). Their entries are dropped unless the item is on disk
    /// after all, and the folder counts as not populated again: the next listing returns them. The caller makes Windows
    /// ask for the folder again (it no longer counts as fully populated there either).
    /// </summary>
    public void AbandonCreated(string folderId, IEnumerable<string> itemIds) => Run(_ =>
    {
        foreach (var id in itemIds)
        {
            if (!_state.IsUnconfirmed(id)) continue;
            if (_state.GetByItem(id) is { } entry && _fs.GetEntry(entry.Path) is null) _state.Remove(entry.Path);
            _state.Confirm(id);
        }
        if (_state.GetByItem(folderId) is { IsFolder: true } folder) _state.SetPopulated(folder.Path, false);
    });

    // ----- ISyncHost -----

    public void OnSpacesChanged(IReadOnlyList<SpaceView> spaces)
    {
        var batch = new Batch();
        try
        {
            lock (_lock) ApplySpaces(spaces, batch);
        }
        finally
        {
            Raise(batch);
        }
        SpacesApplied?.Invoke(spaces);
    }

    public void OnRemoteChanged(IReadOnlyList<ItemChange> changes)
    {
        var batch = new Batch();
        try
        {
            lock (_lock)
            {
                var readOnly = ReadOnlySpaces();
                // A move to another space can arrive as a delete (old space) plus an upsert (new space) of the same
                // id: that is a move, the local item (and its content) moves along.
                var upserted = changes.Where(c => c.New is not null).Select(c => c.New!.Id).ToHashSet(StringComparer.Ordinal);
                var deleted = new Dictionary<string, ItemRecord>(StringComparer.Ordinal);
                foreach (var c in changes)
                    if (c.New is null && c.Old is { } gone)
                    {
                        deleted.TryAdd(gone.Id, gone);
                        if (!upserted.Contains(gone.Id)) batch.PendingRemovals.Add(gone.Id);
                    }
                foreach (var c in changes)
                {
                    if (c.New is { } now)
                        Guard(now.Id, batch, () => ApplyUpsert(c.Old ?? deleted.GetValueOrDefault(now.Id), now, readOnly, batch));
                    else if (c.Old is { } gone && batch.PendingRemovals.Remove(gone.Id))
                        Guard(gone.Id, batch, () => RemoveItem(gone.Id, batch));
                }
            }
        }
        finally
        {
            Raise(batch);
        }
    }

    /// <summary>
    /// Applies the removal of an item the server no longer has (it is not in the mirror) again, e.g. after its local
    /// removal failed because a program held the file open. Does nothing when the mirror has the item again or nothing
    /// is shown for it. Failures are reported through <see cref="ApplyFailed"/>.
    /// </summary>
    public void RemoveGone(string itemId)
    {
        var batch = new Batch();
        try
        {
            lock (_lock)
            {
                if (_runtime.GetItem(itemId) is not null) return;
                Guard(itemId, batch, () => RemoveItem(itemId, batch));
            }
        }
        finally
        {
            Raise(batch);
        }
    }

    // ----- spaces -----

    private void ApplySpaces(IReadOnlyList<SpaceView> spaces, Batch batch)
    {
        var wanted = spaces.Select(v => v.Space.RootId).ToHashSet(StringComparer.Ordinal);
        var spaceIds = spaces.Select(v => v.Space.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _appliedReadOnly.Keys.Where(id => !spaceIds.Contains(id)).ToList()) _appliedReadOnly.Remove(gone);
        foreach (var top in _state.Children(""))
            if (top.ItemId is not null && !wanted.Contains(top.ItemId))
                Guard(top.ItemId, batch, () => RemoveLocal(top.Path, batch));

        foreach (var view in spaces)
        {
            var space = view.Space;
            var readOnly = !space.CanWrite;
            Guard(space.RootId, batch, () =>
            {
                var entry = _state.GetByItem(space.RootId);
                if (entry is null)
                {
                    var name = AssignName("", view.DisplayName, space.RootId, null, batch);
                    var root = _runtime.GetItem(space.RootId);
                    var now = _time.GetUtcNow();
                    _ph.Create("", new PlaceholderInfo(space.RootId, name, true, 0, root?.CreatedAt ?? now,
                        root?.ModifiedAt ?? now, readOnly));
                    _state.Upsert(new StateEntry(name, space.RootId, name, view.DisplayName, true, 0, 0, null, false));
                }
                else
                {
                    if (entry.ServerName != view.DisplayName) Rename(entry, "", view.DisplayName, space.RootId, batch);
                    if (!_appliedReadOnly.TryGetValue(space.Id, out var applied) || applied != readOnly)
                        SetReadOnlyTree(_state.GetByItem(space.RootId)!.Path, readOnly);
                }
                _appliedReadOnly[space.Id] = readOnly;
            });
        }
    }

    // ----- items -----

    private void ApplyUpsert(ItemRecord? old, ItemRecord item, IReadOnlySet<string> readOnlySpaces, Batch batch)
    {
        if (item.ParentId is null) return; // space roots follow the space list
        var entry = _state.GetByItem(item.Id);
        var parent = _state.GetByItem(item.ParentId);
        var parentShown = parent is { IsFolder: true, Populated: true };
        if (entry is null)
        {
            if (!parentShown || SkipClaimed(parent!.Path, item)) return;
            var (info, created) = Plan(parent, item, readOnlySpaces, batch);
            _ph.Create(parent.Path, info);
            var stamp = Stamp(created.Path, info);
            _state.Upsert(item.IsFolder ? created : created with { LocalMtime = stamp.Mtime, LocalSize = stamp.Size });
            _state.Confirm(item.Id);
            if (!item.IsFolder && _runtime.IsPinned(item.Id)) batch.ContentNeeded.Add(created.Path);
            return;
        }

        // The user moved or renamed the item while it was uploaded and the processor has not sent that yet: the local
        // place wins, only content and version follow the server.
        if (_state.PendingMove(item.Id) is { } target)
        {
            // Told once per remote rename/move; the processor's own move (to the target) is no override.
            var toTarget = _state.Get(RelPath.Parent(target))?.ItemId == item.ParentId
                && WindowsNames.ToServer(RelPath.Name(target)) == item.Name;
            if (old is not null && (old.ParentId != item.ParentId || old.Name != item.Name) && !toTarget)
                batch.LocalMoveWins.Add(entry.Path);
        }
        else
        {
            if (!parentShown)
            {
                RemoveLocal(entry.Path, batch);
                return;
            }
            if (RelPath.Parent(entry.Path) != parent!.Path || entry.ServerName != item.Name)
                entry = Rename(entry, parent.Path, item.Name, item.Id, batch);
        }

        var readOnly = readOnlySpaces.Contains(item.SpaceId);
        if (old is not null && old.SpaceId != item.SpaceId && readOnlySpaces.Contains(old.SpaceId) != readOnly)
            SetReadOnlyTree(entry.Path, readOnly);

        if (item.IsFolder || item.Version == entry.SyncedVersion) return;
        var local = _fs.GetEntry(entry.Path);
        if (local is null || IsDirty(entry, local)) return; // deleted or modified locally: the local side wins

        var updated = ToInfo(item, entry.LocalName, readOnly);
        _ph.Update(entry.Path, updated, dehydrate: true);
        var (mtime, size) = Stamp(entry.Path, updated);
        _state.Upsert(entry with { LocalMtime = mtime, LocalSize = size, SyncedVersion = item.Version });
        if (_runtime.IsPinned(item.Id)) batch.ContentNeeded.Add(entry.Path);
    }

    /// <summary>The placeholder and state entry of a new item in <paramref name="parent"/>; nothing is stored yet.</summary>
    private (PlaceholderInfo Info, StateEntry Entry) Plan(StateEntry parent, ItemRecord item, IReadOnlySet<string> readOnlySpaces,
        Batch batch)
    {
        var name = AssignName(parent.Path, item.Name, item.Id, null, batch);
        var info = ToInfo(item, name, readOnlySpaces.Contains(item.SpaceId));
        var entry = new StateEntry(RelPath.Combine(parent.Path, name), item.Id, name, item.Name, item.IsFolder,
            item.IsFolder ? 0 : info.ModifiedAt.UtcTicks, info.Size, item.IsFolder ? null : item.Version, false);
        return (info, entry);
    }

    /// <summary>Moves an entry to its (mapped) server name in <paramref name="parentPath"/>; returns the updated entry.</summary>
    private StateEntry Rename(StateEntry entry, string parentPath, string serverName, string itemId, Batch batch)
    {
        var name = AssignName(parentPath, serverName, itemId, entry.Path, batch);
        var path = RelPath.Combine(parentPath, name);
        if (path != entry.Path)
        {
            if (_fs.GetEntry(entry.Path) is not null) _ph.Move(entry.Path, path);
            _state.Rebase(entry.Path, path);
        }
        var renamed = _state.Get(path)! with { LocalName = name, ServerName = serverName };
        _state.Upsert(renamed);
        return renamed;
    }

    private void RemoveItem(string itemId, Batch batch)
    {
        if (_state.GetByItem(itemId) is { } entry) RemoveLocal(entry.Path, batch);
    }

    /// <summary>
    /// Removes <paramref name="path"/> locally. Dirty files, local-only items and folders holding any of them stay as
    /// regular local-only entries. Returns true when nothing is left at the path.
    /// </summary>
    private bool RemoveLocal(string path, Batch batch)
    {
        var entry = _state.Get(path);
        var local = _fs.GetEntry(path);
        if (local is null)
        {
            _state.RemoveSubtree(path);
            return true;
        }

        if (!local.IsFolder)
        {
            var keep = entry is null
                ? !IgnoreRules.IsIgnored(RelPath.Name(path))
                : entry.ItemId is null || entry.IsFolder || IsDirty(entry, local);
            if (!keep)
            {
                if (entry is null)
                {
                    _ph.Delete(path);
                }
                else if (!_ph.DeleteIfUnchanged(path, entry.LocalMtime, entry.LocalSize))
                {
                    // Written between the check above and the delete: dirty after all, it stays and is uploaded again.
                    KeepLocal(path, entry, _fs.GetEntry(path) ?? local);
                    return false;
                }
                _state.Remove(path);
                return true;
            }
            KeepLocal(path, entry, local);
            return false;
        }

        // A folder that was never populated holds nothing local; enumerating it would ask for its placeholders.
        if (entry is { IsFolder: true, Populated: false, ItemId: not null })
        {
            _ph.Delete(path);
            _state.RemoveSubtree(path);
            return true;
        }

        var empty = true;
        // Known children are addressed by their stored path (the disk name may differ in case).
        foreach (var (disk, stored) in MatchChildren(path))
            empty &= RemoveLocal(stored?.Path ?? RelPath.Combine(path, RelPath.Name(disk.Path)), batch);
        // Entries whose local item is gone were not visited above.
        foreach (var e in _state.Children(path))
            if (_fs.GetEntry(e.Path) is null) _state.RemoveSubtree(e.Path);
        if (empty)
        {
            _ph.Delete(path);
            _state.Remove(path);
            return true;
        }
        KeepLocal(path, entry, local);
        return false;
    }

    private void KeepLocal(string path, StateEntry? entry, FileEntry local)
    {
        if (entry is { ItemId: null }) return;
        if (entry is not null) _ph.Revert(path);
        if (entry is null && IgnoreRules.IsTemporary(RelPath.Name(path), local.IsFolder)) return; // never uploaded, nothing to track
        var name = RelPath.Name(path);
        _state.Upsert(new StateEntry(path, null, name, entry?.ServerName ?? WindowsNames.ToServer(name), local.IsFolder,
            local.ModifiedTicksUtc, local.Size, null, false));
    }

    // ----- names -----

    /// <summary>
    /// The local name for <paramref name="serverName"/> in <paramref name="parentPath"/>: the mapped name, or with the id
    /// tag when a sibling (other than <paramref name="selfPath"/>) holds it. A sibling removed later in the same batch
    /// is removed first.
    /// </summary>
    private string AssignName(string parentPath, string serverName, string itemId, string? selfPath, Batch batch)
    {
        var local = WindowsNames.ToLocal(serverName);
        if (IsFree(parentPath, local, selfPath, batch)) return local;
        var (stem, ext) = ConflictNames.Split(local);
        var tag = WindowsNames.ToLocal(itemId.Length <= TagLength ? itemId : itemId[^TagLength..]);
        for (var n = 1; ; n++)
        {
            var suffix = n == 1 ? $" ({tag})" : $" ({tag} {n})";
            var max = WindowsNames.MaxComponentLength - suffix.Length - ext.Length;
            var cut = stem.Length > max ? stem[..Math.Max(max, 0)] : stem;
            if (cut.Length > 0 && char.IsHighSurrogate(cut[^1])) cut = cut[..^1];
            var candidate = cut + suffix + ext;
            if (IsFree(parentPath, candidate, selfPath, batch)) return candidate;
        }
    }

    private bool IsFree(string parentPath, string name, string? selfPath, Batch batch)
    {
        var key = NameKey.Of(name);
        bool Clashes(string path) => path != selfPath && NameKey.Of(RelPath.Name(path)) == key;

        foreach (var sibling in _state.Children(parentPath).Where(e => Clashes(e.Path)))
        {
            if (sibling.ItemId is null || !batch.PendingRemovals.Remove(sibling.ItemId)) return false;
            RemoveLocal(sibling.Path, batch);
            if (_state.Get(sibling.Path) is not null) return false;
        }
        // The folder being populated is not enumerated (on Windows that would ask for its placeholders again).
        // Only untracked disk siblings count here; stored ones were checked above.
        if (parentPath == batch.Populating) return true;
        return !MatchChildren(parentPath).Any(m => m.Stored is null && NameKey.Of(RelPath.Name(m.Disk.Path)) == key
            && !string.Equals(m.Disk.Path, selfPath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Pairs the disk children of a folder with their stored entries: by exact name first, then (for the rest) by
    /// name key, since the disk name may differ in case. NTFS does not normalize, so an NFC and an NFD name are two
    /// files; each stored entry is matched to at most one disk child. Unmatched disk children are untracked.
    /// </summary>
    private List<(FileEntry Disk, StateEntry? Stored)> MatchChildren(string folderPath)
    {
        var disk = _fs.GetChildren(folderPath);
        var stored = _state.Children(folderPath);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var matched = new StateEntry?[disk.Count];
        for (var i = 0; i < disk.Count; i++)
        {
            var name = RelPath.Name(disk[i].Path);
            matched[i] = stored.FirstOrDefault(e => e.LocalName == name);
            if (matched[i] is { } e) used.Add(e.Path);
        }
        for (var i = 0; i < disk.Count; i++)
        {
            if (matched[i] is not null) continue;
            var key = NameKey.Of(RelPath.Name(disk[i].Path));
            matched[i] = stored.FirstOrDefault(e => !used.Contains(e.Path) && NameKey.Of(e.LocalName) == key);
            if (matched[i] is { } e) used.Add(e.Path);
        }
        return disk.Select((d, i) => (d, matched[i])).ToList();
    }

    // ----- local to remote (LocalChangeProcessor) -----

    /// <summary>The provider, with every call registered in <see cref="Echoes"/>.</summary>
    internal IPlaceholderProvider Placeholders => _ph;

    /// <summary>Runs <paramref name="work"/> under the engine lock (consistent reads of state and disk).</summary>
    internal T Locked<T>(Func<T> work)
    {
        lock (_lock) return work();
    }

    /// <summary>A new local item at <paramref name="path"/> is being uploaded: no placeholder may take its name.</summary>
    internal void Claim(string path)
    {
        lock (_lock) _claims.TryAdd(path, []);
    }

    /// <summary>The claimed item moved (a folder above it was renamed); remote items skipped for it stay skipped.</summary>
    internal void MoveClaim(string from, string to)
    {
        lock (_lock)
        {
            if (from == to || !_claims.Remove(from, out var skipped)) return;
            if (_claims.TryGetValue(to, out var existing)) existing.AddRange(skipped);
            else _claims[to] = skipped;
        }
    }

    /// <summary>The upload of <paramref name="path"/> gave up or the item went away: skipped remote items get their placeholders.</summary>
    internal void ReleaseClaim(string path) => Run(batch =>
    {
        if (_claims.Remove(path, out var skipped)) ReapplySkipped(skipped, null, batch);
    });

    /// <summary>
    /// The new local item at <paramref name="path"/> is now <paramref name="item"/> on the server: stores it with the
    /// given stamps (the file's state when the upload was queued; renamed to the server's name if that differs) and
    /// converts it to an in-sync placeholder. <paramref name="stampsKnown"/> false (the file changed since, or the
    /// uploaded state is unknown): stored as dirty and left a regular file, so Windows never takes content for synced
    /// that is not on the server; its next upload converts it. A placeholder the engine made for the item meanwhile is
    /// removed. Returns the final path, or null when the local item is gone.
    /// </summary>
    /// <param name="keepLocalName">The file moved or was renamed after its request was queued: it keeps its name and
    /// place instead of taking the server's name, and a pending local move to it is stored in the same lock
    /// (<see cref="LocalState.SetPendingMove"/>): until the caller moved the server item and removed it, remote changes
    /// of the item do not move or rename the file.</param>
    internal string? Adopt(string path, ItemRecord item, long mtime, long size, bool stampsKnown, bool keepLocalName = false)
    {
        string? result = null;
        Run(batch =>
        {
            _claims.Remove(path, out var skipped);
            Guard(item.Id, batch, () =>
                result = AdoptLocked(path, item, mtime, size, stampsKnown || item.IsFolder, keepLocalName, batch));
            ReapplySkipped(skipped, item.Id, batch);
        });
        return result;
    }

    private string? AdoptLocked(string path, ItemRecord item, long mtime, long size, bool stampsKnown, bool keepLocalName,
        Batch batch)
    {
        var local = _fs.GetEntry(path);
        if (local is null || local.IsFolder != item.IsFolder) return null;
        if (_state.Get(path) is { ItemId: { } held } && held != item.Id) return null;
        if (_state.GetByItem(item.Id) is { } other && other.Path != path)
        {
            RemoveLocal(other.Path, batch); // dirty: kept as a local-only item
            if (_state.GetByItem(item.Id) is not null) return null;
        }

        var parent = RelPath.Parent(path);
        var name = RelPath.Name(path);
        if (!keepLocalName && WindowsNames.ToServer(name) != item.Name)
        {
            var wanted = AssignName(parent, item.Name, item.Id, path, batch);
            if (wanted != name)
            {
                var to = RelPath.Combine(parent, wanted);
                _ph.Move(path, to);
                if (_state.Get(path) is not null) _state.Rebase(path, to);
                (path, name) = (to, wanted);
            }
        }
        if (stampsKnown && _fs.GetEntry(path) is { } now && (item.IsFolder || (now.ModifiedTicksUtc == mtime && now.Size == size)))
            _ph.ConvertToPlaceholder(path, ToInfo(item, name, ReadOnlySpaces().Contains(item.SpaceId)));
        else (mtime, size) = (-1, -1);
        _state.Upsert(new StateEntry(path, item.Id, name, item.Name, item.IsFolder, item.IsFolder ? 0 : mtime,
            item.IsFolder ? 0 : size, item.IsFolder ? null : item.Version, item.IsFolder));
        _state.Confirm(item.Id);
        if (keepLocalName) _state.SetPendingMove(item.Id, path);
        return path;
    }

    /// <summary>
    /// A content upload of <paramref name="path"/> finished as <paramref name="item"/>. Stores the new version and
    /// the stamps; when the file is still in the uploaded state it is (again) an in-sync placeholder (after a save
    /// pattern it is a regular file). <paramref name="stampsKnown"/> false: the uploaded state is unknown, the file
    /// stays dirty.
    /// </summary>
    internal void CompleteReplace(string path, ItemRecord item, long mtime, long size, bool stampsKnown) => Run(batch =>
        Guard(item.Id, batch, () =>
        {
            var entry = _state.Get(path) is { } e && e.ItemId == item.Id ? e : _state.GetByItem(item.Id);
            if (entry is null || entry.IsFolder) return;
            // The remote change of this version came first and found the file clean (it holds what was uploaded):
            // already applied, with the file's current stamps.
            if (entry.SyncedVersion == item.Version && _fs.GetEntry(entry.Path) is { } same
                && same.ModifiedTicksUtc == entry.LocalMtime && same.Size == entry.LocalSize)
                return;
            var clean = stampsKnown && _fs.GetEntry(entry.Path) is { } local
                && local.ModifiedTicksUtc == mtime && local.Size == size;
            _state.Upsert(entry with
            {
                SyncedVersion = item.Version,
                LocalMtime = stampsKnown ? mtime : -1,
                LocalSize = stampsKnown ? size : -1,
            });
            if (clean)
                _ph.ConvertToPlaceholder(entry.Path, ToInfo(item, entry.LocalName, ReadOnlySpaces().Contains(item.SpaceId)));
        }));

    /// <summary>
    /// The upload of <paramref name="path"/> ran into a conflict: its content is on the server as a conflict copy, so
    /// the file becomes the server's version (<paramref name="item"/>) again, dehydrated (pinned: reloaded). A file
    /// changed since the upload was queued keeps its content and stays dirty (it is uploaded on top).
    /// </summary>
    internal void ReloadFromServer(string path, ItemRecord item, long mtime, long size, bool stampsKnown) => Run(batch =>
        Guard(item.Id, batch, () =>
        {
            var entry = _state.Get(path) is { } e && e.ItemId == item.Id ? e : _state.GetByItem(item.Id);
            if (entry is null || entry.IsFolder) return;
            var local = _fs.GetEntry(entry.Path);
            if (local is null || !stampsKnown || local.ModifiedTicksUtc != mtime || local.Size != size)
            {
                _state.Upsert(entry with { SyncedVersion = item.Version });
                return;
            }
            var info = ToInfo(item, entry.LocalName, ReadOnlySpaces().Contains(item.SpaceId));
            // The provider re-checks the stamps atomically with the dehydration: a save right now keeps its content.
            if (!_ph.ReloadServerVersion(entry.Path, info, mtime, size))
            {
                _state.Upsert(entry with { SyncedVersion = item.Version });
                return;
            }
            var (m, s) = Stamp(entry.Path, info);
            _state.Upsert(entry with { LocalMtime = m, LocalSize = s, SyncedVersion = item.Version });
            if (_runtime.IsPinned(item.Id)) batch.ContentNeeded.Add(entry.Path);
        }));

    /// <summary>
    /// Brings back a tracked item that was deleted locally although that is not allowed (a space folder, an item in a
    /// read-only space, or the server refused): as a placeholder from the mirror (folders: dehydrated, not populated).
    /// </summary>
    internal void RestoreDeleted(string path, string itemId) => Run(batch =>
        Guard(itemId, batch, () =>
        {
            _state.RemoveSubtree(path);
            if (RelPath.Parent(path).Length == 0) ApplySpaces(_runtime.GetSpaceViews(), batch);
            else if (_runtime.GetItem(itemId) is { } item) ApplyUpsert(null, item, ReadOnlySpaces(), batch);
        }));

    /// <summary>Undoes a local rename/move on disk only: <paramref name="diskPath"/> goes back to <paramref name="originalPath"/>.</summary>
    internal void RevertMove(string diskPath, string originalPath)
    {
        lock (_lock) _ph.Move(diskPath, originalPath);
    }

    /// <summary>Is a remote item that would be placed at a claimed path? Then it is skipped (remembered for the claim).</summary>
    private bool SkipClaimed(string parentPath, ItemRecord item)
    {
        if (_claims.Count == 0) return false;
        var key = NameKey.Of(WindowsNames.ToLocal(item.Name));
        foreach (var (path, skipped) in _claims)
        {
            if (RelPath.Parent(path) != parentPath || NameKey.Of(RelPath.Name(path)) != key) continue;
            skipped.Add(item.Id);
            return true;
        }
        return false;
    }

    private void ReapplySkipped(List<string>? skipped, string? adoptedId, Batch batch)
    {
        if (skipped is null) return;
        var readOnly = ReadOnlySpaces();
        foreach (var id in skipped.Distinct(StringComparer.Ordinal))
            if (id != adoptedId && _runtime.GetItem(id) is { } item)
                Guard(id, batch, () => ApplyUpsert(null, item, readOnly, batch));
    }

    private void Run(Action<Batch> work)
    {
        var batch = new Batch();
        try
        {
            lock (_lock) work(batch);
        }
        finally
        {
            Raise(batch);
        }
    }

    // ----- helpers -----

    private HashSet<string> ReadOnlySpaces() =>
        _runtime.GetSpaceViews().Where(v => !v.Space.CanWrite).Select(v => v.Space.Id).ToHashSet(StringComparer.Ordinal);

    private void SetReadOnlyTree(string path, bool readOnly)
    {
        foreach (var e in _state.Subtree(path))
            if (e.ItemId is not null && _fs.GetEntry(e.Path) is not null) _ph.SetReadOnly(e.Path, readOnly);
    }

    private static PlaceholderInfo ToInfo(ItemRecord item, string name, bool readOnly) =>
        new(item.Id, name, item.IsFolder, item.IsFolder ? 0 : item.Size, item.CreatedAt, item.ModifiedAt, readOnly);

    private (long Mtime, long Size) Stamp(string path, PlaceholderInfo info) =>
        _fs.GetEntry(path) is { } e ? (e.ModifiedTicksUtc, e.Size) : (info.ModifiedAt.UtcTicks, info.Size);

    private static bool IsDirty(StateEntry entry, FileEntry local) =>
        !entry.IsFolder && (local.ModifiedTicksUtc != entry.LocalMtime || local.Size != entry.LocalSize);

    private static void Guard(string itemId, Batch batch, Action work)
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            batch.Failures.Add((itemId, ex));
        }
    }

    private void Raise(Batch batch)
    {
        foreach (var (id, ex) in batch.Failures) ApplyFailed?.Invoke(id, ex);
        foreach (var path in batch.ContentNeeded.Distinct(StringComparer.Ordinal)) ContentNeeded?.Invoke(path);
        foreach (var path in batch.LocalMoveWins) LocalMoveWins?.Invoke(path);
    }

    private sealed class Batch
    {
        /// <summary>Items this batch removes that were not removed yet.</summary>
        public HashSet<string> PendingRemovals { get; } = new(StringComparer.Ordinal);
        public List<string> ContentNeeded { get; } = [];
        public List<string> LocalMoveWins { get; } = [];
        /// <summary>The folder <see cref="Populate"/> fills: it has no untracked local children.</summary>
        public string? Populating { get; set; }
        public List<(string ItemId, Exception Error)> Failures { get; } = [];
    }
}
