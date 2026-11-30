using Synclet.Sync.Windows;
using Synclet.Windows.App.Localization;

namespace Synclet.Windows.App;

/// <summary>What signing an account out left behind, as the app shows it.</summary>
/// <param name="KeptPaths">Unsynced files left in the kept folder, as full paths; empty when it was deleted.</param>
/// <param name="Reason">Why the folder was kept (translated text), or null.</param>
internal sealed record HostSignOut(bool RootDeleted, IReadOnlyList<string> KeptPaths, string? Reason);

/// <summary>
/// <see cref="WindowsAccountHost.SignOutAsync"/> as <see cref="HostSignOut"/>. The host must still run: signing out
/// a stopped host throws (it can no longer list or rescue the unsynced files).
/// </summary>
internal static class HostSignOutAdapter
{
    public static async Task<HostSignOut> SignOutAsync(WindowsAccountHost host, string? rescueFolder)
    {
        var outcome = await host.SignOutAsync(rescueFolder).ConfigureAwait(false);
        return From(outcome, host.RootPath);
    }

    internal static HostSignOut From(SignOutOutcome outcome, string rootPath) => new(
        outcome.RootDeleted,
        outcome.KeptPaths.Select(p => AccountRuntimeView.FullPath(rootPath, p)).ToList(),
        outcome.Reason is { } code ? AppStrings.Find("SignOutReason_" + code) ?? code : null);
}
