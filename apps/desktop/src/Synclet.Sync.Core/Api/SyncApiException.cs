using System.Net;
using System.Text.Json;

namespace Synclet.Sync.Core.Api;

/// <summary>
/// A failed Sync API call: an error response (status + stable <see cref="Code"/>, SYNC_API §1) or, with
/// <see cref="Status"/> 0, a transport error (connection, timeout, broken body). Cancellation through the
/// caller's token is never wrapped.
/// </summary>
public sealed class SyncApiException(
    HttpStatusCode status, string? code, string message, SyncItem? item, TimeSpan? retryAfter, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>HTTP status; 0 for a transport error.</summary>
    public HttpStatusCode Status { get; } = status;

    /// <summary>Stable error code from the JSON body; null without one (proxy pages, tus errors, transport).</summary>
    public string? Code { get; } = code;

    /// <summary>409 <c>name_conflict</c>: the existing sibling; 412 <c>conflict</c>: the current server state.</summary>
    public SyncItem? Item { get; } = item;

    /// <summary>From <c>Retry-After</c> (seconds or HTTP date).</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;

    public bool IsTransport => Status == 0;

    /// <summary>
    /// Worth retrying with backoff: transport errors, 423 (tus upload being published), 429, 507 and every
    /// other 5xx except <c>503 space_unavailable</c> (the space is shown as unavailable instead).
    /// </summary>
    public bool IsTransient => IsTransport
        || Status is HttpStatusCode.Locked or HttpStatusCode.TooManyRequests
        || ((int)Status >= 500 && !IsSpaceUnavailable);

    /// <summary>401 of any kind: the token is no longer accepted.</summary>
    public bool IsAuthFailure => Status == HttpStatusCode.Unauthorized;

    /// <summary>401 <c>device_revoked</c>: the client signs out and drops its local state.</summary>
    public bool IsDeviceRevoked => IsAuthFailure && Code == SyncErrorCodes.DeviceRevoked;

    /// <summary>503 <c>space_unavailable</c>: the item's space is not mounted on the server.</summary>
    public bool IsSpaceUnavailable => Status == HttpStatusCode.ServiceUnavailable && Code == SyncErrorCodes.SpaceUnavailable;

    public static SyncApiException Transport(Exception inner) => new(0, null, inner.Message, null, null, inner);

    /// <summary>Maps an error response (any non-success status) to an exception. Reads the body.</summary>
    internal static async Task<SyncApiException> FromResponseAsync(HttpResponseMessage res, TimeProvider time, CancellationToken ct)
    {
        ErrorBody? body = null;
        try
        {
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (text.TrimStart().StartsWith('{'))
                body = JsonSerializer.Deserialize(text, SyncJsonContext.Default.ErrorBody);
        }
        catch (JsonException)
        {
            // Not the Sync error format (e.g. a reverse proxy's error page): status only.
        }
        catch (Exception e) when (e is HttpRequestException or IOException
                                   || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Body broke off or timed out: status only.
        }

        var message = body?.MessageText ?? $"HTTP {(int)res.StatusCode} {res.ReasonPhrase}".TrimEnd();
        return new SyncApiException(res.StatusCode, body?.Code, message, body?.Item, ParseRetryAfter(res, time));
    }

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage res, TimeProvider time)
    {
        var header = res.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (header?.Date is { } date)
        {
            var wait = date - time.GetUtcNow();
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }
        return null;
    }
}
