using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Synclet.Sync.Placeholders;
using Vanara.PInvoke;
using static Vanara.PInvoke.CldApi;
using ComFileTime = System.Runtime.InteropServices.ComTypes.FILETIME;

namespace Synclet.Sync.Windows;

/// <summary>
/// <see cref="IPlaceholderProvider"/> over the Cloud Files API. The placeholder identity is the server id (UTF-8).
/// Folders are created with on-demand population (Windows asks for their children with FETCH_PLACEHOLDERS), files
/// dehydrated and in sync. Moves and deletes go through System.IO: the provider process gets no Cloud Files callbacks
/// for its own I/O, and a moved placeholder keeps its state. Every call opens the item for attribute access only, so
/// it neither hydrates it nor conflicts with programs that hold it open.
/// </summary>
/// <remarks>
/// Besides the engine's calls it offers what the pin bridge and the host need: pin state, (de)hydration, creating a
/// whole listing at once (<see cref="CreateMany"/>) and the folder population flags.
/// </remarks>
public sealed class CloudFilesPlaceholders : IPlaceholderProvider
{
    // HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS)
    internal static readonly HRESULT ErrorAlreadyExists = new(unchecked((int)0x800700B7));

    private const uint FileAttributeReadOnly = 0x1;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeNormal = 0x80;

    private readonly WindowsFileSystem _fs;
    private readonly ISyncLog _log;

    public CloudFilesPlaceholders(WindowsFileSystem fs, ISyncLog log)
    {
        _fs = fs;
        _log = log;
    }

    // ------------------------------------------------------------ IPlaceholderProvider

    public void Create(string parentPath, PlaceholderInfo info)
    {
        var result = CreateMany(parentPath, [info]);
        if (result[0].Failed) throw new IOException($"Placeholder {RelPath.Combine(parentPath, info.Name)} could not be created: {result[0]}");
    }

    /// <remarks>
    /// With <paramref name="dehydrate"/> the file is opened exclusively and updated with VERIFY_IN_SYNC: if another
    /// program has it open, or wrote it since it was last in sync (a write clears the in-sync state), the call fails and
    /// the file stays as it is (the engine reports ApplyFailed), so content that is not on the server is never dropped.
    /// </remarks>
    public void Update(string path, PlaceholderInfo info, bool dehydrate)
    {
        var full = _fs.ToFullPath(path);
        dehydrate &= !info.IsFolder;
        using var handle = dehydrate ? NativeMethods.OpenExclusive(full) : NativeMethods.OpenForPlaceholderUpdate(full);
        var h = NativeMethods.ToHFile(handle);
        var flags = CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC;
        if (dehydrate) flags |= CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_VERIFY_IN_SYNC;
        WithoutPin(h, full, path, dehydrate, () =>
        {
            if (!info.IsFolder) SetReadOnlyAttribute(full, false); // the metadata sets the wanted state
            UpdateMetadata(h, info, flags, path);
        });
    }

    /// <summary>
    /// After an upload conflict: the file becomes the server's version (<paramref name="info"/>), dehydrated, but only
    /// if it still has the stamps the upload saw (<paramref name="mtime"/>, <paramref name="size"/>), checked under an
    /// exclusive handle, so no write can slip in between check and dehydration. Returns false (nothing changed) when the
    /// file changed meanwhile; throws when it is open elsewhere.
    /// </summary>
    public bool ReloadServerVersion(string path, PlaceholderInfo info, long mtime, long size)
    {
        var full = _fs.ToFullPath(path);
        using var handle = NativeMethods.OpenExclusive(full);
        var h = NativeMethods.ToHFile(handle);
        var now = new FileInfo(full);
        if (now.LastWriteTimeUtc.Ticks != mtime || now.Length != size) return false;
        WithoutPin(h, full, path, true, () =>
        {
            SetReadOnlyAttribute(full, false);
            if (IsPlaceholder(h))
            {
                // Not VERIFY_IN_SYNC here: an edited placeholder is not in sync, and the stamps were checked above.
                UpdateMetadata(h, info, CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE, path);
            }
            else
            {
                var identity = Encoding.UTF8.GetBytes(info.Id);
                unsafe
                {
                    fixed (byte* id = identity)
                    {
                        Check(CfConvertToPlaceholder(h, (IntPtr)id, (uint)identity.Length,
                            CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC | CF_CONVERT_FLAGS.CF_CONVERT_FLAG_DEHYDRATE, out _, IntPtr.Zero),
                            "CfConvertToPlaceholder", path);
                    }
                }
                UpdateMetadata(h, info, CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC, path);
            }
        });
        return true;
    }

