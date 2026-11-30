using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Synclet.Desktop.UI.Localization;
using Synclet.Desktop.UI.Services;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>The tray icon: icon and tooltip of the overall state; menu "Öffnen", "Jetzt synchronisieren", "Beenden".</summary>
public sealed partial class TrayViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly IPlatformServices _platform;

    public TrayViewModel(MainViewModel main, IPlatformServices platform)
    {
        _main = main;
        _platform = platform;
        main.StatusChanged += Update;
        Update();
    }

    [ObservableProperty]
    private TrayIconKind _icon;

    [ObservableProperty]
    private string _statusText = "";

    /// <summary>"Synclet – Auf dem neuesten Stand" (Windows cuts tray tooltips at 127 characters).</summary>
    [ObservableProperty]
    private string _toolTip = "";

    /// <summary>"Öffnen" (or a click on the icon): show the main window.</summary>
    public event Action? OpenRequested;

    /// <summary>"Beenden".</summary>
    public event Action? QuitRequested;

    public void Update()
    {
        var statuses = _main.Accounts.Select(a => a.Status).ToList();
        Icon = StatusPresenter.Overall(statuses);
        StatusText = StatusPresenter.OverallText(statuses);
        var tip = Strings.Format("Tray_ToolTip", StatusText);
        ToolTip = Truncate(tip, 127);
    }

    /// <summary>At most <paramref name="max"/> UTF-16 units, never splitting a surrogate pair.</summary>
    public static string Truncate(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..cut];
    }

    [RelayCommand]
    private void Open() => OpenRequested?.Invoke();

    [RelayCommand]
    private void SyncNow() => _platform.SyncNow();

    [RelayCommand]
    private void Quit() => QuitRequested?.Invoke();

    /// <summary>The asset of a tray icon.</summary>
    public static Uri IconUri(TrayIconKind kind) => new(kind switch
    {
        TrayIconKind.Synced => "avares://Synclet.Desktop.UI/Assets/Tray/tray-synced.ico",
        TrayIconKind.Syncing => "avares://Synclet.Desktop.UI/Assets/Tray/tray-syncing.ico",
        TrayIconKind.Offline => "avares://Synclet.Desktop.UI/Assets/Tray/tray-offline.ico",
        TrayIconKind.Error => "avares://Synclet.Desktop.UI/Assets/Tray/tray-error.ico",
        _ => "avares://Synclet.Desktop.UI/Assets/Tray/tray-signin.ico",
    });
}
