using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;

namespace Synclet.Desktop.UI.Services;

/// <summary>
/// What the UI needs of an account's <see cref="SyncAccountRuntime"/> (faked in tests). <see cref="StatusChanged"/>
/// is raised on any thread; the view models marshal it through <see cref="IUiDispatcher"/>.
/// </summary>
public interface IAccountRuntimeView
{
    SyncStatus Status { get; }

    event Action<SyncStatus>? StatusChanged;

    Task<IReadOnlyList<ItemRecord>> ListChildrenAsync(string folderId, CancellationToken ct = default);

    IReadOnlyList<ItemRecord> GetChildren(string folderId);

    Task PinAsync(string itemId, CancellationToken ct = default);

    void Unpin(string itemId);

    /// <summary>True when the item or one of its ancestors is pinned.</summary>
    bool IsPinned(string id);

    IReadOnlyList<SpaceView> GetSpaceViews();
}

/// <summary>The <see cref="IAccountRuntimeView"/> of a real runtime.</summary>
public sealed class SyncAccountRuntimeView(SyncAccountRuntime runtime) : IAccountRuntimeView
{
    public SyncAccountRuntime Runtime { get; } = runtime;

    public SyncStatus Status => Runtime.Status;

    public event Action<SyncStatus>? StatusChanged
    {
        add => Runtime.StatusChanged += value;
        remove => Runtime.StatusChanged -= value;
    }

    public Task<IReadOnlyList<ItemRecord>> ListChildrenAsync(string folderId, CancellationToken ct = default) =>
        Runtime.ListChildrenAsync(folderId, ct);

    public IReadOnlyList<ItemRecord> GetChildren(string folderId) => Runtime.GetChildren(folderId);

    public Task PinAsync(string itemId, CancellationToken ct = default) => Runtime.PinAsync(itemId, ct);

    public void Unpin(string itemId) => Runtime.Unpin(itemId);

    public bool IsPinned(string id) => Runtime.IsPinned(id);

    public IReadOnlyList<SpaceView> GetSpaceViews() => Runtime.GetSpaceViews();
}