    /// <summary>A pinned file cannot be dehydrated: it is unpinned for <paramref name="work"/> and pinned again afterwards.</summary>
    private void WithoutPin(HFILE h, string full, string path, bool dehydrate, Action work)
    {
        var repin = dehydrate && IsPinned(full);
        if (repin) Check(CfSetPinState(h, CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED, CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE, IntPtr.Zero), "CfSetPinState", path);
        try
        {
            work();
        }
        finally
        {
            if (repin)
            {
                var hr = CfSetPinState(h, CF_PIN_STATE.CF_PIN_STATE_PINNED, CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE, IntPtr.Zero);
                if (hr.Failed) _log.Warn($"Pinning {path} again failed: {hr}");
            }
        }
    }

    private static void UpdateMetadata(HFILE h, PlaceholderInfo info, CF_UPDATE_FLAGS flags, string path)
    {
        var identity = Encoding.UTF8.GetBytes(info.Id);
        var meta = Metadata(info);
        unsafe
        {
            fixed (byte* id = identity)
            {
                Check(CfUpdatePlaceholder(h, &meta, (IntPtr)id, (uint)identity.Length, null!, 0, flags, null, null),
                    "CfUpdatePlaceholder", path);
            }
        }
    }

    public void Move(string fromPath, string toPath)
    {
        var from = _fs.ToFullPath(fromPath);
        var to = _fs.ToFullPath(toPath);
        var inSync = ReadBasicInfo(from) is { InSync: true };
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to);
        if (inSync && ReadBasicInfo(to) is { InSync: false }) SetInSync(toPath, true); // a move clears it
    }

    public void Delete(string path)
    {
        var full = _fs.ToFullPath(path);
        if (WindowsFileSystem.Attributes(full) is not { } attributes) return;
        if ((attributes & FileAttributes.Directory) != 0)
        {
            Directory.Delete(full, recursive: false);
        }
        else
        {
            SetReadOnlyAttribute(full, false);
            File.Delete(full);
        }
    }

    /// <summary>
    /// Deletes the file only if it still has the stamps <paramref name="mtime"/> and <paramref name="size"/> and is an
    /// in-sync (or online-only) placeholder, checked on
    /// the one exclusive handle the delete goes through: no program can write it between check and delete. Returns false
    /// (nothing changed) when it changed; throws (sharing violation) when it is open elsewhere. Read-only files are
    /// deleted without touching their attributes. Nothing there: true.
    /// </summary>
    public bool DeleteIfUnchanged(string path, long mtime, long size)
    {
        var full = _fs.ToFullPath(path);
        if (WindowsFileSystem.Attributes(full) is not { } found) return true;
        if ((found & FileAttributes.Directory) != 0) return false;
        using var handle = NativeMethods.OpenExclusiveForDelete(full);
        var (attrs, _) = NativeMethods.GetFileInfo(handle);
        if ((attrs & FileAttributes.Directory) != 0) return false;
        var (m, s) = NativeMethods.GetFileStamps(handle);
        var unchanged = ReadBasicInfo(handle) is { } info && (info.InSync || (attrs & (NativeMethods.RecallOnDataAccess | FileAttributes.Offline)) != 0);
        if (m != mtime || s != size || !unchanged)
        {
            _log.Info($"Not deleting {path}: it changed since its last sync.");
            return false;
        }
        NativeMethods.DeleteIgnoringReadOnly(handle, full);
        return true;
    }

    public void Revert(string path)
    {
        var full = _fs.ToFullPath(path);
        if (!Exists(full) || !IsPlaceholder(full)) return;
        using var handle = NativeMethods.OpenForPlaceholderUpdate(full);
        var h = NativeMethods.ToHFile(handle);
        // A regular file must hold its whole content.
        if (File.Exists(full) && IsDehydrated(full))
            Check(CfHydratePlaceholder(h, 0, -1, CF_HYDRATE_FLAGS.CF_HYDRATE_FLAG_NONE, IntPtr.Zero), "CfHydratePlaceholder", path);
        Check(CfRevertPlaceholder(h, CF_REVERT_FLAGS.CF_REVERT_FLAG_NONE, IntPtr.Zero), "CfRevertPlaceholder", path);
    }

    public void ConvertToPlaceholder(string path, PlaceholderInfo info)
    {
        var full = _fs.ToFullPath(path);
        var identity = Encoding.UTF8.GetBytes(info.Id);
        using (var handle = NativeMethods.OpenForPlaceholderUpdate(full))
        {
            var h = NativeMethods.ToHFile(handle);
            unsafe
            {
                fixed (byte* id = identity)
                {
                    if (IsPlaceholder(h))
                    {
                        // Already a placeholder (edited in place): only identity and in-sync; times and size stay.
                        Check(CfUpdatePlaceholder(h, (CF_FS_METADATA*)null, (IntPtr)id, (uint)identity.Length, null!, 0,
                            CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC, null, null), "CfUpdatePlaceholder", path);
                    }
                    else
                    {
                        // A converted folder holds its local content: it stays fully populated.
                        Check(CfConvertToPlaceholder(h, (IntPtr)id, (uint)identity.Length, CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC,
                            out _, IntPtr.Zero), "CfConvertToPlaceholder", path);
                    }
                }
            }
        }
        if (!info.IsFolder) SetReadOnlyAttribute(full, info.ReadOnly);
    }

    public void SetReadOnly(string path, bool readOnly)
    {
        // Windows does not protect a folder's content through its read-only attribute (it marks customized folders),
        // so only files get it; the policy and NOTIFY_DELETE/NOTIFY_RENAME protect the rest.
        var full = _fs.ToFullPath(path);
        if (File.Exists(full)) SetReadOnlyAttribute(full, readOnly);
    }

    public void SetInSync(string path, bool inSync)
    {
        using var handle = NativeMethods.OpenForPlaceholderUpdate(_fs.ToFullPath(path));
        var state = inSync ? CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC : CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_NOT_IN_SYNC;
        Check(CfSetInSyncState(NativeMethods.ToHFile(handle), state, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, IntPtr.Zero),
            "CfSetInSyncState", path);
    }

    // ------------------------------------------------------------ for the host and the pin bridge

    /// <summary>The OS path of a <see cref="RelPath"/> path.</summary>
    public string FullPath(string path) => _fs.ToFullPath(path);

    /// <summary>
    /// Creates dehydrated, in-sync placeholders in <paramref name="parentPath"/> in one call; returns the result of each
    /// (an existing item counts as created). Folders keep on-demand population.
    /// </summary>
    public IReadOnlyList<HRESULT> CreateMany(string parentPath, IReadOnlyList<PlaceholderInfo> infos)
    {
        if (infos.Count == 0) return [];
        var pins = new List<GCHandle>(infos.Count);
        try
        {
            var create = new CF_PLACEHOLDER_CREATE_INFO[infos.Count];
            for (var i = 0; i < infos.Count; i++)
            {
                var identity = Encoding.UTF8.GetBytes(infos[i].Id);
                var pin = GCHandle.Alloc(identity, GCHandleType.Pinned);
                pins.Add(pin);
                create[i] = new CF_PLACEHOLDER_CREATE_INFO
                {
                    RelativeFileName = infos[i].Name,
                    FsMetadata = Metadata(infos[i]),
                    FileIdentity = pin.AddrOfPinnedObject(),
                    FileIdentityLength = (uint)identity.Length,
                    Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
                };
            }
            var hr = CfCreatePlaceholders(_fs.ToFullPath(parentPath), create, (uint)create.Length, CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE, out var processed);
            var results = new HRESULT[create.Length];
            for (var i = 0; i < create.Length; i++)
            {
                var r = create[i].Result;
                // Entries after the last processed one were not attempted: they share the call's error.
                results[i] = r.Equals(ErrorAlreadyExists) ? HRESULT.S_OK
                    : hr.Failed && r.Succeeded && i >= processed ? (hr.Equals(ErrorAlreadyExists) ? HRESULT.E_FAIL : hr)
                    : r;
            }
            return results;
        }
        finally
        {
            foreach (var pin in pins) pin.Free();
        }
    }

    /// <summary>The folder's children are all on disk: Windows no longer asks for them (FETCH_PLACEHOLDERS).</summary>
    public void MarkPopulated(string path) => SetPopulation(path, CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DISABLE_ON_DEMAND_POPULATION);

    /// <summary>Windows asks for the folder's children again when it is opened next.</summary>
    public void MarkNotPopulated(string path) => SetPopulation(path, CF_UPDATE_FLAGS.CF_UPDATE_FLAG_ENABLE_ON_DEMAND_POPULATION);

    private void SetPopulation(string path, CF_UPDATE_FLAGS flag)
    {
        using var handle = NativeMethods.OpenForPlaceholderUpdate(_fs.ToFullPath(path));
        unsafe
        {
            Check(CfUpdatePlaceholder(NativeMethods.ToHFile(handle), (CF_FS_METADATA*)null, IntPtr.Zero, 0, null!, 0, flag, null, null),
                "CfUpdatePlaceholder", path);
        }
    }

    /// <summary>Downloads the whole file now (blocks until Windows got it from the provider's FETCH_DATA).</summary>
    public void Hydrate(string path)
    {
        using var handle = NativeMethods.OpenForPlaceholderUpdate(_fs.ToFullPath(path));
        Check(CfHydratePlaceholder(NativeMethods.ToHFile(handle), 0, -1, CF_HYDRATE_FLAGS.CF_HYDRATE_FLAG_NONE, IntPtr.Zero),
            "CfHydratePlaceholder", path);
    }

    /// <summary>
    /// Drops the local content ("Free up space") if the file still has the given stamps and is in sync, checked under an
    /// exclusive handle (VERIFY_IN_SYNC). Returns false when it changed; throws when it is open elsewhere.
    /// </summary>
    public bool Dehydrate(string path, long mtime, long size)
    {
        var full = _fs.ToFullPath(path);
        using var handle = NativeMethods.OpenExclusive(full);
        var h = NativeMethods.ToHFile(handle);
        var now = new FileInfo(full);
        if (now.LastWriteTimeUtc.Ticks != mtime || now.Length != size) return false;
        unsafe
        {
            Check(CfUpdatePlaceholder(h, (CF_FS_METADATA*)null, IntPtr.Zero, 0, null!, 0,
                CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_VERIFY_IN_SYNC, null, null),
                "CfUpdatePlaceholder(dehydrate)", path);
        }
        return true;
    }

    /// <summary>Sets the pin state ("Always keep on this device" = pinned, "Free up space" = unpinned).</summary>
    public void SetPinState(string path, CF_PIN_STATE state, bool recurse = false)
    {
        using var handle = NativeMethods.OpenForPlaceholderUpdate(_fs.ToFullPath(path));
        var flags = recurse ? CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_RECURSE : CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE;
        Check(CfSetPinState(NativeMethods.ToHFile(handle), state, flags, IntPtr.Zero), "CfSetPinState", path);
    }

    /// <summary>The pin state from the file attributes (Explorer sets them); null when nothing is there.</summary>
    public CF_PIN_STATE? GetPinState(string path)
    {
        var full = _fs.ToFullPath(path);
        if (!Exists(full)) return null;
        var attrs = File.GetAttributes(full);
        if ((attrs & NativeMethods.Pinned) != 0) return CF_PIN_STATE.CF_PIN_STATE_PINNED;
        if ((attrs & NativeMethods.Unpinned) != 0) return CF_PIN_STATE.CF_PIN_STATE_UNPINNED;
        return CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED;
    }

    /// <summary>Is the file's content (partly) missing locally?</summary>
    public bool IsDehydrated(string path) => IsDehydratedFull(_fs.ToFullPath(path));

    /// <summary>Is the file or folder a placeholder (and not a regular item)?</summary>
    public bool IsPlaceholder(string path)
    {
        var full = _fs.ToFullPath(path);
        return Exists(full) && IsPlaceholderFull(full);
    }

    // ------------------------------------------------------------ helpers

    private static bool Exists(string full) => WindowsFileSystem.Attributes(full) is not null;

    internal static bool IsDehydratedFull(string full) =>
        File.Exists(full) && (File.GetAttributes(full) & (NativeMethods.RecallOnDataAccess | FileAttributes.Offline)) != 0;

    private static bool IsPinned(string full) => (File.GetAttributes(full) & NativeMethods.Pinned) != 0;

    private static bool IsPlaceholderFull(string full)
    {
        using var handle = NativeMethods.OpenForPlaceholderUpdate(full);
        return IsPlaceholder(NativeMethods.ToHFile(handle));
    }

    /// <summary>The server id in the placeholder at an OS path; null when it is a regular item.</summary>
    internal static string? ReadIdentity(string full) => ReadBasicInfo(full)?.Identity;

    /// <summary>Server id and in-sync state of the placeholder at an OS path; null when it is a regular item.</summary>
    internal static (string? Identity, bool InSync)? ReadBasicInfo(string full)
    {
        using var handle = NativeMethods.OpenForPlaceholderUpdate(full);
        return ReadBasicInfo(handle);
    }

    private static (string? Identity, bool InSync)? ReadBasicInfo(SafeFileHandle handle)
    {
        // CF_PLACEHOLDER_BASIC_INFO: pin state, in-sync state (4 bytes each), file id, sync root file id (8 bytes each),
        // identity length (4 bytes), identity.
        const int inSyncOffset = 4, lengthOffset = 24, identityOffset = 28;
        const int size = identityOffset + 4096; // CF_PLACEHOLDER_MAX_FILE_IDENTITY_LENGTH
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (CfGetPlaceholderInfo(NativeMethods.ToHFile(handle), CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_BASIC, buffer, size, out _).Failed)
                return null;
            var length = Marshal.ReadInt32(buffer, lengthOffset);
            return (length is > 0 and <= size - identityOffset ? Marshal.PtrToStringUTF8(buffer + identityOffset, length) : null,
                Marshal.ReadInt32(buffer, inSyncOffset) == (int)CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool IsPlaceholder(HFILE h)
    {
        const int size = 1024;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            return CfGetPlaceholderInfo(h, CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_BASIC, buffer, size, out _).Succeeded;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void SetReadOnlyAttribute(string full, bool readOnly)
    {
        var attrs = File.GetAttributes(full);
        var wanted = readOnly ? attrs | FileAttributes.ReadOnly : attrs & ~FileAttributes.ReadOnly;
        if (wanted != attrs) File.SetAttributes(full, wanted);
    }

    private static void Check(HRESULT hr, string call, string path)
    {
        if (hr.Failed) throw new IOException($"{call} failed for {path}: {hr}", (int)hr);
    }

    internal static CF_FS_METADATA Metadata(PlaceholderInfo info)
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
