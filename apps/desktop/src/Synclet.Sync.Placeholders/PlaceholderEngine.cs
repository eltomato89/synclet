using System.Globalization;
using System.Runtime.CompilerServices;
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
/// sibling (case-insensitive) gets <c>" (&lt;last 6 chars of the id&gt;)"</c> before its extension, unless that sibling
/// leaves the name in the same batch (names swapped or rotated): then it is moved to a temporary name first. Placeholders
/// of read-only spaces are read-only; the state applied per space is remembered (<see cref="LocalState.SpaceReadOnly"/>),
/// so a tree is only changed when it changes. A file is dirty when its local mtime or size differs from the remembered
/// values or Windows no longer has it in sync. A removed space's locally changed or new files stay as local files and are reported once
/// (<see cref="LocalProblemCodes.SpaceRemovedLocalFiles"/>).
/// </summary>
/// <remarks>
/// Thread-safe: callbacks and <see cref="PopulateAsync"/> are serialized by one lock. The lock is never held while the
/// server is asked: <see cref="PopulateAsync"/> first lists the folder (warming the mirror), then reads the stored
/// children under the lock, so a change committed in between is either part of that read or delivered afterwards.
/// Provider calls run under the lock (see <see cref="IPlaceholderProvider"/>). Each change is applied on its own and the
/// rest of the batch continues when one fails. A failed item is tried again (the mirror's current state of it) after
/// <see cref="DefaultRetryDelays"/> (a timer of the <see cref="TimeProvider"/>, outside the lock; remembered in
/// <see cref="LocalState.MarkRetry"/>, so a restart tries again too); <see cref="ApplyDeferred"/> tells about each
/// retry, <see cref="ApplyFailed"/> once when they all failed (it goes on at the last delay). Events are raised after the lock was released.
/// <para>
/// Local to remote (<see cref="LocalChangeProcessor"/>) shares the lock and the state. Every provider call is first
/// registered in <see cref="Echoes"/>, so the events Windows reports for it are not taken for user changes. A local
/// file being uploaded as a new item is <i>claimed</i>: a remote item that would get its name is not given a
/// placeholder until the upload adopted the local file (or gave up), so the upload's own echo does not create a
/// second copy next to the file. An item with a pending local move (<see cref="LocalState.PendingMove"/>: its file was
/// renamed or moved while it was uploaded) is not moved or renamed by remote changes until the processor sent the move.
/// </para>
/// </remarks>
public sealed class PlaceholderEngine : ISyncHost, IDisposable
{
    private const int TagLength = 6;

    private readonly ILocalFileSystem _fs;
    private readonly IPlaceholderProvider _ph;
    private readonly LocalState _state;
    private readonly IAccountView _runtime;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    /// <summary>Items whose last apply failed → their pending retry (under the lock).</summary>
    private readonly Dictionary<string, PendingRetry> _retries = new(StringComparer.Ordinal);
    private bool _disposed;
    /// <summary>Folders of removed spaces whose kept content was reported (<see cref="LocalProblemCodes.SpaceRemovedLocalFiles"/>).</summary>
    private readonly HashSet<string> _keptSpaceFolders = new(StringComparer.Ordinal);
    /// <summary>Claimed local paths (new local items being uploaded) → ids of remote items skipped for them.</summary>
    private readonly Dictionary<string, List<string>> _claims = new(StringComparer.Ordinal);
    /// <summary>
    /// Items whose adoption failed → the claimed path of their file: the item is skipped whatever its name (the
    /// rename to the server's name may have failed, the server may have renamed it since).
    /// </summary>
    private readonly Dictionary<string, string> _claimedItems = new(StringComparer.Ordinal);
    /// <summary>
    /// Items deleted on the server whose uploaded file was kept (<see cref="HoldDeleted"/>): when one comes back
    /// (restored from the trash) it gets no placeholder next to that file, the processor takes the file over.
    /// </summary>
    private readonly HashSet<string> _heldDeleted = new(StringComparer.Ordinal);

