namespace Synclet.Sync.Windows;

/// <summary>One remote entry as the Cloud Files provider shows it: identity, name and metadata.</summary>
/// <param name="Id">Server ID; stored as the placeholder identity (UTF-8).</param>
/// <param name="Name">File name inside its folder (already mapped to a valid Windows name).</param>
public sealed record PlaceholderInfo(
    string Id,
    string Name,
    bool IsFolder,
    long Size,
    DateTimeOffset ModifiedAt,
    DateTimeOffset CreatedAt,
    bool ReadOnly);

/// <summary>Where the Cloud Files provider gets folder contents and file data from.</summary>
public interface IContentSource
{
    /// <summary>Children of a folder. <paramref name="folderId"/> is <see cref="CloudFilesProvider.RootId"/> for the sync root.</summary>
    Task<IReadOnlyList<PlaceholderInfo>> ChildrenAsync(string folderId, CancellationToken ct);

    /// <summary>
    /// Writes up to <paramref name="length"/> bytes of the file starting at <paramref name="offset"/> to
    /// <paramref name="dest"/>; returns the number of bytes written.
    /// </summary>
    Task<long> ReadAsync(string id, Stream dest, long offset, long length, CancellationToken ct);
}
