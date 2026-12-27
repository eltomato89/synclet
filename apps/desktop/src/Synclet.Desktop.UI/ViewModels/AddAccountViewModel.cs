using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Synclet.Desktop.UI.Localization;
using Synclet.Desktop.UI.Services;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Auth;
using ServerAddress = Synclet.Sync.Core.Api.ServerUrl;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>
/// "Konto hinzufügen": the server address (<see cref="ServerAddress.Normalize"/>), then the sign-in in the browser.
/// A certificate the system does not trust is shown first (<see cref="CertificatePrompt"/>); without the user's consent
/// nothing else is sent to the server. Errors (invalid address, cancelled, network, refused) are shown in <see cref="ErrorText"/>.
/// </summary>
public sealed partial class AddAccountViewModel : ObservableObject
{
    private readonly IPlatformServices _platform;
    private readonly Account? _account;
    private CancellationTokenSource? _cts;

    /// <param name="account">The account to sign in again; null adds one.</param>
    public AddAccountViewModel(IPlatformServices platform, Account? account = null)
    {
        _platform = platform;
        _account = account;
        // An account from the time when http was allowed: its port is the http one, so only the host is suggested.
        _serverUrl = account is null ? ""
            : ServerAddress.IsUnencrypted(account.Origin) ? "https://" + account.Origin.Host
            : account.Origin.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>The user name to suggest at the login page (signing in again).</summary>
    public string? LoginHint => _account?.Slug;

    public bool IsSignInAgain => LoginHint is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    private string _serverUrl;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorText;

    /// <summary>What is going on while <see cref="IsBusy"/>.</summary>
    [ObservableProperty]
    private string _busyText = "";

    /// <summary>Signing in with an accepted certificate: the browser does not know it and warns on its own.</summary>
    [ObservableProperty]
    private bool _browserWillWarn;

    /// <summary>The question about an untrusted certificate, while it is open.</summary>
    [ObservableProperty]
    private CertificateViewModel? _certificatePrompt;

    /// <summary>The account was added (or signed in again).</summary>
    public event Action<AccountSession>? Completed;

    /// <summary>Opens the browser and waits for the sign-in; raises <see cref="Completed"/> or sets <see cref="ErrorText"/>.</summary>
    [RelayCommand(CanExecute = nameof(CanSignIn))]
    public async Task SignInAsync()
    {
        ErrorText = null;
        Uri origin;
        try
        {
            origin = ServerAddress.Normalize(ServerUrl);
        }
        catch (HttpsRequiredException)
        {
            ErrorText = Strings.Get("AddAccount_HttpsOnly");
            return;
        }
        catch (ArgumentException)
        {
            ErrorText = Strings.Get("AddAccount_InvalidUrl");
            return;
        }

        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsBusy = true;
        try
        {
            BusyText = Strings.Get("AddAccount_Checking");
            string? accepted = null;
            if (await _platform.CheckCertificateAsync(origin, cts.Token) is { } certificate)
            {
                var known = _account is not null && ServerAddress.SameOrigin(_account.Origin, origin) ? _account.CertificateSha256 : null;
                if (!ServerCertificate.SameFingerprint(known, certificate.Sha256) && !await AskAsync(origin, certificate, known))
                {
                    ErrorText = Strings.Get("AddAccount_CertificateRejected");
                    return;
                }
                accepted = certificate.Sha256;
            }
            BusyText = Strings.Get("AddAccount_Waiting");
            BrowserWillWarn = accepted is not null;
            var session = await _platform.AddAccountAsync(origin, _account, accepted, cts.Token);
            Completed?.Invoke(session);
        }
        catch (Exception e)
        {
            ErrorText = Describe(e, origin, cts.IsCancellationRequested);
        }
        finally
        {
            _cts = null;
            BrowserWillWarn = false;
            IsBusy = false;
        }
    }

    private async Task<bool> AskAsync(Uri origin, ServerCertificate certificate, string? known)
    {
        var answer = new TaskCompletionSource<bool>();
        CertificatePrompt = new CertificateViewModel(origin, certificate, known, forSignIn: true, answer.SetResult);
        try
        {
            return await answer.Task;
        }
        finally
        {
            CertificatePrompt = null;
        }
    }

    private bool CanSignIn() => !IsBusy && !string.IsNullOrWhiteSpace(ServerUrl);

    /// <summary>Stops waiting for the browser.</summary>
    [RelayCommand(CanExecute = nameof(IsBusy))]
    public void Cancel() => _cts?.Cancel();

    /// <summary>
    /// The text shown for a failed sign-in. A cancellation counts as "cancelled" only when the user cancelled
    /// (<paramref name="userCancelled"/>); otherwise it is a timeout (e.g. of the HttpClient), shown as a network error.
    /// </summary>
    public static string Describe(Exception e, Uri origin, bool userCancelled) => e switch
    {
        OperationCanceledException when userCancelled => Strings.Get("AddAccount_Cancelled"),
        OperationCanceledException => Strings.Format("AddAccount_Network", origin.Authority),
        LoginException { Failure: LoginFailure.Denied } l => Strings.Format("AddAccount_Denied", l.Error ?? "access_denied"),
        LoginException => Strings.Get("AddAccount_NotVerified"),
        AccountAtOtherAddressException { Existing: var known } => Strings.Format("AddAccount_OtherAddress", known.Slug, known.Origin.Authority),
        Exception when ServerCertificateException.Find(e) is not null => Strings.Format("AddAccount_CertificateChanged", origin.Authority),
        SyncApiException { IsTransport: true } or HttpRequestException =>
            Strings.Format("AddAccount_Network", origin.Authority),
        SyncApiException { Status: HttpStatusCode.NotFound } => Strings.Format("AddAccount_NoServer", origin.Authority),
        SyncApiException { IsTransient: true } => Strings.Format("AddAccount_Network", origin.Authority),
        _ => Strings.Format("AddAccount_Failed", e.Message),
    };
}
