using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Synclet.Desktop.UI.Localization;
using Synclet.Desktop.UI.Services;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Hosting;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>One account: status, transfers, problems, "Ordner öffnen", "Abmelden" and the offline folders.</summary>
public sealed partial class AccountViewModel : ObservableObject, IDisposable
{
    private readonly IPlatformServices _platform;
    private readonly IUiDispatcher _dispatcher;
    private bool _disposed;

    public AccountViewModel(AccountSession session, IPlatformServices platform, IUiDispatcher dispatcher)
    {
        Session = session;
        _platform = platform;
        _dispatcher = dispatcher;
        Offline = new OfflineViewModel(session.Runtime, dispatcher);
        _status = session.Runtime.Status;
        Apply(_status);
        session.Runtime.StatusChanged += OnRuntimeStatus;
    }

    public AccountSession Session { get; }

    public string Key => Session.Account.Key;

    public string DisplayName => string.IsNullOrWhiteSpace(Session.Account.DisplayName)
        ? Session.Account.Slug
        : Session.Account.DisplayName;

    /// <summary>"anna@files.example.com".</summary>
    public string Address => Session.Account.Slug + "@" + Session.Account.Origin.Authority;

    public string RootPath => Session.RootPath;

    public OfflineViewModel Offline { get; }

    public ObservableCollection<TransferViewModel> Transfers { get; } = [];

    public ObservableCollection<ProblemViewModel> Problems { get; } = [];

    [ObservableProperty]
    private SyncStatus _status;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _lastSyncText = "";

    [ObservableProperty]
    private TrayIconKind _icon;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignOutCommand))]
    private bool _isSigningOut;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Prompt))]
    private SignOutViewModel? _signOutPrompt;

    /// <summary>The question about the server's certificate, while it is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Prompt))]
    private CertificateViewModel? _certificatePrompt;

    /// <summary>The open question, shown over the account.</summary>
    public object? Prompt => (object?)SignOutPrompt ?? CertificatePrompt;

    [ObservableProperty]
    private string? _errorText;

    public bool NeedsSignIn => Status.State is SyncState.AuthRequired or SyncState.SignedOut;

    /// <summary>Signed in with plain http by an earlier version: it goes on, with a permanent note.</summary>
    public bool IsUnencrypted => ServerUrl.IsUnencrypted(Session.Account.Origin);

    /// <summary>Signing in again is what to do next. It is always possible, e.g. when the server's address changed.</summary>
    public bool OffersSignIn => NeedsSignIn || IsUnencrypted;

    /// <summary>The server's certificate was refused and no round succeeded since.</summary>
    public bool NeedsCertificateCheck => Status.Problems.Any(p => p.Code == SyncProblem.CertificateRefused);

    public bool HasTransfers => Transfers.Count > 0;

    public bool HasProblems => Problems.Count > 0;

    /// <summary>"Erneut anmelden" was chosen; the main view opens the sign-in for this account.</summary>
    public event Action<AccountViewModel>? SignInAgainRequested;

    /// <summary>The account runs in a new session (its certificate was accepted).</summary>
    public event Action<AccountSession>? Replaced;

    /// <summary>The account was signed out and is gone.</summary>
    public event Action<AccountViewModel>? SignedOut;

    private void OnRuntimeStatus(SyncStatus status) => _dispatcher.Post(() =>
    {
        if (!_disposed) Apply(status);
    });

    private void Apply(SyncStatus status)
    {
        var refreshSpaces = status.State != Status.State || status.LastSync != Status.LastSync;
        Status = status;
        StatusText = StatusPresenter.Text(status);
        LastSyncText = StatusPresenter.LastSync(status.LastSync);
        Icon = StatusPresenter.Icon(status);
        Transfers.Clear();
        foreach (var t in status.Transfers) Transfers.Add(new TransferViewModel(t));
        Problems.Clear();
        foreach (var p in status.Problems) Problems.Add(new ProblemViewModel(p));
        OnPropertyChanged(nameof(NeedsSignIn));
        OnPropertyChanged(nameof(OffersSignIn));
        OnPropertyChanged(nameof(NeedsCertificateCheck));
        OnPropertyChanged(nameof(HasTransfers));
        OnPropertyChanged(nameof(HasProblems));
        // Spaces only change in a sync round; reading them on every progress update is not needed.
        if (refreshSpaces && Offline.IsLoaded) Offline.RefreshSpaces();
    }

    /// <summary>The selected tab (0 = status, 1 = "Offline verfügbar"); selecting the offline tab refreshes its spaces.</summary>
    [ObservableProperty]
    private int _selectedTab;

    partial void OnSelectedTabChanged(int value)
    {
        if (value == 1) Offline.RefreshSpaces();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            ErrorText = null;
            _platform.OpenFolder(Session.RootPath);
        }
        catch (Exception e)
        {
            ErrorText = Strings.Format("Error_OpenFolder", e.Message);
        }
    }

    [RelayCommand]
    private void SignInAgain() => SignInAgainRequested?.Invoke(this);

    /// <summary>
    /// "Zertifikat prüfen…": asks the server for its certificate again and shows it with the one accepted before. When it
    /// is trusted or the accepted one by now, syncing just goes on.
    /// </summary>
    [RelayCommand]
    private async Task CheckCertificateAsync()
    {
        ErrorText = null;
        var origin = Session.Account.Origin;
        var known = Session.Account.CertificateSha256;
        try
        {
            var certificate = await _platform.CheckCertificateAsync(origin, CancellationToken.None);
            if (certificate is null || ServerCertificate.SameFingerprint(known, certificate.Sha256))
            {
                _platform.SyncNow();
                return;
            }
            if (Prompt is not null) return;
            CertificatePrompt = new CertificateViewModel(origin, certificate, known, forSignIn: false,
                accepted => _ = AnswerCertificateAsync(certificate, accepted));
        }
        catch (Exception e)
        {
            ErrorText = AddAccountViewModel.Describe(e, origin, userCancelled: false);
        }
    }

    private async Task AnswerCertificateAsync(ServerCertificate certificate, bool accepted)
    {
        CertificatePrompt = null;
        if (!accepted) return;
        try
        {
            Replaced?.Invoke(await _platform.AcceptCertificateAsync(Session, certificate.Sha256));
        }
        catch (Exception e)
        {
            ErrorText = Strings.Format("Error_AcceptCertificate", e.Message);
        }
    }

    /// <summary>
    /// "Abmelden…": always asks first; lists the files that were not uploaded yet (read off the UI thread). When the
    /// platform cannot list them, the prompt says so and asks for an explicit acceptance.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSignOut))]
    private async Task SignOutAsync()
    {
        ErrorText = null;
        IReadOnlyList<string>? unsynced = null;
        string? reason = null;
        try
        {
            unsynced = await Task.Run(Session.UnsyncedLocalPaths);
        }
        catch (Exception e)
        {
            reason = e.Message;
        }
        SignOutPrompt = new SignOutViewModel(DisplayName, unsynced, SignOutViewModel.DefaultBackupFolder(DateTime.Now, Address),
            ConfirmSignOutAsync, () => SignOutPrompt = null, reason);
    }

    private bool CanSignOut() => !IsSigningOut;

    private async Task ConfirmSignOutAsync(string? rescueFolder)
    {
        SignOutPrompt = null;
        IsSigningOut = true;
        try
        {
            await _platform.SignOutAsync(Session, rescueFolder);
            SignedOut?.Invoke(this);
        }
        catch (Exception e)
        {
            ErrorText = Strings.Format("Error_SignOut", e.Message);
        }
        finally
        {
            IsSigningOut = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Session.Runtime.StatusChanged -= OnRuntimeStatus;
    }
}

