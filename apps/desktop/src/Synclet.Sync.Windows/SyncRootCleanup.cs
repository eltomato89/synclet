using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Vanara.PInvoke.CldApi;

namespace Synclet.Sync.Windows;

/// <summary>What <see cref="SyncRootCleanup.Run"/> found (and, unless it was a dry run, did).</summary>
/// <param name="OnlineOnlyFiles">Files whose content exists only on the server (dehydrated, in sync): removed (counted only in a dry run).</param>
/// <param name="LocalFiles">Files with local content (hydrated or not uploaded yet) that stay as normal files.</param>
/// <param name="Folders">Folders left empty by that (or never opened) that were removed (counted only in a dry run).</param>
/// <param name="Failed">Entries that could not be examined or removed; they stay.</param>
public sealed record SyncRootCleanupResult(int OnlineOnlyFiles, int LocalFiles, int Folders, int Failed)
{
    public SyncRootCleanupResult Add(SyncRootCleanupResult o) =>
        new(OnlineOnlyFiles + o.OnlineOnlyFiles, LocalFiles + o.LocalFiles, Folders + o.Folders, Failed + o.Failed);
}

/// <summary>
/// Prepares a sync root for unregistering. Without its provider, a file whose content lives only on the server is a
/// dead stub; a file with local content (fully hydrated, or changed and not uploaded yet) is a normal file and stays.
/// So the stubs go (they stay on the server), then the folders they leave empty. A file that is not clearly "placeholder,
/// nothing on disk, nothing modified, in sync" is kept; whatever fails is kept and logged. The sync root folder itself stays.
/// Run it while the root is still registered and the app is not running.
/// </summary>
/// <remarks>
/// <para>Never leaves the sync root: a directory with the reparse point attribute (junction, symbolic link, another
/// provider's placeholder) is entered only when it is a Cloud Files placeholder of THIS sync root (its SyncRootFileId is the
/// root's file ID). Every item is opened with FILE_FLAG_OPEN_REPARSE_POINT, so nothing is followed; symbolic links to
/// files are not placeholders and stay.</para>
/// <para>A stub that is pinned ("Always keep on this device") but not downloaded (the pin is only an attribute) is
/// removed like any other stub: nothing local is lost, the content is on the server.</para>
/// <para>Deleting uses FileDispositionInfoEx with IGNORE_READONLY_ATTRIBUTE: read-only stubs (read-only spaces) are removed
/// without changing their attributes, which would clear their in-sync state.</para>
/// </remarks>
public static class SyncRootCleanup
{
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000; // an unpopulated folder
    private const int InSyncState = 1; // CF_IN_SYNC_STATE_IN_SYNC

    public static SyncRootCleanupResult Run(string rootPath, bool dryRun, ISyncLog? log = null)
    {
        if (!Directory.Exists(rootPath)) return new(0, 0, 0, 0);
        long rootId;
        using (var handle = NativeMethods.OpenNoFollow(rootPath)) rootId = NativeMethods.GetFileId(handle);
        Walk(rootPath, rootId, isRoot: true, dryRun, log, out var result);
        return result;
    }

    /// <summary>Handles one folder; true when it is (or, in a dry run, would be) gone.</summary>
    private static bool Walk(string dir, long rootId, bool isRoot, bool dryRun, ISyncLog? log, out SyncRootCleanupResult result)
    {
        var online = 0;
        var local = 0;
        var folders = 0;
        var failed = 0;
        var allGone = true;
        // Judged before its children are removed: that must not count as a local change of the folder.
        var inSyncPlaceholder = !isRoot && SafeInSyncPlaceholder(dir, rootId, log);
        var unpopulated = !isRoot && SafeAttributes(dir, log) is { } a && (a & RecallOnOpen) != 0;

        IReadOnlyList<string> entries;
        try
        {
            entries = unpopulated ? [] : Directory.GetFileSystemEntries(dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An unopened folder cannot be listed without its provider: the same as unpopulated, handled below.
            log?.Warn($"Listing {dir} failed.", e);
            entries = [];
            allGone = false;
            failed++;
        }

        foreach (var entry in entries)
        {
            try
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if ((attrs & FileAttributes.ReparsePoint) != 0 && !IsPlaceholderOfRoot(entry, rootId))
                    {
                        log?.Info($"Not entering {entry}: a reparse point that is not part of this sync root.");
                        allGone = false;
                        continue;
                    }
                    var gone = Walk(entry, rootId, isRoot: false, dryRun, log, out var sub);
                    online += sub.OnlineOnlyFiles;
                    local += sub.LocalFiles;
                    folders += sub.Folders;
                    failed += sub.Failed;
                    if (!gone) allGone = false;
                    continue;
                }
                // One handle decides and deletes: a file written or hydrated meanwhile cannot slip in between.
                if (!RemoveIfOnlineOnly(entry, rootId, dryRun))
                {
                    log?.Info($"Keeping {entry}: {Describe(entry, rootId)}");
                    local++;
                    allGone = false;
                    continue;
                }
                online++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException)
            {
                log?.Warn($"Keeping {entry}: {e.Message}", e);
                failed++;
                allGone = false;
            }
        }

