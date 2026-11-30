namespace Synclet.Sync.Core.Accounts;

/// <summary>
/// Platform credential store for device tokens (Windows Credential Manager, Secret Service), keyed by
/// <see cref="Account.Key"/>.
/// </summary>
public interface ITokenVault
{
    /// <summary>The stored token, or null.</summary>
    Task<string?> GetAsync(string key);

    /// <summary>Stores or replaces the token; throws when the store refuses.</summary>
    Task SetAsync(string key, string token);

    /// <summary>Removes the token; no error when there is none.</summary>
    Task DeleteAsync(string key);
}
