using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Synclet.Desktop.UI.Services;
using Synclet.Desktop.UI.ViewModels;
using Synclet.Desktop.UI.Views;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Hosting;

namespace Synclet.Desktop.UI.Tests;

/// <summary>The views load and lay out (headless platform, no rendering backend).</summary>
// One collection for all classes: Strings.Culture is process-wide, and starting the headless app sets it.
[Collection("Strings")]
public class HeadlessTests
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true });

    [Fact]
    public async Task Main_window_and_add_account_view_render()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTests));
        await session.Dispatch(() =>
        {
            var runtime = new FakeRuntime
            {
                Status = FakeRuntime.Snapshot(SyncState.Idle,
                    transfers: [new TransferInfo("i", "a.txt", TransferDirection.Download, 10, null)],
                    problems: [new SyncProblem(DateTimeOffset.UnixEpoch, "/a/b.txt", "conflict", "changed")]),
            }.AddSpace(SyncIds.PersonalSpace, SyncIds.PersonalSpace, "Meine Dateien", "root").Add("root", "f1", "Projekte");
            var platform = new FakePlatform();
            platform.SessionList.Add(FakePlatform.Session(new Uri("https://files.example.com/"), runtime: runtime,
                unsynced: ["/a/c.txt"]));
            var main = new MainViewModel(platform, AvaloniaUiDispatcher.Instance, "1.0");
            var window = new MainWindow { DataContext = main };
            window.Show();

            var account = Single<AccountView>(window);
            Assert.NotNull(account);
            // Signing in again is always offered (the server's address may have changed), as the main action only when needed.
            var again = account.GetVisualDescendants().OfType<Button>().Single(b => b.Command == main.Accounts[0].SignInAgainCommand);
            Assert.True(again.IsEffectivelyVisible && again.IsEffectivelyEnabled);
            Assert.DoesNotContain("accent", again.Classes);
            window.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 1;
            Single<OfflineView>(window);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Meine Dateien");

            main.Accounts[0].SignOutCommand.Execute(null);
            var until = DateTime.UtcNow.AddSeconds(10);
            while (main.Accounts[0].SignOutPrompt is null && DateTime.UtcNow < until)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
            Single<SignOutView>(window);
            Assert.True(main.IsModalOpen);
            Assert.False(Single<AccountView>(window).GetVisualDescendants().OfType<TabControl>().Single().IsEffectivelyEnabled);

            main.AddAccount();
            Single<AddAccountView>(window);

            // The certificate question: everything behind it is disabled and Cancel is the default.
            platform.Certificate = new ServerCertificate("files.example.com", new string('A', 64), DateTimeOffset.UnixEpoch, CertificateIssues.SelfSigned);
            var add = (AddAccountViewModel)main.Page!;
            add.ServerUrl = "files.example.com";
            add.SignInCommand.Execute(null);
            var question = Single<CertificateView>(window);
            Assert.True(main.IsModalOpen);
            Assert.False(Single<AddAccountView>(window).FindControl<TextBox>("ServerBox")!.IsEffectivelyEnabled);
            var cancel = question.FindControl<Button>("CancelButton")!;
            var accept = question.FindControl<Button>("AcceptButton")!;
            Assert.True(cancel is { IsDefault: true, IsCancel: true, IsFocused: true });
            Assert.False(accept.IsDefault);
            Assert.StartsWith("AA:AA:", question.FindControl<SelectableTextBlock>("FingerprintText")!.Text);
            cancel.Command!.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(main.IsModalOpen);
            Assert.Empty(platform.AddCalls);

            main.ShowSettings();
            Single<SettingsView>(window);

            foreach (var kind in Enum.GetValues<TrayIconKind>())
            {
                using var stream = AssetLoader.Open(TrayViewModel.IconUri(kind));
                Assert.NotNull(new WindowIcon(stream));
            }
            window.Close();
        }, CancellationToken.None);
    }

    private static T Single<T>(Window window) where T : Control
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<T>().Single();
    }
}
