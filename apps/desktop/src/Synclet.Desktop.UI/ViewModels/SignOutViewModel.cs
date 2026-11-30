using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Synclet.Desktop.UI.Localization;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>
/// The confirmation before signing out. Lists the files that were not uploaded yet; with
/// <see cref="CreateBackup"/> they are copied to <see cref="BackupFolder"/> first. When the platform could not tell
/// which files are not uploaded (<see cref="IsUnknown"/>), signing out needs <see cref="AcceptRisk"/> and makes no
/// backup.
/// </summary>
public sealed partial class SignOutViewModel : ObservableObject
{
    /// <summary>At most this many paths are listed; the rest is summarised.</summary>
    public const int MaxListed = 20;

    private readonly Func<string?, Task> _confirm;
    private readonly Action _cancel;

    /// <param name="unsyncedPaths">Null: unknown (<paramref name="unknownReason"/> says why).</param>
    public SignOutViewModel(string accountName, IReadOnlyList<string>? unsyncedPaths, string backupFolder,
        Func<string?, Task> confirm, Action cancel, string? unknownReason = null)
    {
        _confirm = confirm;
        _cancel = cancel;
        IsUnknown = unsyncedPaths is null;
        UnsyncedPaths = unsyncedPaths ?? [];
        Title = Strings.Format("SignOut_Title", accountName);
        ListedPaths = UnsyncedPaths.Take(MaxListed).ToList();
        MoreText = UnsyncedPaths.Count > MaxListed ? Strings.Format("SignOut_More", UnsyncedPaths.Count - MaxListed) : null;
        UnsyncedText = Strings.Format("SignOut_Unsynced", UnsyncedPaths.Count);
        UnknownText = IsUnknown ? Strings.Format("SignOut_UnsyncedUnknown", unknownReason ?? "") : null;
        _backupFolder = backupFolder;
        _createBackup = HasUnsynced;
    }

    public string Title { get; }

    public IReadOnlyList<string> UnsyncedPaths { get; }

    public IReadOnlyList<string> ListedPaths { get; }

    public string? MoreText { get; }

    public string UnsyncedText { get; }

    public bool HasUnsynced => UnsyncedPaths.Count > 0;

    /// <summary>The platform could not list the files that are not uploaded.</summary>
    public bool IsUnknown { get; }

    public string? UnknownText { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsLossWarning))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _createBackup;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private string _backupFolder;

    /// <summary>"Trotzdem abmelden": required when <see cref="IsUnknown"/>.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _acceptRisk;

    /// <summary>"Nicht hochgeladene Änderungen gehen verloren."</summary>
    public bool ShowsLossWarning => HasUnsynced && !CreateBackup;

    /// <summary>Signs out; the backup folder is only passed when there is something to rescue and it was chosen.</summary>
    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private Task Confirm() => _confirm(HasUnsynced && CreateBackup ? BackupFolder.Trim() : null);

    /// <summary>A chosen backup needs a folder; an unknown state needs the explicit acceptance.</summary>
    private bool CanConfirm() =>
        IsUnknown ? AcceptRisk : !(HasUnsynced && CreateBackup && string.IsNullOrWhiteSpace(BackupFolder));

    [RelayCommand]
    private void Cancel() => _cancel();

    /// <summary>"Dokumente/Synclet – nicht hochgeladene Dateien 2026-11-30 14-05".</summary>
    public static string DefaultBackupFolder(DateTime now)
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(documents)) documents = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(documents, Strings.Format("SignOut_BackupFolderName", now.ToString("yyyy-MM-dd HH-mm",
            System.Globalization.CultureInfo.InvariantCulture)));
    }
}