        // The sync root stays. A folder goes when everything in it went and it is a synced placeholder:
        // an empty one holds nothing local, and what the server has is not lost (it was never opened, or only held stubs).
        var removeFolder = inSyncPlaceholder && allGone;
        if (removeFolder)
        {
            try
            {
                if (!dryRun)
                {
                    DeleteFolder(dir, rootId); // fails while it is not empty
                }
                folders++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log?.Warn($"Keeping folder {dir}: {e.Message}", e);
                failed++;
                removeFolder = false;
            }
        }
        result = new(online, local, folders, failed);
        return removeFolder;
    }

    private static FileAttributes? SafeAttributes(string path, ISyncLog? log)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Warn($"Reading the attributes of {path} failed.", e);
            return null;
        }
    }

    private static bool SafeInSyncPlaceholder(string dir, long rootId, ISyncLog? log)
    {
        try
        {
            return ReadInfo(dir) is { } info && info.InSync && info.SyncRootId == rootId;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Warn($"Reading the placeholder state of {dir} failed.", e);
            return false;
        }
    }

    /// <summary>A placeholder (file or folder) of the sync root with the file ID <paramref name="rootId"/>.</summary>
    private static bool IsPlaceholderOfRoot(string path, long rootId) =>
        ReadInfo(path) is { } info && info.SyncRootId == rootId;

    /// <summary>
    /// Opens the file once (no follow, DELETE access, nobody else may write while it is open), checks on that handle that it
    /// is a placeholder of this root with no data on disk, nothing modified and in sync (its content exists only on the
    /// server), and only then deletes it through the same handle. False when anything does not match: the file stays. A dry
    /// run does everything but the delete.
    /// </summary>
    private static bool RemoveIfOnlineOnly(string file, long rootId, bool dryRun)
    {
        using var handle = NativeMethods.OpenNoFollow(file, forDelete: true, shareWrite: false);
        var (attrs, _) = NativeMethods.GetFileInfo(handle);
        if ((attrs & NativeMethods.RecallOnDataAccess) == 0 || (attrs & FileAttributes.Directory) != 0) return false;
        if (ReadInfo(handle) is not { } info || info.SyncRootId != rootId || info.OnDisk != 0 || info.Modified != 0 || !info.InSync)
            return false;
        if (!dryRun) NativeMethods.DeleteIgnoringReadOnly(handle, file);
        return true;
    }

    private static string Describe(string path, long rootId)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return ReadInfo(path) is { } i
                ? $"attributes {attrs}, on disk {i.OnDisk}, modified {i.Modified}, in sync {i.InSync}, sync root {i.SyncRootId} (this root: {rootId})"
                : $"attributes {attrs}, not a placeholder";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    private static void DeleteFolder(string dir, long rootId)
    {
        using var handle = NativeMethods.OpenNoFollow(dir, forDelete: true, shareWrite: false);
        if (ReadInfo(handle) is not { } info || info.SyncRootId != rootId) throw new IOException($"{dir} is not a placeholder of this sync root.");
        NativeMethods.DeleteIgnoringReadOnly(handle, dir);
    }

    private readonly record struct Info(long OnDisk, long Modified, bool InSync, long SyncRootId);

    // CF_PLACEHOLDER_STANDARD_INFO: OnDiskDataSize, ValidatedDataSize, ModifiedDataSize, PropertiesSize (8 bytes each),
    // PinState (4), InSyncState (4), FileId (8), SyncRootFileId (8), ...; null for a normal item.
    private static Info? ReadInfo(string path)
    {
        using var handle = NativeMethods.OpenNoFollow(path);
        return ReadInfo(handle);
    }

    private static Info? ReadInfo(SafeFileHandle handle)
    {
        const int size = 4096;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (CfGetPlaceholderInfo(NativeMethods.ToHFile(handle), CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD, buffer, size, out _).Failed)
                return null; // not a placeholder (or too large to read): a normal item
            return new(Marshal.ReadInt64(buffer, 0), Marshal.ReadInt64(buffer, 16), Marshal.ReadInt32(buffer, 36) == InSyncState,
                Marshal.ReadInt64(buffer, 48));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
