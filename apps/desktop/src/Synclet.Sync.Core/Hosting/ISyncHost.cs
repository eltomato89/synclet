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
/// committed the reported state, never with an empty list. Callbacks run outside every <c>MirrorSync</c> lock, one at
/// a time and in commit order (on whichever thread delivers them), and may call back into <c>MirrorSync</c>, also
/// synchronously.
/// </summary>
public interface ISyncHost
{
    /// <summary>The space list or a space's name, status or write access changed. Holds every space, in account order.</summary>
    void OnSpacesChanged(IReadOnlyList<SpaceView> spaces);

    /// <summary>Items of listed folders changed on the server.</summary>
    void OnRemoteChanged(IReadOnlyList<ItemChange> changes);
}
