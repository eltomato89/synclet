using Synclet.Sync.Core.Api;

namespace Synclet.Sync.Core.Tests.Fakes;

/// <summary>
/// Passes every call to a <see cref="FakeSyncServer"/>; <see cref="AfterChanges"/> runs after a <c>/changes</c> page
/// was computed and before it is returned, so a test can hold a drain with already fetched (soon stale) data.
/// </summary>
public sealed class HoldingApi(FakeSyncServer inner) : ISyncApi
{
    public Func<string, ChangesPage, Task>? AfterChanges { get; set; }

    /// <summary>Awaited before an upload is passed on, with the caller's progress (to report and hold).</summary>
    public Func<IProgress<long>?, Task>? BeforeUpload { get; set; }

    /// <summary>The <c>If-Match</c> of every <c>PATCH</c> and <c>DELETE</c>, e.g. <c>patch d_0002 t…</c>.</summary>
    public List<string> IfMatches { get; } = [];

    public async Task<ChangesPage> GetChangesAsync(string spaceId, string cursor, CancellationToken ct = default)
    {
        var page = await inner.GetChangesAsync(spaceId, cursor, ct);
        if (AfterChanges is { } hook) await hook(spaceId, page);
        return page;
    }

    public Task<SyncAccount> GetAccountAsync(CancellationToken ct = default) => inner.GetAccountAsync(ct);
    public Task<SyncItem> GetItemAsync(string id, CancellationToken ct = default) => inner.GetItemAsync(id, ct);
    public Task<ChildrenPage> ListChildrenAsync(string id, string? pageToken, CancellationToken ct = default) =>
        inner.ListChildrenAsync(id, pageToken, ct);
    public Task<string> GetCursorAsync(string spaceId, CancellationToken ct = default) => inner.GetCursorAsync(spaceId, ct);
    public Task<long> DownloadAsync(string id, Stream destination, long offset, long? length, string? ifRange,
        IProgress<long>? progress, CancellationToken ct = default) =>
        inner.DownloadAsync(id, destination, offset, length, ifRange, progress, ct);
    public Task<SyncItem> ReplaceContentAsync(string id, string ifMatch, Stream content, long length,
        DateTimeOffset? modifiedAt, IProgress<long>? progress, CancellationToken ct = default) =>
        inner.ReplaceContentAsync(id, ifMatch, content, length, modifiedAt, progress, ct);
    public async Task<SyncItem> UploadNewAsync(string parentId, string name, Stream content, long length,
        DateTimeOffset? modifiedAt, string onConflict, IProgress<long>? progress, CancellationToken ct = default)
    {
        if (BeforeUpload is { } hook) await hook(progress);
        return await inner.UploadNewAsync(parentId, name, content, length, modifiedAt, onConflict, progress, ct);
    }
    public Task<SyncItem> CreateFolderAsync(string parentId, string name, string onConflict, CancellationToken ct = default) =>
        inner.CreateFolderAsync(parentId, name, onConflict, ct);
    public Task<SyncItem> PatchItemAsync(string id, string? name, string? parentId, string? ifMatch, CancellationToken ct = default)
    {
        lock (IfMatches) IfMatches.Add($"patch {id} {ifMatch ?? "-"}");
        return inner.PatchItemAsync(id, name, parentId, ifMatch, ct);
    }

    public Task DeleteItemAsync(string id, string? ifMatch, CancellationToken ct = default)
    {
        lock (IfMatches) IfMatches.Add($"delete {id} {ifMatch ?? "-"}");
        return inner.DeleteItemAsync(id, ifMatch, ct);
    }
    public Task UnregisterCurrentDeviceAsync(CancellationToken ct = default) => inner.UnregisterCurrentDeviceAsync(ct);
}
