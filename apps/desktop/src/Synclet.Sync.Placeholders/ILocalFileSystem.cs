namespace Synclet.Sync.Placeholders;

/// <summary>What the file system reports for a file or folder below the sync root.</summary>
/// <param name="ModifiedTicksUtc">Last write time in UTC ticks (0 for folders).</param>
public sealed record FileEntry(string Path, bool IsFolder, long Size, long ModifiedTicksUtc);

/// <summary>
/// Read access to the sync root. Paths are <see cref="RelPath"/> paths. Windows: System.IO; tests: in memory.
/// Changes go through <see cref="IPlaceholderProvider"/>.
/// Links (junctions, symbolic links) may lead out of the sync root, so they and everything reached through them are
/// not part of it: <see cref="GetEntry"/> and <see cref="GetChildren"/> leave them out.
/// What cannot be read (access denied, a disk error) throws an <see cref="IOException"/> or
/// <see cref="UnauthorizedAccessException"/>; it never looks like nothing is there.
/// </summary>
public interface ILocalFileSystem
{
    /// <summary>The entry at <paramref name="path"/>, or null when nothing is there.</summary>
    FileEntry? GetEntry(string path);

    /// <summary>The direct children of a folder (empty when it does not exist).</summary>
    IReadOnlyList<FileEntry> GetChildren(string folderPath);

    /// <summary>Is <paramref name="path"/>, or a folder above it, a link?</summary>
    bool IsLink(string path);

    /// <summary>
    /// The server id stored in the placeholder at <paramref name="path"/> (it moves with the item); null for a regular
    /// item or when nothing is there.
    /// </summary>
    string? GetItemId(string path);

    /// <summary>
    /// Is the item at <paramref name="path"/> a placeholder marked in sync? Windows clears the mark on every write of the
    /// content, also one that keeps time and size, and when the user renames or moves the item.
    /// </summary>
    bool IsInSync(string path);

    /// <summary>Is the content of the file at <paramref name="path"/> (partly) on the server only?</summary>
    bool IsOnlineOnly(string path);

    /// <summary>Does the folder directly hold a link (so it cannot be deleted as empty)?</summary>
    bool HasLinks(string folderPath);
}
