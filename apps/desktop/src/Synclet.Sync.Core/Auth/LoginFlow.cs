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
/// Browser sign-in and sign-out of an account, in the order of SyncletKit's <c>AccountManager</c>: the device token
/// is the only credential kept; the login session is ended right after the registration.
/// </summary>
public sealed class LoginFlow
{
    private static readonly TimeSpan BestEffortTimeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient _http;
    private readonly AccountStore _accounts;
    private readonly ITokenVault _vault;
    private readonly TimeProvider _time;

    /// <param name="http">Shared client without <c>BaseAddress</c>; not disposed here.</param>
    public LoginFlow(HttpClient http, AccountStore accounts, ITokenVault vault, TimeProvider time)
    {
        _http = http;
        _accounts = accounts;
        _vault = vault;
        _time = time;
    }

    /// <summary>
    /// PKCE → <paramref name="openBrowser"/> with the login page → code on the loopback redirect → tokens → device
    /// registration → <c>GET /account</c> with the device token (fallback: the registration's account) → store the
    /// device token (on failure the device is unregistered again and the error rethrown) → sign the account's
    /// previous device token out (best effort, 3 s) → end the login session → store the account.
    /// </summary>
    /// <exception cref="LoginException">The browser's return carried a wrong state, an error or no code.</exception>
    /// <exception cref="SyncApiException">A server call failed.</exception>
    public async Task<Account> SignInAsync(Uri origin, string? loginHint, LoginOptions options, Func<Uri, Task> openBrowser,
        CancellationToken ct)
    {
        var auth = new AuthClient(_http, origin, _time);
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
            registration = await auth.RegisterDeviceAsync(tokens.AccessToken, DeviceNameOrFallback(options), options.Platform,
                options.AppVersion, InstallationId.From(options.InstallationRawId), ct).ConfigureAwait(false);
            remote = await StoreDeviceTokenAsync(origin, registration, ct).ConfigureAwait(false);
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
            remote.Slug, remote.DisplayName, deviceName, existing?.AddedAt ?? _time.GetUtcNow());
        _accounts.Save(account);
        return account;
    }

    /// <summary>
    /// Signs the account out: <c>DELETE /devices/current</c> (best effort, 3 s, also when offline), then removes token,
    /// account and its state directory.
    /// </summary>
    public async Task SignOutAsync(Account account, CancellationToken ct)
    {
        var token = await _vault.GetAsync(account.Key).ConfigureAwait(false);
        if (token != null) await UnregisterBestEffortAsync(account.Origin, token, ct).ConfigureAwait(false);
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
    private async Task<SyncAccount> StoreDeviceTokenAsync(Uri origin, DeviceRegistration registration, CancellationToken ct)
    {
        string key;
        string? previousToken;
        Uri previousOrigin;
        SyncAccount remote;
        try
        {
            var device = new SyncApiClient(_http, origin, registration.Token, _time);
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
            previousToken = await _vault.GetAsync(key).ConfigureAwait(false);
            previousOrigin = _accounts.Load().FirstOrDefault(a => a.Key == key)?.Origin ?? origin;
            await _vault.SetAsync(key, registration.Token).ConfigureAwait(false);
        }
        catch
        {
            // The token is not kept: do not leave an orphaned device behind.
            await UnregisterBestEffortAsync(origin, registration.Token, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        // Only now that the new token is stored: the server may already have revoked the previous one (same
        // installationId, §2.2) – that is fine.
        if (previousToken != null && previousToken != registration.Token)
            await UnregisterBestEffortAsync(previousOrigin, previousToken, ct).ConfigureAwait(false);
        return remote;
    }

    /// <summary><c>DELETE /devices/current</c> with <paramref name="token"/>, at most 3 s; every failure is ignored.</summary>
    private async Task UnregisterBestEffortAsync(Uri origin, string token, CancellationToken ct)
    {
        try
        {
            using var timeout = new CancellationTokenSource(BestEffortTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            await new SyncApiClient(_http, origin, token, _time).UnregisterCurrentDeviceAsync(linked.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SyncApiException or OperationCanceledException)
        {
            // Best effort.
        }
    }
}
