using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Naming;

namespace Synclet.Sync.Windows;

/// <summary>
/// Where the Windows client keeps its data and the sync folders.
/// </summary>
/// <param name="DataDirectory"><c>%LOCALAPPDATA%\Synclet</c>: <c>accounts.json</c>, one state directory per account
/// (<c>&lt;Key16&gt;\</c>), <c>tokens\</c>, <c>logs\</c>.</param>
/// <param name="UserProfile"><c>%USERPROFILE%</c>: holds the sync folders.</param>
/// <param name="IconPath">Icon resource of the Explorer entry, e.g. <c>C:\…\Synclet.exe,0</c>.</param>
/// <param name="Version">Provider version shown to the shell.</param>
public sealed record AppPaths(string DataDirectory, string UserProfile, string IconPath, string Version)
{
    /// <summary>The standard locations for the current user and process.</summary>
    public static AppPaths Default => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Synclet"),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        $"{Environment.ProcessPath ?? "Synclet.exe"},0",
        typeof(AppPaths).Assembly.GetName().Version?.ToString(3) ?? "0.0.1");

    /// <summary><c>%LOCALAPPDATA%\Synclet\tokens</c> (<see cref="DpapiVault"/>).</summary>
    public string TokensDirectory => Path.Combine(DataDirectory, "tokens");

    /// <summary><c>%LOCALAPPDATA%\Synclet\logs</c>.</summary>
    public string LogsDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>The account's state directory <c>&lt;DataDirectory&gt;\&lt;Key16&gt;\</c> (created if missing).</summary>
    public string AccountDirectory(Account account) => new AccountStore(DataDirectory).DataDirectory(account);

    /// <summary>
    /// The account's sync folder: <c>%USERPROFILE%\Synclet – &lt;slug&gt;@&lt;host&gt;</c> (a non-default port is added as
    /// <c>-&lt;port&gt;</c>, since a colon is not allowed in a Windows name). It keeps its name when the account is signed
    /// in again at another address of the server (<see cref="Account.FolderOrigin"/>).
    /// </summary>
    public string SyncRootPath(Account account) => Path.Combine(UserProfile, SyncRootName(account));

    /// <summary>Folder name and Explorer name of the account's sync root.</summary>
    public static string SyncRootName(Account account)
    {
        var origin = account.FolderOrigin ?? account.Origin;
        var host = origin.IsDefaultPort ? origin.Host : $"{origin.Host}-{origin.Port}";
        return WindowsNames.ToLocal($"Synclet – {account.Slug}@{host}");
    }
}
