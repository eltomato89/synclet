using System.Security.Principal;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;
using static Vanara.PInvoke.CldApi;

namespace Synclet.Sync.Windows;

/// <summary>How a sync root is registered with the shell.</summary>
/// <param name="Id">Full sync root ID, see <see cref="SyncRootRegistrar.SyncRootId"/>.</param>
/// <param name="RootPath">Folder that becomes the sync root (created if missing).</param>
/// <param name="DisplayName">Name in the Explorer navigation pane.</param>
/// <param name="IconPath">Icon resource, e.g. <c>C:\…\Synclet.exe,0</c>.</param>
/// <param name="Version">Provider version shown to the shell.</param>
public sealed record SyncRootSettings(string Id, string RootPath, string DisplayName, string IconPath, string Version);

/// <summary>
/// Registers the sync folder through <c>StorageProviderSyncRootManager</c>: Explorer navigation entry, icon,
/// status column and the "Always keep on this device" / "Free up space" menu.
/// Folders are populated on demand (FETCH_PLACEHOLDERS), files are hydrated in full on first access.
/// </summary>
public static class SyncRootRegistrar
{
    public const string ProviderName = "Synclet";

    /// <summary>Sync root ID by Microsoft convention: <c>Provider!SID!Account</c>.</summary>
    public static string SyncRootId(string accountKey, string provider = ProviderName) =>
        $"{provider}!{WindowsIdentity.GetCurrent().User?.Value ?? "user"}!{accountKey}";

    private const string SyncRootManagerKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";

    /// <summary>
    /// Whether the shell knows the sync root. Reads the registration store directly:
    /// <c>StorageProviderSyncRootManager.GetCurrentSyncRoots()</c> returns nothing for an unpackaged process.
    /// </summary>
    public static bool IsRegistered(string id)
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"{SyncRootManagerKey}\{id}");
        return key != null;
    }

    public static async Task RegisterAsync(SyncRootSettings settings)
    {
        Directory.CreateDirectory(settings.RootPath);
        var folder = await StorageFolder.GetFolderFromPathAsync(settings.RootPath);
        var info = new StorageProviderSyncRootInfo
        {
            Id = settings.Id,
            Path = folder,
            DisplayNameResource = settings.DisplayName,
            IconResource = settings.IconPath,
            // Files on demand: the whole file on first access; Windows may free the space again.
            HydrationPolicy = StorageProviderHydrationPolicy.Full,
            HydrationPolicyModifier = StorageProviderHydrationPolicyModifier.AutoDehydrationAllowed,
            // Folders on demand: Windows asks for a folder's children (FETCH_PLACEHOLDERS) when it is first opened.
            PopulationPolicy = StorageProviderPopulationPolicy.Full,
            InSyncPolicy = StorageProviderInSyncPolicy.FileLastWriteTime | StorageProviderInSyncPolicy.DirectoryLastWriteTime,
            HardlinkPolicy = StorageProviderHardlinkPolicy.None,
            ShowSiblingsAsGroup = false,
            AllowPinning = true,
            Version = settings.Version,
            Context = CryptographicBuffer.ConvertStringToBinary(settings.Id, BinaryStringEncoding.Utf8),
        };
        StorageProviderSyncRootManager.Register(info);
    }

    /// <summary>
    /// Unregisters the sync root and optionally deletes its folder (no placeholder leftovers). Disconnect the
    /// provider first; unsaved local files must have been rescued by the caller.
    /// </summary>
    public static void Unregister(string id, string rootPath, bool deleteFolder)
    {
        try
        {
            StorageProviderSyncRootManager.Unregister(id);
        }
        catch (Exception)
        {
            // The shell registration may already be gone; drop the filter-level sync root directly.
            CfUnregisterSyncRoot(rootPath);
        }
        if (deleteFolder && Directory.Exists(rootPath))
        {
            foreach (var file in Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, System.IO.FileAttributes.Normal);
            Directory.Delete(rootPath, recursive: true);
        }
    }
}
