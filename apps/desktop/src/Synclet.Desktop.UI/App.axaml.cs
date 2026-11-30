using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Synclet.Desktop.UI.Localization;
using Synclet.Desktop.UI.Services;
using Synclet.Desktop.UI.ViewModels;
using Synclet.Desktop.UI.Views;

namespace Synclet.Desktop.UI;

/// <summary>
/// The shared app: tray icon and main window. The platform sets <see cref="Platform"/> before the framework is
/// initialised (e.g. <c>AppBuilder.AfterSetup</c>); without it the app shows nothing (designer, tests).
/// Closing the window hides it; "Beenden" shuts the app down (the platform stops the accounts afterwards).
/// The UI language is fixed in <see cref="Initialize"/> from <see cref="CultureInfo.CurrentUICulture"/> (German or
/// English, <see cref="Strings.Resolve"/>); a host that wants another language sets <see cref="UiCulture"/> before
/// the app is built (texts are read when the XAML loads and are not switched later).
/// </summary>
public class App : Application
{
    private readonly Dictionary<TrayIconKind, WindowIcon> _icons = [];
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private MainWindow? _window;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _statusItem;
    private bool _quitting;

    /// <summary>The language of the texts; null = the system language.</summary>
    public static CultureInfo? UiCulture { get; set; }

    public IPlatformServices? Platform { get; set; }

    /// <summary>Shown in the settings; defaults to the entry assembly's version.</summary>
    public string Version { get; set; } = DefaultVersion();

    /// <summary>Start in the tray only (autostart); the window still opens when no account exists.</summary>
    public bool StartHidden { get; set; }

    public MainViewModel? Main { get; private set; }

    public TrayViewModel? Tray { get; private set; }

    public override void Initialize()
    {
        Strings.Culture = UiCulture ?? CultureInfo.CurrentUICulture;
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && !Design.IsDesignMode)
        {
            var platform = Platform ?? throw new InvalidOperationException(
                "App.Platform must be set before the framework is initialised (AppBuilder.AfterSetup).");
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Main = new MainViewModel(platform, AvaloniaUiDispatcher.Instance, Version);
            Tray = new TrayViewModel(Main, platform);
            Tray.OpenRequested += ShowMainWindow;
            Tray.QuitRequested += Quit;
            Tray.PropertyChanged += (_, _) => UpdateTrayIcon();
            CreateTrayIcon(Tray);
            if (!StartHidden || !Main.HasAccounts) ShowMainWindow();
        }
        base.OnFrameworkInitializationCompleted();
    }

    public void ShowMainWindow()
    {
        if (Main is null) return;
        if (_window is null)
        {
            _window = new MainWindow { DataContext = Main };
            _window.Closing += (_, e) =>
            {
                if (_quitting) return;
                e.Cancel = true;
                _window.Hide();
            };
        }
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void Quit()
    {
        _quitting = true;
        if (_trayIcon is not null) _trayIcon.IsVisible = false;
        _window?.Close();
        Main?.Dispose();
        _desktop?.Shutdown();
    }

    private void CreateTrayIcon(TrayViewModel tray)
    {
        _statusItem = new NativeMenuItem(tray.StatusText) { IsEnabled = false };
        var menu = new NativeMenu
        {
            _statusItem,
            new NativeMenuItemSeparator(),
            new NativeMenuItem(Strings.Get("Tray_Open")) { Command = tray.OpenCommand },
            new NativeMenuItem(Strings.Get("Tray_SyncNow")) { Command = tray.SyncNowCommand },
            new NativeMenuItemSeparator(),
            new NativeMenuItem(Strings.Get("Tray_Quit")) { Command = tray.QuitCommand },
        };
        _trayIcon = new TrayIcon { Menu = menu, IsVisible = true };
        _trayIcon.Clicked += (_, _) => ShowMainWindow();
        TrayIcon.SetIcons(this, new TrayIcons { _trayIcon });
        UpdateTrayIcon();
    }

    private void UpdateTrayIcon()
    {
        if (Tray is null || _trayIcon is null) return;
        _trayIcon.Icon = Icon(Tray.Icon);
        _trayIcon.ToolTipText = Tray.ToolTip;
        if (_statusItem is not null) _statusItem.Header = Tray.StatusText;
    }

    private WindowIcon Icon(TrayIconKind kind)
    {
        if (!_icons.TryGetValue(kind, out var icon))
        {
            using var stream = AssetLoader.Open(TrayViewModel.IconUri(kind));
            _icons[kind] = icon = new WindowIcon(stream);
        }
        return icon;
    }

    private static string DefaultVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(App).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 ? version[..plus] : version;
    }
}
