using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Placeholders.Tests;

/// <summary>
/// The runtime's writing side in memory. Like the runtime, each write updates the mirror (<see cref="FakeAccountView"/>)
/// and reports the change to <see cref="Host"/> before it returns. Records every call as text.
/// </summary>
public sealed class FakeAccountActions(FakeAccountView view) : IAccountActions
{
    private int _next;

    public List<string> Calls { get; } = [];
    public List<UploadRequest> Uploads { get; } = [];
    public ISyncHost? Host { get; set; }
    /// <summary>Returns an exception to throw for a call (by its text), or null.</summary>
    public Func<string, Exception?>? Fail { get; set; }

    public event Action<UploadResult>? UploadCompleted;

    public void EnqueueUpload(UploadRequest request)
    {
        Record(request.ItemId is null ? $"Upload {request.Key}" : $"Upload {request.Key} {request.ItemId} {request.BaseEtag}");
        Uploads.Add(request);
    }

    public Task<ItemRecord> CreateFolderAsync(string parentId, string name, CancellationToken ct = default)
    {
        Record($"CreateFolder {parentId} {name}");
        var item = new ItemRecord($"n{++_next}", SpaceOf(parentId), parentId, name, true, 0, null, "e1", null, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, new SyncCapabilities(), true);
        view.Items[item.Id] = item;
        Host?.OnRemoteChanged([new ItemChange(null, item)]);
        return Task.FromResult(item);
    }

    public Task<ItemRecord> MoveAsync(string id, string? newParentId, string? newName, CancellationToken ct = default)
    {
        Record($"Move {id} {newParentId ?? "-"} {newName ?? "-"}");
        var old = view.Items[id];
        var moved = old with { ParentId = newParentId ?? old.ParentId, Name = newName ?? old.Name, SpaceId = SpaceOf(newParentId ?? old.ParentId!) };
        view.Items[id] = moved;
        Host?.OnRemoteChanged([new ItemChange(old, moved)]);
        return Task.FromResult(moved);
    }

    public Task DeleteAsync(string id, CancellationToken ct = default)
    {
        Record($"Delete {id}");
        if (view.Items.Remove(id, out var old)) Host?.OnRemoteChanged([new ItemChange(old, null)]);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Finishes <paramref name="request"/> as <paramref name="item"/> (stored in the mirror and reported to the host
    /// first, as the runtime does), optionally with a conflict copy that is reported as a new remote item.
    /// </summary>
    public void Complete(UploadRequest request, ItemRecord item, ItemRecord? conflictCopy = null)
    {
        var changes = new List<ItemChange>();
        changes.Add(new ItemChange(view.Items.GetValueOrDefault(item.Id), item));
        view.Items[item.Id] = item;
        if (conflictCopy is not null)
        {
            view.Items[conflictCopy.Id] = conflictCopy;
            changes.Add(new ItemChange(null, conflictCopy));
        }
        Host?.OnRemoteChanged(changes);
        UploadCompleted?.Invoke(new UploadResult(request, ToSync(item), conflictCopy is null ? null : ToSync(conflictCopy),
            conflictCopy is null ? null : item.Id));
    }

    public string NextId() => $"n{++_next}";

    private void Record(string call)
    {
        Calls.Add(call);
        if (Fail?.Invoke(call) is { } e) throw e;
    }

    private string SpaceOf(string parentId) =>
        view.Spaces.FirstOrDefault(s => s.Space.RootId == parentId)?.Space.Id
        ?? view.Items.GetValueOrDefault(parentId)?.SpaceId
        ?? SyncIds.PersonalSpace;

    public static SyncItem ToSync(ItemRecord r) => new()
    {
        Id = r.Id,
        ParentId = r.ParentId,
        Type = r.IsFolder ? SyncIds.Folder : SyncIds.File,
        Kind = r.IsFolder ? SyncIds.Folder : SyncIds.File,
        Name = r.Name,
        Size = r.Size,
        Version = r.Version,
        Etag = r.Etag,
        ContentEtag = r.ContentEtag,
        CreatedAt = r.CreatedAt,
        ModifiedAt = r.ModifiedAt,
        Capabilities = r.Capabilities,
        SpaceId = r.SpaceId,
    };
}
