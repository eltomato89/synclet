using System.Reflection;
using Avalonia;
using Avalonia.Threading;
using Synclet.Sync.Windows;
using DesktopApp = Synclet.Desktop.UI.App;

namespace Synclet.Windows.App;

/// <summary>
/// The Windows app: one instance per user (<see cref="SingleInstance"/>; a second start brings the window to the
/// front; the uninstaller's <c>--quit</c> ends it, see <see cref="InstallerCommands"/>), the file log, every stored account started in this process, the tray and the window (at the first start or
/// without an account; <c>--autostart</c> starts in the tray). On "Beenden" the UI ends first, then the hosts stop.
/// </summary>
internal static class Program
{
    private static ISyncLog? s_log;

    [STAThread]
    public static int Main(string[] args)
    {
        // First of all: nothing that fails from here on may go unlogged.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("Unhandled exception.", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            s_log?.Warn("Unobserved task exception.", e.Exception);
            e.SetObserved();
        };

        var version = Version();
        var log = FileLog.Open(FileLog.DefaultDirectory(), FileLog.FallbackDirectory(), out var fallback);
        s_log = log;
        log.Info($"Process started: pid {Environment.ProcessId}, version {version}.");
        if (fallback) log.Warn($"The log folder {FileLog.DefaultDirectory()} cannot be written; logging to {log.Directory}.");

        var paths = AppPaths.Default;
        var name = SingleInstance.DefaultName();
        if (InstallerCommands.Find(args) is { } command)
        {
            // The uninstaller's switches: they run instead of the app.
            var code = InstallerCommands.Run(command, args, name, paths, log);
            log.Info($"{command} finished with exit code {code}.");
            return code;
        }
        var instance = SingleInstance.TryAcquire(name);
        if (instance is null)
        {
            if (SingleInstance.SignalExisting(name))
            {
                log.Info("Activated the running instance; exiting.");
                return 0;
            }
            // The running instance is shutting down (or hangs): wait for it and become the first, so a restart is not lost.
            log.Info("Synclet is shutting down; waiting for it to end.");
            instance = SingleInstance.WaitAcquire(name, SingleInstance.ShutdownWait);
            if (instance is null)
            {
                log.Warn($"Synclet runs already and did not answer or end within {SingleInstance.ShutdownWait.TotalSeconds:0} s.");
                return 0;
            }
        }
        using var _ = instance;

        var hidden = args.Contains(RunKeyAutostart.AutostartArgument, StringComparer.OrdinalIgnoreCase);
        log.Info($"Synclet {version} starting{(hidden ? " (autostart)" : "")}.");
        WindowsPlatformServices? platform = null;
        try
        {
            // Activations and notices before the UI exists wait for it (nothing is dropped).
            var ui = new UiQueue(action => Dispatcher.UIThread.Post(action));
            DesktopApp? app = null;
            instance.Activated += () => ui.Run(() => app?.ShowMainWindow());
            instance.QuitRequested += () => ui.Run(() =>
            {
                log.Info("Quit requested by the uninstaller.");
                app?.Quit();
            });
            platform = WindowsPlatformServices.Create(paths, log, version);
            platform.Notice += (title, message) => ui.Run(() => new NoticeWindow(title, message).Show());
            platform.StartStoredAccounts();
            var code = BuildAvaloniaApp()
                .AfterSetup(builder =>
                {
                    app = (DesktopApp)builder.Instance!;
                    app.Platform = platform;
                    app.Version = version;
                    app.StartHidden = hidden;
                    ui.Open(); // posted: runs once the main loop runs, after the window and tray exist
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
            // Shutting down: a new start now waits for the mutex instead of signalling this instance.
            instance.StopListening();
            if (platform is not null)
            {
                // Off the UI thread's context: the hosts' continuations must not need it.
                Task.Run(async () => await platform.DisposeAsync()).GetAwaiter().GetResult();
            }
            log.Info("Synclet stopped.");
        }
    }

    /// <summary>The log, or (before it exists, or if it fails) a line in <c>%TEMP%\Synclet-crash.log</c>.</summary>
    private static void LogCrash(string message, Exception? error)
    {
        try
        {
            if (s_log is { } log)
            {
                log.Error(message, error);
                return;
            }
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "Synclet-crash.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} pid {Environment.ProcessId} {message}{Environment.NewLine}{error}{Environment.NewLine}");
        }
        catch
        {
            // Nothing left to log to.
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
