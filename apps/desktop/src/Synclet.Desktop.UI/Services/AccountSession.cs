using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Hosting;

namespace Synclet.Desktop.UI.Services;

/// <summary>A signed-in account as the platform runs it: the account, its runtime and its local root folder.</summary>
/// <param name="UnsyncedLocalPaths">
/// Local files whose changes have not reached the server yet (shown before signing out); supplied by the platform.
/// </param>
public sealed class AccountSession(Account account, IAccountRuntimeView runtime, string rootPath,
    Func<IReadOnlyList<string>> unsyncedLocalPaths)
{
    public AccountSession(Account account, SyncAccountRuntime runtime, string rootPath,
        Func<IReadOnlyList<string>> unsyncedLocalPaths)
        : this(account, new SyncAccountRuntimeView(runtime), rootPath, unsyncedLocalPaths)
    {
    }

    public Account Account { get; } = account;

    public IAccountRuntimeView Runtime { get; } = runtime;

    public string RootPath { get; } = rootPath;

    public IReadOnlyList<string> UnsyncedLocalPaths() => unsyncedLocalPaths();
}
