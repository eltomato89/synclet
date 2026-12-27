using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.Naming;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Core.Engine;

/// <summary>
/// The lazy mirror of one account: folders are listed from the server on first access and then kept current from
/// each space's change journal (SYNC_API §4.6, §5). Only items below listed folders are stored; everything the
/// mirror learns from the server is reported to the <see cref="ISyncHost"/> after it was committed.
/// </summary>
/// <remarks>
/// Thread-safe. Listings (platform callbacks) hold a shared gate from their first request to their commit and may run
/// concurrently. Drains are serialized among themselves and fetch without the gate; only their apply transaction
/// (and a space reload) takes the gate exclusively, so a drain never applies while a listing is in flight (it would
/// drop changes for the folder being listed) and re-checks the listed state at apply time. Concurrent first listings
/// of the same folder share one load. Host notifications are queued in commit order and delivered after the gate is
/// released, one at a time, so callbacks may call back into this class.
/// </remarks>
public sealed class MirrorSync
{
    /// <summary>At most this many unknown parents are fetched at once after a drain round.</summary>
    public const int MaxParallelFetches = 8;

    /// <summary>A skipped id whose refetch failed in this many drains is given up (<see cref="RefetchAbandoned"/>).</summary>
    public const int MaxRefetchAttempts = 5;

    private readonly ISyncApi _api;
    private readonly SyncStateDb _db;
    private readonly ISyncHost _host;
    private readonly ReadWriteGate _gate = new();
    private readonly SemaphoreSlim _drainLock = new(1, 1);
    private readonly ConcurrentQueue<Action> _outbox = new();
    private readonly object _commitLock = new();
    private int _delivering;
    private readonly SemaphoreSlim _cursorInit = new(1, 1);
    private readonly Dictionary<string, Task<IReadOnlyList<ItemRecord>>> _loads = new(StringComparer.Ordinal);
    private readonly object _viewLock = new();
    private CultureInfo _ui = CultureInfo.CurrentUICulture;
    private List<string> _spaceOrder = [];
    // Local writes (ApplyAsync) by id, with the write generation; guarded by _commitLock.
    private readonly Dictionary<string, long> _written = new(StringComparer.Ordinal);
    private long _writeGen;
    // Ids a drain skipped whose refetch has not resolved yet (failed, 503, cancelled, or written locally again), with
    // the space they were skipped in and their failed attempts; later drains of that space refetch them. Entries of
    // spaces that are no longer stored are dropped. Guarded by _commitLock.
    private readonly Dictionary<string, PendingRefetch> _pendingRefetch = new(StringComparer.Ordinal);
    // Changes an earlier run committed but its host did not take (ReplayPending); guarded by _commitLock.
    private IReadOnlyList<(long Seq, string ItemId, ItemRecord? Old)> _unreported;

    private sealed class PendingRefetch(string spaceId)
    {
        public string SpaceId { get; set; } = spaceId;
        public int Failures { get; set; }
    }

    public MirrorSync(ISyncApi api, SyncStateDb db, ISyncHost host)
    {
        _api = api;
        _db = db;
        _host = host;
        _unreported = db.GetPendingChanges();
    }

    /// <summary>
    /// An <see cref="ISyncHost"/> callback threw (raised on the delivering thread). The mirror state is committed
    /// either way; remote changes are reported again after the next start (<see cref="ReplayPending"/>).
    /// </summary>
    public event Action<Exception>? HostCallbackFailed;

    /// <summary>
    /// The refetch of a skipped id (the item id) failed in <see cref="MaxRefetchAttempts"/> drains and was given up;
    /// the id's next journal entry corrects it. Raised on the delivering thread, like host notifications.
    /// </summary>
    public event Action<string, Exception>? RefetchAbandoned;

    /// <summary>
    /// Reports the remote changes again that an earlier run committed (their journal entries will not come again) but
    /// whose host callback did not finish: the process ended in between, or the callback threw. Each item once, from
    /// the state before its first such change to its current one. Call once at startup, when the host is ready.
    /// </summary>
    public void ReplayPending()
    {
        lock (_commitLock)
        {
            if (_unreported.Count == 0) return;
            var changes = new List<ItemChange>();
            // In the order of the latest entries, like a coalesced journal (parents before their children).
            foreach (var entries in _unreported.GroupBy(u => u.ItemId, StringComparer.Ordinal).OrderBy(g => g.Last().Seq))
            {
                var old = entries.First().Old;
                var now = _db.GetItem(entries.Key);
                if (old is not null || now is not null) changes.Add(new ItemChange(old, now));
            }
            var (first, last) = (_unreported[0].Seq, _unreported[^1].Seq);
            _unreported = [];
            if (changes.Count == 0) _db.RemovePendingChanges(first, last);
            else Enqueue(changes, first, last);
        }
        Deliver();
    }

