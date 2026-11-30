using System.Diagnostics;

namespace Synclet.Sync.Windows.Tests;

/// <summary>
/// File access from another process. Windows never sends Cloud Files callbacks for I/O of the connected
/// provider process itself, so the tests read and list through Windows PowerShell like any other program.
/// </summary>
internal static class Reader
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    public static string[] List(string folder) =>
        Run($"Get-ChildItem -Force -LiteralPath '{folder}' | ForEach-Object Name")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public static string Hash(string file) =>
        Run($"[BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([IO.File]::ReadAllBytes('{file}'))).Replace('-', '')").Trim();

    public static Process Start(string script)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // A PowerShell 7 parent's module path breaks Windows PowerShell's own modules.
        psi.Environment.Remove("PSModulePath");
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) psi.ArgumentList.Add(arg);
        return Process.Start(psi)!;
    }

    /// <summary>Runs a script; throws when it fails. Returns its output.</summary>
    public static string Run(string script)
    {
        var (exit, stdout, stderr) = TryRun(script);
        if (exit != 0) throw new InvalidOperationException($"powershell failed ({exit}): {script}\n{stderr}");
        return stdout;
    }

    /// <summary>Runs a script (stopping at its first error); returns exit code, output and error output.</summary>
    public static (int Exit, string Stdout, string Stderr) TryRun(string script)
    {
        using var process = Start("$ErrorActionPreference = 'Stop'; " + script);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(Wait))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"powershell did not finish: {script}");
        }
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
