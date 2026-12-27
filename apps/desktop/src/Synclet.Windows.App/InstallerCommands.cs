using System.Diagnostics;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Placeholders;
using Synclet.Sync.Windows;

namespace Synclet.Windows.App;

/// <summary>
/// Command-line switches for the uninstaller; they run instead of the app and exit:
/// <c>--quit</c> asks this user's running Synclet to end and waits for it,
/// <c>--unregister-roots</c> unregisters every stored account's sync root: files with local content stay as normal files,
/// files that exist only on the server (dehydrated stubs, dead without Synclet) and the folders they leave empty are
/// removed first (<see cref="SyncRootCleanup"/>). <c>--dry-run</c> only counts; <c>--report=&lt;file&gt;</c> writes the counts
/// (<c>OnlineOnly=n</c>, <c>Local=n</c>, <c>Folders=n</c>, <c>Failed=n</c>, one per line) for the installer.
/// </summary>
internal static class InstallerCommands
{
    public const string Quit = "--quit";
    public const string UnregisterRoots = "--unregister-roots";
    public const string DryRun = "--dry-run";
    public const string ReportPrefix = "--report=";

    /// <summary>How long <c>--quit</c> waits for the instance to stop its hosts (they stop within ~60 s).</summary>
    public static readonly TimeSpan QuitWait = TimeSpan.FromSeconds(75);

    /// <summary>Done; for <c>--quit</c>: no instance was running.</summary>
    public const int Ok = 0;

    /// <summary><c>--quit</c>: an instance was running and ended (the installer starts it again after an update).</summary>
    public const int EndedRunning = 1;
    public const int StillRunning = 2;

    /// <summary>The command in <paramref name="args"/>, or null when the app starts normally.</summary>
    public static string? Find(IEnumerable<string> args) =>
        args.FirstOrDefault(a => a.Equals(Quit, StringComparison.OrdinalIgnoreCase) || a.Equals(UnregisterRoots, StringComparison.OrdinalIgnoreCase))
            ?.ToLowerInvariant();

    /// <summary>Exit code: 0 done (for <c>--quit</c>: nothing was running), 1 <c>--quit</c> ended a running instance, 2 a running instance did not end.</summary>
    public static int Run(string command, IReadOnlyList<string> args, string mutexName, AppPaths paths, ISyncLog log)
    {
        if (command == Quit)
        {
            var signalled = SingleInstance.SignalQuit(mutexName);
            log.Info(signalled ? "--quit: asked the running instance to end." : "--quit: no running instance answered.");
            // Always the full time: not signalled can also mean "shutting down already"; with nothing running the
            // mutex is free at once.
            var deadline = DateTime.UtcNow + QuitWait;
            if (!SingleInstance.WaitUntilEnded(mutexName, QuitWait)) return StillRunning;
            // The mutex goes before the process does: wait for the exit, so no file of the install is in use.
            return WaitForProcessExit(Environment.ProcessPath, deadline - DateTime.UtcNow, log) ? (signalled ? EndedRunning : Ok) : StillRunning;
        }
        var dryRun = args.Contains(DryRun, StringComparer.OrdinalIgnoreCase);
        var report = args.FirstOrDefault(a => a.StartsWith(ReportPrefix, StringComparison.OrdinalIgnoreCase))?[ReportPrefix.Length..];

        // Unregistering under a running app would pull the folder away from its host.
        using var instance = SingleInstance.TryAcquire(mutexName);
        if (instance is null)
        {
            log.Warn("--unregister-roots: Synclet is running; quit it first.");
            return StillRunning;
        }
        var result = UnregisterStoredRoots(paths, log, id => SyncRootRegistrar.IsRegistered(id), dryRun,
            (root, dry) => SyncRootCleanup.Run(root, dry, log),
            (id, root) => SyncRootRegistrar.Unregister(id, root, deleteFolder: false, log));
        log.Info($"--unregister-roots{(dryRun ? " --dry-run" : "")}: {result.Roots} sync root(s); online-only files {result.Cleanup.OnlineOnlyFiles}, " +
            $"local files kept {result.Cleanup.LocalFiles}, folders {result.Cleanup.Folders}, failed {result.Cleanup.Failed}.");
        if (report is { Length: > 0 })
        {
            try
            {
                File.WriteAllText(report, $"OnlineOnly={result.Cleanup.OnlineOnlyFiles}\nLocal={result.Cleanup.LocalFiles}\n" +
                    $"Folders={result.Cleanup.Folders}\nFailed={result.Cleanup.Failed}\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Warn($"Writing the report {report} failed.", e);
            }
        }
        return Ok;
    }

    /// <summary>Waits for every other process running <paramref name="exe"/> (the same file, never by name alone) to exit.</summary>
    private static bool WaitForProcessExit(string? exe, TimeSpan wait, ISyncLog log)
    {
        if (exe is null) return true;
        var until = DateTime.UtcNow + (wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId) continue;
                    if (!string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) continue;
                    var left = until - DateTime.UtcNow;
                    if (!process.WaitForExit(left > TimeSpan.Zero ? left : TimeSpan.Zero))
                    {
                        log.Warn($"--quit: process {process.Id} did not exit in time.");
                        return false;
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Gone meanwhile, or not ours to inspect (another user's): not this user's instance.
                }
            }
        }
        return true;
    }

    /// <summary>What <see cref="UnregisterStoredRoots"/> did: how many roots, and the summed cleanup.</summary>
    internal sealed record RootsResult(int Roots, SyncRootCleanupResult Cleanup);

    /// <summary>
    /// For each registered sync root of the stored accounts: cleans it up (stubs out, local files stay), then unregisters
    /// it, keeping the folder. With <paramref name="dryRun"/> only the counts are made.
    /// </summary>
    internal static RootsResult UnregisterStoredRoots(AppPaths paths, ISyncLog log, Func<string, bool> isRegistered, bool dryRun,
        Func<string, bool, SyncRootCleanupResult> cleanup, Action<string, string> unregister)
    {
        IReadOnlyList<Account> accounts;
        try
        {
            accounts = new AccountStore(paths.DataDirectory).Load();
        }
        catch (Exception e)
        {
            log.Error("--unregister-roots: reading the accounts failed.", e);
            return new(0, new(0, 0, 0, 0));
        }
        var roots = 0;
        var total = new SyncRootCleanupResult(0, 0, 0, 0);
        foreach (var account in accounts)
        {
            var id = SyncRootRegistrar.SyncRootId(account.Key16);
            if (!isRegistered(id)) continue;
            var root = paths.SyncRootPath(account);
            try
            {
                if (!dryRun) MarkRebuild(paths, account, log);
                total = total.Add(cleanup(root, dryRun));
                if (!dryRun) unregister(id, root);
                roots++;
            }
            catch (Exception e)
            {
                log.Warn($"--unregister-roots: {id} failed.", e);
            }
        }
        return new(roots, total);
    }

    /// <summary>
    /// Before the online-only files go: should the state be kept, the next start must not take them for deleted by the
    /// user (<see cref="LocalState.RebuildPending"/>). Best effort; a start that has to register the root again sets it too.
    /// </summary>
    private static void MarkRebuild(AppPaths paths, Account account, ISyncLog log)
    {
        var file = Path.Combine(paths.DataDirectory, account.Key16, WindowsAccountHost.StateFile);
        if (!File.Exists(file)) return;
        try
        {
            using var state = LocalState.Open(file);
            state.RebuildPending = true;
        }
        catch (Exception e)
        {
            log.Warn($"--unregister-roots: marking the state of {account.Key16} failed.", e);
        }
    }
}
