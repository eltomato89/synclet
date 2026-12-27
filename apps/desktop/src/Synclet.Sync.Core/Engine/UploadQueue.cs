using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Naming;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Core.Engine;

/// <summary>
/// One local change to upload. <see cref="Key"/> is the platform's key of the local file (inode, file id or
/// path); a newer request with the same key replaces a pending one. Without <see cref="ItemId"/> the file is new
/// (<see cref="ParentId"/> and <see cref="Name"/> required); with it, its content replaces the item's
/// (<see cref="BaseEtag"/> = the content etag the local file is based on, required); <see cref="ParentId"/> and
/// <see cref="Name"/> then say where the file is created again when the server no longer has the item.
/// </summary>
public sealed record UploadRequest(string Key, string? ItemId, string? ParentId, string? Name, string LocalPath, string? BaseEtag);

/// <summary>
/// A finished upload. <see cref="Item"/> is the item the local file now corresponds to (the uploaded file, the
/// identical file already on the server, or, after a conflict, the server's current version of the target).
/// After a conflict the local content went to <see cref="ConflictCopy"/> in the same folder and
/// <see cref="ServerVersionOf"/> is the target's id: the platform reloads the server version into the local file.
/// <see cref="ServerVersionOf"/> stays null after a conflict when the local file was saved again meanwhile (a newer
/// request of the same key is queued): the platform must not reload then, or it would overwrite that newer save;
/// the newer request runs against the old base and produces its own conflict copy. Before reloading, the platform
/// must still check that the local file is unchanged (mtime and size against what was uploaded): a save after this
/// result was built is not covered by that check.
/// </summary>
public sealed record UploadResult(UploadRequest Request, SyncItem Item, SyncItem? ConflictCopy, string? ServerVersionOf)
{
    /// <summary>
    /// The local file's modification time when the attempt read it: tells which save was uploaded when several of the
    /// same key are known. Null: not known.
    /// </summary>
    public DateTimeOffset? LocalModifiedAt { get; init; }
}

/// <summary>
/// A running upload attempt: <see cref="BytesSent"/> of <see cref="BytesTotal"/> sent by the current request (a
/// retry or a second request of the attempt, such as a conflict copy, starts at 0 again). <see cref="Ended"/> is
/// true once, when the attempt finished in any way.
/// </summary>
public sealed record UploadProgress(UploadRequest Request, string Name, long BytesSent, long BytesTotal, bool Ended);

/// <summary>
/// Persistent upload queue (rows in <see cref="SyncStateDb"/>, so it survives restarts). <see cref="RunAsync"/>
/// is the single dispatcher: at most <see cref="Parallelism"/> uploads at once, never two of the same key.
/// Failure handling:
/// <list type="bullet">
/// <item><c>503 space_unavailable</c> and <c>507</c>: retried every 300 s without limit (no attempt counted),
/// reported through <see cref="Blocked"/>.</item>
/// <item>Any other 4xx except 401, 404, 408, <c>409 name_conflict</c>, a 409 without code (a tus offset mismatch
/// that outlasted its resyncs), 412, 423 and 429 (e.g. 413, 403, <c>400 invalid_name</c>): given up at once.</item>
/// <item>Everything else backs off <c>min(2 s · 2^n, 300 s)</c>. What says nothing about the upload itself (no
/// connection, 5xx, 408, 423, 429, unreadable local file) is retried without limit, so a local edit is never dropped;
/// from the <see cref="MaxAttempts"/>th attempt on it is reported through <see cref="Blocked"/>, except a missing
/// connection. A 404, 409 or 412 left over is given up after <see cref="MaxAttempts"/> such answers.</item>
/// <item>A local file written while it is read (<see cref="UploadSource"/>): the attempt ends before the server has all of
/// it and is repeated with the same backoff. It counts per key, so new saves of a file that is written all the time
/// neither restart the backoff nor start an attempt each; reported from the <see cref="MaxAttempts"/>th time on.</item>
/// <item>401: <see cref="RunAsync"/> throws, the entry stays queued.</item>
/// </list>
/// A local file that no longer exists drops its entry. Giving up calls <c>failed</c> (unless a newer request of
/// the key replaced the entry meanwhile) and removes the entry.
/// </summary>
public sealed class UploadQueue
{
    public const int Parallelism = 2;
    public const int MaxAttempts = 10;
    public static readonly TimeSpan BackoffBase = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan BackoffMax = TimeSpan.FromSeconds(300);
    /// <summary>Retry interval while the target space or the server storage is unavailable.</summary>
    public static readonly TimeSpan BlockedRetry = TimeSpan.FromSeconds(300);

