using Synclet.Desktop.UI.Localization;
using Synclet.Desktop.UI.Services;
using Synclet.Desktop.UI.ViewModels;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Hosting;

namespace Synclet.Desktop.UI.Tests;

/// <summary>The certificate question at the sign-in and for a running account, and accounts on plain http.</summary>
[Collection("Strings")]
public class CertificateViewModelTests
{
    private static readonly Uri Origin = new("https://nas.local:8443/");
    private static readonly string Old = new('A', 64);
    private static readonly string New = new('B', 64);

    private static ServerCertificate Certificate(string sha256, CertificateIssues issues = CertificateIssues.SelfSigned) =>
        new("nas.local", sha256, new DateTimeOffset(2027, 5, 1, 12, 0, 0, TimeSpan.Zero), issues);

    private static SyncStatus Refused() => FakeRuntime.Snapshot(SyncState.CertificateRefused,
        problems: [new SyncProblem(DateTimeOffset.UnixEpoch, null, SyncProblem.CertificateRefused, "changed")]);

    [Fact]
    public async Task Trusted_certificate_asks_nothing_and_is_not_pinned()
    {
        var platform = new FakePlatform();
        var vm = new AddAccountViewModel(platform) { ServerUrl = "nas.local:8443" };

        await vm.SignInAsync();

        Assert.Null(vm.CertificatePrompt);
        Assert.Equal([Origin], platform.Checked);
        Assert.Null(Assert.Single(platform.SignInCertificates));
    }

    [Fact]
    public async Task Sign_in_waits_for_the_answer_about_an_untrusted_certificate()
    {
        var platform = new FakePlatform { Certificate = Certificate(New, CertificateIssues.SelfSigned | CertificateIssues.Expired) };
        var vm = new AddAccountViewModel(platform) { ServerUrl = "nas.local:8443" };

        var running = vm.SignInAsync();
        var prompt = vm.CertificatePrompt!;
        Assert.Equal("nas.local:8443", prompt.Host);
        Assert.Equal(Strings.Get("Certificate_SelfSigned") + " " + Strings.Get("Certificate_Expired"), prompt.Reason);
        Assert.Equal(ServerCertificate.Format(New), prompt.Fingerprint);
        Assert.Null(prompt.KnownFingerprint);
        Assert.Equal(Strings.Get("Certificate_Title"), prompt.Title);
        Assert.Empty(platform.AddCalls);

        prompt.CancelCommand.Execute(null);
        await running;
        Assert.Null(vm.CertificatePrompt);
        Assert.False(vm.IsBusy);
        Assert.Equal(Strings.Get("AddAccount_CertificateRejected"), vm.ErrorText);
        prompt.AcceptCommand.Execute(null); // answered already
        Assert.Empty(platform.AddCalls);

        // Accepted: exactly the shown certificate goes on; the browser's own warning is announced meanwhile.
        var warned = false;
        platform.OnAdd = (origin, _) =>
        {
            warned = vm.BrowserWillWarn;
            return Task.FromResult(FakePlatform.Session(origin));
        };
        running = vm.SignInAsync();
        vm.CertificatePrompt!.AcceptCommand.Execute(null);
        await running;
        Assert.Equal([New], platform.SignInCertificates);
        Assert.True(warned);
        Assert.Null(vm.ErrorText);
    }

    [Fact]
    public async Task Signing_in_again_asks_only_for_another_certificate_than_the_accepted_one()
    {
        var platform = new FakePlatform { Certificate = Certificate(Old) };
        var account = FakePlatform.Session(Origin, certificate: Old).Account;
        var vm = new AddAccountViewModel(platform, account);
        await vm.SignInAsync();
        Assert.Equal([Old], platform.SignInCertificates);

        platform.Certificate = Certificate(New);
        var running = vm.SignInAsync();
        Assert.Equal(Strings.Get("Certificate_TitleChanged"), vm.CertificatePrompt!.Title);
        Assert.Equal(ServerCertificate.Format(Old), vm.CertificatePrompt.KnownFingerprint);
        vm.CertificatePrompt.CancelCommand.Execute(null);
        await running;

        // Accepted for this origin only: the same certificate at another port is a new question.
        platform.Certificate = Certificate(Old);
        vm.ServerUrl = "https://nas.local:9443";
        running = vm.SignInAsync();
        Assert.Null(vm.CertificatePrompt!.KnownFingerprint);
        vm.CertificatePrompt.CancelCommand.Execute(null);
        await running;
        Assert.Single(platform.SignInCertificates);
    }

