using System.Reflection;
using Avalonia;
using Avalonia.Threading;
using Synclet.Sync.Windows;
using DesktopApp = Synclet.Desktop.UI.App;

namespace Synclet.Windows.App;

/// <summary>
/// The Windows app: one instance per user (<see cref="SingleInstance"/>; a second start brings the window to the
/// front), the file log, every stored account started in this process, the tray and the window (at the first start or
/// without an account; <c>--autostart</c> starts in the tray). On "Beenden" the UI ends first, then the hosts stop.
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var paths = AppPaths.Default;
        var log = new FileLog(paths.LogsDirectory);
        var name = SingleInstance.DefaultName();
        using var instance = SingleInstance.TryAcquire(name);
        if (instance is null)
        {
            if (!SingleInstance.SignalExisting(name)) log.Warn("Synclet runs already but did not answer.");
            return 0;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Error("Unhandled exception.", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.Warn("Unobserved task exception.", e.Exception);
            e.SetObserved();
        };

        var version = Version();
        var hidden = args.Contains(RunKeyAutostart.AutostartArgument, StringComparer.OrdinalIgnoreCase);
        log.Info($"Synclet {version} starting{(hidden ? " (autostart)" : "")}.");
        WindowsPlatformServices? platform = null;
        try
        {
            platform = WindowsPlatformServices.Create(paths, log, version);
            platform.StartStoredAccounts();
            DesktopApp? app = null;
            instance.Activated += () => Dispatcher.UIThread.Post(() => app?.ShowMainWindow());
            platform.Notice += (title, message) => Dispatcher.UIThread.Post(() => new NoticeWindow(title, message).Show());
            var code = BuildAvaloniaApp()
                .AfterSetup(builder =>
                {
                    app = (DesktopApp)builder.Instance!;
                    app.Platform = platform;
                    app.Version = version;
                    app.StartHidden = hidden;
                })
                .StartWithClassicDesktopLifetime(args);
            return code;
        }
        catch (Exception e)
        {
            log.Error("Synclet failed.", e);
            return 1;
        }
        finally
        {
            if (platform is not null)
            {
                // Off the UI thread's context: the hosts' continuations must not need it.
                Task.Run(async () => await platform.DisposeAsync()).GetAwaiter().GetResult();
            }
            log.Info("Synclet stopped.");
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<DesktopApp>().UsePlatformDetect();

    private static string Version()
    {
        var assembly = typeof(Program).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 ? version[..plus] : version;
    }
}
