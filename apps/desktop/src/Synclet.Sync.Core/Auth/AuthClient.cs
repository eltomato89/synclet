using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Synclet.Sync.Core.Api;

namespace Synclet.Sync.Core.Auth;

/// <summary>Tokens of <c>POST /api/auth/app/token</c>. Neither is stored: the device token replaces both.</summary>
public sealed record AppTokens(string AccessToken, string RefreshToken);

/// <summary>
/// The app-login routes (<c>/api/auth/app/*</c>, SYNC_API §2.1), the device registration (§2.2) and the end of the
/// login session. Errors are <see cref="SyncApiException"/>s.
/// </summary>
public sealed class AuthClient
{
    /// <summary>Server limits of the registration (JavaScript string length = UTF-16 units).</summary>
    public const int MaxDeviceName = 100;
    public const int MaxAppVersion = 40;

    private static readonly TimeSpan EndSessionTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly Uri _origin;
    private readonly TimeProvider _time;

    /// <param name="http">Shared client without <c>BaseAddress</c>; not disposed here.</param>
    /// <param name="origin">Server origin, see <see cref="ServerUrl.Normalize"/>.</param>
    /// <param name="time">Clock of the logout timeout; default <see cref="TimeProvider.System"/>.</param>
    public AuthClient(HttpClient http, Uri origin, TimeProvider? time = null)
    {
        _http = http;
        _origin = origin;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// <c>&lt;origin&gt;/app-login?client_id=…&amp;redirect_uri=…&amp;code_challenge=…&amp;code_challenge_method=S256&amp;state=…</c>
    /// (<c>&amp;login_hint=…</c> when given).
    /// </summary>
    public Uri AuthorizeUri(string clientId, string redirectUri, string challenge, string state, string? loginHint)
    {
        var query = new StringBuilder()
            .Append("client_id=").Append(Uri.EscapeDataString(clientId))
            .Append("&redirect_uri=").Append(Uri.EscapeDataString(redirectUri))
            .Append("&code_challenge=").Append(Uri.EscapeDataString(challenge))
            .Append("&code_challenge_method=S256")
            .Append("&state=").Append(Uri.EscapeDataString(state));
        if (!string.IsNullOrWhiteSpace(loginHint)) query.Append("&login_hint=").Append(Uri.EscapeDataString(loginHint.Trim()));
        return new UriBuilder(_origin) { Path = "/app-login", Query = query.ToString(), Fragment = "" }.Uri;
    }

    /// <summary><c>POST /api/auth/app/token</c> <c>{ code, codeVerifier, clientId, redirectUri }</c>.</summary>
    public async Task<AppTokens> ExchangeCodeAsync(string code, string verifier, string clientId, string redirectUri,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_origin, "/api/auth/app/token"))
        {
            Content = JsonContent.Create(new TokenRequest(code, verifier, clientId, redirectUri), AuthJsonContext.Default.TokenRequest),
        };
        var res = await SendJsonAsync(req, AuthJsonContext.Default.TokenResponse, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(res.AccessToken) || string.IsNullOrEmpty(res.RefreshToken))
            throw new SyncApiException(0, null, "The token response has no tokens.", null, null);
        return new AppTokens(res.AccessToken, res.RefreshToken);
    }

    /// <summary>
    /// <c>POST /api/sync/v1/devices</c> with the access token → device token (shown once) + account. Name and version
    /// are cut to 100 / 40 UTF-16 units at a character boundary.
    /// </summary>
    public async Task<DeviceRegistration> RegisterDeviceAsync(string accessToken, string name, string platform,
        string appVersion, string? installationId, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_origin, "/api/sync/v1/devices"))
        {
            Content = JsonContent.Create(
                new RegisterDeviceRequest(Truncate(name, MaxDeviceName), platform, Truncate(appVersion, MaxAppVersion), installationId),
                AuthJsonContext.Default.RegisterDeviceRequest),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await SendJsonAsync(req, SyncJsonContext.Default.DeviceRegistration, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>POST /api/auth/logout</c> with <c>Cookie: synclet_refresh=…</c>: ends the login session the app no longer
    /// needs (§2.1 step 5). Best effort: at most 5 s, every failure (also cancellation) is ignored.
    /// </summary>
    public async Task EndSessionAsync(string refreshToken, CancellationToken ct = default)
    {
        try
        {
            using var timeout = new CancellationTokenSource(EndSessionTimeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_origin, "/api/auth/logout"));
            req.Headers.TryAddWithoutValidation("Cookie", "synclet_refresh=" + refreshToken);
            using var res = await _http.SendAsync(req, linked.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            // Best effort: the session expires on its own after 30 days.
        }
    }

    /// <summary>
    /// Longest prefix of whole characters (text elements, so surrogate pairs and combining marks stay together)
    /// within <paramref name="utf16Units"/> UTF-16 units – the server counts JavaScript string length.
    /// </summary>
    public static string Truncate(string text, int utf16Units)
    {
        if (text.Length <= utf16Units) return text;
        var length = 0;
        while (length < text.Length)
        {
            var next = StringInfo.GetNextTextElementLength(text, length);
            if (length + next > utf16Units) break;
            length += next;
        }
        return text[..length];
    }

    private async Task<T> SendJsonAsync<T>(HttpRequestMessage req, JsonTypeInfo<T> type, CancellationToken ct)
    {
        HttpResponseMessage res;
        try
        {
            res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw SyncApiException.Transport(e);
        }
        catch (HttpRequestException e)
        {
            throw SyncApiException.Transport(e);
        }

        using (res)
        {
            if (!res.IsSuccessStatusCode) throw await SyncApiException.FromResponseAsync(res, _time, ct).ConfigureAwait(false);
            try
            {
                return await res.Content.ReadFromJsonAsync(type, ct).ConfigureAwait(false)
                    ?? throw new SyncApiException(res.StatusCode, null, "Empty response body.", null, null);
            }
            catch (Exception e) when (e is JsonException or HttpRequestException or IOException)
            {
                throw SyncApiException.Transport(e);
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw SyncApiException.Transport(e);
            }
        }
    }
}

internal sealed record TokenRequest(string Code, string CodeVerifier, string ClientId, string RedirectUri);

internal sealed record TokenResponse(string? AccessToken, string? RefreshToken);

internal sealed record RegisterDeviceRequest(string Name, string Platform, string AppVersion, string? InstallationId);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TokenRequest))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(RegisterDeviceRequest))]
internal sealed partial class AuthJsonContext : JsonSerializerContext;
