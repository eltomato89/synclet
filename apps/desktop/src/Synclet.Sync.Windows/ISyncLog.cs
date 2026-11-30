namespace Synclet.Sync.Windows;

/// <summary>
/// Minimal log sink for the Windows binding. The core has no logging abstraction yet; this may move
/// there once it does.
/// </summary>
public interface ISyncLog
{
    void Info(string message);
    void Warn(string message, Exception? error = null);
    void Error(string message, Exception? error = null);
}