    // ----- listing -----

    /// <summary>
    /// The children of a folder (or space root). From the database when the folder is listed; otherwise every page is
    /// loaded, the stored children are replaced and the folder is marked listed. The first listing in a space stores
    /// the space's cursor (taken before the first page) so the following drains miss nothing.
    /// </summary>
    public async Task<IReadOnlyList<ItemRecord>> ListChildrenAsync(string folderId, CancellationToken ct = default)
    {
        if (_db.GetItem(folderId) is { Listed: true }) return _db.GetChildren(folderId);
        Task<IReadOnlyList<ItemRecord>> load;
        lock (_loads)
        {
            if (!_loads.TryGetValue(folderId, out load!))
            {
                // Not bound to one caller's token: other callers may be waiting for the same load.
                load = Task.Run(() => LoadFolderAsync(folderId, CancellationToken.None), CancellationToken.None);
                _loads[folderId] = load;
                _ = load.ContinueWith(t =>
                {
                    lock (_loads)
                        if (_loads.TryGetValue(folderId, out var current) && current == t)
                            _loads.Remove(folderId);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        return await load.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ItemRecord>> LoadFolderAsync(string folderId, CancellationToken ct)
    {
        try
        {
            return await LoadFolderLockedAsync(folderId, ct).ConfigureAwait(false);
        }
        finally
        {
            // On the pool, not in this task: a callback may wait for this very listing.
            if (!_outbox.IsEmpty) _ = Task.Run(Deliver, CancellationToken.None);
        }
    }

    private async Task<IReadOnlyList<ItemRecord>> LoadFolderLockedAsync(string folderId, CancellationToken ct)
    {
        using var _ = await _gate.ReadAsync(ct).ConfigureAwait(false);
        var folder = _db.GetItem(folderId);
        if (folder is { Listed: true }) return _db.GetChildren(folderId);
        folder ??= await FetchUnknownFolderAsync(folderId, ct).ConfigureAwait(false);

        await _cursorInit.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_db.GetCursor(folder.SpaceId) is null)
                _db.SetCursor(folder.SpaceId, await _api.GetCursorAsync(folder.SpaceId, ct).ConfigureAwait(false));
        }
        finally
        {
            _cursorInit.Release();
        }

        var items = await FetchChildrenAsync(folderId, ct).ConfigureAwait(false);
        var changes = new List<ItemChange>();
        long pending = 0;
        lock (_commitLock)
        {
            _db.RunInTransaction(() =>
            {
                var fresh = items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var gone in _db.GetChildren(folderId).Where(c => !fresh.Contains(c.Id)))
                {
                    _db.DeleteSubtree(gone.Id);
                    changes.Add(new ItemChange(gone, null));
                }
                foreach (var item in items)
                {
                    // New children are the listing's answer; only already known items (moved here) are reported.
                    var old = _db.GetItem(item.Id);
                    _db.UpsertItems([item]);
                    if (old is not null && _db.GetItem(item.Id) is { } now && now != old) changes.Add(new ItemChange(old, now));
                }
                _db.MarkListed(folderId, true);
                pending = AddPending(changes);
            });
            Enqueue(changes, pending);
        }
        return _db.GetChildren(folderId);
    }

    /// <summary>A folder the mirror does not know yet: a space root, or (raced) a child of a listed folder.</summary>
    private async Task<ItemRecord> FetchUnknownFolderAsync(string folderId, CancellationToken ct)
    {
        var item = await _api.GetItemAsync(folderId, ct).ConfigureAwait(false);
        var attach = item.ParentId is null
            ? _db.GetSpaces().Any(s => s.Id == item.SpaceOrPersonal && s.RootId == item.Id)
            : _db.GetItem(item.ParentId) is { Listed: true };
        if (!item.IsFolder || !attach)
            throw new InvalidOperationException($"Folder {folderId} is not part of the mirror.");
        _db.UpsertItems([item]);
        return _db.GetItem(item.Id)!;
    }

    private async Task<List<SyncItem>> FetchChildrenAsync(string folderId, CancellationToken ct)
    {
        var items = new List<SyncItem>();
        string? token = null;
        do
        {
            var page = await _api.ListChildrenAsync(folderId, token, ct).ConfigureAwait(false);
            items.AddRange(page.Items);
            token = page.NextPageToken;
        } while (token is not null);
        return items;
    }

    // ----- drain -----

    /// <summary>
    /// What one space contributes to a drain round: its coalesced changes in journal order and the cursor to store with
    /// them. After a <c>410</c> also the re-listed folders (parents first) and every id the re-listing saw: stored
    /// children of those folders that were not seen are deleted at apply time.
    /// </summary>
    private sealed record SpaceRound(string SpaceId, string Cursor, List<SyncChange> Changes,
        IReadOnlyList<string>? Relisted = null, IReadOnlySet<string>? Seen = null);

    /// <summary>
    /// One drain round over <paramref name="spaceIds"/> (spaces without a cursor, i.e. never listed, are skipped).
    /// Drains run one at a time. All pages of all spaces are fetched first (without blocking listings) and then
    /// applied, with their cursors, in one transaction.
    /// <c>410 cursor_expired</c> re-lists the space's listed folders; <c>503 space_unavailable</c> skips the space and
    /// keeps its cursor; <c>404 not_found</c> drops the space (<see cref="ISyncHost.OnSpacesChanged"/>). Any other failure of a
    /// space leaves that space untouched and is rethrown after the other spaces were applied (auth failures at once).
    /// </summary>
    public async Task DrainAsync(IReadOnlyCollection<string> spaceIds, CancellationToken ct = default)
    {
        await _drainLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DrainLockedAsync(spaceIds, ct).ConfigureAwait(false);
        }
        finally
        {
            _drainLock.Release();
            Deliver();
        }
    }

    private async Task DrainLockedAsync(IReadOnlyCollection<string> spaceIds, CancellationToken ct)
    {
        // Ids written locally after this point are newer than anything fetched below: the apply leaves them alone and
        // the next drain applies their journal entries (they come after the cursors stored now).
        long since;
        lock (_commitLock) since = _writeGen;
        // Skipped ids are fetched again after the commit: the fetched entry may also hold a remote change made after
        // the local write (coalesced into it), and the stored cursor is past it.
        var skipped = new Dictionary<string, string>(StringComparer.Ordinal); // id -> space
        bool Stale(string id, string spaceId)
        {
            if (!_written.TryGetValue(id, out var gen) || gen <= since) return false;
            skipped[id] = spaceId;
            return true;
        }

        // Fetch without the gate: listings (platform callbacks with timeouts) must not wait for the network.
        var spaces = _db.GetSpaces().ToDictionary(s => s.Id, StringComparer.Ordinal);
        var rounds = new List<SpaceRound>();
        var removed = new List<string>();
        var unavailable = new HashSet<string>(StringComparer.Ordinal);
        ExceptionDispatchInfo? failure = null;

        foreach (var spaceId in spaceIds.Distinct(StringComparer.Ordinal))
        {
            if (!spaces.TryGetValue(spaceId, out var space) || _db.GetCursor(spaceId) is not { } cursor) continue;
            try
            {
                rounds.Add(await FetchRoundAsync(space, cursor, ct).ConfigureAwait(false));
            }
            catch (SyncApiException e) when (e.IsSpaceUnavailable)
            {
                unavailable.Add(spaceId);
            }
            catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound && e.Code == SyncErrorCodes.NotFound)
            {
                removed.Add(spaceId);
            }
            catch (SyncApiException e) when (!e.IsAuthFailure)
            {
                failure ??= ExceptionDispatchInfo.Capture(e);
            }
        }

        failure = await FetchUnknownParentsAsync(rounds, unavailable, ct).ConfigureAwait(false) ?? failure;

        using (await _gate.WriteAsync(ct).ConfigureAwait(false))
        {
            lock (_commitLock)
            {
                var changes = new List<ItemChange>();
                long pending = 0;
                _db.RunInTransaction(() =>
                {
                    changes = Apply(rounds, Stale);
                    foreach (var r in rounds) _db.SetCursor(r.SpaceId, r.Cursor);
                    foreach (var id in removed) _db.DeleteSpace(id);
                    pending = AddPending(changes);
                });
                Enqueue(changes, pending);
                // Writes up to the snapshot matter to no later drain (their snapshots are newer).
                foreach (var id in _written.Where(w => w.Value <= since).Select(w => w.Key).ToList()) _written.Remove(id);
                if (removed.Count > 0)
                {
                    PrunePendingLocked();
                    var views = GetSpaceViews();
                    _outbox.Enqueue(() => _host.OnSpacesChanged(views));
                }
            }
        }
        // Only ids of the spaces this drain covered and could reach: a 503 space waits for its next drain, and an
        // unrelated space's pending ids (and their failures) do not affect this drain.
        var reachable = spaceIds.Where(id => spaces.ContainsKey(id) && !unavailable.Contains(id) && !removed.Contains(id))
            .ToHashSet(StringComparer.Ordinal);
        List<string> refetch;
        lock (_commitLock)
        {
            foreach (var (id, spaceId) in skipped)
            {
                if (_pendingRefetch.TryGetValue(id, out var pending)) pending.SpaceId = spaceId; // keeps its failures
                else _pendingRefetch[id] = new PendingRefetch(spaceId);
            }
            PrunePendingLocked();
            refetch = _pendingRefetch.Where(p => reachable.Contains(p.Value.SpaceId)).Select(p => p.Key)
                .Order(StringComparer.Ordinal).ToList();
        }
        if (refetch.Count > 0)
        {
            var refetchFailure = await RefetchAsync(refetch, ct).ConfigureAwait(false);
            failure ??= refetchFailure; // the drain's own failure first
        }
        failure?.Throw();
    }

