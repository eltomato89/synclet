using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Vanara.PInvoke;
using static Vanara.PInvoke.CldApi;
using ComFileTime = System.Runtime.InteropServices.ComTypes.FILETIME;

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
/// </list>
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

    // A child that is already there (e.g. created locally meanwhile) is not an error for the listing.
    private static readonly HRESULT ErrorAlreadyExists = new(unchecked((int)0x800700B7)); // HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS)

    private const uint FileAttributeReadOnly = 0x1;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeNormal = 0x80;

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(30);

    private readonly string _rootPath;
    private readonly IContentSource _source;
    private readonly ISyncLog _log;
    private readonly ConcurrentDictionary<long, Fetch> _fetches = new();
    private long _nextFetch;

    // The delegates must stay referenced for the lifetime of the connection (GC).
    private CF_CALLBACK_REGISTRATION[]? _table;
    private CF_CONNECTION_KEY _key;
    private bool _connected;

    public CloudFilesProvider(string rootPath, IContentSource source, ISyncLog log)
    {
        _rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        _source = source;
        _log = log;
    }

    public bool IsConnected => _connected;

    /// <summary>A block was handed to TRANSFER_DATA: (file offset, length).</summary>
    internal event Action<long, long>? DataTransferred;

    /// <summary>A FETCH_DATA request was answered: (server ID, final NTSTATUS).</summary>
    internal event Action<string, int>? FetchDataCompleted;

    public void Connect()
    {
        if (_connected) return;
        _table =
        [
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS, Callback = OnFetchPlaceholders },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = OnFetchData },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = OnCancelFetchData },
            CF_CALLBACK_REGISTRATION.CF_CALLBACK_REGISTRATION_END,
        ];
        var hr = CfConnectSyncRoot(_rootPath, _table, IntPtr.Zero,
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH, out _key);
        if (hr.Failed) throw new InvalidOperationException($"CfConnectSyncRoot failed: {hr}");
        _connected = true;
        _log.Info($"Sync root connected: {_rootPath}");
    }

    public void Disconnect()
    {
        if (!_connected) return;
        foreach (var fetch in _fetches.Values) TryCancel(fetch);
        CfDisconnectSyncRoot(_key);
        _connected = false;
        _log.Info($"Sync root disconnected: {_rootPath}");
    }

    public void Dispose() => Disconnect();

    // ------------------------------------------------------------ FETCH_PLACEHOLDERS

    private void OnFetchPlaceholders(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        // CF_CALLBACK_INFO is only valid during the callback: copy what is needed, answer asynchronously.
        var op = OperationInfo(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS);
        var folderId = info.FileId == info.SyncRootFileId ? RootId : ReadIdentity(info);
        var path = ToFullPath(info, info.NormalizedPath);
        _ = Task.Run(async () =>
        {
            try
            {
                if (folderId == null) throw new InvalidOperationException("Placeholder folder without server ID.");
                using var cts = new CancellationTokenSource(FetchTimeout);
                var children = await _source.ChildrenAsync(folderId, cts.Token).ConfigureAwait(false);
                TransferPlaceholders(op, children, StatusSuccess);
            }
            catch (Exception ex)
            {
                _log.Warn($"Listing failed: {path}", ex);
                try
                {
                    TransferPlaceholders(op, [], StatusCloudFileUnsuccessful);
                }
                catch (Exception inner)
                {
                    _log.Warn("Reporting the listing error to Cloud Files failed.", inner);
                }
            }
        });
    }

    private static void TransferPlaceholders(CF_OPERATION_INFO op, IReadOnlyList<PlaceholderInfo> children, int status)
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
                    FsMetadata = Metadata(child),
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
            var hr = CfExecute(op, ref opParams);
            if (hr.Failed) throw new IOException($"CfExecute(TRANSFER_PLACEHOLDERS) failed: {hr}");
            for (var i = 0; i < written; i++)
            {
                var result = Marshal.PtrToStructure<CF_PLACEHOLDER_CREATE_INFO>(array + i * size).Result;
                if (result.Failed && !result.Equals(ErrorAlreadyExists)) throw new IOException($"Placeholder {children[i].Name} could not be created: {result}");
            }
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
        var connectionKey = info.ConnectionKey;
        var transferKey = info.TransferKey;
        var requestKey = info.RequestKey;
        var fileId = info.FileId;
        var serverId = ReadIdentity(info);
        var fetchData = parameters.FetchData;
        var (offset, length) = ChunkingStream.AlignRange(fetchData.RequiredFileOffset, fetchData.RequiredLength, info.FileSize);
        var path = ToFullPath(info, info.NormalizedPath);

        var fetch = new Fetch(fileId, offset, length, new CancellationTokenSource(FetchTimeout));
        var handle = Interlocked.Increment(ref _nextFetch);
        _fetches[handle] = fetch;
        _ = Task.Run(async () =>
        {
            var status = StatusSuccess;
            try
            {
                if (serverId == null) throw new InvalidOperationException("Placeholder without server ID.");
                long completed = 0;
                var stream = new ChunkingStream(offset, TransferChunkSize, (data, at) =>
                {
                    Transfer(connectionKey, transferKey, requestKey, data, at, StatusSuccess);
                    DataTransferred?.Invoke(at, data.Length);
                    completed += data.Length;
                    CfReportProviderProgress(connectionKey, transferKey, length, completed);
                });
                await _source.ReadAsync(serverId, stream, offset, length, fetch.Cancel.Token).ConfigureAwait(false);
                stream.Complete();
                if (stream.Transferred < length)
                    throw new IOException($"Incomplete data ({stream.Transferred}/{length}).");
            }
            catch (Exception ex)
            {
                status = ex switch
                {
                    OperationCanceledException => StatusCloudFileRequestCanceled,
                    HttpRequestException => StatusCloudFileNetworkUnavailable,
                    _ => StatusCloudFileUnsuccessful,
                };
                if (status == StatusCloudFileRequestCanceled && fetch.CancelledByWindows)
                {
                    // Windows already dropped the request (CANCEL_FETCH_DATA); answering it would fail with
                    // ERROR_CLOUD_FILE_REQUEST_CANCELED.
                    _log.Info($"Fetching data cancelled by Windows: {path}");
                    return;
                }
                _log.Warn($"Fetching data failed: {path}", ex);
                try
                {
                    Transfer(connectionKey, transferKey, requestKey, ReadOnlyMemory<byte>.Empty, offset, status, length);
                }
                catch (Exception inner)
                {
                    _log.Warn("Reporting the fetch error to Cloud Files failed.", inner);
                }
            }
            finally
            {
                _fetches.TryRemove(handle, out _);
                fetch.Cancel.Dispose();
                FetchDataCompleted?.Invoke(serverId ?? "", status);
            }
        });
    }

    private void OnCancelFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var fileId = info.FileId;
        var cancel = parameters.Cancel.FetchData;
        _log.Info($"Fetch cancelled ({parameters.Cancel.Flags}): {ToFullPath(info, info.NormalizedPath)}");
        long start = cancel.FileOffset, end = cancel.FileOffset + cancel.Length;
        foreach (var fetch in _fetches.Values)
        {
            if (fetch.FileId != fileId || fetch.Offset >= end || fetch.Offset + fetch.Length <= start) continue;
            fetch.CancelledByWindows = true;
            TryCancel(fetch);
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

    private static unsafe void Transfer(CF_CONNECTION_KEY connectionKey, CF_TRANSFER_KEY transferKey, CF_REQUEST_KEY requestKey,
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
            var hr = CfExecute(op, ref opParams);
            if (hr.Failed) throw new IOException($"CfExecute(TRANSFER_DATA) failed: {hr}");
        }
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

    private static CF_FS_METADATA Metadata(PlaceholderInfo info)
    {
        var attrs = info.IsFolder ? FileAttributeDirectory : info.ReadOnly ? FileAttributeReadOnly : FileAttributeNormal;
        return new CF_FS_METADATA
        {
            FileSize = info.IsFolder ? 0 : info.Size,
            BasicInfo = new Kernel32.FILE_BASIC_INFO
            {
                CreationTime = ToFileTime(info.CreatedAt),
                LastWriteTime = ToFileTime(info.ModifiedAt),
                ChangeTime = ToFileTime(info.ModifiedAt),
                LastAccessTime = ToFileTime(info.ModifiedAt),
                FileAttributes = (FileFlagsAndAttributes)attrs,
            },
        };
    }

    private static ComFileTime ToFileTime(DateTimeOffset value)
    {
        var ft = value <= DateTimeOffset.FromFileTime(0) ? 0 : value.ToFileTime();
        return new ComFileTime { dwLowDateTime = unchecked((int)(ft & 0xFFFFFFFF)), dwHighDateTime = unchecked((int)(ft >> 32)) };
    }
}
