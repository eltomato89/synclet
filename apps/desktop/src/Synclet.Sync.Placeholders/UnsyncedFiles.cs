using Synclet.Sync.Core.Naming;

namespace Synclet.Sync.Placeholders;

/// <summary>The files that would be lost with the sync folder (sign-out).</summary>
public static class UnsyncedFiles
{
    /// <summary>
    /// Local files whose content is not on the server yet: local-only items, files waiting for their upload, tracked
    /// files changed since their last sync and new files nobody saw yet, in every folder on disk. Only names that never
    /// sync (<see cref="IgnoreRules.IsIgnored"/>) are left out; a file that merely looks temporary may be the user's.
    /// <see cref="RelPath"/> paths, ordered. Throws when a folder cannot be read.
    /// </summary>
    public static IReadOnlyList<string> List(ILocalFileSystem fs, LocalState state)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in state.UnsyncedPaths()) AddFiles(path);
        foreach (var upload in state.Uploads()) AddFiles(upload.CurrentPath);
        Walk("");
        return [.. result];

        void Walk(string folder)
        {
            foreach (var disk in fs.GetChildren(folder))
            {
                var stored = state.Find(disk.Path);
                if (stored is null)
                {
                    // Also at the account level (next to the space folders): it never syncs, so it is unsynced.
                    AddFiles(disk.Path);
                    continue;
                }
                if (disk.IsFolder)
                {
                    // Also folders never opened (or whose listing was abandoned): a user may have written into them.
                    Walk(disk.Path);
                }
                else if (stored.ItemId is not null && (disk.Size != stored.LocalSize || disk.ModifiedTicksUtc != stored.LocalMtime
                    || (!fs.IsInSync(disk.Path) && !fs.IsOnlineOnly(disk.Path))))
                {
                    result.Add(disk.Path);
                }
            }
        }

        // A file, or every file below a folder.
        void AddFiles(string path)
        {
            if (fs.GetEntry(path) is not { } e || IgnoreRules.IsIgnored(RelPath.Name(e.Path))) return;
            if (!e.IsFolder)
            {
                result.Add(e.Path);
                return;
            }
            foreach (var child in fs.GetChildren(path)) AddFiles(child.Path);
        }
    }
}
