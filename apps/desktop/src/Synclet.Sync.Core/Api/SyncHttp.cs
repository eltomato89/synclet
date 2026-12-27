using System.Net;
using System.Net.Security;

namespace Synclet.Sync.Core.Api;

/// <summary>
/// The <see cref="HttpClient"/> the sync clients need. <see cref="HttpClient.Timeout"/> (100 s by default) limits the
/// whole request, which kills a 16–32 MiB body on a slow uplink and every long download; instead the connection
/// setup is limited (<see cref="ConnectTimeout"/>) and each request may stall at most <see cref="InactivityTimeout"/>
/// (no byte sent or received, or no response headers that long), see <see cref="InactivityTimeoutHandler"/>.
/// </summary>
public static class SyncHttp
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A request that moves no data for this long fails as a transport error.</summary>
    public static readonly TimeSpan InactivityTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Pooled connections are renewed after this long (DNS changes reach long-running clients).</summary>
    public static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(5);

    private static readonly Lazy<HttpClient> SharedClient = new(() => CreateClient(), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>One process-wide client from <see cref="CreateClient"/> (never disposed).</summary>
    public static HttpClient Shared => SharedClient.Value;

    /// <summary>
    /// A client for <see cref="SyncApiClient"/>, <see cref="TusUploader"/> and <see cref="EventStream"/> (no
    /// <c>BaseAddress</c>, no redirects, infinite <see cref="HttpClient.Timeout"/>, the limits above). The caller owns it.
    /// </summary>
    public static HttpClient CreateClient(TimeProvider? time = null) => Wrap(Sockets(CertificateValidation.Callback()), time);

    /// <summary>
    /// Like <see cref="CreateClient(TimeProvider?)"/>, but <paramref name="origin"/> (and only it) may also present the
    /// certificate with this SHA-256 fingerprint. Redirects and other hosts get the system's validation.
    /// </summary>
    internal static HttpClient CreateClient(Uri origin, string certificateSha256, TimeProvider? time = null) =>
        Wrap(new PinnedOriginHandler(origin, Sockets(CertificateValidation.Callback(origin, certificateSha256)),
            Sockets(CertificateValidation.Callback())), time);

    private static readonly Dictionary<(string Origin, string Sha256), HttpClient> PinnedClients = [];

    /// <summary>
    /// The process-wide client (never disposed) for a server: <see cref="Shared"/>, or, with the fingerprint of a
    /// certificate the user accepted for <paramref name="origin"/>, one that accepts it there. Every connection of an
    /// account goes through it.
    /// </summary>
    public static HttpClient For(Uri origin, string? certificateSha256)
    {
        if (certificateSha256 is null || origin.Scheme != Uri.UriSchemeHttps) return Shared;
        var key = (origin.AbsoluteUri, certificateSha256.ToUpperInvariant());
        lock (PinnedClients)
        {
            if (!PinnedClients.TryGetValue(key, out var client))
                PinnedClients[key] = client = CreateClient(origin, certificateSha256);
            return client;
        }
    }

    /// <summary>
    /// Asks the server for its certificate, with a new connection and a request without any credentials. Null: the system
    /// trusts it (or the address is plain http on this device). Otherwise the certificate the user has to judge.
    /// </summary>
    /// <exception cref="SyncApiException">The server cannot be reached.</exception>
    public static async Task<ServerCertificate?> CheckCertificateAsync(Uri origin, CancellationToken ct = default)
    {
        if (origin.Scheme != Uri.UriSchemeHttps) return null;
        using var client = CreateClient();
        try
        {
            using var _ = await client.GetAsync(new Uri(origin, "/api/health"), HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            return null; // any answer: the handshake succeeded
        }
        catch (HttpRequestException e)
        {
            // Not the certificate of an https proxy on the way.
            if (ServerCertificateException.Find(e)?.Certificate is { } certificate && CertificateValidation.IsHostOf(certificate.Host, origin))
                return certificate;
            throw SyncApiException.Transport(e);
        }
    }

    private static HttpClient Wrap(HttpMessageHandler inner, TimeProvider? time) =>
        new(new InactivityTimeoutHandler(InactivityTimeout, time) { InnerHandler = inner }) { Timeout = Timeout.InfiniteTimeSpan };

    private static SocketsHttpHandler Sockets(RemoteCertificateValidationCallback validation) =>
        new()
        {
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = validation },
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = PooledConnectionLifetime,
            AutomaticDecompression = DecompressionMethods.None,
            // The API never redirects. A redirect (misconfigured proxy, http → https) is an error instead of a repeat of
            // the request, with its cookie or one-time code, at another host.
            AllowAutoRedirect = false,
        };
}

