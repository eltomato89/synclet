namespace Synclet.Sync.Placeholders;

/// <summary>What the file system reports for a file or folder below the sync root.</summary>
/// <param name="ModifiedTicksUtc">Last write time in UTC ticks (0 for folders).</param>
public sealed record FileEntry(string Path, bool IsFolder, long Size, long ModifiedTicksUtc);

/// <summary>
/// Read access to the sync root. Paths are <see cref="RelPath"/> paths. Windows: System.IO; tests: in memory.
/// Changes go through <see cref="IPlaceholderProvider"/>.
/// </summary>
public interface ILocalFileSystem
{
    /// <summary>The entry at <paramref name="path"/>, or null when nothing is there.</summary>
    FileEntry? GetEntry(string path);

    /// <summary>The direct children of a folder (empty when it does not exist).</summary>
    IReadOnlyList<FileEntry> GetChildren(string folderPath);
}
