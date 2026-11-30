using Synclet.Sync.Placeholders;

namespace Synclet.Sync.Windows;

/// <summary>Where the Cloud Files provider gets folder contents and file data from.</summary>
public interface IContentSource
{
    /// <summary>Children of a folder. <paramref name="folderId"/> is <see cref="CloudFilesProvider.RootId"/> for the sync root.</summary>
    Task<IReadOnlyList<PlaceholderInfo>> ChildrenAsync(string folderId, CancellationToken ct);

    /// <summary>
    /// The listing <see cref="ChildrenAsync"/> returned went to Windows (TRANSFER_PLACEHOLDERS): <paramref name="created"/>
    /// exist on disk now, <paramref name="failed"/> were not created. <paramref name="populated"/>: Windows marked the
    /// folder fully populated (it will not ask again). Not called when <see cref="ChildrenAsync"/> failed. Runs on a
    /// background thread and must not throw.
    /// </summary>
    void ListingCompleted(string folderId, IReadOnlyList<PlaceholderInfo> created, IReadOnlyList<PlaceholderInfo> failed,
        bool populated)
    {
    }

    /// <summary>
    /// Writes up to <paramref name="length"/> bytes of the file starting at <paramref name="offset"/> to
    /// <paramref name="dest"/>; returns the number of bytes written.
    /// </summary>
    Task<long> ReadAsync(string id, Stream dest, long offset, long length, CancellationToken ct);
}
