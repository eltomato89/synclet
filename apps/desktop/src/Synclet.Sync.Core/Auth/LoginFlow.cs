using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;

namespace Synclet.Sync.Core.Auth;

/// <summary>Platform facts of the sign-in.</summary>
/// <param name="ClientId">OAuth client: <c>linux</c> or <c>windows</c>.</param>
/// <param name="Platform">Device platform: <c>linux</c> or <c>windows</c>.</param>
/// <param name="AppVersion">Cut to 40 characters.</param>
/// <param name="DeviceName">Cut to 100 characters; empty → <c>"Linux"</c> / <c>"Windows"</c>.</param>
/// <param name="InstallationRawId">MachineGuid / <c>/etc/machine-id</c>; hashed with <see cref="InstallationId.From"/>.</param>
public sealed record LoginOptions(string ClientId, string Platform, string AppVersion, string DeviceName, string InstallationRawId);

/// <summary>
/// The account at the address just signed in to is already stored with another address (<see cref="Existing"/>), and the
/// user did not choose to sign that account in again. Nothing was registered, stored or revoked.
/// </summary>
public sealed class AccountAtOtherAddressException(Account existing)
    : Exception($"{existing.Slug} is already signed in at {existing.Origin.Authority}.")
{
    public Account Existing { get; } = existing;
}

/// <summary>
/// Browser sign-in and sign-out of an account, in the order of SyncletKit's <c>AccountManager</c>: the device token
/// is the only credential kept; the login session is ended right after the registration.
/// </summary>
public sealed class LoginFlow
{
    private static readonly TimeSpan BestEffortTimeout = TimeSpan.FromSeconds(3);

    private readonly Func<Uri, string?, HttpClient> _http;
    private readonly AccountStore _accounts;
    private readonly ITokenVault _vault;
    private readonly TimeProvider _time;

    /// <summary>With the clients of <see cref="SyncHttp.For"/>.</summary>
    public LoginFlow(AccountStore accounts, ITokenVault vault, TimeProvider time)
        : this(SyncHttp.For, accounts, vault, time)
    {
    }

    /// <param name="http">The client for an origin and the certificate accepted for it; not disposed here.</param>
    internal LoginFlow(Func<Uri, string?, HttpClient> http, AccountStore accounts, ITokenVault vault, TimeProvider time)
    {
        _http = http;
        _accounts = accounts;
        _vault = vault;
        _time = time;
    }