    /// <summary>Drops pending refetches of spaces that are no longer stored (inside <c>_commitLock</c>).</summary>
    private void PrunePendingLocked()
    {
        if (_pendingRefetch.Count == 0) return;
        var stored = _db.GetSpaces().Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _pendingRefetch.Where(p => !stored.Contains(p.Value.SpaceId)).Select(p => p.Key).ToList())
            _pendingRefetch.Remove(id);
    }

    /// <summary>
    /// Fetches the ids drains skipped because of local writes (<c>_pendingRefetch</c>, at most
    /// <see cref="MaxParallelFetches"/> at a time) and applies their current server state like drain upserts;
    /// <c>404</c> deletes. An id is resolved (leaves the pending set) once fetched or 404 and applied, and on any
    /// other 4xx except 401, 408, 423 and 429 (nothing is applied; the id's next journal entry corrects it). It stays
    /// pending on <c>503</c>, cancellation, or when it was written locally again after the refetch began (the same
    /// generation rule: the local state wins now, a later drain refetches it); on any other failure too, until it
    /// failed in <see cref="MaxRefetchAttempts"/> drains: then it is dropped and reported through
    /// <see cref="RefetchAbandoned"/>. A 401 cancels the remaining fetches. What was fetched is applied, then an
    /// auth failure throws, cancellation throws, and otherwise the failure of the lowest id still pending is returned.
    /// </summary>
    private async Task<ExceptionDispatchInfo?> RefetchAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        long since;
        lock (_commitLock) since = _writeGen;
        var fetched = new ConcurrentDictionary<string, SyncItem?>(StringComparer.Ordinal);
        var errors = new ConcurrentDictionary<string, Exception>(StringComparer.Ordinal);
        var rejected = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = MaxParallelFetches, CancellationToken = stop.Token },
                async (id, token) =>
                {
                    try
                    {
                        fetched[id] = await _api.GetItemAsync(id, token).ConfigureAwait(false);
                    }
                    catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound)
                    {
                        fetched[id] = null;
                    }
                    catch (SyncApiException e) when (e.IsSpaceUnavailable)
                    {
                        // Stays pending; like a drain, a missing space is not an error.
                    }
                    catch (SyncApiException e) when (e.IsAuthFailure)
                    {
                        errors[id] = e;
                        await stop.CancelAsync().ConfigureAwait(false); // the other fetches would fail the same way
                    }
                    catch (SyncApiException e) when (IsPermanent(e))
                    {
                        rejected[id] = true;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        // Stays pending.
                    }
                    catch (Exception e)
                    {
                        errors[id] = e;
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Cancelled (or a 401) before every id was started: the rest stays pending; what was fetched is still applied.
        }

        List<(string Id, Exception Error)> returned = [];
        // Not cancellable: the fetched state must not be dropped once it is here (a short local transaction).
        using (await _gate.WriteAsync(CancellationToken.None).ConfigureAwait(false))
        {
            lock (_commitLock)
            {
                var changes = new List<ItemChange>();
                var resolved = new List<string>();
                long pendingChanges = 0;
                _db.RunInTransaction(() =>
                {
                    // Folders first, so a refetched child finds its refetched parent.
                    foreach (var (id, item) in fetched.OrderBy(f => f.Value is { IsFolder: true } ? 0 : 1)
                                 .ThenBy(f => f.Key, StringComparer.Ordinal))
                    {
                        if (_written.TryGetValue(id, out var gen) && gen > since) continue; // stays pending
                        if (item is not null) ApplyUpsert(item, changes);
                        else if (_db.GetItem(id) is { } old)
                        {
                            _db.DeleteSubtree(id);
                            changes.Add(new ItemChange(old, null));
                        }
                        resolved.Add(id);
                    }
                    pendingChanges = AddPending(changes);
                });
                foreach (var id in resolved.Concat(rejected.Keys)) _pendingRefetch.Remove(id);
                Enqueue(changes, pendingChanges);
                foreach (var (id, e) in errors.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    if (e is SyncApiException { IsAuthFailure: true } || !_pendingRefetch.TryGetValue(id, out var pending))
                    {
                        returned.Add((id, e));
                        continue;
                    }
                    if (++pending.Failures < MaxRefetchAttempts)
                    {
                        returned.Add((id, e));
                        continue;
                    }
                    _pendingRefetch.Remove(id);
                    _outbox.Enqueue(() => RefetchAbandoned?.Invoke(id, e));
                }
                foreach (var id in _written.Where(w => w.Value <= since).Select(w => w.Key).ToList()) _written.Remove(id);
            }
        }

        if (returned.Select(r => r.Error).OfType<SyncApiException>().FirstOrDefault(e => e.IsAuthFailure) is { } auth)
            ExceptionDispatchInfo.Capture(auth).Throw();
        ct.ThrowIfCancellationRequested();
        return returned.Count > 0 ? ExceptionDispatchInfo.Capture(returned[0].Error) : null;
    }

    /// <summary>A 4xx a retry would not change (not 401, 408, 423 or 429; 404 is handled as a deletion).</summary>
    private static bool IsPermanent(SyncApiException e) =>
        (int)e.Status is >= 400 and < 500 && !e.IsAuthFailure && !e.IsTransient && e.Status != HttpStatusCode.RequestTimeout;

    private async Task<SpaceRound> FetchRoundAsync(SyncSpace space, string cursor, CancellationToken ct)
    {
        // Coalesced over the pages like the server coalesces one page: each id once, at the position of its latest
        // entry, so journal order (parents created before their children) is kept.
        var entries = new List<SyncChange?>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            while (true)
            {
                var page = await _api.GetChangesAsync(space.Id, cursor, ct).ConfigureAwait(false);
                foreach (var c in page.Changes)
                {
                    var id = c.Op == SyncIds.Upsert ? c.Item?.Id : c.Id;
                    if (id is null) continue;
                    if (index.TryGetValue(id, out var earlier)) entries[earlier] = null;
                    index[id] = entries.Count;
                    entries.Add(c);
                }
                cursor = page.Cursor;
                if (!page.HasMore) return new SpaceRound(space.Id, cursor, entries.OfType<SyncChange>().ToList());
            }
        }
        catch (SyncApiException e) when (e.Status == HttpStatusCode.Gone && e.Code == SyncErrorCodes.CursorExpired)
        {
            return await RelistAsync(space, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// After <c>410</c>: a fresh cursor, then every listed folder of the space again (from the root down, ids are
    /// stable), expressed as upserts of everything seen; <see cref="Apply"/> deletes the stored children of the
    /// re-listed folders that were not seen (at apply time, so a listing committed meanwhile is respected).
    /// </summary>
    private async Task<SpaceRound> RelistAsync(SyncSpace space, CancellationToken ct)
    {
        var cursor = await _api.GetCursorAsync(space.Id, ct).ConfigureAwait(false);
        var changes = new List<SyncChange>();
        if (_db.GetItem(space.RootId) is not { Listed: true }) return new SpaceRound(space.Id, cursor, changes);

        var seen = new HashSet<string>(StringComparer.Ordinal) { space.RootId };
        var relisted = new List<string>();
        var queue = new Queue<string>([space.RootId]);
        while (queue.TryDequeue(out var folderId))
        {
            List<SyncItem> children;
            try
            {
                children = await FetchChildrenAsync(folderId, ct).ConfigureAwait(false);
            }
            catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound && folderId != space.RootId)
            {
                // Deleted while re-listing: drop it like an unseen item.
                seen.Remove(folderId);
                changes.RemoveAll(c => c.Item?.Id == folderId);
                continue;
            }
            relisted.Add(folderId);
            foreach (var child in children)
            {
                if (!seen.Add(child.Id)) continue;
                changes.Add(new SyncChange(SyncIds.Upsert, child, null));
                if (child.IsFolder && _db.GetItem(child.Id) is { Listed: true }) queue.Enqueue(child.Id);
            }
        }
        return new SpaceRound(space.Id, cursor, changes, relisted, seen);
    }

    /// <summary>
    /// Fetches parents that are neither stored nor part of the round (at most <see cref="MaxParallelFetches"/> at a
    /// time). A fetched parent whose own parent is listed joins its round as an upsert; otherwise the children's
    /// upserts are dropped by <see cref="Apply"/>. A failed fetch (other than 404) withholds its space's round.
    /// </summary>
    private async Task<ExceptionDispatchInfo?> FetchUnknownParentsAsync(List<SpaceRound> rounds, HashSet<string> unavailable,
        CancellationToken ct)
    {
        var upserted = rounds.SelectMany(r => r.Changes).Where(c => c.Op == SyncIds.Upsert).Select(c => c.Item!.Id)
            .ToHashSet(StringComparer.Ordinal);
        var wanted = new Dictionary<string, SpaceRound>(StringComparer.Ordinal);
        foreach (var round in rounds)
            foreach (var c in round.Changes)
                if (c.Op == SyncIds.Upsert && c.Item!.ParentId is { } parent && !upserted.Contains(parent)
                    && !wanted.ContainsKey(parent) && _db.GetItem(parent) is null)
                    wanted[parent] = round;
        if (wanted.Count == 0) return null;

        var fetched = new ConcurrentDictionary<string, SyncItem>(StringComparer.Ordinal);
        var failed = new ConcurrentDictionary<SpaceRound, SyncApiException>();
        await Parallel.ForEachAsync(wanted, new ParallelOptions { MaxDegreeOfParallelism = MaxParallelFetches, CancellationToken = ct },
            async (entry, token) =>
            {
                try
                {
                    fetched[entry.Key] = await _api.GetItemAsync(entry.Key, token).ConfigureAwait(false);
                }
                catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound)
                {
                }
                catch (SyncApiException e) when (!e.IsAuthFailure)
                {
                    failed.TryAdd(entry.Value, e);
                }
            }).ConfigureAwait(false);

        ExceptionDispatchInfo? failure = null;
        foreach (var (round, e) in failed)
        {
            rounds.Remove(round);
            if (e.IsSpaceUnavailable) unavailable.Add(round.SpaceId);
            else failure ??= ExceptionDispatchInfo.Capture(e);
        }
        foreach (var (id, item) in fetched)
        {
            if (item.ParentId is not { } grandparent || _db.GetItem(grandparent) is not { Listed: true }) continue;
            if (rounds.Contains(wanted[id])) wanted[id].Changes.Insert(0, new SyncChange(SyncIds.Upsert, item, null));
        }
        return failure;
    }

    /// <summary>
    /// Applies the rounds (inside the caller's transaction): all upserts, then the deletes. Ids that are
    /// <paramref name="stale"/> (written locally after the fetch began) are left as they are.
    /// </summary>
    private List<ItemChange> Apply(List<SpaceRound> rounds, Func<string, string, bool> stale)
    {
        var changes = new List<ItemChange>();
        var upserted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var round in rounds)
            foreach (var c in round.Changes)
                if (c.Op == SyncIds.Upsert && !stale(c.Item!.Id, round.SpaceId))
                {
                    upserted.Add(c.Item!.Id);
                    ApplyUpsert(c.Item, changes);
                }

        foreach (var round in rounds)
            foreach (var c in round.Changes)
            {
                // An id upserted in this round in another space was moved there (reported by its upsert).
                if (c.Op != SyncIds.Delete || c.Id is not { } id || upserted.Contains(id) || stale(id, round.SpaceId)) continue;
                // Unknown: ignore. Already in another space: moved by an earlier round, this is its old space's delete.
                if (_db.GetItem(id) is not { } old || old.SpaceId != round.SpaceId) continue;
                _db.DeleteSubtree(id);
                changes.Add(new ItemChange(old, null));
            }

        foreach (var round in rounds)
        {
            if (round.Relisted is null || round.Seen is null) continue;
            foreach (var folderId in round.Relisted)
                foreach (var child in _db.GetChildren(folderId))
                {
                    if (round.Seen.Contains(child.Id) || upserted.Contains(child.Id) || stale(child.Id, round.SpaceId)) continue;
                    _db.DeleteSubtree(child.Id);
                    changes.Add(new ItemChange(child, null));
                }
        }
        return changes;
    }

    private void ApplyUpsert(SyncItem item, List<ItemChange> changes)
    {
        var old = _db.GetItem(item.Id);
        var keep = item.ParentId is { } parent ? _db.GetItem(parent) is { Listed: true } : old is not null;
        if (keep)
        {
            _db.UpsertItems([item]);
            var now = _db.GetItem(item.Id)!;
            if (now != old) changes.Add(new ItemChange(old, now));
        }
        else if (old is not null)
        {
            // Moved below a folder that is not listed (or whose parent is unknown): it leaves the mirror.
            _db.DeleteSubtree(item.Id);
            changes.Add(new ItemChange(old, null));
        }
    }

    // ----- local writes -----

    /// <summary>
    /// Applies what a write request of this client answered (the created, moved or uploaded item, or a deletion)
    /// at once, instead of waiting for the next drain, and reports it to the host with
    /// <see cref="ItemChange.Local"/> set. Upserts follow the drain rules (kept only below listed folders); a delete
    /// of an unknown id is ignored. The later drain sees the same entries again and reports nothing new. A drain
    /// that fetched before this write does not overwrite it (it skips the written ids; the next drain applies their
    /// journal entries).
    /// </summary>
    public Task ApplyAsync(IReadOnlyList<SyncChange> changes, CancellationToken ct = default) => ApplyAsync(changes, true, ct);

    /// <summary>
    /// Like <see cref="ApplyAsync(IReadOnlyList{SyncChange}, CancellationToken)"/>; <paramref name="local"/> false
    /// reports the changes as remote ones (<see cref="ItemChange.Local"/> false): the server state of an upload
    /// conflict, whose content the platform must fetch.
    /// </summary>
    public async Task ApplyAsync(IReadOnlyList<SyncChange> changes, bool local, CancellationToken ct = default)
    {
        try
        {
            using (await _gate.WriteAsync(ct).ConfigureAwait(false))
            {
                lock (_commitLock)
                {
                    var reported = new List<ItemChange>();
                    long pending = 0;
                    foreach (var c in changes)
                        if ((c.Op == SyncIds.Upsert ? c.Item?.Id : c.Id) is { } written) _written[written] = ++_writeGen;
                    _db.RunInTransaction(() =>
                    {
                        foreach (var c in changes)
                        {
                            if (c.Op == SyncIds.Upsert && c.Item is { } item) ApplyUpsert(item, reported);
                            else if (c.Op == SyncIds.Delete && c.Id is { } id && _db.GetItem(id) is { } old)
                            {
                                _db.DeleteSubtree(id);
                                reported.Add(new ItemChange(old, null));
                            }
                        }
                        // Own writes are not remembered: the platform already holds that state, and its startup scan
                        // compares it with the mirror.
                        if (!local) pending = AddPending(reported);
                    });
                    Enqueue(local ? reported.Select(c => c with { Local = true }).ToList() : reported, pending);
                }
            }
        }
        finally
        {
            Deliver();
        }
    }

    // ----- spaces -----

    /// <summary>
    /// Makes the stored spaces equal to the account's: new spaces are added (nothing is loaded), vanished ones are
    /// deleted with their items and pins. <see cref="ISyncHost.OnSpacesChanged"/> only when the views differ.
    /// </summary>
    public async Task ReloadSpacesAsync(SyncAccount account, CultureInfo ui, CancellationToken ct = default)
    {
        try
        {
            using var _ = await _gate.WriteAsync(ct).ConfigureAwait(false);
            lock (_commitLock) ReloadLocked(account, ui);
        }
        finally
        {
            Deliver();
        }
    }

    private void ReloadLocked(SyncAccount account, CultureInfo ui)
    {
        var before = GetSpaceViews();
        _db.ReplaceSpaces(account.Spaces);
        PrunePendingLocked();
        lock (_viewLock)
        {
            _ui = ui;
            _spaceOrder = account.Spaces.Select(s => s.Id).ToList();
        }
        var after = GetSpaceViews();
        if (!before.SequenceEqual(after)) _outbox.Enqueue(() => _host.OnSpacesChanged(after));
    }

    /// <summary>The stored spaces with their display names, in the order of the last loaded account.</summary>
    public IReadOnlyList<SpaceView> GetSpaceViews()
    {
        List<string> order;
        CultureInfo ui;
        lock (_viewLock)
        {
            order = _spaceOrder;
            ui = _ui;
        }
        int Rank(SyncSpace s)
        {
            var i = order.IndexOf(s.Id);
            return i < 0 ? int.MaxValue : i;
        }
        var spaces = _db.GetSpaces().OrderBy(Rank).ToList();
        var names = SpaceNames.Assign(spaces, ui);
        return spaces.Select((s, i) => new SpaceView(s, names[i])).ToList();
    }

    /// <summary>Remembers the changes until the host took them; inside the transaction that commits them. Returns the last entry (0: none).</summary>
    private long AddPending(List<ItemChange> changes) =>
        _db.AddPendingChanges(changes.Select(c => ((c.New ?? c.Old)!.Id, c.Old)));

    /// <summary>
    /// Queues a notification; called inside the gate right after the commit, so the queue is in commit order.
    /// <paramref name="pending"/> is what <see cref="AddPending"/> returned for these changes (0: not remembered).
    /// </summary>
    private void Enqueue(List<ItemChange> changes, long pending) => Enqueue(changes, pending - changes.Count + 1, pending);

    /// <summary>Queues a notification; the pending entries go once the host callback returned without an error.</summary>
    private void Enqueue(List<ItemChange> changes, long first, long last)
    {
        if (changes.Count == 0) return;
        _outbox.Enqueue(() =>
        {
            _host.OnRemoteChanged(changes);
            if (last > 0) _db.RemovePendingChanges(first, last);
        });
    }

    /// <summary>
    /// Delivers queued notifications outside every lock. One deliverer at a time: a caller that finds delivery running
    /// (another thread, or a callback re-entering this class) leaves its entries to it. A throwing callback is caught
    /// per entry and reported through <see cref="HostCallbackFailed"/>; the remaining entries are still delivered and
    /// the caller's own result or exception is kept.
    /// </summary>
    private void Deliver()
    {
        while (!_outbox.IsEmpty)
        {
            if (Interlocked.CompareExchange(ref _delivering, 1, 0) != 0) return;
            try
            {
                while (_outbox.TryDequeue(out var notify))
                {
                    try
                    {
                        notify();
                    }
                    catch (Exception e)
                    {
                        try { HostCallbackFailed?.Invoke(e); } catch { /* nothing left to report to */ }
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _delivering, 0);
            }
        }
    }

    /// <summary>
    /// Async reader/writer lock: any number of readers (listings) or one writer (drain, reload). Readers are preferred;
    /// a writer waits until no listing runs.
    /// </summary>
    private sealed class ReadWriteGate
    {
        private readonly SemaphoreSlim _room = new(1, 1);
        private readonly SemaphoreSlim _readerLock = new(1, 1);
        private int _readers;

        public async Task<IDisposable> ReadAsync(CancellationToken ct)
        {
            await _readerLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_readers == 0) await _room.WaitAsync(ct).ConfigureAwait(false);
                _readers++;
            }
            finally
            {
                _readerLock.Release();
            }
            return new Releaser(ExitRead);
        }

        public async Task<IDisposable> WriteAsync(CancellationToken ct)
        {
            await _room.WaitAsync(ct).ConfigureAwait(false);
            return new Releaser(() => _room.Release());
        }

        private void ExitRead()
        {
            // Held only briefly by entering readers (they wait for the room only while no reader is inside).
            _readerLock.Wait();
            try
            {
                if (--_readers == 0) _room.Release();
            }
            finally
            {
                _readerLock.Release();
            }
        }

        private sealed class Releaser(Action release) : IDisposable
        {
            private Action? _release = release;

            public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
        }
    }
}