    private const string KindNew = "new";
    private const string KindReplace = "replace";

    private readonly ISyncApi _api;
    private readonly SyncStateDb _db;
    private readonly TimeProvider _time;
    private readonly string _deviceName;
    private readonly string _fallbackDevice;
    // Serializes Enqueue with the rebase of a superseded row after its predecessor finished.
    private readonly object _gate = new();
    // Conflict-copy name per row id, so a retried attempt reuses it (and finds its own earlier copy).
    private readonly ConcurrentDictionary<long, string> _conflictNames = new();
    // Answers per row id that count towards giving up (a row's Attempts also count unreachable servers).
    private readonly ConcurrentDictionary<long, int> _refused = new();
    // Per key: how often in a row its file changed during the upload, and when the next attempt is due.
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset Due)> _changing = new(StringComparer.Ordinal);
    private TaskCompletionSource _wake = NewSignal();

    public UploadQueue(ISyncApi api, SyncStateDb db, TimeProvider time, string deviceName, string fallbackDevice)
    {
        _api = api;
        _db = db;
        _time = time;
        _deviceName = deviceName;
        _fallbackDevice = fallbackDevice;
    }

    /// <summary>Raised (on any thread) when <see cref="Pending"/> may have changed.</summary>
    public event Action? Changed;

    /// <summary>
    /// An upload waits for its space (<c>503 space_unavailable</c>) or for server storage (<c>507</c>), or keeps
    /// failing for another reason that may pass, and is retried every <see cref="BlockedRetry"/>; the platform shows
    /// this as a sync problem.
    /// </summary>
    public event Action<UploadRequest, SyncApiException>? Blocked;

    /// <summary>
    /// A <c>completed</c>/<c>failed</c> callback or an event handler threw. The queue goes on: the entry is still
    /// completed or given up as decided, so a faulty callback neither stops the dispatcher nor repeats the upload.
    /// </summary>
    public event Action<Exception>? CallbackError;

    /// <summary>A local file is read to hash it (for tests).</summary>
    internal Action<string>? Hashing { get; set; }

    /// <summary>
    /// Progress of the running uploads (on any thread; at every chunk the API client reports, not throttled). The
    /// last event of an attempt has <see cref="UploadProgress.Ended"/> set.
    /// </summary>
    public event Action<UploadProgress>? Progress;

    /// <summary>Queued uploads, including running ones.</summary>
    public int Pending => _db.PendingUploadCount();

    /// <summary><c>min(2 s · 2^n, 300 s)</c> after the attempt with index <paramref name="failedAttempts"/> (0-based) failed.</summary>
    public static TimeSpan Backoff(int failedAttempts) =>
        failedAttempts >= 8 ? BackoffMax : TimeSpan.FromTicks(Math.Min(BackoffBase.Ticks << failedAttempts, BackoffMax.Ticks));

    public void Enqueue(UploadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ItemId is null && (request.ParentId is null || request.Name is null))
            throw new ArgumentException("A new file needs ParentId and Name.", nameof(request));
        if (request.ItemId is not null && request.BaseEtag is null)
            throw new ArgumentException("A replacement needs the BaseEtag.", nameof(request));
        lock (_gate) Store(request);
        Wake();
        Raise(() => Changed?.Invoke());
    }

    /// <summary>
    /// Drops the entry of <paramref name="key"/>, if any: its file is not what was queued any more. An attempt that runs
    /// already finishes (and still reports its result); it is not repeated.
    /// </summary>
    public void Cancel(string key)
    {
        if (_db.GetUploadByKey(key) is { } row) Remove(row);
    }

    /// <summary>
    /// Runs the queue until <paramref name="ct"/> is cancelled (then returns after the running uploads stopped;
    /// cancelled ones stay queued). <paramref name="completed"/> runs before the entry is removed, so a crash in
    /// between repeats the upload, which then resolves to the same item. A 401 throws (the entry stays queued).
    /// Exceptions of the callbacks are caught per entry and reported through <see cref="CallbackError"/>.
    /// </summary>
    public async Task RunAsync(Func<UploadResult, Task> completed, Func<UploadRequest, SyncApiException, Task> failed,
        CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new Dictionary<string, Task>(StringComparer.Ordinal); // by key
        try
        {
            while (!stop.IsCancellationRequested)
            {
                foreach (var (key, task) in running.Where(kv => kv.Value.IsCompleted).ToList())
                {
                    running.Remove(key);
                    await task.ConfigureAwait(false); // rethrows auth failures and callback errors
                }

                Task wake;
                lock (_gate) wake = _wake.Task; // taken before reading the rows: a later Enqueue wakes this round
                var now = _time.GetUtcNow();
                TimeSpan? delay = null;
                // Sorted by due time; the rows of running keys are skipped, the rest fills the free slots.
                foreach (var row in _db.NextDueUploads(DateTimeOffset.MaxValue, running.Count + Parallelism))
                {
                    if (running.ContainsKey(row.Key)) continue;
                    if (running.Count >= Parallelism) break;
                    if (row.NextAttemptAt > now)
                    {
                        delay = row.NextAttemptAt - now;
                        break;
                    }
                    var due = row;
                    running[row.Key] = Task.Run(() => ProcessAsync(due, completed, failed, stop.Token), CancellationToken.None);
                }

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var waits = new List<Task>(running.Values) { wake, Task.Delay(Timeout.InfiniteTimeSpan, waitCts.Token) };
                if (delay is { } d) waits.Add(Task.Delay(d, _time, waitCts.Token));
                await Task.WhenAny(waits).ConfigureAwait(false);
                await waitCts.CancelAsync().ConfigureAwait(false); // disposes the delay timer
            }
        }
        catch
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(running.Values).ConfigureAwait(false); } catch { /* the first error wins */ }
            throw;
        }
        await Task.WhenAll(running.Values).ConfigureAwait(false);
    }

    private async Task ProcessAsync(UploadRow row, Func<UploadResult, Task> completed,
        Func<UploadRequest, SyncApiException, Task> failed, CancellationToken ct)
    {
        var request = new UploadRequest(row.Key, row.ItemId, row.ParentId, row.Name, row.LocalPath, row.BaseEtag);
        var tracker = new Tracker(this, request);
        UploadResult result;
        try
        {
            result = await UploadAsync(row, tracker, ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return; // shutting down: whatever surfaced (cancellation, a torn connection) costs no attempt; stays queued
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            Remove(row); // the platform reports the deletion (or the next save) on its own
            return;
        }
        catch (LocalFileChangedException e)
        {
            RetryChanged(row, request, e);
            return;
        }
        catch (SyncApiException e) when (e.IsAuthFailure)
        {
            throw;
        }
        catch (SyncApiException e) when (IsBlocked(e))
        {
            _db.DeferUpload(row.Id, ErrorText(e), _time.GetUtcNow() + BlockedRetry);
            Raise(() => Blocked?.Invoke(request, e));
            Wake();
            return;
        }
        catch (SyncApiException e) when (IsPermanent(e))
        {
            await GiveUpAsync(row, request, e, failed).ConfigureAwait(false);
            return;
        }
        catch (SyncApiException e)
        {
            if (IsPassing(e)) Retry(row, request, e, report: !e.IsTransport);
            else await RetryOrFailAsync(row, request, e, failed).ConfigureAwait(false);
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException
                                      or System.Text.Json.JsonException or OperationCanceledException)
        {
            // Unreadable or locked local file, or a network/response error that escaped the API client's
            // wrapping (e.g. a timeout surfacing as OperationCanceledException): retried like a transport error.
            Retry(row, request, SyncApiException.Transport(e), report: e is IOException or UnauthorizedAccessException);
            return;
        }

        finally
        {
            tracker.End();
        }

        if (result.ServerVersionOf is not null)
        {
            // Saved again during this upload: the newer save is the local file now, a reload would overwrite it.
            lock (_gate)
                if (_db.GetUploadByKey(row.Key)?.Id != row.Id) result = result with { ServerVersionOf = null };
        }
        try
        {
            await completed(result).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Raise(() => CallbackError?.Invoke(e));
        }
        _changing.TryRemove(row.Key, out _);
        lock (_gate)
        {
            Rebase(row, result);
            _db.CompleteUpload(row.Id);
        }
        _conflictNames.TryRemove(row.Id, out _);
        _refused.TryRemove(row.Id, out _);
        Raise(() => Changed?.Invoke());
        Wake();
    }

    /// <summary>
    /// A row that replaced <paramref name="done"/> while it was running (same key, same base) was enqueued before
    /// the platform knew this result: point it at the uploaded item, or it would conflict with its own predecessor.
    /// Not after a conflict: the item is then the server's version, which the newer row must conflict with too.
    /// </summary>
    private void Rebase(UploadRow done, UploadResult result)
    {
        if (result.ConflictCopy is not null || result.Item.ContentEtag is null) return;
        var next = _db.GetUploadByKey(done.Key);
        if (next is null || next.Id == done.Id || next.ItemId != done.ItemId || next.BaseEtag != done.BaseEtag) return;
        Store(new UploadRequest(next.Key, result.Item.Id, result.Item.ParentId, result.Item.Name, next.LocalPath,
            result.Item.ContentEtag));
    }

    private async Task RetryOrFailAsync(UploadRow row, UploadRequest request, SyncApiException error,
        Func<UploadRequest, SyncApiException, Task> failed)
    {
        if (_refused.AddOrUpdate(row.Id, 1, (_, n) => n + 1) >= MaxAttempts)
            await GiveUpAsync(row, request, error, failed).ConfigureAwait(false);
        else
            Retry(row, request, error, report: false);
    }

    /// <summary>Keeps the entry for another attempt; one that keeps failing is <paramref name="report"/>ed.</summary>
    private void Retry(UploadRow row, UploadRequest request, SyncApiException error, bool report)
    {
        var wait = Backoff(row.Attempts);
        if (error.RetryAfter is { } after && after > wait) wait = after < BackoffMax ? after : BackoffMax;
        _db.FailUpload(row.Id, ErrorText(error), _time.GetUtcNow() + wait);
        if (report && row.Attempts + 1 >= MaxAttempts) Raise(() => Blocked?.Invoke(request, error));
        Wake();
    }

    /// <summary>The file was written during the attempt: tried again later, also when a newer save is queued already.</summary>
    private void RetryChanged(UploadRow row, UploadRequest request, LocalFileChangedException error)
    {
        int count;
        lock (_gate)
        {
            if (_db.GetUploadByKey(row.Key) is not { } current) return; // cancelled
            count = _changing.TryGetValue(row.Key, out var before) ? before.Count + 1 : 1;
            var due = _time.GetUtcNow() + Backoff(count - 1);
            _changing[row.Key] = (count, due);
            _db.FailUpload(current.Id, SyncErrorCodes.FileChanging, due);
        }
        if (count >= MaxAttempts)
            Raise(() => Blocked?.Invoke(request, new SyncApiException(0, SyncErrorCodes.FileChanging, error.Message, null, null, error)));
        Wake();
    }

    /// <summary>The server is reachable again: entries that wait for their next attempt after a failure are due now.</summary>
    public void RetryNow()
    {
        _db.RetryUploadsNow();
        Wake();
    }

    /// <summary>Reports the failure (unless a newer request replaced the entry) and removes the entry.</summary>
    private async Task GiveUpAsync(UploadRow row, UploadRequest request, SyncApiException error,
        Func<UploadRequest, SyncApiException, Task> failed)
    {
        if (_db.GetUploadByKey(row.Key)?.Id == row.Id)
        {
            try
            {
                await failed(request, error).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Raise(() => CallbackError?.Invoke(e));
            }
        }
        Remove(row);
    }

    /// <summary>The space is not mounted (503 space_unavailable) or the server storage is full (507): wait, never give up.</summary>
    private static bool IsBlocked(SyncApiException e) => e.IsSpaceUnavailable || e.Status == HttpStatusCode.InsufficientStorage;

    /// <summary>
    /// A 4xx that a retry cannot fix (401 is handled before; 404 and 412 have their own paths). A 409 without code is
    /// tus' plain-text offset mismatch: the tus upload is dropped, a retry starts a fresh one.
    /// </summary>
    private static bool IsPermanent(SyncApiException e) =>
        (int)e.Status is >= 400 and < 500
        && e.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.RequestTimeout
            or HttpStatusCode.PreconditionFailed or HttpStatusCode.Locked or HttpStatusCode.TooManyRequests)
        && !(e.Status == HttpStatusCode.Conflict && e.Code is SyncErrorCodes.NameConflict or null);

    /// <summary>The connection or the server's state, not an answer to this upload: it can succeed later unchanged.</summary>
    private static bool IsPassing(SyncApiException e) => e.IsTransient || e.Status == HttpStatusCode.RequestTimeout;

    private static string ErrorText(SyncApiException e) => e.Code ?? e.Message;

    /// <summary>Runs an event handler; its exception goes to <see cref="CallbackError"/> (whose own exception is dropped).</summary>
    private void Raise(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception e)
        {
            try { CallbackError?.Invoke(e); } catch { /* nothing left to report to */ }
        }
    }

    private void Remove(UploadRow row)
    {
        _db.CompleteUpload(row.Id); // a no-op when the row was superseded meanwhile
        _conflictNames.TryRemove(row.Id, out _);
        _refused.TryRemove(row.Id, out _);
        _changing.TryRemove(row.Key, out _);
        Raise(() => Changed?.Invoke());
        Wake();
    }

    private void Store(UploadRequest r) => _db.RunInTransaction(() =>
    {
        var id = _db.EnqueueUpload(r.Key, r.ItemId is null ? KindNew : KindReplace, r.ItemId, r.ParentId, r.Name, r.LocalPath,
            r.BaseEtag);
        if (_changing.TryGetValue(r.Key, out var changing) && changing.Due > _time.GetUtcNow())
            _db.FailUpload(id, SyncErrorCodes.FileChanging, changing.Due);
    });

    private void Wake()
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            signal = _wake;
            _wake = NewSignal();
        }
        signal.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ---------------- one attempt ----------------

    private sealed class Local(UploadSource file, IProgress<long> progress, Action hashing)
    {
        public long Length => file.Length;
        public DateTimeOffset ModifiedAt => file.ModifiedAt;

        /// <summary>Reports the bytes the current request sent.</summary>
        public IProgress<long> Progress => progress;

        public Stream Rewound()
        {
            file.Position = 0;
            return file;
        }

        public Task<bool> MatchesAsync(SyncItem? item, CancellationToken ct) =>
            item is { IsFolder: false, Sha256: { } sha } && item.Size == Length ? HasHashAsync(sha, ct) : Task.FromResult(false);

        public Task<bool> MatchesAsync(ItemRecord? item, CancellationToken ct) =>
            item is { IsFolder: false, Sha256: { } sha } && item.Size == Length ? HasHashAsync(sha, ct) : Task.FromResult(false);

        private async Task<bool> HasHashAsync(string sha, CancellationToken ct) =>
            string.Equals(sha, await HashAsync(ct).ConfigureAwait(false), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Reads the whole file, once per attempt. Not remembered longer: a program can change the content and keep size
        /// and time. From then on only the content with this hash is sent.
        /// </summary>
        public async Task<string> HashAsync(CancellationToken ct)
        {
            if (file.ExpectedSha256 is { } known) return known;
            hashing();
            return file.ExpectedSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(Rewound(), ct).ConfigureAwait(false));
        }
    }

    /// <summary>Raises <see cref="Progress"/> for one attempt: from <see cref="Begin"/> on, ending once with <see cref="End"/>.</summary>
    private sealed class Tracker(UploadQueue queue, UploadRequest request) : IProgress<long>
    {
        private readonly object _lock = new();
        private long _total = -1;
        private bool _ended;

        public void Begin(long total)
        {
            lock (_lock) _total = total;
            Report(0);
        }

        public void Report(long value) => Raise(value, false);

        public void End() => Raise(-1, true);

        private void Raise(long sent, bool end)
        {
            long total;
            lock (_lock)
            {
                if (_total < 0 || _ended) return; // never begun (file unreadable) or already ended
                _ended = end;
                total = _total;
            }
            var name = request.Name ?? Path.GetFileName(request.LocalPath);
            queue.Raise(() => queue.Progress?.Invoke(new UploadProgress(request, name, end ? total : sent, total, end)));
        }
    }

    private async Task<UploadResult> UploadAsync(UploadRow row, Tracker tracker, CancellationToken ct)
    {
        var request = new UploadRequest(row.Key, row.ItemId, row.ParentId, row.Name, row.LocalPath, row.BaseEtag);
        await using var file = new UploadSource(row.LocalPath);
        var local = new Local(file, tracker, () => Hashing?.Invoke(row.LocalPath));
        try
        {
            // A small file is read here once: a read error is then reported as one of the file, not of the connection. A
            // large one is only hashed when its content must be compared.
            if (local.Length <= SyncApiClient.DirectUploadLimit) await local.HashAsync(ct).ConfigureAwait(false);
            tracker.Begin(local.Length);
            return await SendAsync(row, request, local, ct).ConfigureAwait(false) with { LocalModifiedAt = local.ModifiedAt };
        }
        catch (Exception e) when (file.Changed && e is not LocalFileChangedException)
        {
            throw new LocalFileChangedException(); // surfaced as a broken request
        }
    }

    private async Task<UploadResult> SendAsync(UploadRow row, UploadRequest request, Local local, CancellationToken ct)
    {
        if (row.ItemId is null)
            return new UploadResult(request, await UploadNewAsync(local, row.ParentId!, row.Name!, row, ct)
                .ConfigureAwait(false), null, null);

        // Touched, but the same content, time and base as the server's version (e.g. Windows only lost its in-sync mark).
        if (_db.GetItem(row.ItemId) is { } known && known.ContentEtag == row.BaseEtag
            && known.ModifiedAt.ToUnixTimeMilliseconds() == local.ModifiedAt.ToUnixTimeMilliseconds()
            && await local.MatchesAsync(known, ct).ConfigureAwait(false)
            && await GetOrNullAsync(row.ItemId, ct).ConfigureAwait(false) is { } same && same.ContentEtag == row.BaseEtag)
            return new UploadResult(request, same, null, null);

        SyncItem? server;
        try
        {
            var item = await _api.ReplaceContentAsync(row.ItemId, row.BaseEtag!, local.Rewound(), local.Length, local.ModifiedAt, local.Progress, ct)
                .ConfigureAwait(false);
            return new UploadResult(request, item, null, null);
        }
        catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound)
        {
            server = null;
        }
        catch (SyncApiException e) when (e.Status == HttpStatusCode.PreconditionFailed)
        {
            server = e.Item ?? await GetOrNullAsync(row.ItemId, ct).ConfigureAwait(false);
        }

        var name = row.Name ?? Path.GetFileName(row.LocalPath);
        if (server is null)
        {
            // Deleted on the server: upload as a new file into the previous folder (or the space root).
            var item = await UploadNewAsync(local, row.ParentId ?? RootOf(row, null), name, row, ct)
                .ConfigureAwait(false);
            return new UploadResult(request, item, null, null);
        }
        if (await local.MatchesAsync(server, ct).ConfigureAwait(false)) return new UploadResult(request, server, null, null);

        // Changed on both sides: the local content becomes a conflict copy next to the server's version.
        var copyName = _conflictNames.GetOrAdd(row.Id, _ => ConflictNames.Build(server.Name, _deviceName,
            TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _time.LocalTimeZone).DateTime, _fallbackDevice));
        var copy = await UploadNewAsync(local, server.ParentId ?? row.ParentId ?? RootOf(row, null), copyName, row, ct)
            .ConfigureAwait(false);
        return new UploadResult(request, server, copy, row.ItemId);
    }

    /// <summary>
    /// <c>onConflict: fail</c> first: a sibling with the same content is the result (an earlier attempt whose
    /// answer got lost, or the same file from elsewhere); otherwise <c>rename</c>. When the parent is listed, the
    /// mirror's sibling of that name is checked first, so the content is not sent twice (tus sends the whole file
    /// before the server reports the clash): the same content → the server's item (fetched, re-checked), other
    /// content → <c>rename</c> at once. A missing parent falls back to the root of its space.
    /// </summary>
    private async Task<SyncItem> UploadNewAsync(Local local, string parentId, string name, UploadRow row, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                var clash = false;
                if (_db.GetItem(parentId) is { Listed: true } && _db.Lookup(parentId, name) is { } sibling)
                {
                    var same = await local.MatchesAsync(sibling, ct).ConfigureAwait(false);
                    var current = same ? await GetOrNullAsync(sibling.Id, ct).ConfigureAwait(false) : null;
                    if (await local.MatchesAsync(current, ct).ConfigureAwait(false) && current!.ParentId == parentId) return current;
                    // Taken by other content (a stale mirror at worst costs a "(2)" name); gone on the server: try as usual.
                    clash = !same || current?.ParentId == parentId;
                }
                if (!clash)
                {
                    try
                    {
                        return await _api.UploadNewAsync(parentId, name, local.Rewound(), local.Length, local.ModifiedAt,
                            OnConflict.Fail, local.Progress, ct).ConfigureAwait(false);
                    }
                    catch (SyncApiException e) when (e.Status == HttpStatusCode.Conflict && e.Code == SyncErrorCodes.NameConflict)
                    {
                        if (await local.MatchesAsync(e.Item, ct).ConfigureAwait(false)) return e.Item!;
                    }
                }
                return await _api.UploadNewAsync(parentId, name, local.Rewound(), local.Length, local.ModifiedAt,
                    OnConflict.Rename, local.Progress, ct).ConfigureAwait(false);
            }
            catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound
                                             && RootOf(row, parentId) is { } root && root != parentId)
            {
                parentId = root;
            }
        }
    }

    private async Task<SyncItem?> GetOrNullAsync(string id, CancellationToken ct)
    {
        try
        {
            return await _api.GetItemAsync(id, ct).ConfigureAwait(false);
        }
        catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Root of the space the item (or else the folder) belongs to, as far as the mirror knows, else of the space the
    /// upload was queued for; the personal root when that is gone.
    /// </summary>
    private string RootOf(UploadRow row, string? folderId)
    {
        var spaceId = (row.ItemId is null ? null : _db.GetItem(row.ItemId)?.SpaceId)
                      ?? (folderId is null ? null : _db.GetItem(folderId)?.SpaceId)
                      ?? row.SpaceId
                      ?? SyncIds.PersonalSpace;
        return _db.GetSpaces().FirstOrDefault(s => s.Id == spaceId)?.RootId ?? SyncIds.PersonalRoot;
    }
}
