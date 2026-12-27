using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.State;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

public sealed class SyncHttpTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));

    private HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> inner) =>
        new(new InactivityTimeoutHandler(Limit, _time) { InnerHandler = new LambdaHandler(inner) }) { Timeout = Timeout.InfiniteTimeSpan };

    [Fact]
    public void Client_has_no_overall_timeout()
    {
        using var client = SyncHttp.CreateClient();
        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(30), SyncHttp.ConnectTimeout);
        Assert.Equal(Limit, SyncHttp.InactivityTimeout);
        Assert.Same(SyncHttp.Shared, SyncHttp.Shared);
    }

    /// <summary>A 307 would repeat the request, cookie and one-time code included, at whatever host it names.</summary>
    [Fact]
    public async Task Redirects_are_not_followed()
    {
        using var elsewhere = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        elsewhere.Start();
        using var server = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var answer = Task.Run(async () =>
        {
            using var connection = await server.AcceptTcpClientAsync(Ct);
            var stream = connection.GetStream();
            _ = await stream.ReadAsync(new byte[4096], Ct);
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 307 Temporary Redirect\r\n"
                + $"Location: http://127.0.0.1:{((IPEndPoint)elsewhere.LocalEndpoint).Port}/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), Ct);
        }, Ct);
        using var client = SyncHttp.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/api/auth/logout");
        req.Headers.TryAddWithoutValidation("Cookie", "synclet_refresh=x");

        using var res = await client.SendAsync(req, Ct).WaitAsync(Wait, Ct);
        await answer;

        Assert.Equal(HttpStatusCode.TemporaryRedirect, res.StatusCode);
        Assert.False(elsewhere.Pending());
    }

    [Fact]
    public async Task Waiting_for_headers_too_long_is_a_timeout()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        });

        var send = client.GetAsync("https://sync.example/x", Ct);
        await entered.Task.WaitAsync(Wait, Ct);
        _time.Advance(Limit - TimeSpan.FromSeconds(1));
        Assert.False(send.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(1));

        var e = await Assert.ThrowsAsync<HttpRequestException>(() => send.WaitAsync(Wait, Ct));
        Assert.IsType<TimeoutException>(e.InnerException);
    }

    [Fact]
    public async Task Caller_cancellation_stays_a_cancellation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        });
        using var cts = new CancellationTokenSource();

        var send = client.GetAsync("https://sync.example/x", cts.Token);
        await entered.Task.WaitAsync(Wait, Ct);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(Wait, Ct));
    }

    [Fact]
    public async Task Slow_but_moving_download_never_times_out_and_a_stall_does()
    {
        var body = new GatedStream();
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) }));

        using var res = await client.GetAsync("https://sync.example/x", HttpCompletionOption.ResponseHeadersRead, Ct);
        await using var stream = await res.Content.ReadAsStreamAsync(Ct);
        var buffer = new byte[16];
        for (var i = 0; i < 3; i++)
        {
            var read = stream.ReadAsync(buffer, Ct).AsTask();
            _time.Advance(TimeSpan.FromSeconds(100)); // 300 s in total, but never 120 s without a byte
            body.Push([1, 2, 3]);
            Assert.Equal(3, await read.WaitAsync(Wait, Ct));
        }

        var stalled = stream.ReadAsync(buffer, Ct).AsTask();
        _time.Advance(Limit);
        var e = await Assert.ThrowsAsync<IOException>(() => stalled.WaitAsync(Wait, Ct));
        Assert.IsType<TimeoutException>(e.InnerException);
    }

    [Fact]
    public async Task Slow_but_moving_upload_is_written_in_pieces_and_never_times_out()
    {
        var sink = new GatedSink();
        using var client = Client(async (req, ct) =>
        {
            await req.Content!.CopyToAsync(sink, ct);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var payload = new byte[3 * InactivityTimeoutHandler.WritePiece]; // one write by ByteArrayContent

        var send = client.PostAsync("https://sync.example/x", new ByteArrayContent(payload), Ct);
        for (var i = 0; i < 3; i++)
        {
            var piece = await sink.Writes.Reader.ReadAsync(Ct).AsTask().WaitAsync(Wait, Ct);
            _time.Advance(TimeSpan.FromSeconds(100));
            piece.SetResult();
        }

        using var res = await send.WaitAsync(Wait, Ct);
        Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        Assert.Equal(payload.Length, sink.Written);
    }

    [Fact]
    public async Task Response_headers_and_buffered_body_pass_through()
    {
        using var client = Client((_, _) =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"a\":1}", System.Text.Encoding.UTF8, "application/json") };
            return Task.FromResult(res);
        });

        using var res = await client.GetAsync("https://sync.example/x", Ct);

        Assert.Equal("application/json", res.Content.Headers.ContentType?.MediaType);
        Assert.Equal("{\"a\":1}", await res.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public void Api_client_from_Create_keeps_tus_state_in_the_database()
    {
        using var db = SyncStateDb.InMemory();
        using var http = new HttpClient(new StubHttpHandler());

        var api = SyncApiClient.Create(http, new Uri("https://sync.example"), "syd_token", db);

        Assert.Same(db, api.TusState);
    }

    [Fact]
    public async Task Stub_handler_records_concurrent_requests()
    {
        var stub = new StubHttpHandler();
        const int n = 64;
        for (var i = 0; i < n; i++) stub.Respond(HttpStatusCode.NoContent);
        using var http = new HttpClient(stub);

        await Task.WhenAll(Enumerable.Range(0, n).Select(i => Task.Run(() => http.GetAsync($"https://sync.example/{i}", Ct), Ct)));

        Assert.Equal(n, stub.Requests.Count);
        Assert.Equal(n, stub.Requests.Select(r => r.Uri).Distinct().Count());
    }

    private sealed class LambdaHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    /// <summary>A body whose reads wait for <see cref="Push"/> (or cancellation).</summary>
    private sealed class GatedStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();

        public void Push(byte[] chunk) => _chunks.Writer.TryWrite(chunk);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var chunk = await _chunks.Reader.ReadAsync(ct);
            chunk.CopyTo(buffer);
            return chunk.Length;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A destination whose every write waits until the test completes the gate it published.</summary>
    private sealed class GatedSink : Stream
    {
        public Channel<TaskCompletionSource> Writes { get; } = Channel.CreateUnbounded<TaskCompletionSource>();
        public long Written;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Writes.Writer.TryWrite(gate);
            await gate.Task.WaitAsync(ct);
            Interlocked.Add(ref Written, buffer.Length);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
