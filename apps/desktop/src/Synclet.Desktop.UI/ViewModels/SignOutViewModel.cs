using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Synclet.Desktop.UI.Localization;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>
/// The confirmation before signing out. Lists the files that were not uploaded yet; with
/// <see cref="CreateBackup"/> they are copied to <see cref="BackupFolder"/> first.
/// </summary>
public sealed partial class SignOutViewModel : ObservableObject
{
    /// <summary>At most this many paths are listed; the rest is summarised.</summary>
    public const int MaxListed = 20;

    private readonly Func<string?, Task> _confirm;
    private readonly Action _cancel;

    public SignOutViewModel(string accountName, IReadOnlyList<string> unsyncedPaths, string backupFolder,
        Func<string?, Task> confirm, Action cancel)
    {
        _confirm = confirm;
        _cancel = cancel;
        UnsyncedPaths = unsyncedPaths;
        Title = Strings.Format("SignOut_Title", accountName);
        ListedPaths = unsyncedPaths.Take(MaxListed).ToList();
        MoreText = unsyncedPaths.Count > MaxListed ? Strings.Format("SignOut_More", unsyncedPaths.Count - MaxListed) : null;
        UnsyncedText = Strings.Format("SignOut_Unsynced", unsyncedPaths.Count);
        _backupFolder = backupFolder;
        _createBackup = HasUnsynced;
    }

    public string Title { get; }

    public IReadOnlyList<string> UnsyncedPaths { get; }

    public IReadOnlyList<string> ListedPaths { get; }

    public string? MoreText { get; }

    public string UnsyncedText { get; }

    public bool HasUnsynced => UnsyncedPaths.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsLossWarning))]
    private bool _createBackup;

    /// <summary>"Ohne Sicherung gehen diese Änderungen verloren."</summary>
    public bool ShowsLossWarning => HasUnsynced && !CreateBackup;

    [ObservableProperty]
    private string _backupFolder;

    /// <summary>Signs out; the backup folder is only passed when there is something to rescue and it was chosen.</summary>
    [RelayCommand]
    private Task Confirm() =>
        _confirm(HasUnsynced && CreateBackup && !string.IsNullOrWhiteSpace(BackupFolder) ? BackupFolder.Trim() : null);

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
