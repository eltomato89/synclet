using Microsoft.Win32;

namespace Synclet.Windows.App;

/// <summary>Start with the Windows session (<see cref="Synclet.Desktop.UI.Services.IPlatformServices.Autostart"/>).</summary>
internal interface IAutostart
{
    bool Enabled { get; set; }
}

/// <summary>
/// Autostart through <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>, value <see cref="ValueName"/> =
/// <c>"&lt;exe&gt;" --autostart</c> (the app then starts in the tray). Tests pass their own value name.
/// </summary>
internal sealed class RunKeyAutostart(string valueName = RunKeyAutostart.DefaultValueName, string? executable = null) : IAutostart
{
    public const string DefaultValueName = "Synclet";
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string AutostartArgument = "--autostart";

    public string ValueName { get; } = valueName;

    public string Command { get; } = $"\"{executable ?? Environment.ProcessPath ?? "Synclet.exe"}\" {AutostartArgument}";

    public bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string { Length: > 0 };
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (value) key.SetValue(ValueName, Command, RegistryValueKind.String);
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
