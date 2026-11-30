using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Synclet.Desktop.UI.Localization;
using Synclet.Desktop.UI.Services;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Auth;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>
/// "Konto hinzufügen": the server address (<see cref="Synclet.Sync.Core.Api.ServerUrl.Normalize"/>), then the sign-in in the browser.
/// Errors (invalid address, cancelled, network, refused) are shown in <see cref="ErrorText"/>.
/// </summary>
public sealed partial class AddAccountViewModel : ObservableObject
{
    private readonly IPlatformServices _platform;
    private CancellationTokenSource? _cts;

    public AddAccountViewModel(IPlatformServices platform, string? serverUrl = null, string? loginHint = null)
    {
        _platform = platform;
        _serverUrl = serverUrl ?? "";
        LoginHint = loginHint;
    }

    /// <summary>The user name to suggest at the login page (signing in again).</summary>
    public string? LoginHint { get; }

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
            origin = Synclet.Sync.Core.Api.ServerUrl.Normalize(ServerUrl);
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
            var session = await _platform.AddAccountAsync(origin, LoginHint, cts.Token);
            Completed?.Invoke(session);
        }
        catch (Exception e)
        {
            ErrorText = Describe(e, origin, cts.IsCancellationRequested);
        }
        finally
        {
            _cts = null;
            IsBusy = false;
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
        SyncApiException { IsTransport: true } or HttpRequestException =>
            Strings.Format("AddAccount_Network", origin.Authority),
        SyncApiException { Status: HttpStatusCode.NotFound } => Strings.Format("AddAccount_NoServer", origin.Authority),
        SyncApiException { IsTransient: true } => Strings.Format("AddAccount_Network", origin.Authority),
        _ => Strings.Format("AddAccount_Failed", e.Message),
    };
}
