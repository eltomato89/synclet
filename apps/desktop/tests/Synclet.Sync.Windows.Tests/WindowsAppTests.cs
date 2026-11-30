using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Synclet.Desktop.UI.Services;
using Synclet.Desktop.UI.ViewModels;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.Tests.Fakes;
using Synclet.Sync.Placeholders;
using Synclet.Windows.App;

namespace Synclet.Sync.Windows.Tests;

/// <summary>
/// The Windows app process parts: autostart, single instance, file log and <see cref="WindowsPlatformServices"/> with
/// real hosts (Cloud Files) against the in-memory server. Registry values, mutex names, sync roots and folders are
/// test-specific and always removed.
/// </summary>
[Collection(CloudFilesCollection.Name)]
public sealed class WindowsAppTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(45);
    private const string Personal = "Meine Dateien";

    private readonly FakeSyncServer _server = new();
    private readonly SerializedApi _api;
    private readonly MemoryVault _vault = new();
    private readonly TestLog _log = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SyncletApp-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly Account _account;
    private readonly AppPaths _paths;
    private readonly List<(string Title, string Message)> _notices = [];
    private WindowsPlatformServices? _platform;

    public WindowsAppTests()
    {
        _api = new SerializedApi(_server);
        _account = new Account("srv1:" + Guid.NewGuid().ToString("N"), "", new Uri("https://sync.example"), "u1", "anna",
            "Anna", "Test PC", DateTimeOffset.UtcNow);
        _account = _account with { Key16 = AccountStore.Key16(_account.Key) };
        _paths = new AppPaths(Path.Combine(_dir, "data"), Path.Combine(_dir, "profile"),
            @"%SystemRoot%\system32\imageres.dll,-1043", "0.0.1");
    }

    private string Root => _paths.SyncRootPath(_account);
    private string Id => SyncRootRegistrar.SyncRootId(_account.Key16);
    private string Backup => Path.Combine(_dir, "backup");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_paths.UserProfile);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (_platform is not null) await _platform.DisposeAsync();
        }
        finally
        {
            try
            {
                if (SyncRootRegistrar.IsRegistered(Id)) SyncRootRegistrar.Unregister(Id, Root, deleteFolder: true, _log);
                if (Directory.Exists(_dir))
                {
                    foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                        File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(_dir, recursive: true);
                }
            }
            catch (Exception ex)
            {
                _log.Error($"cleanup of {_dir} failed", ex);
            }
            _log.Dump();
        }
    }

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");

    // ------------------------------------------------------------ autostart, single instance, log

    [Fact]
    public void Autostart_writes_and_removes_run_key()
    {
        RequireWindows();
        var name = "Synclet-Test-" + Guid.NewGuid().ToString("N")[..12];
        var autostart = new RunKeyAutostart(name, @"C:\Program Files\Synclet\Synclet.exe");
        try
        {
            Assert.False(autostart.Enabled);

            autostart.Enabled = true;

            Assert.True(autostart.Enabled);
            Assert.Equal("\"C:\\Program Files\\Synclet\\Synclet.exe\" --autostart", RunValue(name));

            autostart.Enabled = false;

            Assert.False(autostart.Enabled);
            Assert.Null(RunValue(name));
            autostart.Enabled = false; // removing twice is fine
        }
        finally
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyAutostart.RunKey, writable: true);
            key?.DeleteValue(name, throwOnMissingValue: false);
        }
        Assert.Equal(RunKeyAutostart.DefaultValueName, new RunKeyAutostart().ValueName);
    }

    private static string? RunValue(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyAutostart.RunKey);
        return key?.GetValue(name) as string;
    }

    [Fact]
    public async Task Second_instance_signals_first()
    {
        RequireWindows();
        var name = @"Local\Synclet-Test-" + Guid.NewGuid().ToString("N")[..12];
        Assert.StartsWith(@"Local\Synclet-S-1-", SingleInstance.DefaultName());
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using (var first = SingleInstance.TryAcquire(name))
        {
            Assert.NotNull(first);
            first.Activated += () => activated.TrySetResult();

            // The second start runs elsewhere (another thread stands in for another process).
            var (second, signalled) = await Task.Run(() =>
            {
                var s = SingleInstance.TryAcquire(name);
                return (s, SingleInstance.SignalExisting(name));
            }, Ct);

            Assert.Null(second);
            Assert.True(signalled);
            await activated.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        // Released: the next start is the first again; nobody answers a signal any more.
        Assert.False(SingleInstance.SignalExisting(name, TimeSpan.Zero));
        using var again = SingleInstance.TryAcquire(name);
        Assert.NotNull(again);
    }

    [Fact]
    public void File_log_writes_daily_file_and_keeps_14_days()
    {
        RequireWindows();
        var logs = Path.Combine(_dir, "logs");
        Directory.CreateDirectory(logs);
        var now = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
        var log = new FileLog(logs, new FixedTime(now));
        var old = log.FileOf(now.DateTime.AddDays(-14));
        var kept = log.FileOf(now.DateTime.AddDays(-13));
        var foreign = Path.Combine(logs, "synclet-notes.log");
        foreach (var f in new[] { old, kept, foreign }) File.WriteAllText(f, "x");

        log.Info("hello");
        log.Error("broken", new InvalidOperationException("boom"));

        var today = Path.Combine(logs, "synclet-20261130.log");
        var text = File.ReadAllText(today);
        Assert.Contains("2026-11-30 10:00:00.000 INFO  hello", text);
        Assert.Contains("ERROR broken", text);
        Assert.Contains("boom", text);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(kept));
        Assert.True(File.Exists(foreign));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    // ------------------------------------------------------------ platform services

    [Fact]
    public async Task Sign_out_rescues_unsynced_files()
    {
        RequireWindows();
        _server.AddFile(SyncIds.PersonalRoot, "plan.txt", "from the server");
        var session = await StartPlatformAsync();
        var plan = Path.Combine(Root, Personal, "plan.txt");
        Reader.List(Path.Combine(Root, Personal));
        // Hydrated through another process (the provider process gets no callbacks for its own reads).
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("from the server"))), Reader.Hash(plan));
        Assert.True(SyncRootRegistrar.IsRegistered(Id, Root));

        // Server offline, then the file changes: the change cannot be uploaded.
        _api.Locked(() => _server.BeforeCall = _ => throw SyncApiException.Transport(new HttpRequestException("offline")));
        await File.WriteAllTextAsync(plan, "changed offline", Ct);
        await Eventually(() => session.UnsyncedLocalPaths().Contains(plan)); // full paths for the sign-out list

        await _platform!.SignOutAsync(session, Backup);

        Assert.Equal("changed offline", await File.ReadAllTextAsync(Path.Combine(Backup, Personal, "plan.txt"), Ct));
        Assert.False(Directory.Exists(Root));
        Assert.False(SyncRootRegistrar.IsRegistered(Id));
        Assert.Null(await _vault.GetAsync(_account.Key));
        Assert.Empty(new AccountStore(_paths.DataDirectory).Load());
        Assert.Empty(_platform.Sessions);
        Assert.Empty(Notices()); // the folder is gone: nothing to tell
    }

    [Fact]
    public async Task Device_revoked_removes_root_and_shows_sign_in()
    {
        RequireWindows();
        _server.AddFile(SyncIds.PersonalRoot, "plan.txt", "from the server");
        var session = await StartPlatformAsync();
        Reader.List(Path.Combine(Root, Personal));
        using var vm = new AccountViewModel(session, _platform!, ImmediateDispatcher.Instance);
        Assert.False(vm.NeedsSignIn);

        // The device is revoked; a new local file cannot reach the server any more.
        _api.Locked(() => _server.BeforeCall = _ =>
            throw new SyncApiException(System.Net.HttpStatusCode.Unauthorized, SyncErrorCodes.DeviceRevoked, "revoked", null, null));
        await File.WriteAllTextAsync(Path.Combine(Root, Personal, "new.txt"), "only here", Ct);
        _platform!.SyncNow();

        await Eventually(() => !Directory.Exists(Root) && _vault.Tokens.IsEmpty && Notices().Count > 0);
        Assert.False(SyncRootRegistrar.IsRegistered(Id));
        Assert.Empty(new AccountStore(_paths.DataDirectory).Load());
        Assert.Equal("only here", await File.ReadAllTextAsync(Path.Combine(Backup, Personal, "new.txt"), Ct));

        // The account stays in the list and asks to sign in again.
        Assert.Same(session, Assert.Single(_platform.Sessions));
        await Eventually(() => vm.NeedsSignIn);
        Assert.Equal(SyncState.SignedOut, vm.Status.State);
        var problem = Assert.Single(session.Runtime.Status.Problems, p => p.Code == SyncErrorCodes.DeviceRevoked);
        Assert.Contains(Backup, problem.Message);

        // Signing it out now only removes it from the list.
        await _platform.SignOutAsync(session, null);
        Assert.Empty(_platform.Sessions);
    }

    [Fact]
    public async Task Host_problems_show_next_to_runtime_problems()
    {
        RequireWindows();
        var session = await StartPlatformAsync();
        var view = (AccountRuntimeView)session.Runtime;
        var raised = new List<SyncStatus>();
        view.StatusChanged += s =>
        {
            lock (raised) raised.Add(s);
        };

        view.AddLocalProblem(new LocalProblem($"{Personal}/a.txt", LocalProblemCodes.LocalMoveWins));
        view.AddLocalProblem(new LocalProblem("x.txt", LocalProblemCodes.AccountLevel));

        var problems = view.Status.Problems;
        Assert.Equal([LocalProblemCodes.AccountLevel, LocalProblemCodes.LocalMoveWins], problems.Select(p => p.Code));
        Assert.Equal(Path.Combine(Root, Personal, "a.txt"), problems[1].Path);
        Assert.StartsWith("Info", problems[1].Message); // an info, not an error
        Assert.Equal(SyncState.Idle, view.Status.State);
        lock (raised) Assert.Contains(raised, s => s.Problems.Count == 2);
    }

    // ------------------------------------------------------------ helpers

    private async Task<AccountSession> StartPlatformAsync()
    {
        await _vault.SetAsync(_account.Key, "device-token");
        new AccountStore(_paths.DataDirectory).Save(_account);
        _platform = new WindowsPlatformServices(_paths, _vault, _log, new RunKeyAutostart("Synclet-Test-unused"),
            (account, ct) => WindowsAccountHost.StartAsync(account, _vault, _paths, (db, host, _) =>
            {
                var runtime = new SyncAccountRuntime(account, _api, new FakeEventSource(), db, host, TimeProvider.System,
                    new CultureInfo("de-DE"), account.DeviceName, WindowsAccountHost.FallbackDevice);
                return (runtime, _api);
            }, _log, ct),
            (_, _, _) => throw new NotSupportedException("no browser in tests"),
            _ => Task.CompletedTask,
            () => Backup);
        _platform.Notice += (title, message) =>
        {
            lock (_notices) _notices.Add((title, message));
        };
        _platform.StartStoredAccounts();
        var session = Assert.Single(_platform.Sessions);
        Assert.Equal(Root, session.RootPath);
        await Eventually(() => session.Runtime.Status.State == SyncState.Idle && ((AccountRuntimeView)session.Runtime).Host is not null);
        return session;
    }

    private List<(string Title, string Message)> Notices()
    {
        lock (_notices) return [.. _notices];
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not met in time");
            await Task.Delay(100, Ct);
        }
    }
}
