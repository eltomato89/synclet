using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Core.Hosting;

/// <summary>A space as the platform shows it: the space and its unique display name (<c>SpaceNames.Assign</c>).</summary>
public sealed record SpaceView(SyncSpace Space, string DisplayName);

/// <summary>
/// One change of the local mirror caused by the server. <see cref="Old"/> null = new item, <see cref="New"/> null =
/// removed (with its whole subtree: descendants are not reported separately), both set = changed or moved.
/// </summary>
public sealed record ItemChange(ItemRecord? Old, ItemRecord? New);

/// <summary>
/// The platform side of the sync core (Cloud Files on Windows, FUSE on Linux). Called after the state database
/// committed the reported state, never with an empty list. Calls may come from any thread; they are made in commit
/// order while the mirror is still locked, so a callback must return quickly and must not wait for a
/// <c>MirrorSync</c> call (start such work asynchronously instead).
/// </summary>
public interface ISyncHost
{
    /// <summary>The space list or a space's name, status or write access changed. Holds every space, in account order.</summary>
    void OnSpacesChanged(IReadOnlyList<SpaceView> spaces);

    /// <summary>Items of listed folders changed on the server.</summary>
    void OnRemoteChanged(IReadOnlyList<ItemChange> changes);
}
