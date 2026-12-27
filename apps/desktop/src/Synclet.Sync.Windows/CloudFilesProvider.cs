using Synclet.Sync.Core.Api;
using Synclet.Sync.Placeholders;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Vanara.PInvoke;
using static Vanara.PInvoke.CldApi;

namespace Synclet.Sync.Windows;

/// <summary>
/// Connection to a registered sync root (<c>CfConnectSyncRoot</c>) and its callbacks:
/// <list type="bullet">
/// <item>FETCH_PLACEHOLDERS: a folder is opened for the first time; answer with its children from
/// <see cref="IContentSource.ChildrenAsync"/> and mark it fully populated (no further callbacks for it).</item>
/// <item>FETCH_DATA: hydrate a file; data from <see cref="IContentSource.ReadAsync"/> goes to
/// <c>CfExecute(TRANSFER_DATA)</c> in 4 MB blocks at 4 KB aligned offsets, with progress.</item>
/// <item>CANCEL_FETCH_DATA: cancel the running read. Windows has dropped the request by then, so it is not
/// answered; reads cancelled by <see cref="Disconnect"/> are answered with STATUS_CLOUD_FILE_REQUEST_CANCELED.</item>
/// <item>NOTIFY_DELETE / NOTIFY_RENAME (only with an <see cref="ILocalGuard"/>): another program is about to delete,
/// rename or move a placeholder; the guard decides on the callback thread, a refusal is answered with
/// STATUS_CLOUD_FILE_ACCESS_DENIED (the program gets "access denied") and reported through <see cref="ActionDenied"/>.</item>
/// </list>
/// Callbacks never throw into native code: a failure is logged and the request answered with
/// STATUS_CLOUD_FILE_UNSUCCESSFUL. All background work is tracked; <see cref="Disconnect"/> cancels and drains it
/// before it disconnects, and nothing calls CfExecute after that.
/// Placeholder identity is the server ID (UTF-8). The sync root itself has the ID <see cref="RootId"/>.
/// File system access from the connected process itself never triggers these callbacks (Windows exempts the
/// provider), so this process must create and update placeholders through the Cloud Files API only.
/// </summary>
public sealed class CloudFilesProvider : IDisposable
{
    /// <summary>Folder ID the content source sees for the sync root.</summary>
    public const string RootId = "";

    /// <summary>TRANSFER_DATA block size (a multiple of 4 KB).</summary>
    public const int TransferChunkSize = 4 * 1024 * 1024;

    internal const int StatusSuccess = 0;
    internal const int StatusCloudFileUnsuccessful = unchecked((int)0xC000CF12);
    internal const int StatusCloudFileNetworkUnavailable = unchecked((int)0xC000CF11);
    internal const int StatusCloudFileRequestCanceled = unchecked((int)0xC000CF1B);
    internal const int StatusCloudFileAccessDenied = unchecked((int)0xC000CF18);

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(1);

    private readonly string _rootPath;
    private readonly IContentSource _source;
    private readonly ILocalGuard? _guard;
    private readonly ISyncLog _log;
    private readonly ConcurrentDictionary<long, Fetch> _fetches = new();
    private readonly ConcurrentDictionary<Task, byte> _work = new();
    private long _nextFetch;
    private int _lateExecutes;

    // The delegates must stay referenced for the lifetime of the connection (GC).
    private CF_CALLBACK_REGISTRATION[]? _table;
    private CF_CONNECTION_KEY _key;
    private CancellationTokenSource _shutdown = new();
    private volatile bool _connected;
    /// <summary>New requests are served (false from the start of <see cref="Disconnect"/>).</summary>
    private volatile bool _accepting;
    /// <summary>Callbacks running right now (Disconnect waits for them).</summary>
    private int _inCallbacks;
    /// <summary>True on a thread while it runs a callback: answering it is valid while the connection exists.</summary>
    [ThreadStatic] private static bool t_inCallback;