    /// <summary>
    /// PKCE → <paramref name="openBrowser"/> with the login page → code on the loopback redirect → tokens →
    /// <c>GET /account</c> with the login session (an account stored with another address ends the sign-in here, see
    /// <paramref name="signInAgainKey"/>; the registration would already revoke its device token when it is the same
    /// server) → device registration → <c>GET /account</c> with the device token (fallback: the registration's account) → store the
    /// device token (on failure the device is unregistered again and the error rethrown) → sign the account's
    /// previous device token out (best effort, 3 s) → end the login session → store the account.
    /// </summary>
    /// <param name="certificateSha256">
    /// The certificate the user accepted for <paramref name="origin"/> (<see cref="SyncHttp.CheckCertificateAsync"/>); stored
    /// with the account. Null: only what the system trusts. The browser does not know it and shows its own warning.
    /// </param>
    /// <param name="signInAgainKey"><see cref="Account.Key"/> of the account the user signs in again; null adds one. Only this
    /// account may move to another address.</param>
    /// <exception cref="AccountAtOtherAddressException">The account is stored with another address.</exception>
    /// <exception cref="ArgumentException">Plain http to another device.</exception>
    /// <exception cref="LoginException">The browser's return carried a wrong state, an error or no code.</exception>
    /// <exception cref="SyncApiException">A server call failed.</exception>
    public async Task<Account> SignInAsync(Uri origin, string? loginHint, LoginOptions options, Func<Uri, Task> openBrowser,
        CancellationToken ct, string? certificateSha256 = null, string? signInAgainKey = null)
    {
        if (ServerUrl.IsUnencrypted(origin)) throw new HttpsRequiredException("Plain http is only allowed for this device; use https.", nameof(origin));
        var http = _http(origin, certificateSha256);
        var auth = new AuthClient(http, origin, _time);
        var (verifier, challenge, state) = Pkce.Create();

        string code;
        string redirectUri;
        await using (var receiver = LoopbackReceiver.Start())
        {
            redirectUri = receiver.RedirectUri;
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Listen before the browser opens, so an instant redirect is not missed.
            var wait = receiver.WaitForCodeAsync(state, waitCts.Token);
            try
            {
                await openBrowser(auth.AuthorizeUri(options.ClientId, redirectUri, challenge, state, loginHint)).ConfigureAwait(false);
            }
            catch
            {
                await waitCts.CancelAsync().ConfigureAwait(false);
                try { await wait.ConfigureAwait(false); } catch (Exception e) when (e is OperationCanceledException or LoginException) { }
                throw;
            }
            code = await wait.ConfigureAwait(false);
        }

        var tokens = await auth.ExchangeCodeAsync(code, verifier, options.ClientId, redirectUri, ct).ConfigureAwait(false);

        DeviceRegistration registration;
        SyncAccount remote;
        try
        {
            var signedIn = await new SyncApiClient(http, origin, tokens.AccessToken, _time).GetAccountAsync(ct).ConfigureAwait(false);
            Stored(signedIn.OrganizationId, origin, signInAgainKey);
            registration = await auth.RegisterDeviceAsync(tokens.AccessToken, DeviceNameOrFallback(options), options.Platform,
                options.AppVersion, InstallationId.From(options.InstallationRawId), ct).ConfigureAwait(false);
            remote = await StoreDeviceTokenAsync(http, origin, registration, signInAgainKey, ct).ConfigureAwait(false);
        }
        catch
        {
            // The login session is not needed whatever happened after the exchange.
            await auth.EndSessionAsync(tokens.RefreshToken, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        await auth.EndSessionAsync(tokens.RefreshToken, CancellationToken.None).ConfigureAwait(false);

        var existing = _accounts.Load().FirstOrDefault(a => a.Key == remote.OrganizationId);
        var deviceName = string.IsNullOrEmpty(registration.Device.Name)
            ? AuthClient.Truncate(DeviceNameOrFallback(options), AuthClient.MaxDeviceName)
            : registration.Device.Name;
        var account = new Account(remote.OrganizationId, AccountStore.Key16(remote.OrganizationId), origin, remote.UserId,
            remote.Slug, remote.DisplayName, deviceName, existing?.AddedAt ?? _time.GetUtcNow(),
            certificateSha256, FolderOrigin(existing, origin));
        _accounts.Save(account);
        return account;
    }

    /// <summary>
    /// The stored account <paramref name="key"/>, or null. A server that merely claims to be the account's gets neither
    /// its token, state nor folder: at another address it must be the account the user signs in again.
    /// </summary>
    private Account? Stored(string key, Uri origin, string? signInAgainKey)
    {
        var existing = _accounts.Load().FirstOrDefault(a => a.Key == key);
        if (existing is not null && signInAgainKey != key && !ServerUrl.SameOrigin(existing.Origin, origin))
            throw new AccountAtOtherAddressException(existing);
        return existing;
    }

    /// <summary>The sync folder stays when the account moves to another address.</summary>
    private static Uri? FolderOrigin(Account? existing, Uri origin)
    {
        if (existing is null) return null;
        if (ServerUrl.SameOrigin(existing.Origin, origin)) return existing.FolderOrigin;
        var first = existing.FolderOrigin ?? existing.Origin;
        return ServerUrl.SameOrigin(first, origin) ? null : first;
    }

    /// <summary>
    /// Signs the account out: <c>DELETE /devices/current</c> (best effort, 3 s, also when offline), then removes token,
    /// account and its state directory.
    /// </summary>
    public async Task SignOutAsync(Account account, CancellationToken ct)
    {
        var token = await _vault.GetAsync(account.Key).ConfigureAwait(false);
        if (token != null)
            await UnregisterBestEffortAsync(_http(account.Origin, account.CertificateSha256), account.Origin, token, ct).ConfigureAwait(false);
        await _vault.DeleteAsync(account.Key).ConfigureAwait(false);
        _accounts.Remove(account.Key);
    }

    /// <summary>
    /// <c>"Linux"</c> / <c>"Windows"</c> for an empty name (the server needs 1–100 characters), the same fallback
    /// as conflict copies.
    /// </summary>
    private static string DeviceNameOrFallback(LoginOptions options) =>
        !string.IsNullOrWhiteSpace(options.DeviceName) ? options.DeviceName.Trim()
        : string.Equals(options.Platform, "windows", StringComparison.OrdinalIgnoreCase) ? "Windows" : "Linux";

    /// <summary>
    /// Fetches the account, stores the new device token and signs a previous one of the same account out. Whatever
    /// fails (also cancellation) before the token is stored unregisters the new device again, so no orphan stays.
    /// </summary>
    private async Task<SyncAccount> StoreDeviceTokenAsync(HttpClient http, Uri origin, DeviceRegistration registration,
        string? signInAgainKey, CancellationToken ct)
    {
        string key;
        string? previousToken;
        Account? previous;
        SyncAccount remote;
        try
        {
            var device = new SyncApiClient(http, origin, registration.Token, _time);
            try
            {
                // Authoritative for spaces; the registration's copy is the fallback.
                remote = await device.GetAccountAsync(ct).ConfigureAwait(false);
            }
            catch (SyncApiException)
            {
                remote = registration.Account;
            }

            key = remote.OrganizationId;
            previous = Stored(key, origin, signInAgainKey); // again: this answer may name another account
            previousToken = await _vault.GetAsync(key).ConfigureAwait(false);
            await _vault.SetAsync(key, registration.Token).ConfigureAwait(false);
        }
        catch
        {
            // The token is not kept: do not leave an orphaned device behind.
            await UnregisterBestEffortAsync(http, origin, registration.Token, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        // Only now that the new token is stored: the server may already have revoked the previous one (same
        // installationId, §2.2) – that is fine.
        if (previousToken != null && previousToken != registration.Token)
        {
            // At the origin it belongs to, with the certificate just accepted when that is the same one.
            var previousOrigin = previous?.Origin ?? origin;
            var client = ServerUrl.SameOrigin(previousOrigin, origin) ? http : _http(previousOrigin, previous?.CertificateSha256);
            await UnregisterBestEffortAsync(client, previousOrigin, previousToken, ct).ConfigureAwait(false);
        }
        return remote;
    }

    /// <summary><c>DELETE /devices/current</c> with <paramref name="token"/>, at most 3 s; every failure is ignored.</summary>
    private async Task UnregisterBestEffortAsync(HttpClient http, Uri origin, string token, CancellationToken ct)
    {
        try
        {
            using var timeout = new CancellationTokenSource(BestEffortTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            await new SyncApiClient(http, origin, token, _time).UnregisterCurrentDeviceAsync(linked.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SyncApiException or OperationCanceledException)
        {
            // Best effort.
        }
    }
}