    /// <summary>Delays of the retries of a failed apply (the last one repeats until it succeeds).</summary>
    public static IReadOnlyList<TimeSpan> DefaultRetryDelays { get; } =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];

    /// <param name="retryDelays">Delays of the retries of a failed apply; <see cref="DefaultRetryDelays"/> when null.</param>
    public PlaceholderEngine(ILocalFileSystem fs, IPlaceholderProvider placeholders, LocalState state, IAccountView runtime,
        TimeProvider? time = null, IReadOnlyList<TimeSpan>? retryDelays = null)
    {
        _fs = fs;
        _state = state;
        _runtime = runtime;
        _time = time ?? TimeProvider.System;
        _retryDelays = retryDelays ?? DefaultRetryDelays;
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

    /// <summary>
    /// A change could not be applied locally (file locked, access denied, any other error) and every retry failed too.
    /// Raised once; it is still tried again at the last delay (and after a restart) until it succeeds
    /// (<see cref="ApplyRecovered"/>). Arguments: item id, the last error.
    /// </summary>
    public event Action<string, Exception>? ApplyFailed;

    /// <summary>A change reported by <see cref="ApplyFailed"/> was applied after all. Argument: item id.</summary>
    public event Action<string>? ApplyRecovered;

    /// <summary>A change could not be applied locally and is tried again. Arguments: item id, the error, the delay.</summary>
    public event Action<string, Exception, TimeSpan>? ApplyDeferred;

    /// <summary>A problem the user should see (<see cref="LocalProblemCodes.SpaceRemovedLocalFiles"/>); raised after the lock was released.</summary>
    public event Action<LocalProblem>? Problem;

    /// <summary>
    /// A remote rename or move of an item was not applied because its pending local move wins (see
    /// <see cref="LocalState.PendingMove"/>). Argument: the local path. Raised after the lock was released.
    /// </summary>
    public event Action<string>? LocalMoveWins;

    /// <summary>
    /// The server deleted these items (a remote change, not a move to another space). Argument: the item id. Raised
    /// after the lock was released.
    /// </summary>
    internal event Action<string>? RemoteDeleted;

    /// <summary>
    /// A remote change renamed or moved a local item: events and uploads of it, or of what is below it, that were not
    /// handled yet name the old path. Arguments: from, to. Raised after the lock was released.
    /// </summary>
    internal event Action<string, string>? Moved;

    /// <summary>An item held with <see cref="HoldDeleted"/> is on the server again. Raised after the lock was released.</summary>
    internal event Action<string>? HeldRestored;

    /// <summary>The spaces were applied (<see cref="OnSpacesChanged"/>); raised after the lock was released.</summary>
    public event Action<IReadOnlyList<SpaceView>>? SpacesApplied;

    /// <summary>
    /// Applies the runtime's current spaces (call once at startup; later updates arrive as callbacks) and schedules the
    /// retries of applies that failed before the last stop. After the sync root was registered again
    /// (<see cref="LocalState.RebuildPending"/>) the local items are brought back first.
    /// </summary>
    public void RefreshSpaces()
    {
        Run(RecoverAside); // before anything compares disk and state (the processor's scan)
        if (_state.RebuildPending) Run(Rebuild);
        OnSpacesChanged(_runtime.GetSpaceViews());
        lock (_lock)
        {
            if (_disposed) return;
            // Entries at a temporary name are always tried again, marked or not.
            foreach (var aside in _state.EntriesNamedLike(AsidePrefix))
                if (aside.ItemId is { } id) _state.MarkRetry(id);
            foreach (var id in _state.Retries())
                if (!_retries.ContainsKey(id)) Arm(id, _retries[id] = new PendingRetry(null));
        }
    }

    /// <summary>
    /// A stop right after <see cref="MoveAside"/> renamed an item on disk, before its entry followed: the entry's path
    /// is missing on disk, which a scan would take for a local delete (sent to the server). The item goes back to its
    /// name when that is free; otherwise its entry follows it to the temporary name. Its retry (marked before the
    /// rename) moves it on.
    /// </summary>
    private void RecoverAside(Batch batch)
    {
        foreach (var id in _state.Retries())
        {
            if (_state.GetByItem(id) is not { } entry || IsAsideName(entry.LocalName)) continue;
            Guard(id, batch, () => RecoverAside(id, entry));
        }
    }

    private void RecoverAside(string id, StateEntry entry)
    {
        var parent = RelPath.Parent(entry.Path);
        var prefix = AsidePrefix + Tag(id);
        var aside = _fs.GetChildren(parent).FirstOrDefault(c =>
        {
            var name = RelPath.Name(c.Path);
            return c.IsFolder == entry.IsFolder && (name == prefix
                || (name.StartsWith(prefix + "-", StringComparison.Ordinal) && name[(prefix.Length + 1)..].All(char.IsAsciiDigit)));
        });
        if (aside is null || _state.Get(aside.Path) is not null) return;
        // Taken meanwhile (e.g. a new file of the user's) or by another entry: it stays aside.
        var key = NameKey.Of(entry.LocalName);
        var free = !_fs.GetChildren(parent).Any(c => NameKey.Of(RelPath.Name(c.Path)) == key)
            && !_state.Children(parent).Any(o => o.Path != entry.Path && NameKey.Of(o.LocalName) == key);
        if (free)
        {
            _ph.Move(aside.Path, entry.Path);
            return;
        }
        _state.Rebase(entry.Path, aside.Path);
        _state.Upsert(_state.Get(aside.Path)! with { LocalName = RelPath.Name(aside.Path) });
    }

    /// <summary>
    /// The sync root was unregistered and registered again with the state kept: online-only items were removed from disk
    /// (not by the user) and the rest became regular items. Missing items get their placeholders again, clean items
    /// become placeholders again; changed files stay as they are (the scan uploads them).
    /// </summary>
    private void Rebuild(Batch batch)
    {
        var readOnlyRoots = _runtime.GetSpaceViews().Where(v => !v.Space.CanWrite).Select(v => v.Space.RootId).ToHashSet(StringComparer.Ordinal);
        foreach (var top in _state.Children(""))
            foreach (var entry in _state.Subtree(top.Path)) // parents first
            {
                // Gone or brought back together with a folder above it; behind a link: the scan handles it.
                if (entry.ItemId is not { } id || _state.Get(entry.Path)?.ItemId != id || _fs.IsLink(entry.Path)) continue;
                Guard(id, batch, () =>
                {
                    if (_fs.GetEntry(entry.Path) is not { } local)
                    {
                        RestoreMissing(entry.Path, id, batch);
                        return;
                    }
                    if (local.IsFolder != entry.IsFolder || (!entry.IsFolder && StampsDiffer(entry, local))) return;
                    var modified = local.IsFolder ? _time.GetUtcNow() : new DateTimeOffset(local.ModifiedTicksUtc, TimeSpan.Zero);
                    _ph.ConvertToPlaceholder(entry.Path, new PlaceholderInfo(id, entry.LocalName, entry.IsFolder, local.Size,
                        modified, modified, top.ItemId is { } root && readOnlyRoots.Contains(root)));
                    if (entry is { IsFolder: true, Populated: false }) _ph.MarkNotPopulated(entry.Path);
                });
            }
        _state.RebuildPending = false; // what failed is remembered for a retry
    }

    /// <summary>Stops the pending retries (they stay remembered for the next start); safe to call more than once.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var retry in _retries.Values) retry.Timer?.Dispose();
            _retries.Clear();
        }
    }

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

        var result = new List<PlaceholderInfo>();
        Run(batch =>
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
                    if (SkipClaimed(folder.Path, child, batch)) return;
                    var (info, entry) = Plan(folder, child, readOnly, batch);
                    _state.Upsert(entry); // Windows creates it from the result
                    _state.MarkUnconfirmed(child.Id);
                    result.Add(info);
                    if (!child.IsFolder && _runtime.IsPinned(child.Id)) batch.ContentNeeded.Add(entry.Path);
                });
        });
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
            try
            {
                if (_state.GetByItem(id) is { } entry && _fs.GetEntry(entry.Path) is null) _state.Remove(entry.Path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Cannot be read: it counts as there.
            }
            _state.Confirm(id);
        }
        if (_state.GetByItem(folderId) is { IsFolder: true } folder) _state.SetPopulated(folder.Path, false);
    });

    // ----- ISyncHost -----

    public void OnSpacesChanged(IReadOnlyList<SpaceView> spaces)
    {
        Run(batch => ApplySpaces(spaces, batch));
        SpacesApplied?.Invoke(spaces);
    }

    public void OnRemoteChanged(IReadOnlyList<ItemChange> changes) => Run(batch =>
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
                if (!upserted.Contains(gone.Id))
                {
                    batch.PendingRemovals.Add(gone.Id);
                    batch.Deleted.Add(gone.Id);
                }
            }
        // Items that leave their place in this batch: a name they hold is free for the others (swaps).
        foreach (var c in changes)
            if (c.New is { } now && Vacates(now)) batch.Vacating.Add(now.Id);
        // Names the server no longer uses, also when the local side is done already (the user's own rename or delete).
        foreach (var c in changes)
            if (c.Old is { ParentId: { } folder } before
                && (c.New is not { } after || after.ParentId != folder || after.Name != before.Name))
                batch.Freed.Add((folder, NameKey.Of(WindowsNames.ToLocal(before.Name))));
        foreach (var c in changes)
        {
            if (c.New is { } now)
            {
                batch.Vacating.Remove(now.Id);
                var old = c.Old ?? deleted.GetValueOrDefault(now.Id);
                Guard(now.Id, batch, () => ApplyUpsert(old, now, readOnly, batch), old);
            }
            else if (c.Old is { } gone && batch.PendingRemovals.Remove(gone.Id))
                Guard(gone.Id, batch, () => RemoveItem(gone.Id, batch));
        }
    });

    /// <summary>
    /// Applies the removal of an item the server no longer has (it is not in the mirror) again, e.g. after its local
    /// removal failed because a program held the file open. Does nothing when the mirror has the item again or nothing
    /// is shown for it. A failure is retried like any other.
    /// </summary>
    public void RemoveGone(string itemId) => Run(batch =>
    {
        if (_runtime.GetItem(itemId) is not null) return;
        Guard(itemId, batch, () => RemoveItem(itemId, batch));
    });

    // ----- spaces -----

    private void ApplySpaces(IReadOnlyList<SpaceView> spaces, Batch batch)
    {
        var wanted = spaces.Select(v => v.Space.RootId).ToHashSet(StringComparer.Ordinal);
        _state.RetainSpaces(spaces.Select(v => v.Space.Id).ToHashSet(StringComparer.Ordinal));
        foreach (var top in _state.Children(""))
            if (top.ItemId is not null && !wanted.Contains(top.ItemId))
                Guard(top.ItemId, batch, () =>
                {
                    // What stays is local only from now on (not tracked as the space any more): reported this once.
                    if (RemoveLocal(top.Path, batch)) return;
                    _keptSpaceFolders.Add(top.Path);
                    ReportKept(top.Path, batch);
                });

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
                    if (_state.SpaceReadOnly(space.Id) != readOnly)
                        SetReadOnlyTree(_state.GetByItem(space.RootId)!.Path, readOnly);
                }
                _state.SetSpaceReadOnly(space.Id, readOnly);
            });
        }
    }

    /// <summary>Reports the local-only files (and empty folders) left below a removed space's folder.</summary>
    private void ReportKept(string path, Batch batch)
    {
        var kept = _state.Subtree(path).Where(e => e.ItemId is null).ToList();
        var parents = kept.Select(e => RelPath.Parent(e.Path)).ToHashSet(StringComparer.Ordinal);
        foreach (var e in kept)
            if (!e.IsFolder || !parents.Contains(e.Path))
                batch.Problems.Add(new LocalProblem(e.Path, LocalProblemCodes.SpaceRemovedLocalFiles));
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
            if (!parentShown || SkipClaimed(parent!.Path, item, batch)) return;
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
                && (WindowsNames.ToServer(RelPath.Name(target)) == item.Name || IsLocalNameOf(RelPath.Name(target), item.Name, item.Id));
            if (old is not null && (old.ParentId != item.ParentId || old.Name != item.Name) && !toTarget
                && batch.Retrying != item.Id) // told when the change came, not again by its retry
                batch.LocalMoveWins.Add(entry.Path);
        }
        else
        {
            if (!parentShown)
            {
                RemoveLocal(Unaside(entry, batch).Path, batch);
                return;
            }
            if (RelPath.Parent(entry.Path) != parent!.Path || entry.ServerName != item.Name || IsAsideName(entry.LocalName)
                || CanDropTag(entry, batch))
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
            Frees(entry, batch);
            if (!IsAsideName(entry.LocalName)) batch.Moved.Add((entry.Path, path));
        }
        var renamed = _state.Get(path)! with { LocalName = name, ServerName = serverName };
        _state.Upsert(renamed);
        return renamed;
    }

    private void RemoveItem(string itemId, Batch batch)
    {
        if (_state.GetByItem(itemId) is not { } entry) return;
        Frees(entry, batch);
        RemoveLocal(Unaside(entry, batch).Path, batch);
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
        // A link in it (never entered) keeps the folder, like a local-only item.
        var hasLinks = _fs.HasLinks(path);
        if (entry is { IsFolder: true, Populated: false, ItemId: not null } && !hasLinks)
        {
            _ph.Delete(path);
            _state.RemoveSubtree(path);
            return true;
        }

        var empty = !hasLinks;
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
        for (var n = 1; ; n++)
        {
            var candidate = Tagged(local, Tag(itemId), n);
            if (IsFree(parentPath, candidate, selfPath, batch)) return candidate;
        }
    }

    /// <summary><paramref name="localName"/> with the id tag (and from the second try on a number) before its extension.</summary>
    private static string Tagged(string localName, string tag, int n)
    {
        var (stem, ext) = ConflictNames.Split(localName);
        var suffix = n == 1 ? $" ({tag})" : $" ({tag} {n})";
        var max = WindowsNames.MaxComponentLength - suffix.Length;
        var end = WindowsNames.Cut(ext, max);
        // Again through ToLocal: a cut extension can end with a space.
        return WindowsNames.ToLocal(WindowsNames.Cut(stem, max - end.Length) + suffix + end);
    }

    /// <summary>The name of <paramref name="entry"/> becomes free: a sibling with an id tag may want it (<see cref="DropTags"/>).</summary>
    private void Frees(StateEntry entry, Batch batch)
    {
        if (!IsAsideName(entry.LocalName) && _state.Get(RelPath.Parent(entry.Path)) is { ItemId: { } folder })
            batch.Freed.Add((folder, NameKey.Of(entry.LocalName)));
    }

    /// <summary>After a batch: items that got an id tag because their name was taken take the plain name once it is free.</summary>
    private void DropTags(Batch batch)
    {
        foreach (var (folderId, key) in batch.Freed.ToList())
        {
            if (_state.GetByItem(folderId) is not { IsFolder: true } folder) continue;
            foreach (var e in _state.Children(folder.Path))
                if (e.ItemId is { } id && NameKey.Of(WindowsNames.ToLocal(e.ServerName)) == key && _state.PendingMove(id) is null)
                    Guard(id, batch, () =>
                    {
                        if (CanDropTag(e, batch)) Rename(e, folder.Path, e.ServerName, id, batch);
                    });
        }
    }

    /// <summary>
    /// Has <paramref name="entry"/> an id tag it no longer needs? Not while something at or below it is changed or being
    /// uploaded: that upload reads the file at its current path.
    /// </summary>
    private bool CanDropTag(StateEntry entry, Batch batch)
    {
        if (entry.ItemId is not { } id || !IsTagged(entry.LocalName, entry.ServerName, id)) return false;
        var wanted = WindowsNames.ToLocal(entry.ServerName);
        var parent = RelPath.Parent(entry.Path);
        if (parent == batch.Populating) return false; // its untracked files are not known now
        if (_claims.Keys.Any(claimed => RelPath.IsSameOrDescendant(claimed, entry.Path))) return false;
        try
        {
            if (_state.Subtree(entry.Path).Any(e => e.ItemId is null
                    || _fs.GetEntry(e.Path) is not { } local // deleted or renamed by the user, not handled yet
                    || IsDirty(e, local))) return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // cannot be read: it may be changed
        }
        return IsFree(parent, wanted, entry.Path, batch);
    }

    /// <summary>Is <paramref name="localName"/> the mapped <paramref name="serverName"/> with the id tag of <paramref name="id"/>?</summary>
    internal static bool IsTagged(string localName, string serverName, string id)
    {
        var start = $" ({Tag(id)}";
        var at = localName.LastIndexOf(start, StringComparison.Ordinal);
        if (at < 0) return false;
        var rest = localName[(at + start.Length)..];
        var close = rest.IndexOf(')');
        if (close < 0) return false;
        var n = 1; // "" or " 2"
        if (close > 0 && (rest[0] != ' ' || !int.TryParse(rest.AsSpan(1, close - 1), NumberStyles.None, CultureInfo.InvariantCulture, out n)))
            return false;
        return localName == Tagged(WindowsNames.ToLocal(serverName), Tag(id), n);
    }

    /// <summary>Is <paramref name="localName"/> how the item <paramref name="serverName"/> is named here (mapped, maybe with its id tag)?</summary>
    internal static bool IsLocalNameOf(string localName, string serverName, string id) =>
        localName == WindowsNames.ToLocal(serverName) || IsTagged(localName, serverName, id);

    private bool IsFree(string parentPath, string name, string? selfPath, Batch batch)
    {
        var key = NameKey.Of(name);
        bool Clashes(string path) => path != selfPath && NameKey.Of(RelPath.Name(path)) == key;

        foreach (var sibling in _state.Children(parentPath).Where(e => Clashes(e.Path)))
        {
            if (sibling.ItemId is not null && batch.Vacating.Remove(sibling.ItemId))
            {
                MoveAside(sibling, batch); // its own change moves it on later in this batch
                continue;
            }
            if (sibling.ItemId is null || !batch.PendingRemovals.Remove(sibling.ItemId)) return false;
            RemoveLocal(sibling.Path, batch);
            if (_state.Get(sibling.Path) is not null) return false;
        }
        if (_fs.IsLink(RelPath.Combine(parentPath, name))) return false;
        // The folder being populated is not enumerated (on Windows that would ask for its placeholders again).
        // Only untracked disk siblings count here; stored ones were checked above.
        if (parentPath == batch.Populating) return true;
        return !MatchChildren(parentPath).Any(m => m.Stored is null && NameKey.Of(RelPath.Name(m.Disk.Path)) == key
            && !string.Equals(m.Disk.Path, selfPath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Will the upsert of <paramref name="item"/> move its local item away from its current name (another folder or
    /// another name key)? Not when a pending local move keeps it or its new folder is not shown (then it is removed).
    /// </summary>
    private bool Vacates(ItemRecord item)
    {
        if (item.ParentId is null || _state.GetByItem(item.Id) is not { } entry || _state.PendingMove(item.Id) is not null)
            return false;
        if (_state.GetByItem(item.ParentId) is not { IsFolder: true, Populated: true } parent) return false;
        return RelPath.Parent(entry.Path) != parent.Path
            || NameKey.Of(entry.LocalName) != NameKey.Of(WindowsNames.ToLocal(item.Name));
    }

    /// <summary>
    /// Moves <paramref name="entry"/> to a free temporary name in its folder, freeing its name for a sibling; its own
    /// change later in the batch moves it on. Remembered for a retry until then, so it never stays at that name (a
    /// stop in between, a failure of its change).
    /// </summary>
    private void MoveAside(StateEntry entry, Batch batch)
    {
        var parent = RelPath.Parent(entry.Path);
        var id = entry.ItemId!;
        var tag = Tag(id);
        var children = _state.Children(parent);
        string name;
        for (var n = 1; ; n++)
        {
            name = AsidePrefix + tag + (n == 1 ? "" : $"-{n}");
            var key = NameKey.Of(name);
            if (children.All(e => NameKey.Of(e.LocalName) != key) && _fs.GetEntry(RelPath.Combine(parent, name)) is null) break;
        }
        _state.MarkRetry(id);
        batch.MovedAside.Add(id);
        var path = RelPath.Combine(parent, name);
        if (_fs.GetEntry(entry.Path) is not null) _ph.Move(entry.Path, path);
        _state.Rebase(entry.Path, path);
        _state.Upsert(_state.Get(path)! with { LocalName = name });
    }

    /// <summary>Temporary names of <see cref="MoveAside"/>; ignored names (<see cref="IgnoreRules.IsIgnored"/>), never uploaded.</summary>
    private const string AsidePrefix = ".synclet-tmp-swap-";

    private static bool IsAsideName(string name) => name.StartsWith(AsidePrefix, StringComparison.Ordinal);

    /// <summary>The last characters of an item id, as used in names (suffixes, temporary names).</summary>
    private static string Tag(string itemId) =>
        WindowsNames.ToLocal(itemId.Length <= TagLength ? itemId : itemId[^TagLength..]);

    /// <summary>
    /// An entry at a temporary name that is about to be removed goes back to its server name first: what is kept of
    /// it (a dirty file) must not stay at an ignored name.
    /// </summary>
    private StateEntry Unaside(StateEntry entry, Batch batch) =>
        IsAsideName(entry.LocalName) && entry.ItemId is { } id
            ? Rename(entry, RelPath.Parent(entry.Path), entry.ServerName, id, batch)
            : entry;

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

    /// <summary>
    /// Is <paramref name="path"/> (in) the kept folder of a space removed while this engine ran? Its content was
    /// reported already (<see cref="LocalProblemCodes.SpaceRemovedLocalFiles"/>).
    /// </summary>
    internal bool IsInRemovedSpaceFolder(string path)
    {
        lock (_lock) return _keptSpaceFolders.Any(folder => RelPath.IsSameOrDescendant(path, folder));
    }

    /// <summary>A new local item at <paramref name="path"/> is being uploaded: no placeholder may take its name.</summary>
    /// <param name="itemId">The server item the local item already is (its adoption failed): skipped under any name.</param>
    internal void Claim(string path, string? itemId = null)
    {
        lock (_lock)
        {
            _claims.TryAdd(path, []);
            if (itemId is not null) _claimedItems[itemId] = path;
        }
    }

    /// <summary>
    /// The server deleted <paramref name="itemId"/>, whose uploaded file stays here as a local file: if the item comes
    /// back, it is not given a second file but reported (<see cref="HeldRestored"/>).
    /// </summary>
    internal void HoldDeleted(string itemId)
    {
        lock (_lock) _heldDeleted.Add(itemId);
    }

    /// <summary>The held item's file at <paramref name="path"/> is taken over again: claimed for it like a failed adoption.</summary>
    internal void ClaimRestored(string path, string itemId)
    {
        lock (_lock)
        {
            Claim(path, itemId);
            _claims[path].Add(itemId); // gets its placeholder should the claim be released
            _heldDeleted.Remove(itemId);
        }
    }

    /// <summary>The kept file is gone or became an item of its own: the held item, if it is back, gets its placeholder.</summary>
    internal void ReleaseDeleted(string itemId) => Run(batch =>
    {
        if (_heldDeleted.Remove(itemId)) ReapplySkipped([itemId], null, batch);
    });

    /// <summary>The claimed item moved (a folder above it was renamed); remote items skipped for it stay skipped.</summary>
    internal void MoveClaim(string from, string to)
    {
        lock (_lock)
        {
            if (from == to || !_claims.Remove(from, out var skipped)) return;
            foreach (var (id, path) in _claimedItems.ToList())
                if (path == from) _claimedItems[id] = to;
            if (_claims.TryGetValue(to, out var existing)) existing.AddRange(skipped);
            else _claims[to] = skipped;
        }
    }

    /// <summary>The upload of <paramref name="path"/> gave up or the item went away: skipped remote items get their placeholders.</summary>
    internal void ReleaseClaim(string path) => Run(batch =>
    {
        foreach (var (id, claimed) in _claimedItems.ToList())
            if (claimed == path) _claimedItems.Remove(id);
        if (_claims.Remove(path, out var skipped)) ReapplySkipped(skipped, null, batch);
    });

    /// <summary>
    /// The new local item at <paramref name="path"/> is now <paramref name="item"/> on the server: stores it with the
    /// given stamps (the file's state when the upload was queued; renamed to the server's name if that differs) and
    /// converts it to an in-sync placeholder. <paramref name="stampsKnown"/> false (the file changed since, or the
    /// uploaded state is unknown): stored as dirty and left a regular file, so Windows never takes content for synced
    /// that is not on the server; its next upload converts it. A placeholder the engine made for the item meanwhile is
    /// removed. <see cref="AdoptOutcome.Path"/>: the final path, or null when the local item is gone (or held by
    /// another item). A failure is not retried by the engine: the local item stays the caller's, claimed at the path
    /// it got to (<see cref="AdoptOutcome.ClaimPath"/>, after a rename to the server's name), and the caller adopts
    /// it again later.
    /// </summary>
    /// <param name="keepLocalName">The file moved or was renamed after its request was queued: it keeps its name and
    /// place instead of taking the server's name, and a pending local move to it is stored in the same lock
    /// (<see cref="LocalState.SetPendingMove"/>): until the caller moved the server item and removed it, remote changes
    /// of the item do not move or rename the file.</param>
    internal AdoptOutcome Adopt(string path, ItemRecord item, long mtime, long size, bool stampsKnown, bool keepLocalName = false)
    {
        string? result = null;
        Exception? error = null;
        var at = new StrongBox<string>(path);
        Run(batch =>
        {
            _claims.Remove(path, out var skipped);
            _claimedItems.Remove(item.Id);
            try
            {
                result = AdoptLocked(at, item, mtime, size, stampsKnown || item.IsFolder, keepLocalName, batch);
            }
            catch (Exception e)
            {
                // Claimed again where the file is now, and by its item: no placeholder may appear next to it (under
                // any name) while the caller retries.
                error = e;
                _claims[at.Value!] = skipped ?? [];
                _claimedItems[item.Id] = at.Value!;
                return;
            }
            // Adopted as uploaded; the server may have more by now (a newer version, another name or place): applied
            // like any remote change, so a clean file is reloaded and a changed one stays dirty on the uploaded base.
            if (result is not null && _runtime.GetItem(item.Id) is { } now
                && (now.Version != item.Version || now.ParentId != item.ParentId || now.Name != item.Name || now.SpaceId != item.SpaceId))
            {
                Guard(item.Id, batch, () => ApplyUpsert(item, now, ReadOnlySpaces(), batch), item);
                result = _state.GetByItem(item.Id)?.Path;
            }
            ReapplySkipped(skipped, item.Id, batch);
        });
        return new AdoptOutcome(result, error, at.Value!);
    }

    /// <param name="at">The local item's path; follows the rename to the server's name (also when a later step fails).</param>
    private string? AdoptLocked(StrongBox<string> at, ItemRecord item, long mtime, long size, bool stampsKnown, bool keepLocalName,
        Batch batch)
    {
        var path = at.Value!;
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
                at.Value = to;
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
                && IsUnchanged(entry, same))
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
        Guard(itemId, batch, () => RestoreMissing(path, itemId, batch)));

    private void RestoreMissing(string path, string itemId, Batch batch)
    {
        // Back already: a delete refused with 412 applied the server's state first.
        if (_state.GetByItem(itemId) is { } back && _fs.GetEntry(back.Path) is not null && _fs.GetItemId(back.Path) == itemId) return;
        _state.RemoveSubtree(path);
        _state.RemovePendingMove(itemId);
        if (RelPath.Parent(path).Length == 0) ApplySpaces(_runtime.GetSpaceViews(), batch);
        else if (_runtime.GetItem(itemId) is { } item) ApplyUpsert(null, item, ReadOnlySpaces(), batch);
    }

    /// <summary>
    /// The server refused the pending local move of <paramref name="itemId"/> for good: its local item goes back to the
    /// server's name and place. (Call after the pending move was removed.)
    /// </summary>
    internal void RestorePlace(string itemId) => Run(batch =>
        Guard(itemId, batch, () =>
        {
            if (_state.GetByItem(itemId) is not { } entry || _runtime.GetItem(itemId) is not { ParentId: { } parentId } item) return;
            if (_state.GetByItem(parentId) is { IsFolder: true, Populated: true } parent) Rename(entry, parent.Path, item.Name, itemId, batch);
            else ApplyUpsert(null, item, ReadOnlySpaces(), batch);
        }));

    /// <summary>Undoes a local rename/move on disk only: <paramref name="diskPath"/> goes back to <paramref name="originalPath"/>.</summary>
    internal void RevertMove(string diskPath, string originalPath)
    {
        lock (_lock)
        {
            _ph.Move(diskPath, originalPath);
            MarkMoved(originalPath);
        }
    }

    /// <summary>Is a remote item that would be placed at a claimed path? Then it is skipped (remembered for the claim).</summary>
    private bool SkipClaimed(string parentPath, ItemRecord item, Batch batch)
    {
        if (_heldDeleted.Contains(item.Id))
        {
            batch.HeldRestored.Add(item.Id);
            return true;
        }
        if (_claims.Count == 0) return false;
        if (_claimedItems.TryGetValue(item.Id, out var claimedPath) && _claims.TryGetValue(claimedPath, out var byItem))
        {
            byItem.Add(item.Id);
            return true;
        }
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

    /// <summary>Runs <paramref name="work"/> under the lock, schedules retries of what failed, then raises the events.</summary>
    private void Run(Action<Batch> work)
    {
        var batch = new Batch();
        try
        {
            lock (_lock)
            {
                try
                {
                    work(batch);
                    DropTags(batch);
                }
                finally
                {
                    ScheduleRetries(batch);
                }
            }
        }
        finally
        {
            Raise(batch);
        }
    }

    // ----- retries -----

    /// <summary>
    /// Under the lock, after a batch: a failed item gets a retry (unless one is pending: it applies the current state
    /// anyway). The retry's own item is rescheduled with the next delay (after the last: reported once, then tried
    /// at that delay for good), or done.
    /// </summary>
    private void ScheduleRetries(Batch batch)
    {
        var failed = new Dictionary<string, (Exception Error, ItemRecord? Old)>(StringComparer.Ordinal);
        foreach (var (id, error, old) in batch.Failures) failed.TryAdd(id, (error, old));

        foreach (var (id, (error, old)) in failed)
        {
            if (id == batch.Retrying) continue;
            if (_retries.TryGetValue(id, out var pending))
            {
                pending.Old ??= old;
                continue;
            }
            if (_retryDelays.Count == 0)
            {
                _state.ClearRetry(id);
                batch.GivenUp.Add((id, error));
                continue;
            }
            _state.MarkRetry(id);
            if (_disposed) continue; // tried at the next start
            var retry = _retries[id] = new PendingRetry(old);
            Arm(id, retry);
            batch.Deferred.Add((id, error, _retryDelays[0]));
        }
        // Moved to a temporary name and moved on since: nothing left to repair.
        foreach (var id in batch.MovedAside)
            if (!failed.ContainsKey(id) && !_retries.ContainsKey(id)) _state.ClearRetry(id);

        if (batch.Retrying is not { } retried || !_retries.TryGetValue(retried, out var current)) return;
        if (!failed.TryGetValue(retried, out var failure))
        {
            _retries.Remove(retried);
            _state.ClearRetry(retried);
            if (current.Reported) batch.Recovered.Add(retried);
        }
        else if (++current.Attempt >= _retryDelays.Count)
        {
            // Never dropped: the item would stay on its old state without anyone knowing (a document open for hours).
            // Told once, then tried again at the longest delay for good.
            if (!current.Reported) batch.GivenUp.Add((retried, failure.Error));
            current.Reported = true;
            current.Attempt = _retryDelays.Count - 1;
            Arm(retried, current);
        }
        else
        {
            Arm(retried, current);
            batch.Deferred.Add((retried, failure.Error, _retryDelays[current.Attempt]));
        }
    }

    private void Arm(string itemId, PendingRetry retry)
    {
        retry.Timer?.Dispose();
        retry.Timer = _time.CreateTimer(_ => RetryNow(itemId, retry), null, _retryDelays[retry.Attempt], Timeout.InfiniteTimeSpan);
    }

    /// <summary>A retry's timer (outside the lock): applies the mirror's current state of the item again.</summary>
    private void RetryNow(string itemId, PendingRetry retry)
    {
        try
        {
            Run(batch =>
            {
                if (_disposed || !_retries.TryGetValue(itemId, out var current) || current != retry) return;
                batch.Retrying = itemId;
                retry.Timer?.Dispose();
                retry.Timer = null;
                Reapply(itemId, retry.Old, batch);
            });
        }
        catch (Exception e)
        {
            // A timer thread must not throw (e.g. the state was closed while stopping); the mark stays for the next start.
            try
            {
                if (!_disposed) ApplyFailed?.Invoke(itemId, e);
            }
            catch (Exception)
            {
                // A faulty handler must not end the process either.
            }
        }
    }

    /// <summary>Applies the mirror's current state of <paramref name="itemId"/>; any error counts as a failure of it.</summary>
    private void Reapply(string itemId, ItemRecord? old, Batch batch) => Guard(itemId, batch, () =>
    {
        var views = _runtime.GetSpaceViews();
        // A space folder (added, renamed, read-only changed or removed) follows the space list.
        if (views.Any(v => v.Space.RootId == itemId) || _state.GetByItem(itemId) is { } e && RelPath.Parent(e.Path).Length == 0)
        {
            ApplySpaces(views, batch);
            return;
        }
        if (_runtime.GetItem(itemId) is not { } item)
        {
            RemoveItem(itemId, batch);
            return;
        }
        // A file whose adoption failed is claimed (the processor retries it): SkipClaimed keeps it from a second copy.
        var readOnlySpaces = ReadOnlySpaces();
        ApplyUpsert(old, item, readOnlySpaces, batch);
        // The old record is unknown after a restart: a move between spaces may have changed the read-only state.
        if (old is null && item.ParentId is not null && _state.GetByItem(itemId) is { } entry && _fs.GetEntry(entry.Path) is not null)
            SetReadOnlyTree(entry.Path, readOnlySpaces.Contains(item.SpaceId));
    }, old);



    private sealed class PendingRetry(ItemRecord? old)
    {
        /// <summary>The change's old record, when known (a move between spaces changes the read-only state).</summary>
        public ItemRecord? Old { get; set; } = old;
        /// <summary>Retries that failed so far; the next one waits <c>_retryDelays[Attempt]</c>.</summary>
        public int Attempt { get; set; }
        public ITimer? Timer { get; set; }
        /// <summary>Its failure was reported (<see cref="ApplyFailed"/>); it is still tried again.</summary>
        public bool Reported { get; set; }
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

    private bool IsDirty(StateEntry entry, FileEntry local) => !entry.IsFolder && !IsUnchanged(entry, local);

    /// <summary>
    /// Does the file hold what was last synced? Its time and size are the remembered ones, and it is still the item's
    /// placeholder that nothing wrote to (a write that keeps time and size only clears the in-sync state). Content that is
    /// not here cannot have been changed here.
    /// </summary>
    internal bool IsUnchanged(StateEntry entry, FileEntry local) =>
        !StampsDiffer(entry, local) && _fs.GetItemId(entry.Path) == entry.ItemId
        && (_fs.IsInSync(entry.Path) || _fs.IsOnlineOnly(entry.Path));

    private static bool StampsDiffer(StateEntry entry, FileEntry local) =>
        local.ModifiedTicksUtc != entry.LocalMtime || local.Size != entry.LocalSize;

    /// <summary>
    /// A rename or move clears the in-sync state of an item, but not its content: an item that is otherwise unchanged is
    /// marked in sync again, or it could never be updated or freed any more (call under the engine lock).
    /// </summary>
    internal void MarkMoved(string path)
    {
        if (_state.Get(path) is not { ItemId: { } id } entry || _fs.GetEntry(path) is not { } local) return;
        if (!entry.IsFolder && StampsDiffer(entry, local)) return;
        if (_fs.GetItemId(path) == id && !_fs.IsInSync(path)) _ph.SetInSync(path, true);
    }

    private static void Guard(string itemId, Batch batch, Action work, ItemRecord? old = null)
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            batch.Failures.Add((itemId, ex, old));
        }
    }

    private void Raise(Batch batch)
    {
        foreach (var (id, ex, delay) in batch.Deferred) ApplyDeferred?.Invoke(id, ex, delay);
        foreach (var (id, ex) in batch.GivenUp) ApplyFailed?.Invoke(id, ex);
        foreach (var id in batch.Recovered) ApplyRecovered?.Invoke(id);
        foreach (var problem in batch.Problems) Problem?.Invoke(problem);
        foreach (var path in batch.ContentNeeded.Distinct(StringComparer.Ordinal)) ContentNeeded?.Invoke(path);
        foreach (var path in batch.LocalMoveWins) LocalMoveWins?.Invoke(path);
        foreach (var id in batch.Deleted) RemoteDeleted?.Invoke(id);
        foreach (var id in batch.HeldRestored) HeldRestored?.Invoke(id);
        foreach (var (from, to) in batch.Moved) Moved?.Invoke(from, to);
    }

    private sealed class Batch
    {
        /// <summary>Items this batch removes that were not removed yet.</summary>
        public HashSet<string> PendingRemovals { get; } = new(StringComparer.Ordinal);
        public List<string> ContentNeeded { get; } = [];
        public List<string> LocalMoveWins { get; } = [];
        /// <summary>The folder <see cref="Populate"/> fills: it has no untracked local children.</summary>
        public string? Populating { get; set; }
        public List<(string ItemId, Exception Error, ItemRecord? Old)> Failures { get; } = [];
        /// <summary>Items whose upsert comes later in this batch and moves them away from their name.</summary>
        public HashSet<string> Vacating { get; } = new(StringComparer.Ordinal);
        /// <summary>Items moved to a temporary name (<see cref="MoveAside"/>).</summary>
        public List<string> MovedAside { get; } = [];
        /// <summary>The item this batch retries, or null.</summary>
        public string? Retrying { get; set; }
        public List<(string ItemId, Exception Error, TimeSpan Delay)> Deferred { get; } = [];
        public List<(string ItemId, Exception Error)> GivenUp { get; } = [];
        /// <summary>Items reported by <see cref="ApplyFailed"/> before whose apply succeeded now.</summary>
        public List<string> Recovered { get; } = [];
        public List<LocalProblem> Problems { get; } = [];
        public List<string> Deleted { get; } = [];
        public List<(string From, string To)> Moved { get; } = [];
        /// <summary>Held items (<see cref="HoldDeleted"/>) that are on the server again.</summary>
        public HashSet<string> HeldRestored { get; } = new(StringComparer.Ordinal);
        /// <summary>Names that became free: the folder's item id and the name key.</summary>
        public HashSet<(string FolderId, string Key)> Freed { get; } = [];
    }
}

/// <summary>
/// Result of <see cref="PlaceholderEngine.Adopt"/>: the final path (null: nothing adopted), the error of a failed
/// adoption, and where the local item is claimed then.
/// </summary>
internal readonly record struct AdoptOutcome(string? Path, Exception? Error, string ClaimPath);
