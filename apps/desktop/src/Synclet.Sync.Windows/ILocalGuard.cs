using Synclet.Sync.Placeholders;

namespace Synclet.Sync.Windows;

/// <summary>
/// Decides NOTIFY_DELETE and NOTIFY_RENAME of the Cloud Files provider (another program deletes, renames or moves a
/// placeholder). Called on the callback thread: it must be fast and must not block on the sync engine.
/// </summary>
public interface ILocalGuard
{
    /// <summary>May the item at <paramref name="fullPath"/> be deleted?</summary>
    LocalActionDecision CanDelete(string fullPath);

    /// <summary>May it be renamed or moved to <paramref name="targetFullPath"/> (null = out of the sync root)?</summary>
    LocalActionDecision CanRename(string fullPath, string? targetFullPath);
}
