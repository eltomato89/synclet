using System.Globalization;
using System.Net;
using System.Text;
using Synclet.Sync.Core.Api;

namespace Synclet.Sync.Core.Tests.Fakes;

/// <summary>Volatile <see cref="ITusStateStore"/> that records what was stored.</summary>
public sealed class MemoryTusStateStore : ITusStateStore
{
    public Dictionary<string, (string Location, long Length, DateTimeOffset ModifiedAt)> Entries { get; } = [];

    public string? Get(string key) => Entries.TryGetValue(key, out var e) ? e.Location : null;

    public void Set(string key, string location, long length, DateTimeOffset modifiedAt) => Entries[key] = (location, length, modifiedAt);

    public void Remove(string key) => Entries.Remove(key);
}

/// <summary>A stateful tus 1.0 endpoint. <see cref="Interceptors"/> answer first to inject failures.</summary>
public sealed class FakeTusServer : HttpMessageHandler
{
    public const string ItemJson = """
        {"id":"f_new","parentId":"root","type":"file","kind":"file","name":"big.bin","size":0,"version":1,
         "etag":"v1","contentEtag":"v1","createdAt":"2026-10-15T07:08:09.123Z","modifiedAt":"2026-10-15T07:08:10.000Z",
         "capabilities":{"read":true,"write":true,"rename":true,"move":true,"delete":true,"addChildren":false}}
        """;

    public sealed class Upload(long length)
    {
        public long Length { get; } = length;
        public long Offset { get; set; }
    }

    public Dictionary<string, Upload> Uploads { get; } = [];
    public List<RecordedRequest> Requests { get; } = [];
    public List<Func<RecordedRequest, HttpResponseMessage?>> Interceptors { get; } = [];
    public bool CompleteWithoutBody { get; set; }
    public string Location { get; set; } = "/api/sync/v1/uploads/u1";
    private int _next = 1;

    public RecordedRequest Last() => Requests[^1];

    public IEnumerable<RecordedRequest> Of(string method) => Requests.Where(r => r.Method.Method == method);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        var rec = new RecordedRequest(request.Method, request.RequestUri!, request.Headers, request.Content?.Headers, body);
        Requests.Add(rec);
        foreach (var interceptor in Interceptors)
            if (interceptor(rec) is { } injected) return injected;

        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Post && path == "/api/sync/v1/uploads")
        {
            var length = long.Parse(rec.Header("Upload-Length")!, CultureInfo.InvariantCulture);
            var id = $"u{_next++}";
            var res = new HttpResponseMessage(HttpStatusCode.Created);
            res.Headers.TryAddWithoutValidation("Location", $"/api/sync/v1/uploads/{id}");
            if (length == 0) return Completed(res);
            Uploads[id] = new Upload(length);
            return res;
        }
        if (request.Method == HttpMethod.Get && path == "/api/sync/v1/items/f_new")
            return Json(HttpStatusCode.OK, ItemJson);

        var uploadId = path.StartsWith("/api/sync/v1/uploads/", StringComparison.Ordinal) ? path[21..] : null;
        if (uploadId == null || !Uploads.TryGetValue(uploadId, out var upload))
            return new HttpResponseMessage(HttpStatusCode.NotFound);

        if (request.Method == HttpMethod.Head)
        {
            var res = new HttpResponseMessage(HttpStatusCode.OK);
            res.Headers.TryAddWithoutValidation("Upload-Offset", upload.Offset.ToString(CultureInfo.InvariantCulture));
            res.Headers.TryAddWithoutValidation("Upload-Length", upload.Length.ToString(CultureInfo.InvariantCulture));
            return res;
        }
        if (request.Method == HttpMethod.Delete)
        {
            Uploads.Remove(uploadId);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (request.Method.Method == "PATCH")
        {
            if (long.Parse(rec.Header("Upload-Offset")!, CultureInfo.InvariantCulture) != upload.Offset)
                return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("Offset mismatch") };
            upload.Offset += body.Length;
            if (upload.Offset == upload.Length)
            {
                Uploads.Remove(uploadId);
                return Completed(new HttpResponseMessage(HttpStatusCode.OK));
            }
            var res = new HttpResponseMessage(HttpStatusCode.NoContent);
            res.Headers.TryAddWithoutValidation("Upload-Offset", upload.Offset.ToString(CultureInfo.InvariantCulture));
            return res;
        }
        return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
    }

    private HttpResponseMessage Completed(HttpResponseMessage res)
    {
        res.Headers.TryAddWithoutValidation("X-Synclet-Item", "f_new");
        if (!CompleteWithoutBody) res.Content = new StringContent(ItemJson, Encoding.UTF8, "application/json");
        return res;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Plain(HttpStatusCode status, string text = "") =>
        new(status) { Content = new StringContent(text) };
}
