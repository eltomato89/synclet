namespace Synclet.Sync.Core.Api;

/// <summary>Persists resumable tus upload locations so an interrupted upload can continue after a restart.</summary>
public interface ITusStateStore
{
    string? Get(string key);
    void Set(string key, string location, long length, DateTimeOffset modifiedAt);
    void Remove(string key);
}
