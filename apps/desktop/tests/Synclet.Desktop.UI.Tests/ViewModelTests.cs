using System.Net;
using Synclet.Desktop.UI.Localization;
using Synclet.Desktop.UI.Services;
using Synclet.Desktop.UI.ViewModels;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Auth;
using Synclet.Sync.Core.Hosting;

namespace Synclet.Desktop.UI.Tests;

public class ViewModelTests
{
    private static readonly Uri Origin = new("https://files.example.com/");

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

        // Invalid address: no sign-in.
        vm.ServerUrl = "http://files.example.com";
        await vm.SignInAsync();
        Assert.Equal(Strings.Get("AddAccount_InvalidUrl"), vm.ErrorText);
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

        account.SignOutCommand.Execute(null);

        Assert.Empty(platform.SignOuts);
        var prompt = Assert.IsType<SignOutViewModel>(account.SignOutPrompt);
        Assert.True(prompt.HasUnsynced);
        Assert.Equal(2, prompt.ListedPaths.Count);
        Assert.True(prompt.CreateBackup);

        // Cancel: nothing happens.
        prompt.CancelCommand.Execute(null);
        Assert.Null(account.SignOutPrompt);
        Assert.Empty(platform.SignOuts);

        // Confirm with backup: the rescue folder is passed.
        account.SignOutCommand.Execute(null);
        prompt = account.SignOutPrompt!;
        prompt.BackupFolder = "/backup/here";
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

        main.Accounts[0].SignOutCommand.Execute(null);
        var prompt = main.Accounts[0].SignOutPrompt!;
        prompt.CreateBackup = false;
        await prompt.ConfirmCommand.ExecuteAsync(null);

        main.Accounts[0].SignOutCommand.Execute(null);
        prompt = main.Accounts[0].SignOutPrompt!;
        Assert.False(prompt.HasUnsynced);
        Assert.False(prompt.CreateBackup);
        await prompt.ConfirmCommand.ExecuteAsync(null);

        Assert.Equal([("a", (string?)null), ("b", null)],
            platform.SignOuts.Select(s => (s.Session.Account.Key, s.Rescue)).ToList());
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
