using Microsoft.Win32;

namespace Synclet.Windows.App;

/// <summary>The facts of this machine for the device registration.</summary>
internal static class MachineIdentity
{
    public const string FallbackDeviceName = "Windows";

    /// <summary>
    /// <c>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid</c> (64-bit view), hashed by the core; the server replaces
    /// the device of an earlier sign-in from this installation with it. Fallback: the machine name.
    /// </summary>
    public static string InstallationRawId()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (key?.GetValue("MachineGuid") is string { Length: > 0 } guid) return guid;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }
        return DeviceName();
    }

    /// <summary><see cref="Environment.MachineName"/>, or <c>"Windows"</c>.</summary>
    public static string DeviceName()
    {
        try
        {
            var name = Environment.MachineName;
            return string.IsNullOrWhiteSpace(name) ? FallbackDeviceName : name;
        }
        catch (InvalidOperationException)
        {
            return FallbackDeviceName;
        }
    }
}
