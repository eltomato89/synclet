using Synclet.Sync.Core.Api;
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

    /// <summary>Drops a queued upload whose file was replaced (a running one still finishes).</summary>
    void CancelUpload(string key) { }

    Task<ItemRecord> CreateFolderAsync(string parentId, string name, CancellationToken ct = default);

    /// <summary>Renames and/or moves an item; null leaves that part unchanged.</summary>
    Task<ItemRecord> MoveAsync(string id, string? newParentId, string? newName, CancellationToken ct = default);

    /// <summary>Moves an item (with its subtree) to the trash of its space.</summary>
    Task DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// An upload finished (on any thread). Contract: raised synchronously inside the upload queue's <c>completed</c>
    /// callback, before the queue row is removed, and after the runtime applied the result to its mirror (and reported
    /// it as a remote change). <see cref="LocalChangeProcessor"/> relies on this to tell a finished request from one the
    /// queue dropped.
    /// </summary>
    event Action<UploadResult>? UploadCompleted;

    /// <summary>
    /// The upload queue gave a request up (a permanent error such as 403, or retries exhausted); its entry leaves the
    /// queue. Contract: raised synchronously inside the queue's <c>failed</c> callback (on any thread), and not when a
    /// newer request of the same key had replaced the entry before. <see cref="LocalChangeProcessor"/> forgets the
    /// request, releases its claim and reports it; the local file is never changed.
    /// </summary>
    event Action<UploadRequest, SyncApiException>? UploadFailed { add { } remove { } }
}