    [Fact]
    public async Task Certificate_change_during_the_sign_in_is_explained()
    {
        var platform = new FakePlatform
        {
            OnAdd = (_, _) => throw SyncApiException.Transport(new HttpRequestException("tls", new ServerCertificateException(Certificate(New)))),
        };
        var vm = new AddAccountViewModel(platform) { ServerUrl = "nas.local:8443" };

        await vm.SignInAsync();

        Assert.Equal(Strings.Format("AddAccount_CertificateChanged", "nas.local:8443"), vm.ErrorText);
    }

    [Fact]
    public void Changed_certificate_leads_to_the_question_with_both_fingerprints()
    {
        var runtime = new FakeRuntime();
        var platform = new FakePlatform { Certificate = Certificate(New) };
        platform.SessionList.Add(FakePlatform.Session(Origin, runtime: runtime, certificate: Old));
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");
        var account = Assert.Single(main.Accounts);
        Assert.False(account.NeedsCertificateCheck);

        runtime.Raise(Refused());
        Assert.True(account.NeedsCertificateCheck);
        Assert.False(account.NeedsSignIn);
        Assert.Empty(platform.Checked); // nothing happens without the user

        account.CheckCertificateCommand.Execute(null);
        Assert.Equal((ServerCertificate.Format(New), ServerCertificate.Format(Old)),
            (account.CertificatePrompt!.Fingerprint, account.CertificatePrompt.KnownFingerprint));
        Assert.True(main.IsModalOpen);
        account.CertificatePrompt.CancelCommand.Execute(null);
        Assert.False(main.IsModalOpen);
        Assert.Empty(platform.Accepted);

        account.CheckCertificateCommand.Execute(null);
        account.CertificatePrompt!.AcceptCommand.Execute(null);
        Assert.Equal(New, Assert.Single(platform.Accepted).Sha256);
        var fresh = Assert.Single(main.Accounts);
        Assert.NotSame(account, fresh);
        Assert.Same(fresh, main.Page);
        Assert.Equal(New, fresh.Session.Account.CertificateSha256);
        Assert.Equal(0, runtime.StatusHandlers);
    }

    [Fact]
    public void Acceptable_certificate_just_syncs_and_an_unreachable_server_is_told()
    {
        var runtime = new FakeRuntime { Status = Refused() };
        var platform = new FakePlatform();
        using var account = new AccountViewModel(FakePlatform.Session(Origin, runtime: runtime, certificate: Old), platform, ImmediateDispatcher.Instance);

        account.CheckCertificateCommand.Execute(null); // trusted by the system now
        platform.Certificate = Certificate(Old); // the accepted one is back
        account.CheckCertificateCommand.Execute(null);
        Assert.Null(account.CertificatePrompt);
        Assert.Equal(2, platform.SyncNowCalls);

        platform.CheckError = SyncApiException.Transport(new HttpRequestException("refused"));
        account.CheckCertificateCommand.Execute(null);
        Assert.Equal(Strings.Format("AddAccount_Network", "nas.local:8443"), account.ErrorText);
    }

    [Theory]
    [InlineData("http://192.168.1.5:8080/", true, "https://192.168.1.5")]
    [InlineData("http://localhost:8080/", false, "http://localhost:8080")]
    [InlineData("https://nas.local:8443/", false, "https://nas.local:8443")]
    public void Account_on_plain_http_goes_on_with_a_note_and_offers_https(string origin, bool unencrypted, string suggested)
    {
        var platform = new FakePlatform();
        platform.SessionList.Add(FakePlatform.Session(new Uri(origin)));
        var main = new MainViewModel(platform, ImmediateDispatcher.Instance, "1.0");
        var account = Assert.Single(main.Accounts);

        Assert.Equal((unencrypted, unencrypted), (account.IsUnencrypted, account.OffersSignIn));
        Assert.Equal(SyncState.Idle, account.Status.State);

        account.SignInAgainCommand.Execute(null);
        Assert.Equal(suggested, Assert.IsType<AddAccountViewModel>(main.Page).ServerUrl);
        Assert.Single(main.Accounts);
    }
}
