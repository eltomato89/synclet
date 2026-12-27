using System.Net;
using Synclet.Desktop.UI.Localization;
using Synclet.Desktop.UI.Services;
using Synclet.Desktop.UI.ViewModels;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Auth;
using Synclet.Sync.Core.Hosting;

namespace Synclet.Desktop.UI.Tests;

[Collection("Strings")]
public class ViewModelTests
{
    private static readonly Uri Origin = new("https://files.example.com/");

    [Fact]
    public void Backup_folder_is_never_shared_by_two_rescues()
    {
        var profile = Path.Combine(Path.GetTempPath(), "synclet-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        var saved = Strings.Culture;
        try
        {
            Strings.Culture = new System.Globalization.CultureInfo("de-DE");
            var now = new DateTime(2026, 11, 30, 14, 5, 59);
            var reserved = new HashSet<string>();
            string Pick(string account)
            {
                var folder = SignOutViewModel.DefaultBackupFolder(now, account, reserved.Contains, profile);
                reserved.Add(folder);
                return folder;
            }

            var first = Pick("anna@files.example.com");
            var second = Pick("bob@files.example.com:8443");
            var third = Pick("bob@files.example.com:8443");

            Assert.Equal(Path.Combine(profile, "Synclet – Gesichert 2026-11-30 14-05"), first);
            Assert.Equal(first + " – bob@files.example.com-8443", second);
            Assert.Equal(second + " (2)", third);

            // An existing folder counts as taken even without a reservation.
            Directory.CreateDirectory(first);
            Assert.Equal(first + " – anna@files.example.com",
                SignOutViewModel.DefaultBackupFolder(now, "anna@files.example.com", profile: profile));
        }
        finally
        {
            Strings.Culture = saved;
            Directory.Delete(profile, recursive: true);
        }
    }

    [Fact]
    public async Task Add_account_normalizes_url_and_shows_errors()
    {
        var platform = new FakePlatform();
        var vm = new AddAccountViewModel(platform) { ServerUrl = "  files.example.com/some/path " };
        AccountSession? added = null;
        vm.Completed += s => added = s;

        await vm.SignInAsync();

        Assert.Equal(Origin, Assert.Single(platform.AddCalls).Origin);
        Assert.NotNull(added);
        Assert.Null(vm.ErrorText);
        Assert.False(vm.IsBusy);

        // Invalid address: no sign-in, not even a connection.
        vm.ServerUrl = "ftp://files.example.com";
        await vm.SignInAsync();
        Assert.Equal(Strings.Get("AddAccount_InvalidUrl"), vm.ErrorText);
        vm.ServerUrl = "http://192.168.1.5:8080";
        await vm.SignInAsync();
        Assert.Equal(Strings.Get("AddAccount_HttpsOnly"), vm.ErrorText);
        Assert.Single(platform.Checked);
        Assert.Single(platform.AddCalls);

        // Cancelled while waiting for the browser.
        var waiting = new TaskCompletionSource();
        platform.OnAdd = async (_, ct) =>
        {
            waiting.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        };
        vm.ServerUrl = "files.example.com";
        var running = vm.SignInAsync();
        await waiting.Task;
        Assert.True(vm.IsBusy);
        Assert.True(vm.CancelCommand.CanExecute(null));
        vm.Cancel();
        await running;
        Assert.Equal(Strings.Get("AddAccount_Cancelled"), vm.ErrorText);
        Assert.False(vm.IsBusy);

        // Network error.
        platform.OnAdd = (_, _) => throw SyncApiException.Transport(new HttpRequestException("refused"));
        await vm.SignInAsync();
        Assert.Equal(Strings.Format("AddAccount_Network", "files.example.com"), vm.ErrorText);

        // No Synclet server there.
        platform.OnAdd = (_, _) => throw new SyncApiException(HttpStatusCode.NotFound, null, "nope", null, null);
        await vm.SignInAsync();
        Assert.Equal(Strings.Format("AddAccount_NoServer", "files.example.com"), vm.ErrorText);

        // Refused in the browser.
        platform.OnAdd = (_, _) => throw new LoginException(LoginFailure.Denied, "access_denied", "denied");
        await vm.SignInAsync();
        Assert.Equal(Strings.Format("AddAccount_Denied", "access_denied"), vm.ErrorText);

        // Empty address cannot be submitted.
        vm.ServerUrl = " ";
        Assert.False(vm.SignInCommand.CanExecute(null));
    }

    [Fact]
    public void Add_account_completion_adds_and_selects_the_account()
    {
        var platform = new FakePlatform();
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.2.3");
        var add = Assert.IsType<AddAccountViewModel>(main.Page);

        add.ServerUrl = "files.example.com";
        add.SignInCommand.Execute(null);

        var account = Assert.Single(main.Accounts);
        Assert.Same(account, main.SelectedAccount);
        Assert.Same(account, main.Page);
        Assert.Equal("anna@files.example.com", account.Address);
    }

    public static TheoryData<SyncState, TrayIconKind, string> States => new()
    {
        { SyncState.Starting, TrayIconKind.Syncing, "Status_Starting" },
        { SyncState.Idle, TrayIconKind.Synced, "Status_Idle" },
        { SyncState.Syncing, TrayIconKind.Syncing, "Status_Syncing" },
        { SyncState.Offline, TrayIconKind.Offline, "Status_Offline" },
        { SyncState.AuthRequired, TrayIconKind.SignInRequired, "Status_AuthRequired" },
        { SyncState.SignedOut, TrayIconKind.SignInRequired, "Status_SignedOut" },
        { SyncState.Error, TrayIconKind.Error, "Status_Error" },
        { SyncState.CertificateRefused, TrayIconKind.Error, "Status_CertificateRefused" },
    };

    [Theory]
    [MemberData(nameof(States))]
    public void Status_maps_to_text_and_tray_icon(SyncState state, TrayIconKind icon, string key)
    {
        var runtime = new FakeRuntime { Status = FakeRuntime.Snapshot(SyncState.Starting) };
        var platform = new FakePlatform();
        platform.SessionList.Add(FakePlatform.Session(Origin, runtime: runtime));
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");
        var tray = new TrayViewModel(main, platform);
        var account = Assert.Single(main.Accounts);

        runtime.Raise(FakeRuntime.Snapshot(state));

        Assert.Equal(Strings.Get(key), account.StatusText);
        Assert.Equal(icon, account.Icon);
        Assert.Equal(icon, tray.Icon);
        Assert.Equal(Strings.Get(key), tray.StatusText);
        Assert.Equal(Strings.Format("Tray_ToolTip", Strings.Get(key)), tray.ToolTip);
        Assert.Equal(state is SyncState.AuthRequired or SyncState.SignedOut, account.NeedsSignIn);
    }

    [Fact]
    public void Status_shows_pending_uploads_transfers_and_problems()
    {
        var runtime = new FakeRuntime();
        var account = new AccountViewModel(FakePlatform.Session(Origin, runtime: runtime), new FakePlatform(),
            ImmediateDispatcher.Instance);

        runtime.Raise(FakeRuntime.Snapshot(SyncState.Idle, pending: 3));
        Assert.Equal(Strings.Format("Status_PendingUploads", 3), account.StatusText);
        Assert.Equal(TrayIconKind.Syncing, account.Icon);

        runtime.Raise(FakeRuntime.Snapshot(SyncState.Idle,
            transfers: [new TransferInfo("i1", "a.txt", TransferDirection.Upload, 512, 1024)],
            problems: [new SyncProblem(DateTimeOffset.UnixEpoch, "/x/big.iso", SyncErrorCodes.TooLarge, "too large")]));
        var transfer = Assert.Single(account.Transfers);
        Assert.Equal("a.txt", transfer.Name);
        Assert.Equal(50, transfer.Percent);
        var problem = Assert.Single(account.Problems);
        Assert.Equal("big.iso", problem.Title);
        Assert.Equal(Strings.Get("Problem_too_large"), problem.Message);
        Assert.True(account.HasProblems);
    }

    [Fact]
    public void Overall_tray_state_takes_the_most_urgent_account()
    {
        Assert.Equal(TrayIconKind.SignInRequired, StatusPresenter.Overall([]));
        Assert.Equal(TrayIconKind.Error, StatusPresenter.Overall([
            FakeRuntime.Snapshot(SyncState.Idle), FakeRuntime.Snapshot(SyncState.Error), FakeRuntime.Snapshot(SyncState.Offline)]));
        Assert.Equal(TrayIconKind.SignInRequired, StatusPresenter.Overall([
            FakeRuntime.Snapshot(SyncState.Error), FakeRuntime.Snapshot(SyncState.AuthRequired)]));
        Assert.Equal(TrayIconKind.Synced, StatusPresenter.Overall([
            FakeRuntime.Snapshot(SyncState.Idle), FakeRuntime.Snapshot(SyncState.Idle)]));
    }

    [Fact]
    public void Status_changes_go_through_the_dispatcher()
    {
        var runtime = new FakeRuntime();
        var dispatcher = new QueueDispatcher();
        var account = new AccountViewModel(FakePlatform.Session(Origin, runtime: runtime), new FakePlatform(), dispatcher);

        runtime.Raise(FakeRuntime.Snapshot(SyncState.Offline));
        Assert.Equal(TrayIconKind.Synced, account.Icon);
        dispatcher.RunAll();
        Assert.Equal(TrayIconKind.Offline, account.Icon);

        account.Dispose();
        Assert.Equal(0, runtime.StatusHandlers);
    }

    [Fact]
    public async Task Sign_out_with_unsynced_requires_confirmation()
    {
        var platform = new FakePlatform();
        var session = FakePlatform.Session(Origin, unsynced: [@"C:\Users\anna\Synclet\a.docx", @"C:\Users\anna\Synclet\b.xlsx"]);
        platform.SessionList.Add(session);
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");
        var account = Assert.Single(main.Accounts);

        await account.SignOutCommand.ExecuteAsync(null);

        Assert.Empty(platform.SignOuts);
        var prompt = Assert.IsType<SignOutViewModel>(account.SignOutPrompt);
        Assert.True(main.IsModalOpen);
        Assert.True(prompt.HasUnsynced);
        Assert.Equal(2, prompt.ListedPaths.Count);
        Assert.True(prompt.CreateBackup);

        // Cancel: nothing happens.
        prompt.CancelCommand.Execute(null);
        Assert.Null(account.SignOutPrompt);
        Assert.False(main.IsModalOpen);
        Assert.Empty(platform.SignOuts);

        // Confirm with backup: the rescue folder is passed.
        await account.SignOutCommand.ExecuteAsync(null);
        prompt = account.SignOutPrompt!;

        // A chosen backup needs a folder.
        prompt.BackupFolder = "  ";
        Assert.False(prompt.ConfirmCommand.CanExecute(null));
        prompt.CreateBackup = false;
        Assert.True(prompt.ConfirmCommand.CanExecute(null));
        Assert.True(prompt.ShowsLossWarning);
        prompt.CreateBackup = true;
        Assert.False(prompt.ConfirmCommand.CanExecute(null));
        prompt.BackupFolder = "/backup/here";
        Assert.True(prompt.ConfirmCommand.CanExecute(null));
        await prompt.ConfirmCommand.ExecuteAsync(null);

        var (signedOut, rescue) = Assert.Single(platform.SignOuts);
        Assert.Same(session, signedOut);
        Assert.Equal("/backup/here", rescue);
        Assert.Empty(main.Accounts);
        Assert.IsType<AddAccountViewModel>(main.Page);
    }

    [Fact]
    public async Task Sign_out_without_backup_or_unsynced_passes_no_rescue_folder()
    {
        var platform = new FakePlatform();
        var withUnsynced = FakePlatform.Session(Origin, key: "a", unsynced: ["/x"]);
        var clean = FakePlatform.Session(Origin, key: "b");
        platform.SessionList.AddRange([withUnsynced, clean]);
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");

        await main.Accounts[0].SignOutCommand.ExecuteAsync(null);
        var prompt = main.Accounts[0].SignOutPrompt!;
        prompt.CreateBackup = false;
        await prompt.ConfirmCommand.ExecuteAsync(null);

        await main.Accounts[0].SignOutCommand.ExecuteAsync(null);
        prompt = main.Accounts[0].SignOutPrompt!;
        Assert.False(prompt.HasUnsynced);
        Assert.False(prompt.CreateBackup);
        await prompt.ConfirmCommand.ExecuteAsync(null);

        Assert.Equal([("a", (string?)null), ("b", null)],
            platform.SignOuts.Select(s => (s.Session.Account.Key, s.Rescue)).ToList());
    }

    [Fact]
    public void Offline_tree_tolerates_spaces_with_the_same_root()
    {
        var runtime = new FakeRuntime()
            .AddSpace(SyncIds.PersonalSpace, SyncIds.PersonalSpace, "Meine Dateien", "root")
            .AddSpace("sp1", "team", "Team", "shared-root")
            .AddSpace("sp2", "team", "Team (Kopie)", "shared-root");
        var offline = new OfflineViewModel(runtime, ImmediateDispatcher.Instance);

        offline.Reload();
        Assert.Equal(["Meine Dateien", "Team"], offline.Roots.Select(r => r.Name));

        // Refreshed again (a changed list): no duplicate key, still one node per root.
        runtime.Spaces.RemoveAt(0);
        offline.RefreshSpaces();
        Assert.Equal(["Team"], offline.Roots.Select(r => r.Name));
        Assert.Null(offline.ErrorText);
    }

    [Fact]
    public async Task Offline_tree_pins_and_unpins()
    {
        var runtime = new FakeRuntime()
            .AddSpace(SyncIds.PersonalSpace, SyncIds.PersonalSpace, "Meine Dateien", "root")
            .AddSpace("sp1", "team", "Team", "sp1-root", canWrite: false)
            .Add("root", "f1", "Projekte")
            .Add("root", "file1", "notes.txt", folder: false)
            .Add("f1", "f2", "Alt");
        var offline = new OfflineViewModel(runtime, ImmediateDispatcher.Instance);
        offline.Reload();

        Assert.Equal(["Meine Dateien", "Team"], offline.Roots.Select(r => r.Name));
        Assert.Equal(Strings.Get("Space_Shared") + " · " + Strings.Get("Space_ReadOnly"), offline.Roots[1].Detail);
        var mine = offline.Roots[0];
        Assert.True(Assert.Single(mine.Children).IsPlaceholder);
        Assert.Empty(runtime.Listed);

        // Expanding loads the folders lazily (files are not shown).
        mine.IsExpanded = true;
        await mine.LoadChildrenAsync();
        Assert.Equal(["root"], runtime.Listed);
        var projects = Assert.Single(mine.Children);
        Assert.Equal("Projekte", projects.Name);
        Assert.False(projects.IsPinned);

        await projects.LoadChildrenAsync();
        var old = Assert.Single(projects.Children);

        // Check mark pins; the subfolder is pinned with it and cannot be changed on its own.
        await projects.SetPinnedAsync(true);
        Assert.Contains("f1", runtime.Pins);
        Assert.True(projects.IsPinned);
        Assert.True(old.IsPinned);
        Assert.True(old.IsInherited);
        Assert.False(old.CanToggle);
        await old.SetPinnedAsync(false);
        Assert.Contains("f1", runtime.Pins);

        // Removing the check mark unpins.
        await projects.SetPinnedAsync(false);
        Assert.Empty(runtime.Pins);
        Assert.False(projects.IsPinned);
        Assert.False(old.IsPinned);
        Assert.True(old.CanToggle);

        // A whole space can be pinned.
        await mine.SetPinnedAsync(true);
        Assert.Contains("root", runtime.Pins);
        Assert.True(projects.IsInherited);

        // A failed pin goes back and shows the error.
        runtime.PinError = new InvalidOperationException("boom");
        var team = offline.Roots[1];
        await team.SetPinnedAsync(true);
        Assert.False(team.IsPinned);
        Assert.Equal(Strings.Format("Offline_PinFailed", "boom"), offline.ErrorText);
    }

    [Fact]
    public async Task Offline_tree_shows_an_excluded_child_unchecked_and_lets_it_be_pinned_again()
    {
        var runtime = new FakeRuntime()
            .AddSpace(SyncIds.PersonalSpace, SyncIds.PersonalSpace, "Meine Dateien", "root")
            .Add("root", "f1", "Projekte")
            .Add("f1", "f2", "Alt")
            .Add("f1", "f3", "Neu");
        runtime.Pins.Add("f1");
        runtime.Excluded.Add("f2"); // "Free up space" on Alt in Explorer
        var offline = new OfflineViewModel(runtime, ImmediateDispatcher.Instance);
        offline.Reload();
        var mine = offline.Roots[0];
        await mine.LoadChildrenAsync();
        var projects = Assert.Single(mine.Children);
        await projects.LoadChildrenAsync();
        var old = projects.Children.Single(c => c.Name == "Alt");
        var fresh = projects.Children.Single(c => c.Name == "Neu");

        Assert.True(projects.IsPinned);
        Assert.False(old.IsPinned);
        Assert.False(old.IsInherited);
        Assert.True(old.CanToggle);
        Assert.True(fresh.IsInherited);
        Assert.False(fresh.CanToggle);

        await old.SetPinnedAsync(true);

        Assert.Empty(runtime.Excluded);
        Assert.Equal(["f1"], runtime.Pins);
        Assert.True(old.IsPinned);
        Assert.True(old.IsInherited);
        Assert.False(old.CanToggle);
    }

    [Fact]
    public void Settings_toggle_autostart_and_open_logs()
    {
        var platform = new FakePlatform { AutostartValue = true };
        var settings = new SettingsViewModel(platform, "1.2.3");

        Assert.True(settings.Autostart);
        Assert.Equal(Strings.Format("Settings_Version", "1.2.3"), settings.VersionText);
        settings.Autostart = false;
        Assert.False(platform.AutostartValue);

        platform.AutostartError = new UnauthorizedAccessException("denied");
        settings.Autostart = true;
        Assert.False(settings.Autostart);
        Assert.Equal(Strings.Format("Settings_AutostartFailed", "denied"), settings.ErrorText);

        settings.OpenLogsCommand.Execute(null);
        Assert.Equal(1, platform.LogsOpened);
    }

    [Fact]
    public void Tray_menu_opens_syncs_and_quits()
    {
        var platform = new FakePlatform();
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");
        var tray = new TrayViewModel(main, platform);
        int opened = 0, quit = 0;
        tray.OpenRequested += () => opened++;
        tray.QuitRequested += () => quit++;

        Assert.Equal(TrayIconKind.SignInRequired, tray.Icon);
        Assert.Equal(Strings.Get("Status_NoAccount"), tray.StatusText);
        tray.OpenCommand.Execute(null);
        tray.SyncNowCommand.Execute(null);
        tray.QuitCommand.Execute(null);

        Assert.Equal((1, 1, 1), (opened, platform.SyncNowCalls, quit));
    }

    [Fact]
    public void Sign_in_again_reuses_the_account_and_replaces_it()
    {
        var platform = new FakePlatform();
        var runtime = new FakeRuntime { Status = FakeRuntime.Snapshot(SyncState.AuthRequired) };
        platform.SessionList.Add(FakePlatform.Session(Origin, runtime: runtime));
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");
        var old = Assert.Single(main.Accounts);

        old.SignInAgainCommand.Execute(null);
        var add = Assert.IsType<AddAccountViewModel>(main.Page);
        Assert.Equal("anna", add.LoginHint);
        add.SignInCommand.Execute(null);

        Assert.Equal((Origin, (string?)"anna"), Assert.Single(platform.AddCalls));
        var fresh = Assert.Single(main.Accounts);
        Assert.NotSame(old, fresh);
        Assert.Equal(0, runtime.StatusHandlers);
    }

    [Fact]
    public async Task Sign_out_when_unsynced_files_are_unknown_needs_explicit_acceptance()
    {
        var platform = new FakePlatform();
        var session = FakePlatform.Session(Origin, unsyncedProvider: () => throw new IOException("db locked"));
        platform.SessionList.Add(session);
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");
        var account = Assert.Single(main.Accounts);

        await account.SignOutCommand.ExecuteAsync(null);

        var prompt = Assert.IsType<SignOutViewModel>(account.SignOutPrompt);
        Assert.True(prompt.IsUnknown);
        Assert.Equal(Strings.Format("SignOut_UnsyncedUnknown", "db locked"), prompt.UnknownText);
        Assert.False(prompt.ConfirmCommand.CanExecute(null));
        prompt.AcceptRisk = true;
        Assert.True(prompt.ConfirmCommand.CanExecute(null));
        await prompt.ConfirmCommand.ExecuteAsync(null);

        Assert.Equal((session, (string?)null), Assert.Single(platform.SignOuts));
    }

    [Fact]
    public async Task Account_stored_with_another_address_can_be_moved_there_by_signing_it_in_again()
    {
        var platform = new FakePlatform();
        platform.SessionList.Add(FakePlatform.Session(Origin));
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");
        var stored = Assert.Single(main.Accounts);
        platform.OnAdd = (_, _) => throw new AccountAtOtherAddressException(stored.Session.Account);

        main.AddAccount();
        var add = Assert.IsType<AddAccountViewModel>(main.Page);
        add.ServerUrl = "new.example.com";
        await add.SignInAsync();

        // The message names the account and its address; the account is unchanged.
        Assert.Equal(Strings.Format("AddAccount_OtherAddress", "anna", Origin.Authority), add.ErrorText);
        Assert.Contains(Strings.Get("Account_SignInAgain"), add.ErrorText);
        Assert.Same(stored, Assert.Single(main.Accounts));

        // The way it points to is open although the account is fine, and takes a new address.
        Assert.False(stored.NeedsSignIn);
        platform.OnAdd = null;
        stored.SignInAgainCommand.Execute(null);
        var again = Assert.IsType<AddAccountViewModel>(main.Page);
        again.ServerUrl = "new.example.com";
        await again.SignInAsync();
        Assert.Equal((new Uri("https://new.example.com/"), (string?)"anna"), platform.AddCalls[^1]);
        Assert.Single(main.Accounts);
    }

    [Fact]
    public async Task Add_account_timeout_is_a_network_error_not_a_cancel()
    {
        var platform = new FakePlatform
        {
            OnAdd = (_, _) => throw new TaskCanceledException("HttpClient.Timeout elapsed", new TimeoutException()),
        };
        var vm = new AddAccountViewModel(platform) { ServerUrl = "files.example.com" };

        await vm.SignInAsync();

        Assert.Equal(Strings.Format("AddAccount_Network", "files.example.com"), vm.ErrorText);
    }

    [Fact]
    public async Task Offline_tree_follows_space_changes_in_place()
    {
        var runtime = new FakeRuntime()
            .AddSpace(SyncIds.PersonalSpace, SyncIds.PersonalSpace, "Meine Dateien", "root")
            .AddSpace("sp1", "team", "Team", "sp1-root")
            .Add("root", "f1", "Projekte");
        var platform = new FakePlatform();
        platform.SessionList.Add(FakePlatform.Session(Origin, runtime: runtime));
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");
        var account = Assert.Single(main.Accounts);
        var offline = account.Offline;
        var mine = offline.Roots[0];
        mine.IsExpanded = true;
        await mine.LoadChildrenAsync();
        var projects = Assert.Single(mine.Children);

        // Unchanged spaces: nothing is rebuilt on selection or status updates.
        main.ShowSettings();
        main.SelectedAccount = account;
        runtime.Raise(FakeRuntime.Snapshot(SyncState.Syncing));
        Assert.Same(mine, offline.Roots[0]);

        // A renamed space, a new one and a removed one: updated in place after the next round.
        runtime.Spaces.RemoveAt(1);
        runtime.Spaces[0] = runtime.Spaces[0] with { DisplayName = "Meine Dateien (Anna)" };
        runtime.AddSpace("sp2", "team", "Neu", "sp2-root");
        runtime.Raise(FakeRuntime.Snapshot(SyncState.Idle) with { LastSync = DateTimeOffset.UnixEpoch });

        Assert.Equal(["Meine Dateien (Anna)", "Neu"], offline.Roots.Select(r => r.Name));
        Assert.Same(mine, offline.Roots[0]);
        Assert.True(mine.IsExpanded);
        Assert.Same(projects, Assert.Single(mine.Children));

        // Progress-only updates do not read the spaces.
        var reads = runtime.SpaceReads;
        runtime.Raise(FakeRuntime.Snapshot(SyncState.Idle, transfers: [new TransferInfo("i", "a", TransferDirection.Download, 1, 2)])
            with { LastSync = DateTimeOffset.UnixEpoch });
        Assert.Equal(reads, runtime.SpaceReads);

        // Selecting the offline tab checks again.
        account.SelectedTab = 1;
        Assert.Equal(reads + 1, runtime.SpaceReads);
    }

    [Fact]
    public void Account_without_spaces_is_not_reloaded_on_every_selection()
    {
        var runtime = new FakeRuntime();
        var platform = new FakePlatform();
        platform.SessionList.Add(FakePlatform.Session(Origin, runtime: runtime));
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");
        var account = Assert.Single(main.Accounts);
        Assert.True(account.Offline.IsLoaded);
        Assert.Empty(account.Offline.Roots);

        main.ShowSettings();
        main.SelectedAccount = account;

        // Read again (cheap), but nothing changed so nothing is rebuilt.
        Assert.Empty(account.Offline.Roots);
        Assert.Null(account.Offline.ErrorText);
    }

    [Fact]
    public void Tray_tooltip_truncation_keeps_surrogate_pairs()
    {
        var text = new string('a', 126) + "\U0001F600" + "b";
        var cut = TrayViewModel.Truncate(text, 127);
        Assert.Equal(126, cut.Length);
        Assert.Equal("abc", TrayViewModel.Truncate("abc", 127));
    }

    private sealed class QueueDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _queue = new();

        public void Post(Action action) => _queue.Enqueue(action);

        public void RunAll()
        {
            while (_queue.TryDequeue(out var a)) a();
        }
    }
}