    /// <param name="guard">Decides NOTIFY_DELETE/NOTIFY_RENAME; null: those callbacks are not registered (Windows
    /// then deletes and renames without asking).</param>
    public CloudFilesProvider(string rootPath, IContentSource source, ISyncLog log, ILocalGuard? guard = null)
    {
        _rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        _source = source;
        _guard = guard;
        _log = log;
    }

    /// <summary>
    /// A delete, rename or move by another program was refused: (full path, <see cref="LocalProblemCodes"/> reason).
    /// Raised on a background thread after the request was answered.
    /// </summary>
    public event Action<string, string>? ActionDenied;

    public bool IsConnected => _connected;

    /// <summary>A block was handed to TRANSFER_DATA: (file offset, length).</summary>
    internal event Action<long, long>? DataTransferred;

    /// <summary>A FETCH_DATA request finished: (server ID, final NTSTATUS).</summary>
    internal event Action<string, int>? FetchDataCompleted;

    /// <summary>A CfExecute call went to Cloud Files: (operation, completion status, result).</summary>
    internal event Action<CF_OPERATION_TYPE, int, HRESULT>? Executed;

    /// <summary>CANCEL_FETCH_DATA arrived: (file path, flags).</summary>
    internal event Action<string, CF_CALLBACK_CANCEL_FLAGS>? CancelReceived;

    /// <summary>CfExecute calls that were dropped because the provider was no longer connected.</summary>
    internal int LateExecutes => _lateExecutes;

