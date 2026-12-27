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

    // A mutex is owned by a thread and re-entrant on it: every "process" below gets a thread of its own.

    [Fact]
    public async Task Second_instance_signals_first()
    {
        RequireWindows();
        var name = @"Local\Synclet-Test-" + Guid.NewGuid().ToString("N")[..12];
        Assert.StartsWith(@"Local\Synclet-S-1-", SingleInstance.DefaultName());
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using (var first = new InstanceThread(name, i => i.Activated += () => activated.TrySetResult()))
        {
            Assert.NotNull(first.Instance);

            var (second, signalled) = await OnNewThread(() =>
            {
                var s = SingleInstance.TryAcquire(name);
                return (s, SingleInstance.SignalExisting(name));
            });

            Assert.Null(second);
            Assert.True(signalled);
            await activated.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        // Released: the next start is the first again; nobody answers a signal any more.
        Assert.False(SingleInstance.SignalExisting(name, TimeSpan.Zero));
        using var again = new InstanceThread(name);
        Assert.NotNull(again.Instance);
    }

    [Fact]
    public async Task Start_during_shutdown_waits_and_becomes_first()
    {
        RequireWindows();
        var name = @"Local\Synclet-Test-" + Guid.NewGuid().ToString("N")[..12];
        var first = new InstanceThread(name);
        Assert.NotNull(first.Instance);
        first.Instance.StopListening(); // "Beenden": the hosts are stopping

        var next = OnNewThread(() =>
        {
            if (SingleInstance.TryAcquire(name) is not null) return "acquired at once";
            if (SingleInstance.SignalExisting(name, TimeSpan.FromMilliseconds(300))) return "signalled";
            using var instance = SingleInstance.WaitAcquire(name, TimeSpan.FromSeconds(20));
            return instance is null ? "timed out" : "first";
        });
        await Task.Delay(1000, Ct);
        Assert.False(next.IsCompleted);
        first.Dispose(); // the old instance ended

        Assert.Equal("first", await next.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public async Task Quit_signal_reaches_the_first_instance_and_wait_ends_with_it()
    {
        RequireWindows();
        var name = @"Local\Synclet-Test-" + Guid.NewGuid().ToString("N")[..12];
        Assert.False(SingleInstance.SignalQuit(name)); // nobody runs
        var quit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var first = new InstanceThread(name, i => i.QuitRequested += () => quit.TrySetResult());
        Assert.NotNull(first.Instance);
        Assert.False(await OnNewThread(() => SingleInstance.WaitUntilEnded(name, TimeSpan.FromMilliseconds(200))));

        Assert.True(await OnNewThread(() => SingleInstance.SignalQuit(name)));
        await quit.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var ended = OnNewThread(() => SingleInstance.WaitUntilEnded(name, TimeSpan.FromSeconds(20)));
        first.Dispose(); // "Beenden" completed
        Assert.True(await ended.WaitAsync(TimeSpan.FromSeconds(20), Ct));
    }

    [Fact]
    public void Installer_commands_are_found_case_insensitively()
    {
        Assert.Equal("--quit", InstallerCommands.Find(["--autostart", "--QUIT"]));
        Assert.Equal("--unregister-roots", InstallerCommands.Find(["--unregister-roots"]));
        Assert.Null(InstallerCommands.Find(["--autostart"]));
        Assert.Null(InstallerCommands.Find([]));
    }

    [Fact]
    public void Unregister_roots_unregisters_only_registered_roots_and_keeps_folders()
    {
        RequireWindows();
        Directory.CreateDirectory(_paths.DataDirectory);
        var other = _account with { Key = "srv2:" + Guid.NewGuid().ToString("N"), Slug = "bert" };
        other = other with { Key16 = AccountStore.Key16(other.Key) };
        var store = new AccountStore(_paths.DataDirectory);
        store.Save(_account);
        store.Save(other);
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "keep.txt"), "x");
        var unregistered = new List<(string Id, string Root)>();
        var stateFile = Path.Combine(_paths.AccountDirectory(_account), WindowsAccountHost.StateFile);
        LocalState.Open(stateFile).Dispose();
        bool RebuildPending()
        {
            using var state = LocalState.Open(stateFile);
            return state.RebuildPending;
        }

        var cleaned = new List<(string Root, bool Dry)>();
        SyncRootCleanupResult Clean(string root, bool dry)
        {
            cleaned.Add((root, dry));
            return new(2, 1, 0, 0);
        }

        var dry = InstallerCommands.UnregisterStoredRoots(_paths, _log, id => id == Id, true, Clean, (id, root) => unregistered.Add((id, root)));
        Assert.Equal(1, dry.Roots);
        Assert.Empty(unregistered); // a dry run changes nothing
        Assert.False(RebuildPending());
        Assert.Equal([(Root, true)], cleaned);
        cleaned.Clear();

        var result = InstallerCommands.UnregisterStoredRoots(_paths, _log, id => id == Id, false, Clean, (id, root) => unregistered.Add((id, root)));

        Assert.Equal(1, result.Roots);
        Assert.Equal(new SyncRootCleanupResult(2, 1, 0, 0), result.Cleanup);
        Assert.Equal([(Root, false)], cleaned);
        Assert.Equal([(Id, Root)], unregistered);
        Assert.True(RebuildPending()); // with the state kept, the removed stubs are no deletes after a reinstall
        Assert.True(File.Exists(Path.Combine(Root, "keep.txt")));
    }

    private static Task<T> OnNewThread<T>(Func<T> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                result.SetResult(work());
            }
            catch (Exception e)
            {
                result.SetException(e);
            }
        }) { IsBackground = true };
        thread.Start();
        return result.Task;
    }

    /// <summary>A first instance on a thread of its own, which holds the mutex until disposed.</summary>
    private sealed class InstanceThread : IDisposable
    {
        private readonly ManualResetEventSlim _ready = new();
        private readonly ManualResetEventSlim _release = new();
        private readonly Thread _thread;

        public InstanceThread(string name, Action<SingleInstance>? setup = null)
        {
            _thread = new Thread(() =>
            {
                Instance = SingleInstance.TryAcquire(name);
                if (Instance is not null) setup?.Invoke(Instance);
                _ready.Set();
                _release.Wait();
                Instance?.Dispose();
            }) { IsBackground = true };
            _thread.Start();
            _ready.Wait();
        }

        public SingleInstance? Instance { get; private set; }

        public void Dispose()
        {
            if (_release.IsSet) return;
            _release.Set();
            _thread.Join();
        }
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

    [Fact]
    public void File_log_falls_back_when_its_folder_cannot_be_written()
    {
        RequireWindows();
        Directory.CreateDirectory(_dir);
        var blocked = Path.Combine(_dir, "not-a-folder");
        File.WriteAllText(blocked, "a file where the log folder should be");
        var fallback = Path.Combine(_dir, "fallback");

        var log = FileLog.Open(Path.Combine(blocked, "logs"), fallback, out var usedFallback);
        log.Info("first line");

        Assert.True(usedFallback);
        Assert.Equal(fallback, log.Directory);
        Assert.Contains("first line", File.ReadAllText(Assert.Single(Directory.GetFiles(fallback, "synclet-*.log"))));
        var normal = FileLog.Open(Path.Combine(_dir, "logs"), fallback, out var second);
        Assert.False(second);
        Assert.Equal(Path.Combine(_dir, "logs"), normal.Directory);
        // The log's default folder is the app's log folder.
        Assert.Equal(AppPaths.Default.LogsDirectory, FileLog.DefaultDirectory());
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
        CloudFilesAvailability.Require();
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
    public async Task Sign_out_without_backup_keeps_folder_and_says_why()
    {
        CloudFilesAvailability.Require();
        var session = await StartPlatformAsync();
        Reader.List(Path.Combine(Root, Personal));
        _api.Locked(() => _server.BeforeCall = _ => throw SyncApiException.Transport(new HttpRequestException("offline")));
        var file = Path.Combine(Root, Personal, "draft.txt");
        await File.WriteAllTextAsync(file, "not uploaded", Ct);
        await Eventually(() => session.UnsyncedLocalPaths().Contains(file));

        await _platform!.SignOutAsync(session, null);

        // Nothing could be rescued: the folder stays with the file as a regular file, and the user is told.
        Assert.Equal("not uploaded", await File.ReadAllTextAsync(file, Ct));
        Assert.False(SyncRootRegistrar.IsRegistered(Id));
        Assert.Null(await _vault.GetAsync(_account.Key));
        Assert.Empty(_platform.Sessions);
        var notice = Assert.Single(Notices());
        Assert.Contains(Root, notice.Message);
        Assert.DoesNotContain(SignOutReasons.NoRescueFolder, notice.Message); // translated, not the code
    }

    [Fact]
    public async Task Sign_out_of_an_account_that_never_ran_removes_its_online_only_stubs()
    {
        CloudFilesAvailability.Require();
        _server.AddFile(SyncIds.PersonalRoot, "stub.txt", "only online");
        _server.AddFile(SyncIds.PersonalRoot, "local.txt", "downloaded");
        await _vault.SetAsync(_account.Key, "device-token");
        new AccountStore(_paths.DataDirectory).Save(_account);
        // An earlier run left a registered root with a stub and a downloaded file.
        var earlier = await StartHost(_account, Ct);
        var stub = Path.Combine(Root, Personal, "stub.txt");
        var local = Path.Combine(Root, Personal, "local.txt");
        Reader.List(Path.Combine(Root, Personal));
        Reader.Hash(local);
        await earlier.StopAsync();
        Assert.True(SyncRootRegistrar.IsRegistered(Id, Root));
        // This run's start fails: the account is signed out without its host.
        var platform = NewPlatform((_, _) => throw new IOException("disk full"));
        platform.StartStoredAccounts();
        var session = Assert.Single(platform.Sessions);
        await Eventually(() => session.Runtime.Status.State == SyncState.Error);

        await platform.SignOutAsync(session, null);

        Assert.False(SyncRootRegistrar.IsRegistered(Id));
        // A dead stub without its provider: removed (it is on the server). The build server's Windows also drops
        // in-sync stubs when a root is unregistered; the cleanup does not rely on that (it ran and removed the stub).
        Assert.DoesNotContain("stub.txt", Directory.EnumerateFileSystemEntries(Path.Combine(Root, Personal)).Select(Path.GetFileName));
        Assert.True(_log.Contains("OnlineOnlyFiles = 1"));
        Assert.Equal("downloaded", await File.ReadAllTextAsync(local, Ct)); // local content stays as a normal file
        Assert.Empty(platform.Sessions);
        Assert.Contains(Root, Assert.Single(Notices()).Message);
    }

    [Fact]
    public void Sign_out_outcome_is_shown_with_full_paths_and_text()
    {
        var root = Path.Combine(_dir, "root");
        var shown = HostSignOutAdapter.From(new SignOutOutcome(false, [$"{Personal}/a.txt"], SignOutReasons.CopyFailed), root);

        Assert.False(shown.RootDeleted);
        Assert.Equal([Path.Combine(root, Personal, "a.txt")], shown.KeptPaths);
        Assert.NotNull(shown.Reason);
        Assert.NotEqual(SignOutReasons.CopyFailed, shown.Reason);
        Assert.Null(HostSignOutAdapter.From(new SignOutOutcome(true, [], null), root).Reason);
    }

    [Fact]
    public void Every_code_the_app_shows_has_a_text_in_german_and_english()
    {
        var resources = new System.Resources.ResourceManager("Synclet.Windows.App.Localization.AppStrings",
            typeof(WindowsPlatformServices).Assembly);
        var de = Texts(resources, CultureInfo.InvariantCulture);
        var en = Texts(resources, CultureInfo.GetCultureInfo("en"));
        Assert.NotEmpty(de);
        Assert.Equal(de.Keys.Order(), en.Keys.Order());
        foreach (var (key, value) in de)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), key);
            Assert.False(string.IsNullOrWhiteSpace(en[key]), key);
            Assert.Equal(Placeholders(value), Placeholders(en[key]));
        }

        var expected = Codes(typeof(SignOutReasons)).Select(c => "SignOutReason_" + c)
            .Concat(Codes(typeof(LocalProblemCodes)).Concat(Codes(typeof(HostProblemCodes))).Select(c => "LocalProblem_" + c))
            .ToList();
        Assert.True(expected.Count >= 17, string.Join(", ", expected));
        foreach (var key in expected)
        {
            Assert.True(de.ContainsKey(key), $"Missing German text '{key}'.");
            Assert.True(en.ContainsKey(key), $"Missing English text '{key}'.");
        }

        static Dictionary<string, string> Texts(System.Resources.ResourceManager resources, CultureInfo culture) =>
            (resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)
                ?? throw new InvalidOperationException($"No resources for '{culture.Name}'."))
            .Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);

        static IEnumerable<string> Codes(Type type) =>
            type.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!);

        static string[] Placeholders(string text) =>
            System.Text.RegularExpressions.Regex.Matches(text, @"\{\d+\}").Select(m => m.Value).Distinct().Order().ToArray();
    }

    [Fact]
    public void Sign_out_reasons_are_shown_translated()
    {
        foreach (var code in new[] { SignOutReasons.Busy, SignOutReasons.ChangedDuringSignOut })
        {
            var shown = HostSignOutAdapter.From(new SignOutOutcome(false, [], code), Path.Combine(_dir, "root"));
            Assert.NotNull(shown.Reason);
            Assert.DoesNotContain(code, shown.Reason);
        }
    }

    [Fact]
    public async Task Device_revoked_removes_root_and_shows_sign_in()
    {
        CloudFilesAvailability.Require();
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
    public async Task Signing_in_again_at_a_new_address_keeps_files_that_are_not_uploaded_yet()
    {
        CloudFilesAvailability.Require();
        var moved = _account with { Origin = new Uri("https://new.example"), FolderOrigin = _account.Origin };
        var draft = Path.Combine(Root, Personal, "draft.txt");
        AccountSession? running = null;
        var session = await StartPlatformAsync(async (origin, again, _, ct) =>
        {
            Assert.Equal((moved.Origin, _account.Key), (origin, again?.Key));
            // The registration revokes the device's old token before the new one is stored: the running host sees that.
            _api.Locked(() => _server.BeforeCall = _ =>
                throw new SyncApiException(System.Net.HttpStatusCode.Unauthorized, SyncErrorCodes.DeviceRevoked, "revoked", null, null));
            await File.WriteAllTextAsync(draft, "only here", ct);
            _platform!.SyncNow();
            await Eventually(() => running!.Runtime.Status.State == SyncState.SignedOut);
            await Task.Delay(500, ct); // time to sign out locally, which must not happen
            Assert.True(File.Exists(draft));
            _api.Locked(() => _server.BeforeCall = null);
            await _vault.SetAsync(_account.Key, "new-token");
            new AccountStore(_paths.DataDirectory).Save(moved);
            return moved;
        });
        running = session;
        Reader.List(Path.Combine(Root, Personal));

        var fresh = await _platform!.AddAccountAsync(moved.Origin, session.Account, null, Ct);

        Assert.Same(fresh, Assert.Single(_platform.Sessions));
        Assert.Equal(Root, fresh.RootPath);
        await Eventually(() => fresh.Runtime.Status.State == SyncState.Idle && fresh.UnsyncedLocalPaths().Count == 0);
        Assert.Equal("only here", await File.ReadAllTextAsync(draft, Ct));
        var onServer = await _api.ListChildrenAsync(SyncIds.PersonalRoot, null, Ct);
        Assert.Equal("only here", _server.ContentText(Assert.Single(onServer.Items, i => i.Name == "draft.txt").Id));
        Assert.False(Directory.Exists(Backup));
        Assert.Equal("new-token", await _vault.GetAsync(_account.Key));
        Assert.Empty(Notices());
    }

    [Fact]
    public async Task Host_problems_show_next_to_runtime_problems()
    {
        CloudFilesAvailability.Require();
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

    [Fact]
    public void Successful_upload_clears_the_failed_upload_problem_of_its_file()
    {
        var view = new AccountRuntimeView(Root, TimeProvider.System);
        view.AddLocalProblem(new LocalProblem($"{Personal}/a.txt", LocalProblemCodes.UploadForbidden));
        view.AddLocalProblem(new LocalProblem($"{Personal}/a.txt", LocalProblemCodes.CreateFailed));
        view.AddLocalProblem(new LocalProblem($"{Personal}/b.txt", LocalProblemCodes.UploadFailed));
        var raised = 0;
        view.StatusChanged += _ => raised++;

        view.UploadSucceeded(Path.Combine(Root, Personal, "A.TXT")); // Windows paths ignore case

        Assert.Equal(
            [(Path.Combine(Root, Personal, "b.txt"), LocalProblemCodes.UploadFailed), (Path.Combine(Root, Personal, "a.txt"), LocalProblemCodes.CreateFailed)],
            view.Status.Problems.Select(p => (p.Path, p.Code)));
        Assert.Equal(1, raised);
        view.UploadSucceeded(Path.Combine(Root, Personal, "c.txt"));
        Assert.Equal(1, raised); // nothing to clear: no status change
    }

    // ------------------------------------------------------------ start, quit, broken state (fake host starter)

    [Fact]
    public async Task Missing_token_asks_to_sign_in_and_starts_no_host()
    {
        RequireWindows();
        StoredAccount("anna");
        var starts = 0;
        var platform = NewPlatform((_, _) =>
        {
            Interlocked.Increment(ref starts);
            throw new InvalidOperationException("must not start");
        });

        platform.StartStoredAccounts();

        var session = Assert.Single(platform.Sessions);
        await Eventually(() => session.Runtime.Status.State == SyncState.AuthRequired);
        Assert.Equal(0, starts);
        session.Runtime.Unpin("anything"); // nothing runs: a no-op, not a throw
        Assert.Empty(session.Runtime.GetSpaceViews());
    }

    [Fact]
    public async Task Failing_start_shows_start_failed_and_does_not_block_other_accounts()
    {
        RequireWindows();
        var hanging = StoredAccount("anna");
        var failing = StoredAccount("bob");
        await _vault.SetAsync(hanging.Key, "t1");
        await _vault.SetAsync(failing.Key, "t2");
        var platform = NewPlatform(async (account, ct) =>
        {
            if (account.Key == hanging.Key) await Task.Delay(Timeout.Infinite, ct); // e.g. a server that never answers
            throw new IOException("disk full");
        });

        platform.StartStoredAccounts();

        var sessions = platform.Sessions;
        Assert.Equal([hanging.Key, failing.Key], sessions.Select(s => s.Account.Key));
        await Eventually(() => sessions[1].Runtime.Status.State == SyncState.Error);
        var problem = Assert.Single(sessions[1].Runtime.Status.Problems);
        Assert.Equal("start_failed", problem.Code);
        // A translated text; the (English) exception message only goes to the log.
        Assert.DoesNotContain("disk full", problem.Message);
        Assert.True(_log.Contains("disk full"));
        Assert.Equal(SyncState.Starting, sessions[0].Runtime.Status.State);
    }

    [Fact]
    public async Task Accepted_certificate_is_stored_and_starts_the_account_again_with_it()
    {
        RequireWindows();
        var account = StoredAccount("anna");
        await _vault.SetAsync(account.Key, "t1");
        var started = new System.Collections.Concurrent.ConcurrentQueue<Account>();
        var platform = NewPlatform((a, _) =>
        {
            started.Enqueue(a);
            throw new IOException("no host in this test");
        });
        platform.StartStoredAccounts();
        var session = Assert.Single(platform.Sessions);
        await Eventually(() => session.Runtime.Status.State == SyncState.Error);
        var sha = new string('A', 64);

        var replaced = await platform.AcceptCertificateAsync(session, sha);

        Assert.Same(replaced, Assert.Single(platform.Sessions));
        await Eventually(() => started.Count == 2);
        Assert.Equal([null, sha], started.Select(a => a.CertificateSha256));
        Assert.Equal(account with { CertificateSha256 = sha }, Assert.Single(new AccountStore(_paths.DataDirectory).Load()));
        Assert.Equal("t1", await _vault.GetAsync(account.Key));
        // The replaced session can accept nothing any more.
        await Assert.ThrowsAsync<InvalidOperationException>(() => platform.AcceptCertificateAsync(session, sha));
    }

    [Fact]
    public void Sync_folder_keeps_its_name_when_the_server_address_changes()
    {
        var http = _account with { Origin = new Uri("http://192.168.1.5:8080/") };
        var https = http with { Origin = new Uri("https://nas.local/"), FolderOrigin = http.Origin };
        Assert.Equal(_paths.SyncRootPath(http), _paths.SyncRootPath(https));
        Assert.NotEqual(_paths.SyncRootPath(http), _paths.SyncRootPath(https with { FolderOrigin = null }));
    }

    [Fact]
    public async Task Quit_cancels_a_host_that_is_still_starting()
    {
        RequireWindows();
        var account = StoredAccount("anna");
        await _vault.SetAsync(account.Key, "t1");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = NewPlatform(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });
        platform.StartStoredAccounts();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await platform.DisposeAsync();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"quit took {watch.Elapsed}");
        Assert.True(_log.Contains("cancelled: the app quits"));
    }

    [Fact]
    public async Task Corrupt_account_list_is_moved_aside_and_sign_ins_work_again()
    {
        RequireWindows();
        Directory.CreateDirectory(_paths.DataDirectory);
        var file = Path.Combine(_paths.DataDirectory, WindowsPlatformServices.AccountsFile);
        await File.WriteAllTextAsync(file, "{ not json", Ct);
        var platform = NewPlatform((_, _) => throw new InvalidOperationException("no accounts to start"));

        platform.StartStoredAccounts();

        Assert.Empty(platform.Sessions);
        Assert.False(File.Exists(file));
        var aside = Assert.Single(Directory.GetFiles(_paths.DataDirectory, "accounts.json.corrupt-*"));
        Assert.Equal("{ not json", await File.ReadAllTextAsync(aside, Ct));
        Assert.Contains(aside, Assert.Single(Notices()).Message);
        // A new sign-in can store its account again.
        var store = new AccountStore(_paths.DataDirectory);
        store.Save(_account);
        Assert.Single(store.Load());
    }

    [Fact]
    public void Ui_queue_holds_work_until_the_ui_exists()
    {
        var ran = new List<string>();
        var queue = new UiQueue(action => action());
        queue.Run(() => ran.Add("activate"));
        queue.Run(() => ran.Add("notice"));
        Assert.Empty(ran);

        queue.Open();
        queue.Run(() => ran.Add("later"));

        Assert.Equal(["activate", "notice", "later"], ran);
    }

    // ------------------------------------------------------------ helpers

    private async Task<AccountSession> StartPlatformAsync(SignIn? signIn = null)
    {
        await _vault.SetAsync(_account.Key, "device-token");
        new AccountStore(_paths.DataDirectory).Save(_account);
        NewPlatform(StartHost, signIn);
        _platform!.StartStoredAccounts();
        var session = Assert.Single(_platform.Sessions);
        Assert.Equal(Root, session.RootPath);
        await Eventually(() => session.Runtime.Status.State == SyncState.Idle && ((AccountRuntimeView)session.Runtime).Host is not null);
        return session;
    }

    private Task<WindowsAccountHost> StartHost(Account account, CancellationToken ct) =>
        WindowsAccountHost.StartAsync(account, _vault, _paths, (db, host, _) =>
        {
            var runtime = new SyncAccountRuntime(account, _api, new FakeEventSource(), db, host, TimeProvider.System,
                new CultureInfo("de-DE"), account.DeviceName, WindowsAccountHost.FallbackDevice);
            return (runtime, _api);
        }, _log, ct);

    private WindowsPlatformServices NewPlatform(HostStarter starter, SignIn? signIn = null)
    {
        _platform = new WindowsPlatformServices(_paths, _vault, _log, new RunKeyAutostart("Synclet-Test-unused"), starter,
            signIn ?? ((_, _, _, _) => throw new NotSupportedException("no browser in tests")),
            _ => Task.CompletedTask,
            (_, _) => Backup);
        _platform.Notice += (title, message) =>
        {
            lock (_notices) _notices.Add((title, message));
        };
        return _platform;
    }

    private Account StoredAccount(string slug)
    {
        var account = new Account("srv1:" + Guid.NewGuid().ToString("N"), "", new Uri("https://sync.example"), slug, slug,
            slug, "Test PC", DateTimeOffset.UtcNow);
        account = account with { Key16 = AccountStore.Key16(account.Key) };
        new AccountStore(_paths.DataDirectory).Save(account);
        return account;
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
