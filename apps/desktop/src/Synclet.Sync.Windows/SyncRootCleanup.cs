using System.Runtime.InteropServices;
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
public static class SyncRootCleanup
{
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000; // an unpopulated folder
    private const int InSyncState = 1; // CF_IN_SYNC_STATE_IN_SYNC

    public static SyncRootCleanupResult Run(string rootPath, bool dryRun, ISyncLog? log = null)
    {
        if (!Directory.Exists(rootPath)) return new(0, 0, 0, 0);
        Walk(rootPath, isRoot: true, dryRun, log, out var result);
        return result;
    }

    /// <summary>Handles one folder; true when it is (or, in a dry run, would be) gone.</summary>
    private static bool Walk(string dir, bool isRoot, bool dryRun, ISyncLog? log, out SyncRootCleanupResult result)
    {
        var online = 0;
        var local = 0;
        var folders = 0;
        var failed = 0;
        var allGone = true;
        // Judged before its children are removed: that must not count as a local change of the folder.
        var inSyncPlaceholder = !isRoot && SafeInSyncPlaceholder(dir, log);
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
                    var gone = Walk(entry, isRoot: false, dryRun, log, out var sub);
                    online += sub.OnlineOnlyFiles;
                    local += sub.LocalFiles;
                    folders += sub.Folders;
                    failed += sub.Failed;
                    if (!gone) allGone = false;
                    continue;
                }
                if (!IsOnlineOnly(entry))
                {
                    local++;
                    allGone = false;
                    continue;
                }
                if (!dryRun)
                {
                    // Read-only stubs (read-only spaces) first lose that attribute; the content is not touched.
                    if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                    if (!IsOnlineOnly(entry)) throw new IOException("the file changed meanwhile");
                    File.Delete(entry);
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
                    var attrs = File.GetAttributes(dir);
                    if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
                    Directory.Delete(dir, recursive: false);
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

    /// <summary>Placeholder with no data on disk and nothing modified, in sync: its content exists only on the server.</summary>
    private static bool IsOnlineOnly(string file)
    {
        if ((File.GetAttributes(file) & NativeMethods.RecallOnDataAccess) == 0) return false;
        return ReadStandardInfo(file, out var onDisk, out var modified, out var inSync) && onDisk == 0 && modified == 0 && inSync;
    }

    private static bool SafeInSyncPlaceholder(string dir, ISyncLog? log)
    {
        try
        {
            return ReadStandardInfo(dir, out _, out _, out var inSync) && inSync;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Warn($"Reading the placeholder state of {dir} failed.", e);
            return false;
        }
    }

    // CF_PLACEHOLDER_STANDARD_INFO: OnDiskDataSize, ValidatedDataSize, ModifiedDataSize, PropertiesSize (8 bytes each),
    // PinState (4), InSyncState (4), ...
    private static bool ReadStandardInfo(string path, out long onDisk, out long modified, out bool inSync)
    {
        onDisk = modified = 0;
        inSync = false;
        using var handle = NativeMethods.OpenForPlaceholderUpdate(path);
        const int size = 4096;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (CfGetPlaceholderInfo(NativeMethods.ToHFile(handle), CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD, buffer, size, out _).Failed)
                return false; // not a placeholder (or too large to read): a normal item
            onDisk = Marshal.ReadInt64(buffer, 0);
            modified = Marshal.ReadInt64(buffer, 16);
            inSync = Marshal.ReadInt32(buffer, 36) == InSyncState;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
