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
    /// <summary>Keys the (persistent) queue holds.</summary>
    public HashSet<string> Queued { get; } = new(StringComparer.Ordinal);

    /// <summary>How often <see cref="IsQueued"/> was asked.</summary>
    public int IsQueuedCalls { get; private set; }

    public bool IsQueued(string key)
    {
        IsQueuedCalls++;
        return Queued.Contains(key);
    }
    public ISyncHost? Host { get; set; }
    /// <summary>Returns an exception to throw for a call (by its text), or null.</summary>
    public Func<string, Exception?>? Fail { get; set; }

    public event Action<UploadResult>? UploadCompleted;
    public event Action<UploadRequest, SyncApiException>? UploadFailed;

    /// <summary>When set, <see cref="CreateFolderAsync"/> waits for it (a round blocked in a server call).</summary>
    public TaskCompletionSource? HoldCreateFolder { get; set; }

    public void EnqueueUpload(UploadRequest request)
    {
        Record(request.ItemId is null ? $"Upload {request.Key}" : $"Upload {request.Key} {request.ItemId} {request.BaseEtag}");
        Uploads.Add(request);
        Queued.Add(request.Key);
    }

    public void CancelUpload(string key) => Queued.Remove(key);

    public Task<ItemRecord> CreateFolderAsync(string parentId, string name, CancellationToken ct = default)
    {
        Record($"CreateFolder {parentId} {name}");
        return HoldCreateFolder is { } hold ? CreateFolderAfterAsync(hold.Task, parentId, name) : Task.FromResult(NewFolder(parentId, name));
    }

    private async Task<ItemRecord> CreateFolderAfterAsync(Task hold, string parentId, string name)
    {
        await hold.ConfigureAwait(false);
        return NewFolder(parentId, name);
    }

    private ItemRecord NewFolder(string parentId, string name)
    {
        var item = new ItemRecord($"n{++_next}", SpaceOf(parentId), parentId, name, true, 0, null, "e1", null, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, new SyncCapabilities(), true);
        view.Items[item.Id] = item;
        Host?.OnRemoteChanged([new ItemChange(null, item)]);
        return item;
    }

    public Task<ItemRecord> MoveAsync(string id, string? newParentId, string? newName, CancellationToken ct = default)
    {
        Record($"Move {id} {newParentId ?? "-"} {newName ?? "-"}");
        var old = view.Items[id];
        var moved = old with { ParentId = newParentId ?? old.ParentId, Name = newName ?? old.Name, SpaceId = SpaceOf(newParentId ?? old.ParentId!) };
        if (moved.SpaceId == old.SpaceId)
        {
            view.Items[id] = moved;
            Host?.OnRemoteChanged([new ItemChange(old, moved)]);
            return Task.FromResult(moved);
        }
        // Another space: the server reports a delete of the subtree in the old space and upserts in the new one.
        var subtree = new List<ItemRecord> { old };
        for (var i = 0; i < subtree.Count; i++)
            subtree.AddRange(view.Items.Values.Where(c => c.ParentId == subtree[i].Id));
        var changes = subtree.Select(o => new ItemChange(o, null)).ToList();
        foreach (var o in subtree)
        {
            var now = o.Id == id ? moved : o with { SpaceId = moved.SpaceId };
            view.Items[o.Id] = now;
            changes.Add(new ItemChange(null, now));
        }
        Host?.OnRemoteChanged(changes);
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
    /// first, as the runtime does), optionally with a conflict copy that is reported as a new remote item. With
    /// <paramref name="superseded"/> a newer request of the key is queued: no reload is asked for after a conflict, and
    /// the key stays queued. <paramref name="uploadedMtime"/>: the file's time (UTC ticks) when it was uploaded.
    /// </summary>
    public void Complete(UploadRequest request, ItemRecord item, ItemRecord? conflictCopy = null, bool superseded = false,
        long? uploadedMtime = null)
    {
        if (!superseded) Queued.Remove(request.Key);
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
            conflictCopy is null || superseded ? null : item.Id)
        {
            LocalModifiedAt = uploadedMtime is { } ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null,
        });
    }

    /// <summary>The queue gives <paramref name="request"/> up (synchronously, as the runtime does) and drops its key.</summary>
    public void FailUpload(UploadRequest request, SyncApiException error)
    {
        Queued.Remove(request.Key);
        UploadFailed?.Invoke(request, error);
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
