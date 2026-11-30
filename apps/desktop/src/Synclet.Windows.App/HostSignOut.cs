using Synclet.Sync.Windows;

namespace Synclet.Windows.App;

/// <summary>What signing an account out left behind: whether the sync folder is gone, or why not.</summary>
/// <param name="KeptPaths">Files that stayed in the folder (as normal files) when it was not deleted.</param>
internal sealed record HostSignOut(bool RootDeleted, IReadOnlyList<string> KeptPaths, string? Reason);

/// <summary>Adapter over <see cref="WindowsAccountHost.SignOutAsync"/>, so the platform reads one result shape.</summary>
internal static class HostSignOutAdapter
{
    public static async Task<HostSignOut> SignOutAsync(WindowsAccountHost host, string? rescueFolder)
    {
        // The host decides whether deleting the folder is safe; the folder's presence afterwards is the result.
        await host.SignOutAsync(rescueFolder).ConfigureAwait(false);
        var deleted = !Directory.Exists(host.RootPath);
        return new HostSignOut(deleted, [], null);
    }
}
