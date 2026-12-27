using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Synclet.Desktop.UI.Services;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>
/// The main window: the account list, "Konto hinzufügen" and "Einstellungen". <see cref="Page"/> is what the right
/// side shows: an <see cref="AccountViewModel"/>, an <see cref="AddAccountViewModel"/> or the
/// <see cref="SettingsViewModel"/>.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IPlatformServices _platform;
    private readonly IUiDispatcher _dispatcher;

    public MainViewModel(IPlatformServices platform, IUiDispatcher dispatcher, string version)
    {
        _platform = platform;
        _dispatcher = dispatcher;
        Settings = new SettingsViewModel(platform, version);
        foreach (var session in platform.Sessions) Accounts.Add(Track(new AccountViewModel(session, platform, dispatcher)));
        ShowStart();
    }

    public ObservableCollection<AccountViewModel> Accounts { get; } = [];

    public SettingsViewModel Settings { get; }

    [ObservableProperty]
    private AccountViewModel? _selectedAccount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModalOpen))]
    private object? _page;

    /// <summary>A question (sign-out, certificate) is open: everything behind it is disabled (keyboard focus stays in it).</summary>
    public bool IsModalOpen => Page is AccountViewModel { Prompt: not null } or AddAccountViewModel { CertificatePrompt: not null };

    public bool HasAccounts => Accounts.Count > 0;

    /// <summary>A status of an account changed (the tray follows it).</summary>
    public event Action? StatusChanged;

    partial void OnSelectedAccountChanged(AccountViewModel? value)
    {
        if (value is null) return;
        value.Offline.RefreshSpaces();
        Page = value;
    }

    [RelayCommand]
    public void AddAccount() => ShowAddAccount(new AddAccountViewModel(_platform));

    [RelayCommand]
    public void ShowSettings()
    {
        SelectedAccount = null;
        Page = Settings;
    }

    private void ShowAddAccount(AddAccountViewModel add)
    {
        SelectedAccount = null;
        add.Completed += OnAccountAdded;
        add.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AddAccountViewModel.CertificatePrompt)) OnPropertyChanged(nameof(IsModalOpen));
        };
        Page = add;
    }

    private void OnSignInAgain(AccountViewModel account) =>
        ShowAddAccount(new AddAccountViewModel(_platform, account.Session.Account));

    private void OnAccountAdded(AccountSession session)
    {
        var vm = Track(new AccountViewModel(session, _platform, _dispatcher));
        var existing = Accounts.FirstOrDefault(a => a.Key == session.Account.Key);
        if (existing is not null)
        {
            Accounts[Accounts.IndexOf(existing)] = vm;
            Untrack(existing);
        }
        else
        {
            Accounts.Add(vm);
        }
        OnPropertyChanged(nameof(HasAccounts));
        SelectedAccount = vm;
        StatusChanged?.Invoke();
    }

    private void OnSignedOut(AccountViewModel account)
    {
        Accounts.Remove(account);
        Untrack(account);
        OnPropertyChanged(nameof(HasAccounts));
        StatusChanged?.Invoke();
        ShowStart();
    }

    /// <summary>The first account, or "Konto hinzufügen" without one.</summary>
    private void ShowStart()
    {
        if (Accounts.Count > 0) SelectedAccount = Accounts[0];
        else AddAccount();
    }

    private AccountViewModel Track(AccountViewModel vm)
    {
        vm.SignInAgainRequested += OnSignInAgain;
        vm.SignedOut += OnSignedOut;
        vm.Replaced += OnAccountAdded;
        vm.PropertyChanged += OnAccountPropertyChanged;
        return vm;
    }

    private void Untrack(AccountViewModel vm)
    {
        vm.SignInAgainRequested -= OnSignInAgain;
        vm.SignedOut -= OnSignedOut;
        vm.Replaced -= OnAccountAdded;
        vm.PropertyChanged -= OnAccountPropertyChanged;
        vm.Dispose();
    }

    private void OnAccountPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AccountViewModel.Status)) StatusChanged?.Invoke();
        else if (e.PropertyName == nameof(AccountViewModel.Prompt)) OnPropertyChanged(nameof(IsModalOpen));
    }

    public void Dispose()
    {
        foreach (var vm in Accounts) Untrack(vm);
    }
}
