using System.Collections.Concurrent;
using Synclet.Sync.Core.Accounts;

namespace Synclet.Sync.Core.Tests.Fakes;

/// <summary>Token vault in memory; <see cref="FailOnSet"/> simulates a credential store that refuses to write.</summary>
public sealed class MemoryVault : ITokenVault
{
    public ConcurrentDictionary<string, string> Tokens { get; } = new();

    public bool FailOnSet { get; set; }

    public Task<string?> GetAsync(string key) =>
        Task.FromResult(Tokens.TryGetValue(key, out var token) ? token : null);

    public Task SetAsync(string key, string token)
    {
        if (FailOnSet) throw new IOException("credential store unavailable");
        Tokens[key] = token;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key)
    {
        Tokens.TryRemove(key, out _);
        return Task.CompletedTask;
    }
}
