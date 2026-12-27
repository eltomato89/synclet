using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Synclet.Sync.Core.Api;

/// <summary>What <see cref="EventStream"/> reports (SYNC_API §5a). Events are wake-up hints, never data.</summary>
public abstract record SyncEvent
{
    /// <summary>First event of a stream: drain every space. <c>Cursors</c> maps space id to its head.</summary>
    public sealed record Hello(string Cursor, IReadOnlyDictionary<string, string> Cursors) : SyncEvent;

    /// <summary>New journal entries in <c>Space</c> (<c>personal</c> or a uuid): drain its <c>/changes</c>.</summary>
    public sealed record Changes(string Space, string Cursor) : SyncEvent;

    /// <summary>The space list or rights changed: reload <c>/account</c>.</summary>
    public sealed record AccountChanged : SyncEvent;

    /// <summary>The server ends the stream (<c>too_many_streams</c>, <c>unauthorized</c>, <c>server_shutdown</c>, …).</summary>
    public sealed record Bye(string Reason) : SyncEvent;

    /// <summary>The connection is open (a valid event-stream response arrived).</summary>
    public sealed record Connected : SyncEvent;

    /// <summary>The connection ended or could not be opened; the stream reconnects by itself. Null: clean end.</summary>
    public sealed record Disconnected(Exception? Error) : SyncEvent;
}

/// <summary>One parsed server-sent event.</summary>
public sealed record SseEvent(string Name, string Data);

/// <summary>
/// Incremental parser of the SSE wire format (UTF-8; LF, CR or CRLF line ends). Comment lines, <c>id:</c> and
/// unknown fields are ignored, <c>retry:</c> is kept in <see cref="RetryMilliseconds"/>. A line above
/// <see cref="MaxLineBytes"/>, or an event whose data lines add up to more, sets <see cref="LineTooLong"/>; the caller drops the connection.
/// </summary>
public sealed class SseParser
{
    public const int MaxLineBytes = 1 << 20;

    private readonly List<byte> _line = [];
    private readonly StringBuilder _data = new();
    private string _name = "";
    private bool _hasData;
    private bool _skipLf;

    public bool LineTooLong { get; private set; }

    /// <summary>The last valid <c>retry:</c> value, if any.</summary>
    public long? RetryMilliseconds { get; private set; }

    /// <summary>Feeds bytes; returns the events completed by them.</summary>
    public IReadOnlyList<SseEvent> Feed(ReadOnlySpan<byte> bytes)
    {
        var events = new List<SseEvent>();
        foreach (var b in bytes)
        {
            if (LineTooLong) break;
            if (_skipLf)
            {
                _skipLf = false;
                if (b == (byte)'\n') continue;
            }
            if (b is (byte)'\n' or (byte)'\r')
            {
                _skipLf = b == (byte)'\r';
                if (EndLine() is { } e) events.Add(e);
                else if (_data.Length > MaxLineBytes) LineTooLong = true;
            }
            else if (_line.Count >= MaxLineBytes)
            {
                LineTooLong = true;
            }
            else
            {
                _line.Add(b);
            }
        }
        return events;
    }

    private SseEvent? EndLine()
    {
        var line = Encoding.UTF8.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_line));
        _line.Clear();

        if (line.Length == 0)
        {
            var e = _hasData || _name.Length > 0 ? new SseEvent(_name.Length > 0 ? _name : "message", _data.ToString()) : null;
            _name = "";
            _data.Clear();
            _hasData = false;
            return e;
        }
        if (line[0] == ':') return null;

        var colon = line.IndexOf(':');
        var field = colon < 0 ? line : line[..colon];
        var value = colon < 0 ? "" : line[(colon + 1)..];
        if (value.StartsWith(' ')) value = value[1..];

        switch (field)
        {
            case "event":
                _name = value;
                break;
            case "data":
                if (_hasData) _data.Append('\n');
                _data.Append(value);
                _hasData = true;
                break;
            case "retry":
                if (value.Length > 0 && value.All(char.IsAsciiDigit) && long.TryParse(value, out var ms)) RetryMilliseconds = ms;
                break;
        }
        return null;
    }
}

