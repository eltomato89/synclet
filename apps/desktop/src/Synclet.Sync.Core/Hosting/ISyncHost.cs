using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Core.Hosting;

/// <summary>A space as the platform shows it: the space and its unique display name (<c>SpaceNames.Assign</c>).</summary>
public sealed record SpaceView(SyncSpace Space, string DisplayName);

/// <summary>
/// One change of the local mirror. <see cref="Old"/> null = new item, <see cref="New"/> null = removed (with its whole
/// subtree: descendants are not reported separately), both set = changed or moved.
/// </summary>
/// <param name="Local">
/// True when the change is this client's own write coming back (<c>MirrorSync.ApplyAsync</c>: a created folder, a
/// move or rename, a delete, a finished upload or its conflict copy). The platform already holds that state on disk:
/// it updates its placeholder metadata (id, etag, version) only and must not dehydrate, download or overwrite the
/// local file. Exception: after an upload conflict the server's version of the target is reported with
/// <see cref="Local"/> false, because the platform must fetch it (<c>UploadResult.ServerVersionOf</c>). Before it
/// reloads that server version, the platform must check that the local file is unchanged (mtime and size against
/// what it uploaded); otherwise a newer local save would be overwritten.
/// </param>
public sealed record ItemChange(ItemRecord? Old, ItemRecord? New, bool Local = false);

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

    /// <summary>
    /// Items of listed folders changed: on the server (drains, listings) or through this client's own writes
    /// (<see cref="ItemChange.Local"/>; content of local changes must not be replaced, see there).
    /// Returning means the platform took them (applied, or durably remembered to apply): remote changes whose call
    /// threw or did not return before the process ended are reported again at the next start, from the state before to
    /// the then current one, so applying a change twice must be harmless.
    /// </summary>
    void OnRemoteChanged(IReadOnlyList<ItemChange> changes);
}
