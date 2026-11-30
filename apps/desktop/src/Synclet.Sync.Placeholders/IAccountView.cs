using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Placeholders;

/// <summary>The reading side of an account's sync runtime that the placeholder engine needs (fakes in tests).</summary>
public interface IAccountView
{
    /// <summary>The children of a folder or space root; lists it on the server on first access (<c>MirrorSync</c>).</summary>
    Task<IReadOnlyList<ItemRecord>> ListChildrenAsync(string folderId, CancellationToken ct = default);

    /// <summary>The stored children of a folder; never asks the server (safe under a lock).</summary>
    IReadOnlyList<ItemRecord> GetChildren(string folderId);

    /// <summary>A stored item, or null.</summary>
    ItemRecord? GetItem(string id);

    /// <summary>True when the item or one of its ancestors is pinned (<c>PinManager</c>).</summary>
    bool IsPinned(string id);

    /// <summary>The account's spaces with their display names (<c>MirrorSync</c>).</summary>
    IReadOnlyList<SpaceView> GetSpaceViews();
}
