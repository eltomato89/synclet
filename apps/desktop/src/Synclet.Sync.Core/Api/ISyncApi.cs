namespace Synclet.Sync.Core.Api;

/// <summary>
/// The Sync API v1 as the sync engine uses it, authenticated with the device token. Every failure is a
/// <see cref="SyncApiException"/>; cancellation through <c>ct</c> throws <see cref="OperationCanceledException"/>.
/// </summary>
public interface ISyncApi
{
    /// <summary><c>GET /account</c>.</summary>
    Task<SyncAccount> GetAccountAsync(CancellationToken ct = default);

    /// <summary><c>GET /items/:id</c>.</summary>
    Task<SyncItem> GetItemAsync(string id, CancellationToken ct = default);

    /// <summary><c>GET /items/:id/children</c>, 500 per page; null <paramref name="pageToken"/> = first page.</summary>
    Task<ChildrenPage> ListChildrenAsync(string id, string? pageToken, CancellationToken ct = default);

    /// <summary><c>GET /cursor</c> of a space (<see cref="SyncIds.PersonalSpace"/> or the space uuid).</summary>
    Task<string> GetCursorAsync(string spaceId, CancellationToken ct = default);

    /// <summary>
    /// <c>GET /changes</c> of a space since <paramref name="cursor"/>, 500 per page. Entries with an unknown
    /// <c>op</c> are dropped. <c>410 cursor_expired</c> means: re-enumerate the space.
    /// </summary>
    Task<ChangesPage> GetChangesAsync(string spaceId, string cursor, CancellationToken ct = default);

    /// <summary>
    /// <c>GET /items/:id/content</c> into <paramref name="destination"/>, from <paramref name="offset"/>
    /// (<paramref name="length"/> bytes, or to the end). <paramref name="ifRange"/> (the known content etag)
    /// makes the server answer with the whole file when it changed. Returns the number of bytes written.
    /// When the server answers <c>200</c> instead of <c>206</c>:
    /// <list type="bullet">
    /// <item>bounded range (<paramref name="length"/> set): nothing is written; throws <see cref="SyncApiException"/>
    /// with status 200 and code <see cref="SyncErrorCodes.RangeIgnored"/> (not transient). The content changed
    /// (or the server ignores <c>Range</c>): refetch the item's metadata.</item>
    /// <item>open-ended resume (<paramref name="offset"/> &gt; 0, no length): <paramref name="destination"/> is
    /// emptied and the whole file written from position 0. Such a resume needs a seekable destination
    /// (<see cref="ArgumentException"/> before any request otherwise).</item>
    /// </list>
    /// </summary>
    Task<long> DownloadAsync(string id, Stream destination, long offset, long? length, string? ifRange,
        IProgress<long>? progress, CancellationToken ct = default);

    /// <summary><c>PUT /items/:id/content</c> with exactly <paramref name="length"/> bytes of <paramref name="content"/>.</summary>
    Task<SyncItem> ReplaceContentAsync(string id, string ifMatch, Stream content, long length, DateTimeOffset? modifiedAt,
        IProgress<long>? progress, CancellationToken ct = default);

    /// <summary><c>POST /items/upload</c> with exactly <paramref name="length"/> bytes of <paramref name="content"/>.</summary>
    Task<SyncItem> UploadNewAsync(string parentId, string name, Stream content, long length, DateTimeOffset? modifiedAt,
        string onConflict, IProgress<long>? progress, CancellationToken ct = default);

    /// <summary><c>POST /items</c> with <c>type: "folder"</c>.</summary>
    Task<SyncItem> CreateFolderAsync(string parentId, string name, string onConflict, CancellationToken ct = default);

    /// <summary><c>PATCH /items/:id</c>: rename and/or move (null = unchanged).</summary>
    Task<SyncItem> PatchItemAsync(string id, string? name, string? parentId, string? ifMatch, CancellationToken ct = default);

    /// <summary><c>DELETE /items/:id</c> (to the space's trash).</summary>
    Task DeleteItemAsync(string id, string? ifMatch, CancellationToken ct = default);

    /// <summary><c>DELETE /devices/current</c>: sign-out, revokes the device token.</summary>
    Task UnregisterCurrentDeviceAsync(CancellationToken ct = default);
}
