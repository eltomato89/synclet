using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Synclet.Desktop.UI.Localization;
using Synclet.Desktop.UI.Services;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>"Einstellungen": start with the system, version, logs.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly IPlatformServices _platform;
    private bool _autostart;

    public SettingsViewModel(IPlatformServices platform, string version)
    {
        _platform = platform;
        VersionText = Strings.Format("Settings_Version", version);
        try
        {
            _autostart = platform.Autostart;
        }
        catch (Exception e)
        {
            _errorText = Strings.Format("Settings_AutostartFailed", e.Message);
        }
    }

    public string VersionText { get; }

    [ObservableProperty]
    private string? _errorText;

    /// <summary>Changes the platform's autostart; a failure keeps the old value and shows the error.</summary>
    public bool Autostart
    {
        get => _autostart;
        set
        {
            if (value == _autostart) return;
            ErrorText = null;
            try
            {
                _platform.Autostart = value;
                _autostart = value;
            }
            catch (Exception e)
            {
                ErrorText = Strings.Format("Settings_AutostartFailed", e.Message);
            }
            OnPropertyChanged();
        }
    }

    [RelayCommand]
    private void OpenLogs()
    {
        try
        {
            ErrorText = null;
            _platform.OpenLogs();
        }
        catch (Exception e)
        {
            ErrorText = Strings.Format("Settings_OpenLogsFailed", e.Message);
        }
    }
}