/// <summary>
/// Client of <c>GET /sync/v1/events</c> (SYNC_API §5a). <see cref="RunAsync"/> reconnects by itself (see
/// <see cref="ReconnectPolicy"/>) until the token is cancelled, which ends the sequence without an exception,
/// or the server rejects the token with a Sync API error body (401), which throws that
/// <see cref="SyncApiException"/> (<see cref="SyncApiException.IsAuthFailure"/>). 404, 429, a response that is
/// not <c>text/event-stream</c> and an over-long line back off to the maximum. A connection that delivers
/// nothing (no event, no ping) for 60 s is dropped. All waiting goes through the <see cref="TimeProvider"/>.
/// </summary>
public sealed class EventStream : Hosting.IEventSource
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Uri _url;
    private readonly string _token;
    private readonly TimeProvider _time;
    private readonly ReconnectPolicy _policy;
    // The last retry: value of any stream; it outlives reconnects.
    private long? _serverRetryMs;

    public EventStream(HttpClient http, Uri origin, string token, TimeProvider? time = null, Random? random = null)
    {
        _http = http;
        _url = new Uri(origin, "/api/sync/v1/events");
        _token = token;
        _time = time ?? TimeProvider.System;
        _policy = new ReconnectPolicy(random);
    }

    /// <summary>Per-connection facts the backoff needs; filled while the connection runs.</summary>
    private sealed class Attempt
    {
        public bool Slow;
        public TimeSpan? OpenFor;
        public TimeSpan? RetryAfter;
        public long? OpenedAt;
        public SseParser? Parser;
        public Exception? Error;
    }

    public async IAsyncEnumerable<SyncEvent> RunAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var attempt = new Attempt();
            var connection = Connect(attempt, ct).GetAsyncEnumerator(ct);
            try
            {
                while (true)
                {
                    SyncEvent next;
                    try
                    {
                        if (!await connection.MoveNextAsync().ConfigureAwait(false)) break;
                        next = connection.Current;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        yield break;
                    }
                    catch (SyncApiException e) when (e.IsAuthFailure)
                    {
                        throw;
                    }
                    catch (Exception e) when (e is HttpRequestException or IOException or TimeoutException
                                                  or OperationCanceledException or SyncApiException)
                    {
                        attempt.Error = e;
                        break;
                    }
                    yield return next;
                }
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested) yield break;
            if (attempt.OpenedAt is { } opened) attempt.OpenFor = _time.GetElapsedTime(opened);
            yield return new SyncEvent.Disconnected(attempt.Error);

            if (attempt.Parser?.RetryMilliseconds is { } seen) _serverRetryMs = seen;
            var delay = _policy.Next(new ReconnectOutcome(
                attempt.Slow, attempt.OpenFor, attempt.RetryAfter,
                _serverRetryMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null));
            try
            {
                await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
        }
    }

    private async IAsyncEnumerable<SyncEvent> Connect(Attempt attempt, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        HttpResponseMessage response;
        using (var idle = Watchdog(ct))
        {
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("No response from the event stream endpoint.");
            }
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                SyncApiException error;
                using (var idle = Watchdog(ct))
                {
                    try
                    {
                        error = await SyncApiException.FromResponseAsync(response, _time, idle.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException("The error response stalled.");
                    }
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    // Only the server's own rejection (error body with a code) means "sign in again".
                    if (error.Code != null && error.IsAuthFailure) throw error;
                    attempt.Slow = true;
                }
                else if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests)
                {
                    attempt.Slow = true;
                    attempt.RetryAfter = error.RetryAfter;
                }
                attempt.Error = error;
                yield break;
            }

            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                attempt.Slow = true;
                attempt.Error = new SyncApiException(response.StatusCode, null, "The response is not an event stream.", null, null);
                yield break;
            }

            attempt.OpenedAt = _time.GetTimestamp();
            yield return new SyncEvent.Connected();

            var parser = attempt.Parser = new SseParser();
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[8192];
            while (true)
            {
                int read;
                using (var idle = Watchdog(ct))
                {
                    try
                    {
                        read = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException("No event or ping for " + IdleTimeout.TotalSeconds + " s.");
                    }
                }
                if (read == 0) yield break;

                foreach (var e in parser.Feed(buffer.AsSpan(0, read)))
                {
                    if (Translate(e) is not { } translated) continue;
                    yield return translated;
                    if (translated is SyncEvent.Bye bye)
                    {
                        attempt.Slow = bye.Reason == "too_many_streams";
                        yield break;
                    }
                }
                if (parser.LineTooLong)
                {
                    attempt.Slow = true;
                    attempt.Error = new SyncApiException(response.StatusCode, null, "Event stream line too long.", null, null);
                    yield break;
                }
            }
        }
    }

    private IdleWatch Watchdog(CancellationToken ct) => new(IdleTimeout, _time, ct);

    /// <summary>A token that cancels after the idle timeout (on the injected clock) or with the caller's token.</summary>
    private sealed class IdleWatch : IDisposable
    {
        private readonly CancellationTokenSource _timeout;
        private readonly CancellationTokenRegistration _link;

        public IdleWatch(TimeSpan idle, TimeProvider time, CancellationToken ct)
        {
            _timeout = new CancellationTokenSource(idle, time);
            _link = ct.Register(static state => ((CancellationTokenSource)state!).Cancel(), _timeout);
        }

        public CancellationToken Token => _timeout.Token;

        public void Dispose()
        {
            _link.Dispose();
            _timeout.Dispose();
        }
    }

    private static SyncEvent? Translate(SseEvent e)
    {
        JsonElement fields = default;
        try
        {
            using var doc = JsonDocument.Parse(e.Data.Length == 0 ? "{}" : e.Data);
            fields = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // An unreadable payload is still a wake-up.
        }

        string Text(JsonElement source, string key) =>
            source.ValueKind == JsonValueKind.Object && source.TryGetProperty(key, out var v)
                ? v.ValueKind switch { JsonValueKind.String => v.GetString() ?? "", JsonValueKind.Number => v.GetRawText(), _ => "" }
                : "";

        switch (e.Name)
        {
            case "hello":
                var cursors = new Dictionary<string, string>();
                if (fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("cursors", out var map)
                    && map.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in map.EnumerateObject())
                        if (p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                            cursors[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText();
                }
                return new SyncEvent.Hello(Text(fields, "cursor"), cursors);
            case "changes":
                return new SyncEvent.Changes(Text(fields, "space"), Text(fields, "cursor"));
            case "account":
                return new SyncEvent.AccountChanged();
            case "bye":
                var reason = Text(fields, "reason");
                return new SyncEvent.Bye(reason.Length == 0 ? "unknown" : reason);
            default:
                return null;
        }
    }
}
