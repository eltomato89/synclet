using System.Globalization;
using System.Text;
using Synclet.Sync.Windows;

namespace Synclet.Windows.App;

/// <summary>
/// The app's log: one file per day, <c>%LOCALAPPDATA%\Synclet\logs\synclet-YYYYMMDD.log</c>; files older than
/// <see cref="RetentionDays"/> days are deleted at start and when the day changes. Logging never throws.
/// </summary>
internal sealed class FileLog : ISyncLog
{
    public const int RetentionDays = 14;

    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private DateOnly _day;

    public FileLog(string directory, TimeProvider? time = null)
    {
        _directory = directory;
        _time = time ?? TimeProvider.System;
    }

    public string Directory => _directory;

    /// <summary><c>%LOCALAPPDATA%\Synclet\logs</c> (the same as <c>AppPaths.LogsDirectory</c>), computed without anything else.</summary>
    public static string DefaultDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Synclet", "logs");

    /// <summary><c>%TEMP%\Synclet-logs</c>: where the log goes when the default folder cannot be written.</summary>
    public static string FallbackDirectory() => Path.Combine(Path.GetTempPath(), "Synclet-logs");

    /// <summary>
    /// The log in <paramref name="directory"/>, or in <paramref name="fallback"/> when that cannot be created or
    /// written (<paramref name="usedFallback"/>). Never throws: without any writable folder the log discards.
    /// </summary>
    public static FileLog Open(string directory, string fallback, out bool usedFallback, TimeProvider? time = null)
    {
        usedFallback = false;
        foreach (var candidate in new[] { directory, fallback })
        {
            var log = new FileLog(candidate, time);
            if (log.CanWrite()) return log;
            usedFallback = true;
        }
        return new FileLog(fallback, time);
    }

    private bool CanWrite()
    {
        try
        {
            if (string.IsNullOrEmpty(_directory)) return false;
            System.IO.Directory.CreateDirectory(_directory);
            File.AppendAllText(FileOf(_time.GetLocalNow().DateTime), "");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The file of a day.</summary>
    public string FileOf(DateTime localDay) =>
        Path.Combine(_directory, $"synclet-{localDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");

    public void Info(string message) => Write("INFO ", message, null);

    public void Warn(string message, Exception? error = null) => Write("WARN ", message, error);

    public void Error(string message, Exception? error = null) => Write("ERROR", message, error);

    private void Write(string level, string message, Exception? error)
    {
        var now = _time.GetLocalNow().DateTime;
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(' ')
            .Append(level).Append(' ').Append(message);
        if (error is not null) line.AppendLine().Append("    ").Append(error);
        line.AppendLine();
        lock (_lock)
        {
            try
            {
                var day = DateOnly.FromDateTime(now);
                if (day != _day)
                {
                    System.IO.Directory.CreateDirectory(_directory);
                    Prune(now);
                    _day = day;
                }
                File.AppendAllText(FileOf(now), line.ToString(), Encoding.UTF8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The log must never break the app.
            }
        }
    }

    /// <summary>Deletes the log files of days before the last <see cref="RetentionDays"/> days.</summary>
    private void Prune(DateTime now)
    {
        var keepFrom = now.Date.AddDays(-(RetentionDays - 1));
        foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "synclet-*.log"))
        {
            var stem = Path.GetFileNameWithoutExtension(file)["synclet-".Length..];
            if (!DateTime.TryParseExact(stem, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
            if (day >= keepFrom) continue;
            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
