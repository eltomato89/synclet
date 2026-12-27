using System.Diagnostics;
using Synclet.Desktop.UI.Services;
using Synclet.Desktop.UI.ViewModels;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Auth;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Windows;
using Synclet.Windows.App.Localization;

namespace Synclet.Windows.App;

/// <summary>Starts an account's host (production: <see cref="WindowsAccountHost.StartAsync(Account, ITokenVault, AppPaths, ISyncLog?, CancellationToken)"/>).</summary>
internal delegate Task<WindowsAccountHost> HostStarter(Account account, CancellationToken ct);

/// <summary>Browser sign-in (production: <see cref="LoginFlow.SignInAsync"/>); stores token and account.</summary>
internal delegate Task<Account> SignIn(Uri origin, Account? signInAgain, string? certificateSha256, CancellationToken ct);

/// <summary>
/// The Windows side of the shared UI. Every stored account gets a session at once (<see cref="StartStoredAccounts"/>);
/// its <see cref="WindowsAccountHost"/> starts in the background (<see cref="AccountRuntimeView"/> shows "Starting"
/// meanwhile), so the window never waits for the network.
/// </summary>
/// <remarks>
/// <para>Device revoked (<see cref="SyncState.SignedOut"/>): the account is signed out locally – not yet uploaded files
/// are saved to a backup folder, the sync root, token and state are removed – off the runtime's event thread; the
/// session stays in the list with its SignedOut status, so the UI offers "Erneut anmelden".</para>
/// <para>Never blocks on a host's stop inside a runtime event handler: that work runs on its own task. Each account's
/// sign-out, revocation and replacement run one at a time (<see cref="AccountEntry.Gate"/>).</para>
/// </remarks>
internal sealed class WindowsPlatformServices : IPlatformServices, IAsyncDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(60);

    private readonly AppPaths _paths;
    private readonly ITokenVault _vault;
    private readonly AccountStore _store;
    private readonly ISyncLog _log;
    private readonly IAutostart _autostart;
    private readonly HostStarter _startHost;
    private readonly SignIn _signIn;
    private readonly Func<Account, Task> _signOutWithoutHost;
    private readonly Func<Account, Func<string, bool>, string> _revokedBackupFolder;
    private readonly HashSet<string> _reservedBackups = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdown = new();
    // Read after the source was disposed (a start outliving the quit timeout): the token stays usable.
    private readonly CancellationToken _shutdownToken;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly List<AccountEntry> _entries = [];
    private readonly List<Task> _background = [];
    /// <summary>The sign-ins going on (under <see cref="_lock"/>); each completes, never faulted, when its account runs or it failed.</summary>
    private readonly List<Task> _signIns = [];
    private bool _disposed;

    /// <param name="signOutWithoutHost">Signs an account out whose host never ran (server best effort, token, account).</param>
    /// <param name="revokedBackupFolder">
    /// Where the unsynced files of a revoked device go: the account and a check for folders other rescues of this
    /// process reserved (production: <see cref="SignOutViewModel.DefaultBackupFolder"/>).
    /// </param>
    public WindowsPlatformServices(AppPaths paths, ITokenVault vault, ISyncLog log, IAutostart autostart, HostStarter startHost,
        SignIn signIn, Func<Account, Task> signOutWithoutHost, Func<Account, Func<string, bool>, string> revokedBackupFolder,
        TimeProvider? time = null)
    {
        _paths = paths;
        _vault = vault;
        _store = new AccountStore(paths.DataDirectory);
        _log = log;
        _autostart = autostart;
        _startHost = startHost;
        _signIn = signIn;
        _signOutWithoutHost = signOutWithoutHost;
        _revokedBackupFolder = revokedBackupFolder;
        _time = time ?? TimeProvider.System;
        _shutdownToken = _shutdown.Token;
    }

    /// <summary>The app's composition: DPAPI tokens, Run-key autostart, browser sign-in as client <c>windows</c>.</summary>
    public static WindowsPlatformServices Create(AppPaths paths, ISyncLog log, string version)
    {
        var vault = new DpapiVault(paths.TokensDirectory);
        var login = new LoginFlow(new AccountStore(paths.DataDirectory), vault, TimeProvider.System);
        var options = new LoginOptions("windows", "windows", version, MachineIdentity.DeviceName(), MachineIdentity.InstallationRawId());
        return new WindowsPlatformServices(paths, vault, log, new RunKeyAutostart(),
            (account, ct) => WindowsAccountHost.StartAsync(account, vault, paths, log, ct),
            (origin, again, certificate, ct) => login.SignInAsync(origin, again?.Slug, options, OpenUriAsync, ct, certificate, again?.Key),
            account => login.SignOutAsync(account, CancellationToken.None),
            (account, taken) => SignOutViewModel.DefaultBackupFolder(DateTime.Now, Label(account), taken));
    }

    /// <summary><c>slug@host</c> (with a non-default port), as the UI shows the account.</summary>
    internal static string Label(Account account) => account.Slug + "@" + account.Origin.Authority;

    /// <summary>A message for the user (sign-out kept the folder, device revoked); raised on any thread.</summary>
    public event Action<string, string>? Notice;

    // ------------------------------------------------------------ IPlatformServices

    public Task OpenBrowserAsync(Uri uri) => OpenUriAsync(uri);

    private static Task OpenUriAsync(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            throw new ArgumentException($"Not a web address: {uri}", nameof(uri));
        using var _ = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    public void OpenFolder(string path)
    {
        var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        psi.ArgumentList.Add(path);
        using var _ = Process.Start(psi);
    }

    public void OpenLogs()
    {
        Directory.CreateDirectory(_paths.LogsDirectory);
        OpenFolder(_paths.LogsDirectory);
    }

    public bool Autostart
    {
        get => _autostart.Enabled;
        set => _autostart.Enabled = value;
    }

    public IReadOnlyList<AccountSession> Sessions
    {
        get
        {
            lock (_lock) return _entries.Select(e => e.Session).ToList();
        }
    }

    /// <summary>Creates the sessions of the stored accounts and starts their hosts in the background.</summary>
    public void StartStoredAccounts()
    {
        IReadOnlyList<Account> accounts;
        try
        {
            accounts = _store.Load();
        }
        catch (Exception e)
        {
            _log.Error("Reading the accounts failed.", e);
            MoveAsideCorruptAccounts();
            return;
        }
        foreach (var account in accounts) Add(account, previous: null);
        _log.Info($"{accounts.Count} account(s) found.");
    }

    /// <summary>
    /// <c>accounts.json</c> cannot be read: it is moved to <c>accounts.json.corrupt-&lt;timestamp&gt;</c>, so new sign-ins
    /// work; the user is told (the accounts must be signed in again).
    /// </summary>
    private void MoveAsideCorruptAccounts()
    {
        var file = Path.Combine(_paths.DataDirectory, AccountsFile);
        var aside = $"{file}.corrupt-{_time.GetUtcNow():yyyyMMdd-HHmmss}";
        try
        {
            if (!File.Exists(file)) return;
            File.Move(file, aside, overwrite: true);
            _log.Warn($"The account list was damaged; moved to {aside}.");
            RaiseNotice(AppStrings.Get("Accounts_CorruptTitle"), AppStrings.Format("Accounts_Corrupt", aside));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.Error($"Moving the damaged account list to {aside} failed.", e);
        }
    }

    internal const string AccountsFile = "accounts.json";

    public Task<ServerCertificate?> CheckCertificateAsync(Uri origin, CancellationToken ct) => SyncHttp.CheckCertificateAsync(origin, ct);

    public Task<AccountSession> AcceptCertificateAsync(AccountSession session, string certificateSha256)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var entry = Find(session);
        if (entry is null || _store.AcceptCertificate(entry.Account.Key, entry.Account.Origin, certificateSha256) is not { } account)
            throw new InvalidOperationException("The account is not signed in.");
        _log.Info($"Certificate accepted for {account.Slug}@{account.Origin.Authority}: {certificateSha256}");
        // The host starts again with it; state, files and queued uploads stay.
        return Task.FromResult(Add(account, entry).Session);
    }

    public async Task<AccountSession> AddAccountAsync(Uri origin, Account? signInAgain, string? certificateSha256, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _signIns.Add(done.Task);
        try
        {
            return await SignInAsync(origin, signInAgain, certificateSha256, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) _signIns.Remove(done.Task);
            done.SetResult();
        }
    }

    private async Task<AccountSession> SignInAsync(Uri origin, Account? signInAgain, string? certificateSha256, CancellationToken ct)
    {
        var account = await _signIn(origin, signInAgain, certificateSha256, ct).ConfigureAwait(false);
        _log.Info($"Signed in: {account.Slug}@{account.Origin.Host}");
        AccountEntry? previous;
        lock (_lock) previous = _entries.FirstOrDefault(e => e.Account.Key == account.Key);
        return Add(account, previous).Session;
    }

    public async Task SignOutAsync(AccountSession session, string? rescueFolder)
    {
        var entry = Find(session) ?? throw new InvalidOperationException("The account is not signed in.");
        await entry.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!entry.Removed)
            {
                await entry.Started.ConfigureAwait(false);
                // A host that was stopped cannot sign out (it no longer lists or rescues files).
                var outcome = entry.View.Host is { } host && !entry.Stopped
                    ? await HostSignOutAdapter.SignOutAsync(host, rescueFolder).ConfigureAwait(false)
                    : await SignOutWithoutHostAsync(entry).ConfigureAwait(false);
                entry.Removed = true;
                if (!outcome.RootDeleted) RaiseNotice(AppStrings.Get("SignOut_Title"), KeptText(entry, outcome));
            }
        }
        finally
        {
            entry.Gate.Release();
        }
        lock (_lock) _entries.Remove(entry);
    }

    public void SyncNow()
    {
        List<AccountEntry> entries;
        lock (_lock) entries = [.. _entries];
        foreach (var entry in entries)
        {
            try
            {
                entry.View.Host?.Runtime.RequestSync(); // only queues a round
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    // ------------------------------------------------------------ accounts

    private AccountEntry Add(Account account, AccountEntry? previous)
    {
        var root = _paths.SyncRootPath(account);
        var view = new AccountRuntimeView(root, _time);
        var entry = new AccountEntry(account, view, new AccountSession(account, view, root, view.UnsyncedLocalPaths));
        lock (_lock)
        {
            var index = previous is null ? -1 : _entries.IndexOf(previous);
            if (index >= 0) _entries[index] = entry;
            else _entries.Add(entry);
            if (previous is not null) previous.Superseded = true;
            entry.Started = StartAsync(entry, previous);
        }
        return entry;
    }

    /// <summary>Stops the replaced host of the same account (same folder and state), then starts this one. Never throws.</summary>
    private async Task StartAsync(AccountEntry entry, AccountEntry? previous)
    {
        await Task.Yield();
        try
        {
            if (previous is not null) await StopAsync(previous).ConfigureAwait(false);
            entry.Token = await _vault.GetAsync(entry.Account.Key).ConfigureAwait(false);
            if (entry.Token is null)
            {
                _log.Warn($"No device token for {entry.Account.Slug}@{entry.Account.Origin.Host}: sign in again.");
                entry.View.Fail(SyncState.AuthRequired, null, new InvalidOperationException("No device token stored."));
                return;
            }
            if (_disposed)
            {
                entry.View.Fail(SyncState.Starting, null, new ObjectDisposedException(nameof(WindowsPlatformServices)));
                return;
            }
            var token = _shutdownToken;
            // Off the calling (UI) thread: the start registers the root and runs the first round.
            var host = await Task.Run(() => _startHost(entry.Account, token), token).ConfigureAwait(false);
            host.Runtime.StatusChanged += status =>
            {
                if (status.State == SyncState.SignedOut) BeginRevoked(entry);
            };
            entry.View.Attach(host);
            // Revoked in the first round, before the handler was there.
            if (host.Runtime.Status.State == SyncState.SignedOut) BeginRevoked(entry);
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested)
        {
            _log.Info($"Start of {entry.Account.Slug}@{entry.Account.Origin.Host} cancelled: the app quits.");
            entry.View.Fail(SyncState.Starting, null, new OperationCanceledException(_shutdownToken));
        }
        catch (Exception e)
        {
            _log.Error($"Starting {entry.Account.Slug}@{entry.Account.Origin.Host} failed.", e);
            entry.View.Fail(SyncState.Error,
                new SyncProblem(_time.GetUtcNow(), null, "start_failed", AppStrings.Get("Start_Failed")), e); // details: the log
        }
    }

    /// <summary>Stops an account's host (after its start finished). Never throws.</summary>
    private async Task StopAsync(AccountEntry entry)
    {
        await entry.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await entry.Started.ConfigureAwait(false);
            if (entry.View.Host is { } host && !entry.Removed && !entry.Stopped)
            {
                entry.Stopped = true;
                await host.StopAsync().ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            _log.Warn($"Stopping {entry.Account.Slug}@{entry.Account.Origin.Host} failed.", e);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>The runtime reported SignedOut: removes the account locally on a task of its own (once).</summary>
    private void BeginRevoked(AccountEntry entry)
    {
        if (Interlocked.Exchange(ref entry.RevokedStarted, 1) != 0) return;
        var task = Task.Run(() => OnRevokedAsync(entry));
        lock (_lock) _background.Add(task);
    }

    private async Task OnRevokedAsync(AccountEntry entry)
    {
        var name = $"{entry.Account.Slug}@{entry.Account.Origin.Host}";
        // A sign-in revokes this device's old token when it registers the new one, before that one is stored: the running
        // host sees it at once. Only after the sign-in it is clear whether the account goes on.
        Task[] signIns;
        lock (_lock) signIns = [.. _signIns];
        try
        {
            await Task.WhenAll(signIns).WaitAsync(_shutdownToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // the app quits; the next start finds out again
        }
        await entry.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (entry.Removed || entry.Superseded || entry.Stopped || _disposed || entry.View.Host is not { } host) return;
            _log.Warn($"Device revoked for {name}: signing out locally.");
            // A sign-in of the same account revokes this device's old token: then the new token stays.
            if (await _vault.GetAsync(entry.Account.Key).ConfigureAwait(false) != entry.Token)
            {
                entry.Stopped = true;
                await host.StopAsync().ConfigureAwait(false);
                return;
            }
            string backup;
            lock (_reservedBackups)
            {
                backup = _revokedBackupFolder(entry.Account, _reservedBackups.Contains);
                _reservedBackups.Add(backup);
            }
            var outcome = await HostSignOutAdapter.SignOutAsync(host, backup).ConfigureAwait(false);
            entry.Removed = true;
            var message = AppStrings.Format("Revoked_Message", name);
            if (Directory.Exists(backup)) message += " " + AppStrings.Format("Revoked_Rescued", backup);
            if (!outcome.RootDeleted) message += " " + KeptText(entry, outcome);
            entry.View.AddProblem(new SyncProblem(_time.GetUtcNow(), Directory.Exists(backup) ? backup : null,
                SyncErrorCodes.DeviceRevoked, message));
            RaiseNotice(AppStrings.Get("Revoked_Title"), message);
        }
        catch (Exception e)
        {
            _log.Error($"Signing out {name} after the device was revoked failed.", e);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// An account whose host never ran: no unsynced list is possible, so its folder is kept (unregistered). Before
    /// unregistering, the stubs whose content is only on the server are removed (<see cref="SyncRootCleanup"/>): without
    /// the provider they could never be opened again; files with local content stay as normal files.
    /// </summary>
    private async Task<HostSignOut> SignOutWithoutHostAsync(AccountEntry entry)
    {
        await _signOutWithoutHost(entry.Account).ConfigureAwait(false);
        var root = entry.View.RootPath;
        var id = SyncRootRegistrar.SyncRootId(AccountStore.Key16(entry.Account.Key));
        if (SyncRootRegistrar.IsRegistered(id))
        {
            try
            {
                var cleaned = SyncRootCleanup.Run(root, dryRun: false, _log);
                _log.Info($"Cleanup of {root}: {cleaned}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"Cleaning up {root} before unregistering failed; its files stay.", e);
            }
            SyncRootRegistrar.Unregister(id, root, deleteFolder: false, _log);
        }
        if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
        _log.Info($"Signed out (not running): {entry.Account.Slug}@{entry.Account.Origin.Host}");
        return Directory.Exists(root)
            ? new HostSignOut(false, [], AppStrings.Get("SignOut_NotStarted"))
            : new HostSignOut(true, [], null);
    }

    private static string KeptText(AccountEntry entry, HostSignOut outcome)
    {
        var text = outcome.Reason is { Length: > 0 } reason
            ? AppStrings.Format("SignOut_Kept", entry.View.RootPath, reason)
            : AppStrings.Format("SignOut_KeptNoReason", entry.View.RootPath);
        if (outcome.KeptPaths.Count > 0) text += " " + AppStrings.Format("SignOut_KeptFiles", outcome.KeptPaths.Count);
        return text;
    }

    private void RaiseNotice(string title, string message)
    {
        _log.Info($"{title}: {message}");
        try
        {
            Notice?.Invoke(title, message);
        }
        catch (Exception e)
        {
            _log.Warn("Notice handler failed.", e);
        }
    }

    private AccountEntry? Find(AccountSession session)
    {
        lock (_lock) return _entries.FirstOrDefault(e => ReferenceEquals(e.Session, session));
    }

    /// <summary>Stops every host (after the UI ended). Waits at most a minute.</summary>
    public async ValueTask DisposeAsync()
    {
        List<AccountEntry> entries;
        List<Task> background;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            entries = [.. _entries];
            background = [.. _background];
        }
        // First: hosts still starting give up instead of finishing their first round.
        await _shutdown.CancelAsync().ConfigureAwait(false);
        var all = Task.WhenAll(entries.Select(StopAsync).Concat(background));
        if (await Task.WhenAny(all, Task.Delay(StopTimeout)).ConfigureAwait(false) != all)
            _log.Warn($"Stopping the accounts took longer than {StopTimeout.TotalSeconds:0} s.");
        _shutdown.Dispose();
    }

    /// <summary>One account as the platform runs it.</summary>
    private sealed class AccountEntry(Account account, AccountRuntimeView view, AccountSession session)
    {
        public Account Account { get; } = account;
        public AccountRuntimeView View { get; } = view;
        public AccountSession Session { get; } = session;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Task Started { get; set; } = Task.CompletedTask;
        public string? Token { get; set; }
        /// <summary>Signed out (by the user or after the revocation): the host is gone.</summary>
        public volatile bool Removed;
        /// <summary>Replaced by a new sign-in of the same account.</summary>
        public volatile bool Superseded;
        /// <summary>The host was stopped (quit, replaced): it can no longer sign out.</summary>
        public volatile bool Stopped;
        public int RevokedStarted;
    }
}
