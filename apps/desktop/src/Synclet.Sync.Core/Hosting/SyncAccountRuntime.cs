using System.Globalization;
using System.Threading.Channels;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.Localization;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Core.Hosting;

/// <summary>
/// Everything that keeps one account in sync, for the platforms (Windows, Linux, the UI) to use instead of the
/// engine parts: the mirror (<see cref="MirrorSync"/>), pins, the upload queue, the event stream and the timers.
/// </summary>
/// <remarks>
/// <para>Flow: <see cref="StartAsync"/> loads <c>/account</c> and the spaces, then the event stream runs.
/// <c>hello</c> reloads <c>/account</c>, drains every space and retries waiting uploads at once; <c>changes</c> drains its space unless the cursor
/// is the stored one; <c>account</c> reloads <c>/account</c>. Without a connection (and while
/// <see cref="SyncState.Offline"/> or <see cref="SyncState.Error"/>) every space is drained every
/// <see cref="PollInterval"/>; <c>/account</c> is also reloaded every <see cref="AccountInterval"/>. Requests are
/// coalesced into rounds that run one at a time. The upload queue runs alongside; each finished upload is applied
/// to the mirror at once and its space drained.</para>
/// <para>A 401 from any part sets <see cref="SyncState.AuthRequired"/> (<see cref="SyncState.SignedOut"/> for
/// <c>device_revoked</c>) and stops everything; the runtime deletes no data (the platform does on SignedOut).</para>
/// <para>Thread-safe. Events are raised on any thread; <see cref="StatusChanged"/> is raised one at a time.</para>
/// </remarks>
public sealed class SyncAccountRuntime : IAsyncDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan AccountInterval = TimeSpan.FromMinutes(15);
    /// <summary>Download and upload progress changes the status at most this often (per transfer).</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private readonly ISyncApi _api;
    private readonly IEventSource _events;
    private readonly SyncStateDb _db;
    private readonly TimeProvider _time;
    private readonly CultureInfo _ui;
    private readonly MirrorSync _mirror;
    private readonly PinManager _pins;
    private readonly UploadQueue _uploads;

    // Work of the next round.
    private readonly object _workLock = new();
    private bool _accountDirty = true;
    private bool _allDirty;
    private HashSet<string> _dirtySpaces = new(StringComparer.Ordinal);
    private bool _completePins;
    private bool _pinsStarted;
    private readonly Channel<bool> _workSignal = Signal();
    private readonly Channel<bool> _pollWake = Signal();
    private readonly Channel<PinWork> _pinWork = Channel.CreateUnbounded<PinWork>();
    private volatile bool _connected;

    // Status.
    private readonly object _statusLock = new();
    // StatusChanged is raised by one dispatcher, without any lock held; changes only mark the status dirty.
    private readonly Channel<bool> _statusDirty =
        Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task _dispatcher;
    private SyncState _state = SyncState.Starting;
    private readonly List<(string? Key, SyncProblem Problem)> _problems = [];
    private readonly Dictionary<long, TransferInfo> _transfers = [];
    private long _transferSerial;
    private int _pendingUploads;
    private DateTimeOffset? _lastSync;

    // Lifecycle.
    private readonly object _lifeLock = new();
    private CancellationTokenSource? _stop;
    private Task _start = Task.CompletedTask;
    private Task _running = Task.CompletedTask;
    private bool _disposed;

    public SyncAccountRuntime(Account account, ISyncApi api, IEventSource events, SyncStateDb db, ISyncHost host,
        TimeProvider time, CultureInfo ui, string deviceName, string fallbackDevice)
    {
        Account = account;
        _api = api;
        _events = events;
        _db = db;
        _time = time;
        _ui = ui;
        _mirror = new MirrorSync(api, db, new HostProxy(this, host));
        _mirror.HostCallbackFailed += e => AddProblem(null, "host_callback", e.Message);
        _mirror.RefetchAbandoned += OnRefetchAbandoned;
        _pins = new PinManager(_mirror, db);
        _uploads = new UploadQueue(api, db, time, deviceName, fallbackDevice);
        _uploads.Changed += OnUploadsChanged;
        _uploads.Blocked += (request, e) => AddProblem(UploadKey(request), request.LocalPath, CodeOf(e), e.Message);
        _uploads.CallbackError += e => AddProblem(null, "upload_callback", e.Message);
        _uploads.Progress += OnUploadProgress;
        _dispatcher = Task.Run(DispatchStatusAsync, CancellationToken.None);
    }

    /// <summary>
    /// Composes a runtime the way the platforms should: <see cref="SyncApiClient"/> and <see cref="EventStream"/> on
    /// <paramref name="http"/> (default: <see cref="SyncHttp.For"/> the account's origin and accepted certificate), the
    /// tus resume state in <paramref name="db"/> (survives restarts), conflict copies named after
    /// <see cref="Account.DeviceName"/>.
    /// </summary>
    /// <param name="fallbackDevice">Device name for conflict copies when the account's is empty: <c>"Linux"</c> or <c>"Windows"</c>.</param>
    public static SyncAccountRuntime Create(Account account, string deviceToken, SyncStateDb db, ISyncHost host,
        CultureInfo ui, string fallbackDevice, HttpClient? http = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        http ??= SyncHttp.For(account.Origin, account.CertificateSha256);
        time ??= TimeProvider.System;
        var api = SyncApiClient.Create(http, account.Origin, deviceToken, db, time);
        var events = new EventStream(http, account.Origin, deviceToken, time);
        return new SyncAccountRuntime(account, api, events, db, host, time, ui, account.DeviceName, fallbackDevice);
    }

    public Account Account { get; }

    /// <summary>The account's API client (sign-out needs it for <see cref="ISyncApi.UnregisterCurrentDeviceAsync"/>).</summary>
    public ISyncApi Api => _api;

    /// <summary>
    /// Raised after the status changed, one at a time on a dispatcher thread with no lock of the runtime held (a
    /// handler may marshal synchronously to a UI thread). Changes in quick succession are coalesced: the snapshot
    /// is read when the handler runs, so the last one raised is always the current one. A handler must not wait for
    /// <see cref="DisposeAsync"/> (or <see cref="StopAsync"/> followed by it): disposing waits for the dispatcher,
    /// which waits for the handler. Status changes after <see cref="DisposeAsync"/> are dropped.
    /// </summary>
    public event Action<SyncStatus>? StatusChanged;

    /// <summary>Ids of pinned files whose content the platform must fetch (it skips the ones it already holds).</summary>
    public event Action<IReadOnlyList<string>>? ContentNeeded;

    /// <summary>The event stream is connected (again): what failed because the server was away can be tried now.</summary>
    public event Action? Connected;

    /// <summary>An upload finished; the mirror already holds <see cref="UploadResult.Item"/>.</summary>
    public event Action<UploadResult>? UploadCompleted;

    /// <summary>
    /// An upload was given up (a permanent error, or retries exhausted; see <see cref="UploadQueue"/>): its entry
    /// leaves the queue. Raised on the upload worker. Not raised when a newer request replaced the entry.
    /// With a handler attached, the platform shows the failure itself: the runtime adds no problem of its own for it.
    /// Without one (or when the handler throws) the failure is a problem in <see cref="SyncStatus.Problems"/> (it
    /// stays there); a throwing handler is also an <c>upload_callback</c> problem.
    /// </summary>
    public event Action<UploadRequest, SyncApiException>? UploadFailed;

    public SyncStatus Status
    {
        get
        {
            lock (_statusLock)
                return new SyncStatus(_state, _pendingUploads, _transfers.OrderBy(t => t.Key).Select(t => t.Value).ToList(),
                    _problems.Select(p => p.Problem).ToList(), _lastSync);
        }
    }

    // ---------------- lifecycle ----------------

    /// <summary>
    /// Loads <c>/account</c> and the spaces (a failure only sets the state; it is retried), then starts the event
    /// stream, the timers, the upload queue and the completion of the pins, and returns.
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        Task start;
        lock (_lifeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stop is not null) throw new InvalidOperationException("The runtime was already started.");
            _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _start = start = StartCoreAsync(_stop.Token);
        }
        await start.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private async Task StartCoreAsync(CancellationToken token)
    {
        await Task.Yield(); // StartAsync returns its task before the first round runs
        lock (_statusLock) _pendingUploads = _uploads.Pending;
        RaiseStatus();
        _mirror.ReplayPending(); // what the last run did not get to the platform; needs no connection
        await RoundAsync(token).ConfigureAwait(false);
        lock (_lifeLock)
        {
            if (token.IsCancellationRequested) return;
            _running = Task.WhenAll(
                Task.Run(() => Loop(EventLoopAsync, "events", token), CancellationToken.None),
                Task.Run(() => Loop(WorkLoopAsync, RoundKey, token), CancellationToken.None),
                Task.Run(() => Loop(PollLoopAsync, "poll", token), CancellationToken.None),
                Task.Run(() => Loop(AccountLoopAsync, "account", token), CancellationToken.None),
                Task.Run(() => Loop(UploadLoopAsync, "uploads", token), CancellationToken.None),
                Task.Run(() => Loop(PinLoopAsync, PinsKey, token), CancellationToken.None));
        }
    }

    /// <summary>
    /// Stops everything and waits for it, including a first round still running in <see cref="StartAsync"/>.
    /// Queued uploads stay queued. Safe to call more than once.
    /// </summary>
    public async Task StopAsync()
    {
        CancelStop();
        Task start;
        lock (_lifeLock) start = _start;
        await start.ConfigureAwait(false); // never faults: the round reports its errors
        Task running;
        lock (_lifeLock) running = _running; // set by the start task, which has finished
        await running.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        lock (_lifeLock)
        {
            if (_disposed) return;
            _disposed = true;
            _stop?.Dispose();
        }
        _statusDirty.Writer.TryComplete();
        await _dispatcher.ConfigureAwait(false);
    }

    /// <summary>Cancels the stop token, outside every lock (its callbacks run synchronously).</summary>
    private void CancelStop()
    {
        CancellationTokenSource? stop;
        lock (_lifeLock) stop = _disposed ? null : _stop;
        try
        {
            stop?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Disposed meanwhile: already stopped.
        }
    }

    /// <summary>Runs a background part; it ends with the token. Errors are reported (as problem <paramref name="key"/>), never thrown.</summary>
    private async Task Loop(Func<CancellationToken, Task> body, string key, CancellationToken token)
    {
        try
        {
            await body(token).ConfigureAwait(false);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            HandleFailure(e, key);
        }
    }

    // ---------------- reading (platform callbacks) ----------------

    /// <summary>Children of a folder; loads it from the server on first access (<see cref="MirrorSync.ListChildrenAsync"/>).</summary>
    public Task<IReadOnlyList<ItemRecord>> ListChildrenAsync(string folderId, CancellationToken ct = default) =>
        GuardAsync(() => _mirror.ListChildrenAsync(folderId, ct));

    /// <summary>The stored children of a folder; never calls the server.</summary>
    public IReadOnlyList<ItemRecord> GetChildren(string folderId) => _db.GetChildren(folderId);

    public ItemRecord? GetItem(string id) => _db.GetItem(id);

    /// <summary>The stored child with this name (name key comparison).</summary>
    public ItemRecord? Lookup(string parentId, string name) => _db.Lookup(parentId, name);

    public IReadOnlyList<SpaceView> GetSpaceViews() => _mirror.GetSpaceViews();

    /// <summary>
    /// Downloads a file's content (from <paramref name="offset"/>, <paramref name="length"/> bytes or to the end,
    /// with the stored content etag as <c>If-Range</c>); reported in <see cref="SyncStatus.Transfers"/> meanwhile.
    /// </summary>
    public async Task<long> DownloadAsync(string id, Stream destination, long offset = 0, long? length = null,
        CancellationToken ct = default)
    {
        var item = _db.GetItem(id);
        var total = length ?? (item is null ? null : Math.Max(0, item.Size - offset));
        long serial;
        lock (_statusLock)
        {
            serial = ++_transferSerial;
            _transfers[serial] = new TransferInfo(id, item?.Name ?? id, TransferDirection.Download, 0, total);
        }
        RaiseStatus();
        try
        {
            long? lastRaise = null;
            var progress = new Progress(written =>
            {
                lock (_statusLock)
                    if (_transfers.TryGetValue(serial, out var t)) _transfers[serial] = t with { BytesDone = written };
                // At most one status change per ProgressInterval; the snapshot always holds the latest count.
                var now = _time.GetTimestamp();
                if (lastRaise is { } last && _time.GetElapsedTime(last, now) < ProgressInterval) return;
                lastRaise = now;
                RaiseStatus();
            });
            return await GuardAsync(() => _api.DownloadAsync(id, destination, offset, length, item?.ContentEtag, progress, ct))
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_statusLock) _transfers.Remove(serial);
            RaiseStatus();
        }
    }

    // ---------------- writing ----------------

    /// <summary>Queues a local change for upload (see <see cref="UploadQueue"/>).</summary>
    public void EnqueueUpload(UploadRequest request) => _uploads.Enqueue(request);

    /// <summary>Drops the queued upload of <paramref name="key"/> (see <see cref="UploadQueue.Cancel"/>).</summary>
    public void CancelUpload(string key) => _uploads.Cancel(key);

    /// <summary>
    /// <c>POST /items</c> (<c>onConflict: fail</c>, a taken name throws <c>409 name_conflict</c>). The new folder is
    /// in the mirror on return and reported to the host before or shortly after it (another thread may be delivering
    /// concurrently).
    /// </summary>
    public async Task<ItemRecord> CreateFolderAsync(string parentId, string name, CancellationToken ct = default)
    {
        var item = await GuardAsync(() => _api.CreateFolderAsync(parentId, name, OnConflict.Fail, ct)).ConfigureAwait(false);
        // Done on the server: the mirror must follow even if the caller gives up now.
        await _mirror.ApplyAsync([new SyncChange(SyncIds.Upsert, item, null)], CancellationToken.None).ConfigureAwait(false);
        return Record(item);
    }

    /// <summary>
    /// <c>PATCH /items/:id</c> with the stored etag as <c>If-Match</c>: rename and/or move (null = unchanged), also
    /// to another space. The mirror holds the answer on return; an item moved below a folder that is not listed
    /// leaves the mirror (the returned record is then built from the server's answer). <c>412</c> (changed on the
    /// server meanwhile): the server's state is applied to the mirror (reported to the host as a remote change, so
    /// the platform restores the item), then the <see cref="SyncApiException"/> is rethrown.
    /// </summary>
    public async Task<ItemRecord> MoveAsync(string id, string? newParentId, string? newName, CancellationToken ct = default)
    {
        var etag = _db.GetItem(id)?.Etag;
        var item = await PreconditionAsync(() => _api.PatchItemAsync(id, newName, newParentId, etag, ct)).ConfigureAwait(false);
        await _mirror.ApplyAsync([new SyncChange(SyncIds.Upsert, item, null)], CancellationToken.None).ConfigureAwait(false);
        return Record(item);
    }

    /// <summary>
    /// <c>DELETE /items/:id</c> (to the trash) with the stored etag as <c>If-Match</c>; the item and its subtree
    /// leave the mirror on return. <c>412</c> is handled like in <see cref="MoveAsync"/>.
    /// </summary>
    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        var etag = _db.GetItem(id)?.Etag;
        await PreconditionAsync(async () =>
        {
            await _api.DeleteItemAsync(id, etag, ct).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        await _mirror.ApplyAsync([new SyncChange(SyncIds.Delete, null, id)], CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary><see cref="GuardAsync{T}"/>; a <c>412</c> first applies the server's current item (remote change).</summary>
    private async Task<T> PreconditionAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await GuardAsync(call).ConfigureAwait(false);
        }
        catch (SyncApiException e) when (e.Status == System.Net.HttpStatusCode.PreconditionFailed && e.Item is { } current)
        {
            await _mirror.ApplyAsync([new SyncChange(SyncIds.Upsert, current, null)], false, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The stored record of a server item, or one built from it when the mirror does not keep it.</summary>
    private ItemRecord Record(SyncItem i) => _db.GetItem(i.Id) ?? new ItemRecord(i.Id, i.SpaceOrPersonal, i.ParentId,
        i.Name, i.IsFolder, i.Size, i.Version, i.Etag, i.ContentEtag, i.Sha256, i.CreatedAt, i.ModifiedAt, i.Capabilities, false);

    // ---------------- pins ----------------

    /// <summary>Pins an item (lists a folder's subtree) and raises <see cref="ContentNeeded"/> with its files.</summary>
    public async Task PinAsync(string itemId, CancellationToken ct = default)
    {
        await GuardAsync(async () =>
        {
            await _pins.PinAsync(itemId, ct).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        var files = _pins.PinnedFiles()
            .Where(f => f.Id == itemId || _db.GetAncestors(f.Id).Any(a => a.Id == itemId))
            .Select(f => f.Id).ToList();
        RaiseContentNeeded(files);
    }

    public void Unpin(string itemId) => _pins.Unpin(itemId);

    /// <summary>
    /// "Free up space": no pin is left on the item or below it, and a pinned ancestor keeps everything else
    /// (<see cref="PinManager.Exclude"/>). Downloads and evicts nothing.
    /// </summary>
    public void Exclude(string itemId) => _pins.Exclude(itemId);

    public bool IsPinned(string id) => _pins.IsPinned(id);

    // ---------------- rounds ----------------

    /// <summary>
    /// "Sync now": the next round reloads <c>/account</c> and drains every space (coalesced with whatever is already
    /// requested). Returns at once; the round runs on the runtime's work loop (before <see cref="StartAsync"/> it waits
    /// for the start, after a stop it is dropped).
    /// </summary>
    public void RequestSync() => Request(account: true, allSpaces: true);

    private void Request(bool account = false, bool allSpaces = false, string? space = null)
    {
        lock (_workLock)
        {
            _accountDirty |= account;
            _allDirty |= allSpaces;
            if (space is not null) _dirtySpaces.Add(space);
        }
        _workSignal.Writer.TryWrite(true);
    }

    private async Task WorkLoopAsync(CancellationToken token)
    {
        while (await _workSignal.Reader.WaitToReadAsync(token).ConfigureAwait(false))
        {
            while (_workSignal.Reader.TryRead(out _)) { }
            await RoundAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>One round: reload the account if asked, then drain the requested spaces. Failed work stays requested.</summary>
    private async Task RoundAsync(CancellationToken token)
    {
        bool account, all;
        HashSet<string> spaces;
        lock (_workLock)
        {
            account = _accountDirty;
            all = _allDirty;
            spaces = _dirtySpaces;
            _accountDirty = _allDirty = false;
            _dirtySpaces = new HashSet<string>(StringComparer.Ordinal);
        }
        if (!account && !all && spaces.Count == 0) return;

        SetState(SyncState.Syncing);
        try
        {
            if (account)
            {
                var info = await _api.GetAccountAsync(token).ConfigureAwait(false);
                await _mirror.ReloadSpacesAsync(info, _ui, token).ConfigureAwait(false);
                lock (_workLock)
                {
                    // Pins are completed once the spaces are known (and again after a failed pin step).
                    _completePins |= !_pinsStarted;
                    _pinsStarted = true;
                }
            }
            bool completePins;
            lock (_workLock)
            {
                completePins = _pinsStarted && _completePins;
                if (completePins) _completePins = false;
            }
            if (completePins) _pinWork.Writer.TryWrite(PinWork.Complete);
            var ids = all ? _db.GetSpaces().Select(s => s.Id).ToList() : spaces.ToList();
            if (ids.Count > 0) await _mirror.DrainAsync(ids, token).ConfigureAwait(false);
            lock (_statusLock) _lastSync = _time.GetUtcNow();
            RemoveProblem(RoundKey);
            RemoveProblem(CertificateKey);
            SetState(SyncState.Idle);
        }
        catch (Exception e)
        {
            lock (_workLock)
            {
                _accountDirty |= account;
                _allDirty |= all;
                _dirtySpaces.UnionWith(spaces);
            }
            if (token.IsCancellationRequested) return;
            HandleFailure(e, RoundKey);
        }
    }

    // ---------------- event stream and timers ----------------

    private async Task EventLoopAsync(CancellationToken token)
    {
        try
        {
            await foreach (var e in _events.RunAsync(token).WithCancellation(token).ConfigureAwait(false))
                OnEvent(e);
        }
        finally
        {
            SetConnected(false);
        }
    }

    private void OnEvent(SyncEvent e)
    {
        switch (e)
        {
            case SyncEvent.Connected:
                SetConnected(true);
                break;
            case SyncEvent.Disconnected d:
                SetConnected(false);
                if (ServerCertificateException.Find(d.Error) is { } refused) HandleFailure(refused, null);
                break;
            case SyncEvent.Hello:
                SetConnected(true);
                Request(account: true, allSpaces: true);
                _uploads.RetryNow();
                try
                {
                    Connected?.Invoke();
                }
                catch (Exception ex)
                {
                    AddProblem(null, "host_callback", ex.Message);
                }
                break;
            case SyncEvent.Changes c:
                if (_db.GetCursor(c.Space) != c.Cursor) Request(space: c.Space);
                break;
            case SyncEvent.AccountChanged:
                Request(account: true);
                break;
        }
    }

    private void SetConnected(bool connected)
    {
        _connected = connected;
        _pollWake.Writer.TryWrite(true);
    }

    private bool NeedsPolling
    {
        get
        {
            if (!_connected) return true;
            lock (_statusLock) return _state is SyncState.Offline or SyncState.Error or SyncState.CertificateRefused;
        }
    }

    /// <summary>Every <see cref="PollInterval"/> while polling is needed; the timer stops when it is no longer.</summary>
    private async Task PollLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (!NeedsPolling)
            {
                await _pollWake.Reader.ReadAsync(token).ConfigureAwait(false);
                continue;
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var delay = Task.Delay(PollInterval, _time, cts.Token);
            while (true)
            {
                var wake = _pollWake.Reader.WaitToReadAsync(cts.Token).AsTask();
                if (await Task.WhenAny(delay, wake).ConfigureAwait(false) == delay) break;
                while (_pollWake.Reader.TryRead(out _)) { }
                if (!NeedsPolling) break;
            }
            await cts.CancelAsync().ConfigureAwait(false);
            if (delay.IsCompletedSuccessfully && NeedsPolling) Request(account: NeedsAccount(), allSpaces: true);
        }
    }

    /// <summary>The account never loaded (offline start): polling retries it too.</summary>
    private bool NeedsAccount()
    {
        lock (_workLock) return !_pinsStarted;
    }

    private async Task AccountLoopAsync(CancellationToken token)
    {
        while (true)
        {
            await Task.Delay(AccountInterval, _time, token).ConfigureAwait(false);
            Request(account: true);
        }
    }

    // ---------------- uploads ----------------

    private async Task UploadLoopAsync(CancellationToken token)
    {
        while (true)
        {
            try
            {
                await _uploads.RunAsync(OnUploadCompletedAsync, OnUploadFailedAsync, token).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                HandleFailure(e, "uploads");
                if (e is SyncApiException { IsAuthFailure: true }) return;
                await Task.Delay(PollInterval, _time, token).ConfigureAwait(false);
            }
        }
    }

    private async Task OnUploadCompletedAsync(UploadResult result)
    {
        // Local changes (the platform holds that content), except the server version after a conflict, which the
        // platform must fetch.
        await _mirror.ApplyAsync([new SyncChange(SyncIds.Upsert, result.Item, null)], result.ServerVersionOf is null)
            .ConfigureAwait(false);
        if (result.ConflictCopy is { } copy)
            await _mirror.ApplyAsync([new SyncChange(SyncIds.Upsert, copy, null)]).ConfigureAwait(false);
        RemoveProblem(UploadKey(result.Request));
        try
        {
            UploadCompleted?.Invoke(result);
        }
        catch (Exception e)
        {
            AddProblem(null, "upload_callback", e.Message);
        }
        Request(space: result.Item.SpaceOrPersonal);
    }

    private Task OnUploadFailedAsync(UploadRequest request, SyncApiException error)
    {
        var handler = UploadFailed;
        if (handler is null)
        {
            AddProblem(UploadKey(request), request.LocalPath, CodeOf(error), error.Message);
            return Task.CompletedTask;
        }
        try
        {
            handler(request, error);
        }
        catch (Exception e)
        {
            AddProblem(UploadKey(request), request.LocalPath, CodeOf(error), error.Message);
            AddProblem(null, "upload_callback", e.Message);
        }
        return Task.CompletedTask;
    }

    private void OnUploadsChanged()
    {
        lock (_statusLock)
        {
            // Read under the lock: Changed is raised on several threads, and a count read before the lock could be
            // stored after a newer one (a finished upload would stay pending). The database lock nests inside
            // _statusLock here; nothing takes _statusLock while holding the database lock.
            var pending = _uploads.Pending;
            if (_pendingUploads == pending) return;
            _pendingUploads = pending;
        }
        RaiseStatus();
    }

    private static string UploadKey(UploadRequest request) => "upload:" + request.Key;

    // Running uploads in _transfers by upload key (one attempt per key at a time), with the last status raise.
    private readonly Dictionary<string, (long Serial, long? LastRaise)> _uploadTransfers = new(StringComparer.Ordinal);

    /// <summary>Upload progress into <see cref="SyncStatus.Transfers"/>, throttled like downloads.</summary>
    private void OnUploadProgress(UploadProgress p)
    {
        var key = p.Request.Key;
        bool raise;
        lock (_statusLock)
        {
            if (p.Ended)
            {
                if (!_uploadTransfers.Remove(key, out var ended)) return;
                _transfers.Remove(ended.Serial);
                raise = true;
            }
            else if (!_uploadTransfers.TryGetValue(key, out var running))
            {
                var serial = ++_transferSerial;
                _uploadTransfers[key] = (serial, null);
                // A new file has no id yet: the upload key stands in.
                _transfers[serial] = new TransferInfo(p.Request.ItemId ?? key, p.Name, TransferDirection.Upload, p.BytesSent, p.BytesTotal);
                raise = true;
            }
            else
            {
                if (_transfers.TryGetValue(running.Serial, out var t)) _transfers[running.Serial] = t with { BytesDone = p.BytesSent };
                var now = _time.GetTimestamp();
                raise = running.LastRaise is not { } last || _time.GetElapsedTime(last, now) >= ProgressInterval;
                if (raise) _uploadTransfers[key] = (running.Serial, now);
            }
        }
        if (raise) RaiseStatus();
    }

    // ---------------- pins ----------------

    private sealed record PinWork(IReadOnlyList<ItemChange>? Changes)
    {
        public static readonly PinWork Complete = new((IReadOnlyList<ItemChange>?)null);
    }

    /// <summary>The PinManager contract, outside the host callbacks: for every reported change set (drains, listings, writes).</summary>
    private async Task PinLoopAsync(CancellationToken token)
    {
        await foreach (var work in _pinWork.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            try
            {
                IReadOnlyList<string> files;
                if (work.Changes is not { } changes)
                {
                    files = await _pins.CompletePinsAsync(token).ConfigureAwait(false);
                }
                else
                {
                    var needed = _pins.FilesNeedingContent(changes);
                    var expanded = await _pins.ExpandPinsAsync(changes, token).ConfigureAwait(false);
                    files = needed.Union(expanded, StringComparer.Ordinal).ToList();
                    _pins.OnRemoved(changes.Where(c => c.New is null).Select(c => c.Old!.Id));
                }
                RemoveProblem(PinsKey);
                RaiseContentNeeded(files);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                // CompletePinsAsync covers whatever this missed: it runs again after the next successful round.
                lock (_workLock) _completePins = true;
                HandleFailure(e, PinsKey);
            }
        }
    }

    private void RaiseContentNeeded(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return;
        // The list was computed before (listings in between): an Exclude/Unpin meanwhile must not download.
        files = _pins.WherePinned(files);
        if (files.Count == 0) return;
        try
        {
            ContentNeeded?.Invoke(files);
        }
        catch (Exception e)
        {
            AddProblem(null, "content_callback", e.Message);
        }
    }

    /// <summary>Forwards to the platform's host and queues the changes for the pins.</summary>
    private sealed class HostProxy(SyncAccountRuntime runtime, ISyncHost host) : ISyncHost
    {
        public void OnSpacesChanged(IReadOnlyList<SpaceView> spaces) => host.OnSpacesChanged(spaces);

        public void OnRemoteChanged(IReadOnlyList<ItemChange> changes)
        {
            try
            {
                host.OnRemoteChanged(changes);
            }
            finally
            {
                runtime._pinWork.Writer.TryWrite(new PinWork(changes));
                // The server's state of the item arrived: a given-up refetch no longer matters. Local changes (this
                // client's own writes) say nothing about the server state and keep the problem.
                foreach (var c in changes)
                    if (!c.Local && (c.New ?? c.Old) is { } item) runtime.RemoveProblem(RefetchKey(item.Id));
            }
        }
    }

    // ---------------- failures and status ----------------

    /// <summary>Runs a call of the platform: a transient error sets Offline, a 401 stops everything; both rethrow.</summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (SyncApiException e) when (e.IsTransient || e.IsAuthFailure)
        {
            HandleFailure(e, null);
            throw;
        }
    }

    /// <summary>
    /// 401 → AuthRequired/SignedOut and stop; a refused certificate → CertificateRefused and its problem, until a round
    /// succeeds; transient → Offline; anything else → a problem and Error. With a
    /// <paramref name="key"/> (the failing part), repeated failures update one problem that the part's next success clears.
    /// </summary>
    private void HandleFailure(Exception e, string? key)
    {
        switch (e)
        {
            case SyncApiException { IsAuthFailure: true } auth:
                // SignedOut deletes local data. Over plain http anybody on the network can forge this answer: then the
                // user only has to sign in again.
                var trusted = Account.Origin.Scheme == Uri.UriSchemeHttps || Account.Origin.IsLoopback;
                SetState(auth.IsDeviceRevoked && trusted ? SyncState.SignedOut : SyncState.AuthRequired);
                CancelStop();
                break;
            case Exception when ServerCertificateException.Find(e) is not null:
                AddProblem(CertificateKey, null, SyncProblem.CertificateRefused, CoreStrings.Format(_ui,
                    Account.CertificateSha256 is null ? "Problem_CertificateUntrusted" : "Problem_CertificateChanged"));
                SetState(SyncState.CertificateRefused);
                break;
            case SyncApiException { IsTransient: true }:
                SetState(SyncState.Offline);
                break;
            default:
                AddProblem(key, null, CodeOf(e), e.Message);
                SetState(SyncState.Error);
                break;
        }
    }

    /// <summary>
    /// A refetch was given up: one problem per item (<c>refetch:&lt;id&gt;</c>, updated in place), with the item's
    /// path in the mirror and its name in the text.
    /// </summary>
    private void OnRefetchAbandoned(string id, Exception e)
    {
        var item = _db.GetItem(id);
        var text = CoreStrings.Format(_ui, "Problem_RefetchAbandoned", item?.Name ?? id, e.Message);
        AddProblem(RefetchKey(id), item is null ? null : MirrorPath(item), CodeOf(e), text);
    }

    /// <summary>
    /// The item's path below the sync root, <c>/</c>-separated: the space's display name, then the names below the
    /// space root. Null when the chain up to the space root is not stored.
    /// </summary>
    private string? MirrorPath(ItemRecord item)
    {
        var chain = _db.GetAncestors(item.Id).Append(item).ToList();
        var space = _mirror.GetSpaceViews().FirstOrDefault(v => v.Space.RootId == chain[0].Id);
        if (space is null) return null;
        return string.Join('/', chain.Skip(1).Select(i => i.Name).Prepend(space.DisplayName));
    }

    private static string RefetchKey(string id) => "refetch:" + id;

    private const string RoundKey = "round";
    private const string PinsKey = "pins";
    private const string CertificateKey = "certificate";

    private static string CodeOf(Exception e) => e switch
    {
        SyncApiException { Code: { } code } => code,
        SyncApiException { IsTransport: true } => "transport",
        SyncApiException api => "http_" + ((int)api.Status).ToString(CultureInfo.InvariantCulture),
        _ => "internal",
    };

    private void SetState(SyncState state)
    {
        lock (_statusLock)
        {
            // AuthRequired and SignedOut are final for this runtime.
            if (_state == state || _state is SyncState.AuthRequired or SyncState.SignedOut) return;
            _state = state;
        }
        _pollWake.Writer.TryWrite(true);
        RaiseStatus();
    }

    private void AddProblem(string? path, string code, string message) => AddProblem(null, path, code, message);

    /// <summary>Adds a problem (newest first, at most 50). With a <paramref name="key"/>, an existing problem of the key is updated in place.</summary>
    private void AddProblem(string? key, string? path, string code, string message)
    {
        lock (_statusLock)
        {
            var i = key is null ? -1 : _problems.FindIndex(p => p.Key == key);
            if (i >= 0)
            {
                var old = _problems[i].Problem;
                _problems[i] = (key, old with { Path = path, Code = code, Message = message });
            }
            else
            {
                _problems.Insert(0, (key, new SyncProblem(_time.GetUtcNow(), path, code, message)));
                if (_problems.Count > SyncStatus.MaxProblems) _problems.RemoveRange(SyncStatus.MaxProblems, _problems.Count - SyncStatus.MaxProblems);
            }
        }
        RaiseStatus();
    }

    private void RemoveProblem(string key)
    {
        lock (_statusLock)
            if (_problems.RemoveAll(p => p.Key == key) == 0) return;
        RaiseStatus();
    }

    /// <summary>Marks the status changed; the dispatcher raises <see cref="StatusChanged"/>.</summary>
    private void RaiseStatus() => _statusDirty.Writer.TryWrite(true);

    private async Task DispatchStatusAsync()
    {
        await foreach (var _ in _statusDirty.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                StatusChanged?.Invoke(Status);
            }
            catch
            {
                // A faulty status handler must not break the runtime; reporting it would raise again.
            }
        }
    }

    private static Channel<bool> Signal() =>
        Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private sealed class Progress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
