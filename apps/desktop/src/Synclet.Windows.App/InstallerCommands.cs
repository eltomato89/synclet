using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Windows;

namespace Synclet.Windows.App;

/// <summary>
/// Command-line switches for the uninstaller; they run instead of the app and exit:
/// <c>--quit</c> asks this user's running Synclet to end and waits for it,
/// <c>--unregister-roots</c> unregisters every stored account's sync root (the folders and files stay).
/// </summary>
internal static class InstallerCommands
{
    public const string Quit = "--quit";
    public const string UnregisterRoots = "--unregister-roots";

    /// <summary>How long <c>--quit</c> waits for the instance to stop its hosts (they stop within ~60 s).</summary>
    public static readonly TimeSpan QuitWait = TimeSpan.FromSeconds(75);

    public const int Ok = 0;
    public const int StillRunning = 2;

    /// <summary>The command in <paramref name="args"/>, or null when the app starts normally.</summary>
    public static string? Find(IEnumerable<string> args) =>
        args.FirstOrDefault(a => a.Equals(Quit, StringComparison.OrdinalIgnoreCase) || a.Equals(UnregisterRoots, StringComparison.OrdinalIgnoreCase))
            ?.ToLowerInvariant();

    /// <summary>Exit code: 0 done (nothing was running counts), 2 a running instance did not end.</summary>
    public static int Run(string command, string mutexName, AppPaths paths, ISyncLog log)
    {
        if (command == Quit)
        {
            var signalled = SingleInstance.SignalQuit(mutexName);
            log.Info(signalled ? "--quit: asked the running instance to end." : "--quit: no running instance answered.");
            // Not signalled can also mean "shutting down already": the mutex tells.
            return SingleInstance.WaitUntilEnded(mutexName, signalled ? QuitWait : TimeSpan.FromSeconds(5)) ? Ok : StillRunning;
        }

        // Unregistering under a running app would pull the folder away from its host.
        using var instance = SingleInstance.TryAcquire(mutexName);
        if (instance is null)
        {
            log.Warn("--unregister-roots: Synclet is running; quit it first.");
            return StillRunning;
        }
        var count = UnregisterStoredRoots(paths, log, id => SyncRootRegistrar.IsRegistered(id),
            (id, root) => SyncRootRegistrar.Unregister(id, root, deleteFolder: false, log));
        log.Info($"--unregister-roots: {count} sync root(s) unregistered.");
        return Ok;
    }

    /// <summary>Unregisters the registered sync roots of the stored accounts, keeping their folders; returns how many.</summary>
    internal static int UnregisterStoredRoots(AppPaths paths, ISyncLog log, Func<string, bool> isRegistered, Action<string, string> unregister)
    {
        IReadOnlyList<Account> accounts;
        try
        {
            accounts = new AccountStore(paths.DataDirectory).Load();
        }
        catch (Exception e)
        {
            log.Error("--unregister-roots: reading the accounts failed.", e);
            return 0;
        }
        var count = 0;
        foreach (var account in accounts)
        {
            var id = SyncRootRegistrar.SyncRootId(account.Key16);
            if (!isRegistered(id)) continue;
            try
            {
                unregister(id, paths.SyncRootPath(account));
                count++;
            }
            catch (Exception e)
            {
                log.Warn($"--unregister-roots: {id} failed.", e);
            }
        }
        return count;
    }
}