/// <summary>A running transfer.</summary>
public sealed class TransferViewModel(TransferInfo info)
{
    public string Name { get; } = info.Name;

    public string Direction { get; } = Strings.Get(info.Direction == TransferDirection.Upload ? "Transfer_Upload" : "Transfer_Download");

    public string Progress { get; } = StatusPresenter.Progress(info);

    /// <summary>0–100, or null when the size is unknown.</summary>
    public double? Percent { get; } = info.BytesTotal is > 0 and var total ? 100.0 * info.BytesDone / total : null;

    public bool IsIndeterminate => Percent is null;

    /// <summary>Screen reader name of the progress bar: "a.txt, Hochladen, 1,0 KB von 2,0 KB".</summary>
    public string AccessibleName => Name + ", " + Direction + ", " + Progress;

    public double PercentValue => Percent ?? 0;
}

/// <summary>A problem of the account ("Letzte Probleme"). Known error codes get a translated text.</summary>
public sealed class ProblemViewModel(SyncProblem problem)
{
    public string Title { get; } = problem.Path is { Length: > 0 } path
        ? System.IO.Path.GetFileName(path) is { Length: > 0 } name ? name : path
        : Strings.Get("Problem_General");

    public string? Path { get; } = problem.Path;

    public string Message { get; } = Translate(problem);

    public string Time { get; } = problem.At.ToLocalTime().ToString("g", Strings.FormatCulture);

    private static string Translate(SyncProblem problem) =>
        Strings.Resources.GetString("Problem_" + problem.Code, Strings.Culture) ?? problem.Message;
}