/// <summary>
/// Fails a request that stalls: no response headers, no request body byte written and no response body byte read for
/// <c>limit</c>. Each piece of progress restarts the limit, so a slow but moving transfer never times out. The failure
/// is an <see cref="HttpRequestException"/> (waiting for headers) or <see cref="IOException"/> (body), both with a
/// <see cref="TimeoutException"/> inside; the API clients report them as transport errors. Cancellation through the
/// caller's token stays an <see cref="OperationCanceledException"/>. The limit also runs between the consumer's
/// reads of a response body: a consumer that pauses longer than <c>limit</c> (e.g. waits on a slow destination)
/// makes its next read fail, even though the server would have delivered.
/// </summary>
public sealed class InactivityTimeoutHandler : DelegatingHandler
{
    /// <summary>Request bodies are written in pieces of at most this size, each one counting as progress.</summary>
    public const int WritePiece = 64 << 10;

    private readonly TimeSpan _limit;
    private readonly TimeProvider _time;

    public InactivityTimeoutHandler(TimeSpan limit, TimeProvider? time = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, TimeSpan.Zero);
        _limit = limit;
        _time = time ?? TimeProvider.System;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var watch = new Watch(_limit, _time, ct);
        try
        {
            if (request.Content is { } content) request.Content = new WatchedRequestContent(content, watch);
            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, watch.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (watch.Expired && !ct.IsCancellationRequested
                                      && e is OperationCanceledException or HttpRequestException or IOException)
            {
                throw new HttpRequestException($"No progress for {_limit.TotalSeconds:0} s.", new TimeoutException(e.Message, e));
            }
            watch.Restart();
            response.Content = new WatchedResponseContent(response.Content, watch);
            watch = null; // owned by the response content now
            return response;
        }
        finally
        {
            watch?.Dispose();
        }
    }

    /// <summary>Cancels <see cref="Token"/> after the limit without progress; also cancelled with the caller's token.</summary>
    internal sealed class Watch : IDisposable
    {
        private readonly TimeSpan _limit;
        private readonly CancellationTokenSource _timer;
        private readonly CancellationTokenSource _linked;

        public Watch(TimeSpan limit, TimeProvider time, CancellationToken ct)
        {
            _limit = limit;
            _timer = new CancellationTokenSource(limit, time);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(_timer.Token, ct);
        }

        public CancellationToken Token => _linked.Token;

        public bool Expired => _timer.IsCancellationRequested;

        public void Restart()
        {
            try
            {
                if (!_timer.IsCancellationRequested) _timer.CancelAfter(_limit);
            }
            catch (ObjectDisposedException)
            {
                // The response is gone.
            }
        }

        /// <summary>A token for one read/write: the caller's (of that call) and the watch.</summary>
        public CancellationTokenSource Link(CancellationToken ct) => CancellationTokenSource.CreateLinkedTokenSource(_timer.Token, ct);

        public Exception Timeout(Exception inner) =>
            new IOException($"No progress for {_limit.TotalSeconds:0} s.", new TimeoutException(inner.Message, inner));

        public void Dispose()
        {
            _linked.Dispose();
            _timer.Dispose();
        }
    }

    private static void CopyHeaders(HttpContent from, HttpContent to)
    {
        foreach (var (name, values) in from.Headers) to.Headers.TryAddWithoutValidation(name, values);
    }

    /// <summary>Writes the inner content in pieces through a stream that restarts the watch after each piece.</summary>
    private sealed class WatchedRequestContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Watch _watch;

        public WatchedRequestContent(HttpContent inner, Watch watch)
        {
            _inner = inner;
            _watch = watch;
            CopyHeaders(inner, this);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct) =>
            _inner.CopyToAsync(new WatchedStream(stream, _watch), context, ct);

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? -1;
            return length >= 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>The response body read through the watch; disposing it ends the watch.</summary>
    private sealed class WatchedResponseContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Watch _watch;

        public WatchedResponseContent(HttpContent inner, Watch watch)
        {
            _inner = inner;
            _watch = watch;
            CopyHeaders(inner, this);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            await using var body = await CreateContentReadStreamAsync(ct).ConfigureAwait(false);
            await body.CopyToAsync(stream, ct).ConfigureAwait(false);
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken ct) =>
            new WatchedStream(await _inner.ReadAsStreamAsync(ct).ConfigureAwait(false), _watch);

        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? -1;
            return length >= 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _watch.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Reads and writes through the watch: every completed call restarts it, a stall fails the call.</summary>
    private sealed class WatchedStream(Stream inner, Watch watch) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            using var link = watch.Link(ct);
            try
            {
                var n = await inner.ReadAsync(buffer, link.Token).ConfigureAwait(false);
                watch.Restart();
                return n;
            }
            catch (Exception e) when (watch.Expired && !ct.IsCancellationRequested && e is OperationCanceledException or IOException)
            {
                throw watch.Timeout(e);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            using var link = watch.Link(ct);
            try
            {
                while (!buffer.IsEmpty)
                {
                    var piece = buffer[..Math.Min(buffer.Length, WritePiece)];
                    await inner.WriteAsync(piece, link.Token).ConfigureAwait(false);
                    watch.Restart();
                    buffer = buffer[piece.Length..];
                }
            }
            catch (Exception e) when (watch.Expired && !ct.IsCancellationRequested && e is OperationCanceledException or IOException)
            {
                throw watch.Timeout(e);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);

        // Synchronous calls (not used by HttpClient's async paths) go through the async ones.
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
