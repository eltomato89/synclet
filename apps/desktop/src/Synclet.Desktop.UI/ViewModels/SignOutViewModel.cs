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

    /// <summary>
    /// A rescue folder that no other rescue uses: <c>%USERPROFILE%\Synclet – Gesichert 2026-11-30 14-05</c>; when that
    /// is taken (it exists, or <paramref name="taken"/> says so, e.g. another account is rescued in the same minute),
    /// <c>… – anna@files.example.com</c>, then <c>… – anna@files.example.com (2)</c>, <c>(3)</c>, ….
    /// </summary>
    /// <param name="account">The account (<c>slug@host</c>); characters not allowed in a folder name become <c>-</c>.</param>
    /// <param name="taken">Extra check for names reserved but not created yet; existing files and folders always count.</param>
    /// <param name="profile">The parent folder (tests); default <c>%USERPROFILE%</c>.</param>
    public static string DefaultBackupFolder(DateTime now, string? account = null, Func<string, bool>? taken = null,
        string? profile = null)
    {
        profile ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile)) profile = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        bool Taken(string path) => Directory.Exists(path) || File.Exists(path) || (taken?.Invoke(path) ?? false);

        var stamp = now.ToString("yyyy-MM-dd HH-mm", System.Globalization.CultureInfo.InvariantCulture);
        var first = Path.Combine(profile, Strings.Format("SignOut_BackupFolderName", stamp));
        if (!Taken(first)) return first;
        var named = account is { Length: > 0 } ? first + " – " + SafeName(account) : first;
        if (named != first && !Taken(named)) return named;
        for (var i = 2; ; i++)
        {
            var numbered = $"{named} ({i})";
            if (!Taken(numbered)) return numbered;
        }
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat([':', '\\', '/', '*', '?', '"', '<', '>', '|']).ToHashSet();
        return new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '-' : c).ToArray()).Trim(' ', '.');
    }
}
