namespace Synclet.Sync.Core.Accounts;

/// <summary>A signed-in account of this device. The device token lives in the <see cref="ITokenVault"/>.</summary>
/// <param name="Key">Account key = <c>SyncAccount.organizationId</c> (<c>&lt;serverId&gt;:&lt;userId&gt;</c>).</param>
/// <param name="Key16">First 16 hex characters of <c>sha256(Key)</c>: local directory name (<see cref="AccountStore.Key16"/>).</param>
/// <param name="Origin">Server origin.</param>
/// <param name="Slug">The username.</param>
/// <param name="DeviceName">Name of this device at the server (also used for conflict copies).</param>
/// <param name="AddedAt">First sign-in of this account on this device; kept across re-logins.</param>
public sealed record Account(string Key, string Key16, Uri Origin, string UserId, string Slug,
    string DisplayName, string DeviceName, DateTimeOffset AddedAt);
