using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Placeholders;

/// <summary>
/// The writing side of an account's sync runtime that local changes go through (<c>SyncAccountRuntime</c>; fakes in
/// tests). Each call updates the runtime's mirror from the server response, so the change also comes back to the
/// <see cref="PlaceholderEngine"/> as a remote change.
/// </summary>
public interface IAccountActions
{
    /// <summary>Queues an upload (persistent; a newer request with the same key replaces a pending one).</summary>
    void EnqueueUpload(UploadRequest request);

    Task<ItemRecord> CreateFolderAsync(string parentId, string name, CancellationToken ct = default);

    /// <summary>Renames and/or moves an item; null leaves that part unchanged.</summary>
    Task<ItemRecord> MoveAsync(string id, string? newParentId, string? newName, CancellationToken ct = default);

    /// <summary>Moves an item (with its subtree) to the trash of its space.</summary>
    Task DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>An upload finished (on any thread).</summary>
    event Action<UploadResult>? UploadCompleted;
}
