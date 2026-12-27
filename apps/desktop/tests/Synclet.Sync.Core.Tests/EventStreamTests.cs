using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

public class EventStreamTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    /// <summary>Jitter factor exactly 1.0, so delays are the nominal ones.</summary>
    private sealed class MiddleRandom : Random
    {
        public override double NextDouble() => 0.5;
    }

    private readonly StubHttpHandler _stub = new();
    private readonly TrackingTimeProvider _time = new(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
    private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
    private readonly Channel<object> _out = Channel.CreateUnbounded<object>();
    private Task? _pump;

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        if (_pump != null) await _pump.WaitAsync(Guard, Ct);
        _cts.Dispose();
    }

    private void Start(Random? random = null)
    {
        var stream = new EventStream(new HttpClient(_stub), new Uri("https://files.example.com/"), "syd_token", _time,
            random ?? new MiddleRandom());
        _pump = Task.Run(async () =>
        {
            try
            {
                await foreach (var e in stream.RunAsync(_cts.Token)) _out.Writer.TryWrite(e);
                _out.Writer.TryWrite("done");
            }
            catch (Exception ex)
            {
                _out.Writer.TryWrite(ex);
            }
        }, Ct);
    }

    private async Task<object> NextAsync() => await _out.Reader.ReadAsync(Ct).AsTask().WaitAsync(Guard, Ct);

    private async Task<T> NextAsync<T>() => Assert.IsType<T>(await NextAsync());

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Minute = TimeSpan.FromSeconds(60);

    private Task TimerAsync(TimeSpan due) => _time.WaitForTimerAsync(due, Ct);

    private ChannelStream Sse(Action<HttpResponseMessage>? configure = null)
    {
        var body = new ChannelStream();
        _stub.Respond(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            configure?.Invoke(res);
            return res;
        });
        return body;
    }

    private Task AwaitRequestsAsync(int count) => _stub.WaitForRequestsAsync(count, Ct);

    // ---- Parser ----

    private static IReadOnlyList<SseEvent> Parse(string text)
    {
        var parser = new SseParser();
        return parser.Feed(Encoding.UTF8.GetBytes(text));
    }

    [Fact]
    public void Parser_reads_event_and_data_blocks_and_ignores_comments()
    {
        var events = Parse(": ping\n\nevent: changes\ndata: {\"space\":\"personal\"}\nid: 7\n\nevent: account\ndata: {}\n\n");
        Assert.Equal([new SseEvent("changes", "{\"space\":\"personal\"}"), new SseEvent("account", "{}")], events);
    }

    [Fact]
    public void Parser_joins_multiline_data_and_accepts_crlf_and_cr()
    {
        Assert.Equal([new SseEvent("x", "a\nb")], Parse("event: x\r\ndata: a\r\ndata:b\r\n\r\n"));
        Assert.Equal([new SseEvent("x", "a")], Parse("event: x\rdata: a\r\r"));
    }

    [Fact]
    public void Parser_handles_chunks_split_anywhere_including_inside_crlf()
    {
        var bytes = Encoding.UTF8.GetBytes("event: x\r\ndata: ä\r\n\r\n");
        var parser = new SseParser();
        var events = new List<SseEvent>();
        foreach (var b in bytes) events.AddRange(parser.Feed([b]));
        Assert.Equal([new SseEvent("x", "ä")], events);
    }

    [Fact]
    public void Parser_keeps_retry_and_ignores_malformed_retry()
    {
        var parser = new SseParser();
        parser.Feed("retry: 5000\n\n"u8);
        Assert.Equal(5000, parser.RetryMilliseconds);
        parser.Feed("retry: soon\n\n"u8);
        Assert.Equal(5000, parser.RetryMilliseconds);
    }

    [Fact]
    public void Parser_flags_line_above_one_MiB()
    {
        var parser = new SseParser();
        parser.Feed(new byte[SseParser.MaxLineBytes]);
        Assert.False(parser.LineTooLong);
        parser.Feed("x"u8);
        Assert.True(parser.LineTooLong);
    }

    [Fact]
    public void Parser_flags_an_event_whose_data_lines_add_up_to_too_much()
    {
        var parser = new SseParser();
        var line = System.Text.Encoding.UTF8.GetBytes("data: " + new string('x', SseParser.MaxLineBytes / 4) + "\n");
        for (var i = 0; i < 3; i++) parser.Feed(line);
        Assert.Single(parser.Feed("\n"u8)); // a finished event does not count for the next one
        for (var i = 0; i < 3; i++) parser.Feed(line);
        Assert.False(parser.LineTooLong);
        for (var i = 0; i < 2; i++) parser.Feed(line);
        Assert.True(parser.LineTooLong);
        Assert.Empty(parser.Feed("\n"u8));
    }

    [Fact]
    public void Parser_flags_an_endless_run_of_empty_data_lines()
    {
        var parser = new SseParser();
        var lines = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("data\n", 100_000)));
        for (var i = 0; i < 11 && !parser.LineTooLong; i++) parser.Feed(lines);
        Assert.True(parser.LineTooLong);
    }

    // ---- Policy ----

    [Fact]
    public void Backoff_doubles_from_1s_to_60s_with_20_percent_jitter()
    {
        var policy = new ReconnectPolicy(new Random(42));
        double[] nominal = [1, 2, 4, 8, 16, 32, 60, 60, 60];
        foreach (var n in nominal)
        {
            var delay = policy.Next(new ReconnectOutcome()).TotalSeconds;
            Assert.InRange(delay, n * 0.8 - 1e-6, Math.Min(60, n * 1.2) + 1e-6);
        }
    }

    [Fact]
    public void Backoff_resets_after_60s_connected()
    {
        var policy = new ReconnectPolicy(new MiddleRandom());
        for (var i = 0; i < 4; i++) policy.Next(new ReconnectOutcome());
        Assert.Equal(TimeSpan.FromSeconds(16), policy.Next(new ReconnectOutcome(OpenFor: TimeSpan.FromSeconds(59))));
        Assert.Equal(TimeSpan.FromSeconds(1), policy.Next(new ReconnectOutcome(OpenFor: TimeSpan.FromSeconds(60))));
        Assert.Equal(TimeSpan.FromSeconds(2), policy.Next(new ReconnectOutcome()));
    }

    [Fact]
    public void Slow_outcome_backs_off_to_max_and_stays_there()
    {
        var policy = new ReconnectPolicy(new Random(1));
        var delay = policy.Next(new ReconnectOutcome(Slow: true));
        Assert.InRange(delay.TotalSeconds, 48, 60);
        Assert.InRange(policy.Next(new ReconnectOutcome()).TotalSeconds, 48, 60);
    }

    [Fact]
    public void Retry_after_longer_than_max_wins_and_retry_field_is_lower_bound_capped_at_60s()
    {
        var policy = new ReconnectPolicy(new MiddleRandom());
        Assert.Equal(TimeSpan.FromSeconds(120),
            policy.Next(new ReconnectOutcome(Slow: true, RetryAfter: TimeSpan.FromSeconds(120))));
        policy = new ReconnectPolicy(new MiddleRandom());
        Assert.Equal(TimeSpan.FromSeconds(30), policy.Next(new ReconnectOutcome(ServerRetry: TimeSpan.FromSeconds(30))));
        Assert.Equal(TimeSpan.FromSeconds(2), policy.Next(new ReconnectOutcome(ServerRetry: TimeSpan.FromMilliseconds(10))));
        Assert.Equal(TimeSpan.FromSeconds(60), policy.Next(new ReconnectOutcome(ServerRetry: TimeSpan.FromHours(1))));
    }

    [Fact]
    public void Retry_after_is_capped_at_one_hour()
    {
        var policy = new ReconnectPolicy(new MiddleRandom());
        Assert.Equal(TimeSpan.FromHours(1), policy.Next(new ReconnectOutcome(Slow: true, RetryAfter: TimeSpan.FromDays(400))));
    }

    // ---- Stream ----

    /// <summary>The stream waits exactly <paramref name="delay"/> before request number <paramref name="next"/>.</summary>
    private async Task ExpectReconnectAfterAsync(TimeSpan delay, int next)
    {
        await TimerAsync(delay);
        _time.Advance(delay - TimeSpan.FromMilliseconds(1));
        Assert.Equal(next - 1, _stub.Requests.Count);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await AwaitRequestsAsync(next);
    }

    [Fact]
    public async Task Events_are_translated_and_request_is_authenticated()
    {
        var body = Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        body.Send("event: hello\ndata: {\"cursor\":\"12\",\"cursors\":{\"personal\":\"12\",\"s1\":34}}\n\n");
        var hello = await NextAsync<SyncEvent.Hello>();
        Assert.Equal("12", hello.Cursor);
        Assert.Equal("12", hello.Cursors["personal"]);
        Assert.Equal("34", hello.Cursors["s1"]);
        body.Send(": ping\n\nevent: changes\ndata: {\"space\":\"s1\",\"cursor\":\"35\"}\n\nevent: account\ndata: {}\n\nevent: future\ndata: 1\n\n");
        Assert.Equal(new SyncEvent.Changes("s1", "35"), await NextAsync());
        await NextAsync<SyncEvent.AccountChanged>();

        Assert.Equal("https://files.example.com/api/sync/v1/events", _stub.Last.Uri.ToString());
        Assert.Equal("Bearer syd_token", _stub.Last.Header("Authorization"));
        Assert.Contains("text/event-stream", _stub.Last.Header("Accept"));
    }

    [Fact]
    public async Task Clean_end_reconnects_after_the_first_delay()
    {
        var first = Sse();
        Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        first.End();
        var gone = await NextAsync<SyncEvent.Disconnected>();
        Assert.Null(gone.Error);
        await ExpectReconnectAfterAsync(Second, 2);
        await NextAsync<SyncEvent.Connected>();
    }

    [Fact]
    public async Task Silence_for_60s_reconnects()
    {
        Sse();
        Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        await TimerAsync(Minute);
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(_out.Reader.TryRead(out _));

        _time.Advance(Second);
        var gone = await NextAsync<SyncEvent.Disconnected>();
        Assert.IsType<TimeoutException>(gone.Error);
        await ExpectReconnectAfterAsync(Second, 2);
    }

    [Fact]
    public async Task A_ping_keeps_the_connection_alive()
    {
        var body = Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        for (var i = 0; i < 4; i++)
        {
            await TimerAsync(Minute);          // the watchdog of the read that is waiting now
            _time.Advance(TimeSpan.FromSeconds(30));
            body.Send(": ping\n\n");          // re-arms the watchdog
        }
        await TimerAsync(Minute);
        Assert.Single(_stub.Requests);
        Assert.False(_out.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Backoff_resets_when_the_connection_stayed_open_for_60s()
    {
        var a = Sse();
        var b = Sse();
        Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        await TimerAsync(Minute);
        _time.Advance(TimeSpan.FromSeconds(30));
        a.Send(": ping\n\n");
        await TimerAsync(Minute);
        _time.Advance(TimeSpan.FromSeconds(31));
        a.End();
        await NextAsync<SyncEvent.Disconnected>();
        await ExpectReconnectAfterAsync(Second, 2);
        await NextAsync<SyncEvent.Connected>();

        // The second one dies at once: the next delay is 2 s (the sequence restarted, it is not at 1 s again).
        b.End();
        await NextAsync<SyncEvent.Disconnected>();
        await ExpectReconnectAfterAsync(TimeSpan.FromSeconds(2), 3);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Http_404_and_429_back_off_to_max(HttpStatusCode status)
    {
        _stub.Respond(status, "{\"statusCode\":" + (int)status + ",\"code\":\"rate_limited\"}");
        Sse();
        Start();
        var gone = await NextAsync<SyncEvent.Disconnected>();
        Assert.IsType<SyncApiException>(gone.Error);
        await ExpectReconnectAfterAsync(Minute, 2);
    }

    [Fact]
    public async Task Http_429_with_longer_Retry_After_waits_that_long()
    {
        _stub.Respond(HttpStatusCode.TooManyRequests, "{\"code\":\"rate_limited\"}",
            configure: r => r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120)));
        Sse();
        Start();
        await NextAsync<SyncEvent.Disconnected>();
        await ExpectReconnectAfterAsync(TimeSpan.FromSeconds(120), 2);
    }

    [Fact]
    public async Task Error_response_whose_body_stalls_is_dropped_after_60s()
    {
        var stalled = new ChannelStream();
        _stub.Respond(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StreamContent(stalled) });
        Sse();
        Start();
        await stalled.ReadStarted.WaitAsync(Guard, Ct);   // the header watchdog is gone, the body watchdog runs
        await TimerAsync(Minute);
        _time.Advance(Minute);
        var gone = await NextAsync<SyncEvent.Disconnected>();
        Assert.IsType<TimeoutException>(gone.Error);
        await ExpectReconnectAfterAsync(Second, 2);
    }

    [Fact]
    public async Task Non_event_stream_response_backs_off_to_max()
    {
        _stub.Respond(HttpStatusCode.OK, "<html>proxy</html>", "text/html");
        Sse();
        Start();
        await NextAsync<SyncEvent.Disconnected>();
        await ExpectReconnectAfterAsync(Minute, 2);
    }

    [Fact]
    public async Task Bye_too_many_streams_backs_off_to_max()
    {
        var body = Sse();
        Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        body.Send("event: bye\ndata: {\"reason\":\"too_many_streams\"}\n\n");
        Assert.Equal(new SyncEvent.Bye("too_many_streams"), await NextAsync());
        await NextAsync<SyncEvent.Disconnected>();
        await ExpectReconnectAfterAsync(Minute, 2);
    }

    [Fact]
    public async Task Bye_server_shutdown_uses_normal_backoff()
    {
        var body = Sse();
        Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        body.Send("event: bye\ndata: {\"reason\":\"server_shutdown\"}\n\n");
        Assert.Equal(new SyncEvent.Bye("server_shutdown"), await NextAsync());
        await NextAsync<SyncEvent.Disconnected>();
        await ExpectReconnectAfterAsync(Second, 2);
    }

    [Fact]
    public async Task Unauthorized_with_code_stops_the_stream()
    {
        _stub.Respond(HttpStatusCode.Unauthorized, "{\"statusCode\":401,\"message\":\"x\",\"code\":\"device_revoked\"}");
        Start();
        var error = Assert.IsType<SyncApiException>(await NextAsync());
        Assert.True(error.IsAuthFailure);
        Assert.True(error.IsDeviceRevoked);
        Assert.Single(_stub.Requests);
    }

    [Fact]
    public async Task Unauthorized_without_body_code_is_a_proxy_and_backs_off_to_max()
    {
        _stub.Respond(HttpStatusCode.Unauthorized, "<html>login</html>", "text/html");
        Sse();
        Start();
        await NextAsync<SyncEvent.Disconnected>();
        await ExpectReconnectAfterAsync(Minute, 2);
    }

    [Fact]
    public async Task Retry_field_is_lower_bound_capped_at_60s()
    {
        var body = Sse();
        Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        body.Send("retry: 20000\n\n");
        body.End();
        await NextAsync<SyncEvent.Disconnected>();
        await ExpectReconnectAfterAsync(TimeSpan.FromSeconds(20), 2);
    }

    [Fact]
    public async Task Retry_field_survives_reconnects()
    {
        var first = Sse();
        var second = Sse();
        Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        first.Send("retry: 20000\n\n");
        first.End();
        await NextAsync<SyncEvent.Disconnected>();
        await ExpectReconnectAfterAsync(TimeSpan.FromSeconds(20), 2);
        await NextAsync<SyncEvent.Connected>();

        second.End();   // no retry: on this stream; the earlier value still applies
        await NextAsync<SyncEvent.Disconnected>();
        await ExpectReconnectAfterAsync(TimeSpan.FromSeconds(20), 3);
    }

    [Fact]
    public async Task Overlong_line_drops_the_connection_and_backs_off_to_max()
    {
        var body = Sse();
        Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        body.Send(new byte[SseParser.MaxLineBytes + 1].Select(_ => (byte)'a').ToArray());
        var gone = await NextAsync<SyncEvent.Disconnected>();
        Assert.NotNull(gone.Error);
        await ExpectReconnectAfterAsync(Minute, 2);
    }

    [Fact]
    public async Task Transport_error_reports_disconnect_and_reconnects()
    {
        var body = Sse();
        Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        body.Break(new IOException("reset"));
        var gone = await NextAsync<SyncEvent.Disconnected>();
        Assert.IsType<IOException>(gone.Error);
        await ExpectReconnectAfterAsync(Second, 2);
    }

    [Fact]
    public async Task Cancellation_ends_the_sequence_without_exception()
    {
        Sse();
        Start();
        await NextAsync<SyncEvent.Connected>();
        await _cts.CancelAsync();
        Assert.Equal("done", await NextAsync());
    }
}
