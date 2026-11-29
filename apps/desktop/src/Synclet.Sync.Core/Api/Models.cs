namespace Synclet.Sync.Core.Api;

/// <summary>A space of the signed-in account (<c>GET /account</c>). Kind is "personal" or a shared kind.</summary>
public sealed record SyncSpace(string Id, string Kind, string Name, string RootId, bool CanWrite, string? Status)
{
    /// <summary>False while the space's storage is not mounted on the server (<c>status: "missing"</c>).</summary>
    public bool IsAvailable => Status != "missing";
}
