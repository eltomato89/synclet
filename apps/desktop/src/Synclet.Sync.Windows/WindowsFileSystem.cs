using Synclet.Sync.Placeholders;

namespace Synclet.Sync.Windows;

/// <summary>
/// <see cref="ILocalFileSystem"/> over System.IO for one sync root. Reading attributes, sizes and times never hydrates
/// a placeholder, and the connected provider process gets no Cloud Files callbacks for its own I/O, so listing a folder
/// that was never populated returns what is on disk (nothing) instead of asking for its placeholders.
/// </summary>
public sealed class WindowsFileSystem : ILocalFileSystem
{
    public WindowsFileSystem(string rootPath)
    {
        RootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
    }

    /// <summary>The sync root, without a trailing separator.</summary>
    public string RootPath { get; }

    /// <summary><see cref="RelPath"/> path → OS path.</summary>
    public string ToFullPath(string relPath)
    {
        relPath = RelPath.Normalize(relPath);
        return relPath.Length == 0 ? RootPath : Path.Combine(RootPath, relPath.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>OS path → <see cref="RelPath"/> path, or null when it is not below (or equal to) the sync root.</summary>
    public string? ToRelPath(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return null;
        var full = Path.TrimEndingDirectorySeparator(fullPath);
        if (string.Equals(full, RootPath, StringComparison.OrdinalIgnoreCase)) return "";
        var prefix = RootPath + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        return RelPath.Normalize(full[prefix.Length..]);
    }

    public bool IsLink(string path)
    {
        for (var p = RelPath.Normalize(path); p.Length > 0; p = RelPath.Parent(p))
            if (IsLink(new DirectoryInfo(ToFullPath(p)))) return true;
        return false;
    }

    public string? GetItemId(string path)
    {
        var full = ToFullPath(path);
        return Attributes(full) is not null ? CloudFilesPlaceholders.ReadIdentity(full) : null;
    }

    public bool IsInSync(string path)
    {
        var full = ToFullPath(path);
        return Attributes(full) is not null && CloudFilesPlaceholders.ReadBasicInfo(full) is { InSync: true };
    }

    public bool IsOnlineOnly(string path) => CloudFilesPlaceholders.IsDehydratedFull(ToFullPath(path));

    public bool HasLinks(string folderPath)
    {
        var dir = new DirectoryInfo(ToFullPath(folderPath));
        return dir.Exists && dir.EnumerateFileSystemInfos().Any(IsLink);
    }

    /// <summary>Junction or symbolic link; a Cloud Files placeholder is a reparse point, too, but has no target.</summary>
    private static bool IsLink(FileSystemInfo e) =>
        e.Exists && (e.Attributes & FileAttributes.ReparsePoint) != 0 && e.LinkTarget is not null;

    public FileEntry? GetEntry(string path)
    {
        if (IsLink(path)) return null;
        var full = ToFullPath(path);
        if (Attributes(full) is not { } attributes) return null;
        if ((attributes & FileAttributes.Directory) != 0) return new FileEntry(RelPath.Normalize(path), true, 0, 0);
        var file = new FileInfo(full);
        try
        {
            return new FileEntry(RelPath.Normalize(path), false, file.Length, file.LastWriteTimeUtc.Ticks);
        }
        catch (FileNotFoundException)
        {
            return null; // deleted since the check
        }
    }

    /// <summary>
    /// The attributes of the item at an OS path, null when nothing is there. Any other error throws, unlike
    /// <see cref="File.Exists"/>, which takes "access denied" for "missing".
    /// </summary>
    internal static FileAttributes? Attributes(string full)
    {
        try
        {
            return File.GetAttributes(full);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException
            || e.HResult == unchecked((int)0x8007007B)) // ERROR_INVALID_NAME: no such item can exist
        {
            return null;
        }
    }

    public IReadOnlyList<FileEntry> GetChildren(string folderPath)
    {
        folderPath = RelPath.Normalize(folderPath);
        if (IsLink(folderPath)) return [];
        var dir = new DirectoryInfo(ToFullPath(folderPath));
        if (Attributes(dir.FullName) is not { } attributes || (attributes & FileAttributes.Directory) == 0) return [];
        var list = new List<FileEntry>();
        try
        {
            foreach (var e in dir.EnumerateFileSystemInfos())
            {
                if (IsLink(e)) continue;
                var rel = RelPath.Combine(folderPath, e.Name);
                list.Add(e is FileInfo f
                    ? new FileEntry(rel, false, f.Length, f.LastWriteTimeUtc.Ticks)
                    : new FileEntry(rel, true, 0, 0));
            }
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        return list;
    }
}
