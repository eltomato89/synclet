using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Synclet.Sync.Core.Tests.Fakes;

/// <summary>A request as the handler saw it; the body is copied before the request is disposed.</summary>
public sealed record RecordedRequest(HttpMethod Method, Uri Uri, HttpRequestHeaders Headers,
    HttpContentHeaders? ContentHeaders, byte[] Body)
{
    public string? Header(string name) =>
        Headers.TryGetValues(name, out var values) ? string.Join(",", values)
        : ContentHeaders != null && ContentHeaders.TryGetValues(name, out var content) ? string.Join(",", content)
        : null;

    public string BodyText => Encoding.UTF8.GetString(Body);
}

/// <summary>Records every request and answers with prepared responses, in order.</summary>
public sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

    public List<RecordedRequest> Requests { get; } = [];

    private readonly SemaphoreSlim _arrived = new(0);
    private int _count;

    /// <summary>Completes once at least <paramref name="count"/> requests have arrived (no polling).</summary>
    public async Task WaitForRequestsAsync(int count, CancellationToken ct = default)
    {
        while (Volatile.Read(ref _count) < count)
        {
            if (!await _arrived.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false) && Volatile.Read(ref _count) < count)
                throw new TimeoutException($"Expected {count} requests, saw {_count}.");
        }
    }

    public RecordedRequest Last => Requests[^1];

    public StubHttpHandler Respond(Func<HttpRequestMessage, HttpResponseMessage> response)
    {
        _responses.Enqueue(response);
        return this;
    }

    public StubHttpHandler Respond(HttpStatusCode status, string? body = null, string contentType = "application/json",
        Action<HttpResponseMessage>? configure = null) =>
        Respond(_ =>
        {
            var res = new HttpResponseMessage(status);
            if (body != null) res.Content = new StringContent(body, Encoding.UTF8, contentType);
            configure?.Invoke(res);
            return res;
        });

    public StubHttpHandler RespondBytes(HttpStatusCode status, byte[] body, Action<HttpResponseMessage>? configure = null) =>
        Respond(_ =>
        {
            var res = new HttpResponseMessage(status) { Content = new ByteArrayContent(body) };
            configure?.Invoke(res);
            return res;
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var body = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers, request.Content?.Headers, body));
        Interlocked.Increment(ref _count);
        _arrived.Release();
        if (_responses.Count == 0) throw new InvalidOperationException($"No response prepared for {request.Method} {request.RequestUri}");
        var response = _responses.Dequeue()(request);
        response.RequestMessage = request;
        return response;
    }
}
