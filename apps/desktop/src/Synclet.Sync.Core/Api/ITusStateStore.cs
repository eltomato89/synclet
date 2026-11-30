namespace Synclet.Sync.Core.Api;

/// <summary>
/// Remembers created tus uploads across restarts so an interrupted upload resumes from the server's offset.
/// Implemented by the local state database; <see cref="InMemoryTusStateStore"/> is the volatile default.
/// </summary>
public interface ITusStateStore
{
    /// <summary>The stored upload location (path-only or absolute) for <paramref name="key"/>, or null.</summary>
    string? Get(string key);

    void Set(string key, string location, long length, DateTimeOffset modifiedAt);

    void Remove(string key);
}

/// <summary>State that lives only as long as the process.</summary>
public sealed class InMemoryTusStateStore : ITusStateStore
{
    private readonly Dictionary<string, string> _locations = [];

    public string? Get(string key)
    {
        lock (_locations) return _locations.GetValueOrDefault(key);
    }

    public void Set(string key, string location, long length, DateTimeOffset modifiedAt)
    {
        lock (_locations) _locations[key] = location;
    }

    public void Remove(string key)
    {
        lock (_locations) _locations.Remove(key);
    }
}