    public void Connect()
    {
        if (_connected) return;
        var table = new List<CF_CALLBACK_REGISTRATION>
        {
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS, Callback = OnFetchPlaceholders },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = OnFetchData },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = OnCancelFetchData },
        };
        if (_guard is not null)
        {
            table.Add(new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DELETE, Callback = OnNotifyDelete });
            table.Add(new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME, Callback = OnNotifyRename });
        }
        table.Add(CF_CALLBACK_REGISTRATION.CF_CALLBACK_REGISTRATION_END);
        _table = [.. table];
        _shutdown = new CancellationTokenSource();
        _connected = true;
        _accepting = true;
        var hr = CfConnectSyncRoot(_rootPath, _table, IntPtr.Zero,
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH, out _key);
        if (hr.Failed)
        {
            _connected = false;
            throw new InvalidOperationException($"CfConnectSyncRoot failed: {hr}");
        }
        _log.Info($"Sync root connected: {_rootPath}");
    }

    /// <summary>
    /// Cancels all running listings and reads (their requests are answered with
    /// STATUS_CLOUD_FILE_REQUEST_CANCELED), waits up to 10 s for them, then disconnects.
    /// </summary>
    public void Disconnect()
    {
        if (!_connected) return;
        // Requests arriving from now on are answered as cancelled right in their callback (Windows may send another
        // FETCH_DATA for a read whose first request was just cancelled); work that started is cancelled and drained
        // until nothing runs any more, so no answer comes too late.
        _accepting = false;
        _shutdown.Cancel();
        var deadline = DateTime.UtcNow + DrainTimeout;
        while (true)
        {
            var running = _work.Keys.ToArray();
            if (running.Length == 0 && Volatile.Read(ref _inCallbacks) == 0) break;
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                _log.Warn($"{running.Count(t => !t.IsCompleted)} Cloud Files request(s) still running at disconnect.");
                break;
            }
            try
            {
                Task.WhenAll(running).Wait(left < TimeSpan.FromMilliseconds(50) ? left : TimeSpan.FromMilliseconds(50));
            }
            catch (AggregateException)
            {
                // The tasks log their own failures.
            }
        }
        _connected = false;
        var hr = CfDisconnectSyncRoot(_key);
        if (hr.Failed) _log.Warn($"CfDisconnectSyncRoot failed: {hr}");
        _shutdown.Dispose();
        _log.Info($"Sync root disconnected: {_rootPath}");
    }

    /// <summary>Runs callback work in the background and keeps track of it for <see cref="Disconnect"/>.</summary>
    private void Track(Func<Task> work)
    {
        // Registered before it starts, so a fast task cannot finish before it is tracked.
        var start = new Task<Task>(work);
        var task = start.Unwrap();
        _work.TryAdd(task, 0);
        task.ContinueWith(t => _work.TryRemove(t, out _), TaskScheduler.Default);
        start.Start(TaskScheduler.Default);
    }

    /// <summary>All CfExecute calls go through here: never after disconnect, and observable by the tests.</summary>
    private HRESULT Execute(CF_OPERATION_INFO op, ref CF_OPERATION_PARAMETERS parameters, int status)
    {
        if (!_connected && !t_inCallback)
        {
            Interlocked.Increment(ref _lateExecutes);
            return new HRESULT(unchecked((int)0x80004004)); // E_ABORT
        }
        var hr = CfExecute(op, ref parameters);
        Executed?.Invoke(op.Type, status, hr);
        return hr;
    }

    public void Dispose() => Disconnect();

    // ------------------------------------------------------------ FETCH_PLACEHOLDERS

    private void OnFetchPlaceholders(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        Interlocked.Increment(ref _inCallbacks);
        t_inCallback = true;
        try
        {
            OnFetchPlaceholdersCore(info, parameters);
        }
        finally
        {
            t_inCallback = false;
            Interlocked.Decrement(ref _inCallbacks);
        }
    }

    private void OnFetchPlaceholdersCore(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        // Nothing may escape into native code. CF_CALLBACK_INFO is only valid during the callback: copy what is
        // needed and answer asynchronously.
        CF_OPERATION_INFO? answer = null;
        var path = "";
        try
        {
            var op = OperationInfo(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS);
            answer = op;
            path = ToFullPath(info, info.NormalizedPath);
            var folderId = info.FileId == info.SyncRootFileId ? RootId : ReadIdentity(info);
            if (!_accepting)
            {
                FailPlaceholders(op, StatusCloudFileRequestCanceled);
                return;
            }
            var shutdown = _shutdown.Token;
            Track(async () =>
            {
                IReadOnlyList<PlaceholderInfo> children;
                try
                {
                    if (folderId == null) throw new InvalidOperationException("Placeholder folder without server ID.");
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                    cts.CancelAfter(FetchTimeout);
                    children = await _source.ChildrenAsync(folderId, cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Listing failed: {path}", ex);
                    FailPlaceholders(op, StatusCloudFileUnsuccessful);
                    return;
                }
                bool[] created;
                try
                {
                    created = TransferPlaceholders(op, children, StatusSuccess);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Transferring the listing failed: {path}", ex);
                    ListingCompleted(folderId, [], children, populated: false);
                    FailPlaceholders(op, StatusCloudFileUnsuccessful);
                    return;
                }
                var failed = children.Where((_, i) => !created[i]).ToList();
                if (failed.Count > 0) _log.Warn($"{failed.Count} placeholder(s) could not be created in {path}.");
                ListingCompleted(folderId, children.Where((_, i) => created[i]).ToList(), failed, populated: true);
            });
        }
        catch (Exception ex)
        {
            _log.Error($"FETCH_PLACEHOLDERS callback failed: {path}", ex);
            if (answer is { } op) FailPlaceholders(op, StatusCloudFileUnsuccessful);
        }
    }

    private void FailPlaceholders(CF_OPERATION_INFO op, int status)
    {
        try
        {
            TransferPlaceholders(op, [], status);
        }
        catch (Exception ex)
        {
            _log.Warn("Reporting the listing error to Cloud Files failed.", ex);
        }
    }

    private void ListingCompleted(string folderId, IReadOnlyList<PlaceholderInfo> created, IReadOnlyList<PlaceholderInfo> failed,
        bool populated)
    {
        try
        {
            _source.ListingCompleted(folderId, created, failed, populated);
        }
        catch (Exception ex)
        {
            _log.Error($"Handling the finished listing of {folderId} failed.", ex);
        }
    }

    /// <summary>Answers a listing; returns which children Windows created (an existing one counts as created).</summary>
    private bool[] TransferPlaceholders(CF_OPERATION_INFO op, IReadOnlyList<PlaceholderInfo> children, int status)
    {
        var size = Marshal.SizeOf<CF_PLACEHOLDER_CREATE_INFO>();
        var pins = new List<GCHandle>(children.Count);
        var array = children.Count == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(size * children.Count);
        var written = 0;
        try
        {
            foreach (var child in children)
            {
                var identity = Encoding.UTF8.GetBytes(child.Id);
                var pin = GCHandle.Alloc(identity, GCHandleType.Pinned);
                pins.Add(pin);
                // Child folders keep on-demand population: they get their own FETCH_PLACEHOLDERS when opened.
                var entry = new CF_PLACEHOLDER_CREATE_INFO
                {
                    RelativeFileName = child.Name,
                    FsMetadata = CloudFilesPlaceholders.Metadata(child),
                    FileIdentity = pin.AddrOfPinnedObject(),
                    FileIdentityLength = (uint)identity.Length,
                    Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
                };
                Marshal.StructureToPtr(entry, array + written * size, false);
                written++;
            }
            var transfer = new CF_OPERATION_PARAMETERS.TRANSFERPLACEHOLDERS
            {
                // Marks the folder being listed as fully populated: Windows stops asking for it.
                Flags = status == StatusSuccess
                    ? CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION
                    : CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_NONE,
                CompletionStatus = new NTStatus(status),
                PlaceholderTotalCount = (uint)children.Count,
                PlaceholderArray = array,
                PlaceholderCount = (uint)children.Count,
            };
            var opParams = CF_OPERATION_PARAMETERS.Create(transfer);
            var hr = Execute(op, ref opParams, status);
            if (hr.Failed) throw new IOException($"CfExecute(TRANSFER_PLACEHOLDERS) failed: {hr}");
            var created = new bool[written];
            for (var i = 0; i < written; i++)
            {
                var result = Marshal.PtrToStructure<CF_PLACEHOLDER_CREATE_INFO>(array + i * size).Result;
                created[i] = result.Succeeded || result.Equals(CloudFilesPlaceholders.ErrorAlreadyExists);
                if (!created[i]) _log.Warn($"Placeholder {children[i].Name} could not be created: {result}");
            }
            return created;
        }
        finally
        {
            for (var i = 0; i < written; i++) Marshal.DestroyStructure<CF_PLACEHOLDER_CREATE_INFO>(array + i * size);
            if (array != IntPtr.Zero) Marshal.FreeHGlobal(array);
            foreach (var pin in pins) pin.Free();
        }
    }

    // ------------------------------------------------------------ FETCH_DATA

    private void OnFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        Interlocked.Increment(ref _inCallbacks);
        t_inCallback = true;
        try
        {
            OnFetchDataCore(info, parameters);
        }
        finally
        {
            t_inCallback = false;
            Interlocked.Decrement(ref _inCallbacks);
        }
    }

    private void OnFetchDataCore(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var connectionKey = info.ConnectionKey;
        var transferKey = info.TransferKey;
        var requestKey = info.RequestKey;
        long offset = 0, length = 0;
        var path = "";
        try
        {
            path = ToFullPath(info, info.NormalizedPath);
            var fileId = info.FileId;
            var serverId = ReadIdentity(info);
            var fetchData = parameters.FetchData;
            (offset, length) = ChunkingStream.AlignRange(fetchData.RequiredFileOffset, fetchData.RequiredLength, info.FileSize);
            if (!_accepting)
            {
                _log.Info($"Fetching data cancelled (disconnecting): {path}");
                TryFail(connectionKey, transferKey, requestKey, offset, length, StatusCloudFileRequestCanceled);
                FetchDataCompleted?.Invoke(serverId ?? "", StatusCloudFileRequestCanceled);
                return;
            }
            var fetch = new Fetch(fileId, offset, length, CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token));
            fetch.Cancel.CancelAfter(FetchTimeout);
            var handle = Interlocked.Increment(ref _nextFetch);
            _fetches[handle] = fetch;
            var (start, size) = (offset, length);
            Track(() => FetchDataAsync(connectionKey, transferKey, requestKey, serverId, path, start, size, fetch, handle));
        }
        catch (Exception ex)
        {
            _log.Error($"FETCH_DATA callback failed: {path}", ex);
            TryFail(connectionKey, transferKey, requestKey, offset, length, StatusCloudFileUnsuccessful);
        }
    }

    private async Task FetchDataAsync(CF_CONNECTION_KEY connectionKey, CF_TRANSFER_KEY transferKey, CF_REQUEST_KEY requestKey,
        string? serverId, string path, long offset, long length, Fetch fetch, long handle)
    {
        var status = StatusSuccess;
        try
        {
            if (serverId == null) throw new InvalidOperationException("Placeholder without server ID.");
            // Progress resets Windows' 60 s request timeout, so it is reported while a block fills, about once a
            // second, not only when a whole block is transferred.
            var lastProgress = DateTime.MinValue;
            var stream = new ChunkingStream(offset, TransferChunkSize, length,
                (data, at) =>
                {
                    Transfer(connectionKey, transferKey, requestKey, data, at, StatusSuccess);
                    DataTransferred?.Invoke(at, data.Length);
                },
                received =>
                {
                    var now = DateTime.UtcNow;
                    if (now - lastProgress < ProgressInterval && received < length) return;
                    lastProgress = now;
                    CfReportProviderProgress(connectionKey, transferKey, length, received);
                });
            var read = await _source.ReadAsync(serverId, stream, offset, length, fetch.Cancel.Token).ConfigureAwait(false);
            stream.Complete();
            if (read != length || stream.Transferred != length)
                throw new IOException($"Wrong amount of data: source reported {read}, transferred {stream.Transferred}, requested {length}.");
        }
        catch (Exception ex)
        {
            status = FetchStatus(ex);
            if (status == StatusCloudFileRequestCanceled && fetch.CancelledByWindows)
            {
                // Windows already dropped the request (CANCEL_FETCH_DATA); answering it would fail with
                // ERROR_CLOUD_FILE_REQUEST_CANCELED.
                _log.Info($"Fetching data cancelled by Windows: {path}");
            }
            else
            {
                if (status == StatusCloudFileRequestCanceled) _log.Info($"Fetching data cancelled: {path}");
                else _log.Warn($"Fetching data failed: {path}", ex);
                TryFail(connectionKey, transferKey, requestKey, offset, length, status);
            }
        }
        finally
        {
            _fetches.TryRemove(handle, out _);
            fetch.Cancel.Dispose();
            FetchDataCompleted?.Invoke(serverId ?? "", status);
        }
    }

    /// <summary>What Windows tells the program that opened the file.</summary>
    internal static int FetchStatus(Exception ex) => ex switch
    {
        OperationCanceledException => StatusCloudFileRequestCanceled,
        HttpRequestException or SyncApiException { IsTransport: true } => StatusCloudFileNetworkUnavailable,
        _ => StatusCloudFileUnsuccessful,
    };

    private void TryFail(CF_CONNECTION_KEY connectionKey, CF_TRANSFER_KEY transferKey, CF_REQUEST_KEY requestKey,
        long offset, long length, int status)
    {
        try
        {
            Transfer(connectionKey, transferKey, requestKey, ReadOnlyMemory<byte>.Empty, offset, status, length);
        }
        catch (Exception ex)
        {
            _log.Warn("Reporting the fetch error to Cloud Files failed.", ex);
        }
    }

    private void OnCancelFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        Interlocked.Increment(ref _inCallbacks);
        t_inCallback = true;
        try
        {
            OnCancelFetchDataCore(info, parameters);
        }
        finally
        {
            t_inCallback = false;
            Interlocked.Decrement(ref _inCallbacks);
        }
    }

    private void OnCancelFetchDataCore(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        try
        {
            var fileId = info.FileId;
            var cancel = parameters.Cancel;
            long start = cancel.FetchData.FileOffset, end = cancel.FetchData.FileOffset + cancel.FetchData.Length;
            var matched = 0;
            foreach (var fetch in _fetches.Values)
            {
                if (fetch.FileId != fileId || fetch.Offset >= end || fetch.Offset + fetch.Length <= start) continue;
                fetch.CancelledByWindows = true;
                TryCancel(fetch);
                matched++;
            }
            var path = ToFullPath(info, info.NormalizedPath);
            _log.Info($"Fetch cancelled by Windows ({cancel.Flags}, {matched} read(s)): {path}");
            CancelReceived?.Invoke(path, cancel.Flags);
        }
        catch (Exception ex)
        {
            _log.Error("CANCEL_FETCH_DATA callback failed.", ex);
        }
    }

    private static void TryCancel(Fetch fetch)
    {
        try
        {
            fetch.Cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Finished in the meantime.
        }
    }

    private unsafe void Transfer(CF_CONNECTION_KEY connectionKey, CF_TRANSFER_KEY transferKey, CF_REQUEST_KEY requestKey,
        ReadOnlyMemory<byte> data, long offset, int status, long? failedLength = null)
    {
        fixed (byte* buffer = data.Span)
        {
            var op = new CF_OPERATION_INFO
            {
                StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
                Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
                ConnectionKey = connectionKey,
                TransferKey = transferKey,
                RequestKey = requestKey,
            };
            var transfer = new CF_OPERATION_PARAMETERS.TRANSFERDATA
            {
                Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
                CompletionStatus = new NTStatus(status),
                Buffer = status == StatusSuccess ? (IntPtr)buffer : IntPtr.Zero,
                Offset = offset,
                Length = failedLength ?? data.Length,
            };
            var opParams = CF_OPERATION_PARAMETERS.Create(transfer);
            var hr = Execute(op, ref opParams, status);
            if (hr.Failed) throw new IOException($"CfExecute(TRANSFER_DATA) failed: {hr}");
        }
    }

    // ------------------------------------------------------------ NOTIFY_DELETE / NOTIFY_RENAME

    private void OnNotifyDelete(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        Interlocked.Increment(ref _inCallbacks);
        t_inCallback = true;
        try
        {
            OnNotifyDeleteCore(info, parameters);
        }
        finally
        {
            t_inCallback = false;
            Interlocked.Decrement(ref _inCallbacks);
        }
    }

    private void OnNotifyDeleteCore(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var path = "";
        var decision = LocalActionDecision.Allow;
        try
        {
            path = ToFullPath(info, info.NormalizedPath);
            decision = _guard!.CanDelete(path);
        }
        catch (Exception ex)
        {
            // Allowed: the local change processor restores what may not be deleted.
            _log.Error($"NOTIFY_DELETE check failed: {path}", ex);
        }
        Acknowledge(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DELETE, path, decision, (in CF_OPERATION_INFO op, int status) =>
        {
            var ack = new CF_OPERATION_PARAMETERS.ACKDELETE
            {
                Flags = CF_OPERATION_ACK_DELETE_FLAGS.CF_OPERATION_ACK_DELETE_FLAG_NONE,
                CompletionStatus = new NTStatus(status),
            };
            var p = CF_OPERATION_PARAMETERS.Create(ack);
            return Execute(op, ref p, status);
        });
    }

    private void OnNotifyRename(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        Interlocked.Increment(ref _inCallbacks);
        t_inCallback = true;
        try
        {
            OnNotifyRenameCore(info, parameters);
        }
        finally
        {
            t_inCallback = false;
            Interlocked.Decrement(ref _inCallbacks);
        }
    }

    private void OnNotifyRenameCore(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var path = "";
        var decision = LocalActionDecision.Allow;
        try
        {
            path = ToFullPath(info, info.NormalizedPath);
            var rename = parameters.Rename;
            var target = rename.Flags.HasFlag(CF_CALLBACK_RENAME_FLAGS.CF_CALLBACK_RENAME_FLAG_TARGET_IN_SCOPE)
                ? ToFullPath(info, rename.TargetPath)
                : null;
            decision = _guard!.CanRename(path, target);
        }
        catch (Exception ex)
        {
            _log.Error($"NOTIFY_RENAME check failed: {path}", ex);
        }
        Acknowledge(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_RENAME, path, decision, (in CF_OPERATION_INFO op, int status) =>
        {
            var ack = new CF_OPERATION_PARAMETERS.ACKRENAME
            {
                Flags = CF_OPERATION_ACK_RENAME_FLAGS.CF_OPERATION_ACK_RENAME_FLAG_NONE,
                CompletionStatus = new NTStatus(status),
            };
            var p = CF_OPERATION_PARAMETERS.Create(ack);
            return Execute(op, ref p, status);
        });
    }

    private delegate HRESULT AckCall(in CF_OPERATION_INFO op, int status);

    /// <summary>Answers a NOTIFY_* callback on its own thread (the guard is fast) and reports a refusal.</summary>
    private void Acknowledge(in CF_CALLBACK_INFO info, CF_OPERATION_TYPE type, string path, LocalActionDecision decision, AckCall ack)
    {
        var status = decision.Allowed ? StatusSuccess : StatusCloudFileAccessDenied;
        try
        {
            var op = OperationInfo(info, type);
            var hr = ack(op, status);
            if (hr.Failed) _log.Warn($"Answering {type} failed for {path}: {hr}");
        }
        catch (Exception ex)
        {
            _log.Error($"Answering {type} failed for {path}", ex);
        }
        if (decision.Allowed) return;
        _log.Info($"Refused ({decision.Reason}): {type} {path}");
        var reason = decision.Reason ?? "";
        Track(() =>
        {
            try
            {
                ActionDenied?.Invoke(path, reason);
            }
            catch (Exception ex)
            {
                _log.Warn("ActionDenied handler failed.", ex);
            }
            return Task.CompletedTask;
        });
    }

    // ------------------------------------------------------------ helpers

    private sealed record Fetch(long FileId, long Offset, long Length, CancellationTokenSource Cancel)
    {
        public volatile bool CancelledByWindows;
    }

    private static CF_OPERATION_INFO OperationInfo(in CF_CALLBACK_INFO info, CF_OPERATION_TYPE type) => new()
    {
        StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
        Type = type,
        ConnectionKey = info.ConnectionKey,
        TransferKey = info.TransferKey,
        RequestKey = info.RequestKey,
    };

    private static string? ReadIdentity(in CF_CALLBACK_INFO info)
    {
        if (info.FileIdentity == IntPtr.Zero || info.FileIdentityLength == 0) return null;
        var bytes = new byte[info.FileIdentityLength];
        Marshal.Copy(info.FileIdentity, bytes, 0, bytes.Length);
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Normalized paths are volume-relative ("\Users\…"); prepend the drive.</summary>
    private static string ToFullPath(in CF_CALLBACK_INFO info, string? normalized)
    {
        if (string.IsNullOrEmpty(normalized)) return "";
        if (normalized.Length >= 2 && normalized[1] == ':') return normalized;
        return (info.VolumeDosName ?? "").TrimEnd('\\') + normalized;
    }
}
