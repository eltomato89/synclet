using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Synclet.Sync.Core.Api;

namespace Synclet.Sync.Core.Tests.Fakes;

/// <summary>
/// The HTTP side of the Sync API v1 (SYNC_API.md) in front of a <see cref="FakeSyncServer"/>, so tests can run the
/// real <see cref="SyncApiClient"/>, <see cref="TusUploader"/> and <see cref="EventStream"/> without a socket: routes,
/// bearer token, JSON bodies, error bodies, ranges, tus with <c>Upload-Metadata</c> and the event stream.
/// </summary>
public sealed class FakeServerHttp : HttpMessageHandler
{
    public const string Token = "syd_fake";
    private const string Prefix = "/api/sync/v1/";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Upload(long Length, IReadOnlyDictionary<string, string> Metadata)
    {
        public MemoryStream Received { get; } = new();

        private int _finishing;

        /// <summary>Is it being published right now? Then it can neither be appended to nor terminated.</summary>
        public bool Finishing => Volatile.Read(ref _finishing) != 0;

        public bool TryFinish() => Interlocked.Exchange(ref _finishing, 1) == 0;

        public void StopFinishing() => Volatile.Write(ref _finishing, 0);
    }

    private readonly FakeSyncServer _server;
    private readonly ConcurrentDictionary<string, Upload> _uploads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ChannelStream, bool> _streams = new();
    private int _nextUpload;

    public FakeServerHttp(FakeSyncServer server)
    {
        _server = server;
        server.Journaled += (space, cursor) => Broadcast("changes", new { space, cursor });
    }

    /// <summary>Runs before a request is served, with e.g. <c>PATCH uploads/u1</c>: throw or answer to inject a failure.</summary>
    public Func<string, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>The device was revoked: every request answers 401 <c>device_revoked</c> and open streams end.</summary>
    public void Revoke()
    {
        Intercept = _ => Error(HttpStatusCode.Unauthorized, SyncErrorCodes.DeviceRevoked);
        foreach (var stream in _streams.Keys) stream.End();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (!path.StartsWith(Prefix, StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        path = path[Prefix.Length..];
        if (Intercept?.Invoke($"{request.Method} {path}") is { } injected) return injected;
        if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: Token })
            return Error(HttpStatusCode.Unauthorized, SyncErrorCodes.Unauthorized);
        try
        {
            return await RouteAsync(request, path.Split('/').Select(Uri.UnescapeDataString).ToArray(), Query(request.RequestUri), ct);
        }
        catch (SyncApiException e)
        {
            return Error(e.Status, e.Code, e.Item);
        }
    }

    private async Task<HttpResponseMessage> RouteAsync(HttpRequestMessage request, string[] path,
        IReadOnlyDictionary<string, string> query, CancellationToken ct)
    {
        var space = query.GetValueOrDefault("space", SyncIds.PersonalSpace);
        var ifMatch = Header(request, "If-Match");
        switch (request.Method.Method, path)
        {
            case ("GET", ["account"]): return Ok(await _server.GetAccountAsync(ct));
            case ("GET", ["cursor"]): return Ok(new { cursor = await _server.GetCursorAsync(space, ct) });
            case ("GET", ["changes"]): return Ok(await _server.GetChangesAsync(space, query["cursor"], ct));
            case ("GET", ["events"]): return await EventsAsync(ct);
            case ("DELETE", ["devices", "current"]):
                await _server.UnregisterCurrentDeviceAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.NoContent);

            case ("GET", ["items", var id]): return Ok(await _server.GetItemAsync(id, ct));
            case ("GET", ["items", var id, "children"]):
                return Ok(await _server.ListChildrenAsync(id, query.GetValueOrDefault("pageToken"), ct));
            case ("GET", ["items", var id, "content"]): return await ContentAsync(request, id, ct);
            case ("PUT", ["items", var id, "content"]):
                if (ifMatch is null) return Error(HttpStatusCode.PreconditionRequired, SyncErrorCodes.PreconditionRequired);
                return Ok(await _server.ReplaceContentAsync(id, ifMatch, await request.Content!.ReadAsStreamAsync(ct),
                    request.Content.Headers.ContentLength!.Value, ModifiedAt(Header(request, "X-Synclet-Modified-At")), null, ct));
            case ("POST", ["items", "upload"]):
                return Ok(await _server.UploadNewAsync(query["parentId"], query["name"], await request.Content!.ReadAsStreamAsync(ct),
                    request.Content.Headers.ContentLength!.Value, ModifiedAt(Header(request, "X-Synclet-Modified-At")),
                    query["onConflict"], null, ct), HttpStatusCode.Created);
            case ("POST", ["items"]):
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
                return Ok(await _server.CreateFolderAsync(Text(body, "parentId")!, Text(body, "name")!, Text(body, "onConflict")!, ct),
                    HttpStatusCode.Created);
            }
            case ("PATCH", ["items", var id]):
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
                return Ok(await _server.PatchItemAsync(id, Text(body, "name"), Text(body, "parentId"), ifMatch, ct));
            }
            case ("DELETE", ["items", var id]):
                await _server.DeleteItemAsync(id, ifMatch, ct);
                return new HttpResponseMessage(HttpStatusCode.NoContent);

            case ("POST", ["uploads"]): return CreateUpload(request);
            case (_, ["uploads", var id]): return await UploadAsync(request, id, ct);
            default: return Error(HttpStatusCode.NotFound, SyncErrorCodes.NotFound);
        }
    }

    private async Task<HttpResponseMessage> ContentAsync(HttpRequestMessage request, string id, CancellationToken ct)
    {
        var item = await _server.GetItemAsync(id, ct);
        var body = new MemoryStream();
        var range = request.Headers.Range?.Ranges.Single();
        if (range is null || Header(request, "If-Range") is { } ifRange && ifRange != $"\"{item.ContentEtag}\"")
        {
            await _server.DownloadAsync(id, body, 0, null, null, null, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body.ToArray()) };
        }
        var from = range.From!.Value;
        await _server.DownloadAsync(id, body, from, range.To - from + 1, null, null, ct);
        var res = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body.ToArray()) };
        if (body.Length > 0) res.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + body.Length - 1, item.Size);
        return res;
    }

    // ---- tus ----

    private HttpResponseMessage CreateUpload(HttpRequestMessage request)
    {
        var metadata = Header(request, "Upload-Metadata")!.Split(',').Select(p => p.Split(' '))
            .ToDictionary(p => p[0], p => Encoding.UTF8.GetString(Convert.FromBase64String(p[1])), StringComparer.Ordinal);
        if (metadata.ContainsKey("itemId") == metadata.ContainsKey("name"))
            return Error(HttpStatusCode.BadRequest, SyncErrorCodes.InvalidRequest);
        if (metadata.ContainsKey("itemId") && !metadata.ContainsKey("ifMatch"))
            return Error(HttpStatusCode.PreconditionRequired, SyncErrorCodes.PreconditionRequired);
        var length = long.Parse(Header(request, "Upload-Length")!, CultureInfo.InvariantCulture);
        if (length > _server.MaxUploadBytes) return Plain(HttpStatusCode.RequestEntityTooLarge, "Maximum size exceeded\n"); // by the tus library
        if (length > _server.FreeBytes) return Error(HttpStatusCode.InsufficientStorage, SyncErrorCodes.InsufficientStorage);
        var id = "u" + Interlocked.Increment(ref _nextUpload);
        _uploads[id] = new Upload(length, metadata);
        var res = new HttpResponseMessage(HttpStatusCode.Created);
        res.Headers.Location = new Uri($"{Prefix}uploads/{id}", UriKind.Relative);
        return res;
    }

    private async Task<HttpResponseMessage> UploadAsync(HttpRequestMessage request, string id, CancellationToken ct)
    {
        if (!_uploads.TryGetValue(id, out var upload)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (request.Method != HttpMethod.Head && upload.Finishing) return Plain(HttpStatusCode.Locked, "Upload is being finished\n");
        if (request.Method == HttpMethod.Delete)
        {
            _uploads.TryRemove(id, out _);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (request.Method == HttpMethod.Patch)
        {
            if (Header(request, "Upload-Offset") != upload.Received.Length.ToString(CultureInfo.InvariantCulture))
                return Plain(HttpStatusCode.Conflict, "Upload-Offset conflict");
            await request.Content!.CopyToAsync(upload.Received, ct);
            if (upload.Received.Length == upload.Length) return await FinishAsync(id, upload, ct);
        }
        var res = new HttpResponseMessage(request.Method == HttpMethod.Patch ? HttpStatusCode.NoContent : HttpStatusCode.OK);
        res.Headers.Add("Upload-Offset", upload.Received.Length.ToString(CultureInfo.InvariantCulture));
        res.Headers.Add("Upload-Length", upload.Length.ToString(CultureInfo.InvariantCulture));
        return res;
    }

    /// <summary>
    /// Publishes a complete upload. A client error drops it; without free storage it stays, and an empty PATCH at the final
    /// offset tries again.
    /// </summary>
    private async Task<HttpResponseMessage> FinishAsync(string id, Upload upload, CancellationToken ct)
    {
        if (!upload.TryFinish()) return Plain(HttpStatusCode.Locked, "Upload is being finished\n");
        try
        {
            var m = upload.Metadata;
            var modifiedAt = ModifiedAt(m.GetValueOrDefault("modifiedAt"));
            using var content = new MemoryStream(upload.Received.ToArray());
            var item = m.TryGetValue("itemId", out var target)
                ? await _server.ReplaceContentAsync(target, m["ifMatch"], content, upload.Length, modifiedAt, null, ct)
                : await _server.UploadNewAsync(m["parentId"], m["name"], content, upload.Length, modifiedAt,
                    m.GetValueOrDefault("onConflict", OnConflict.Rename), null, ct);
            _uploads.TryRemove(id, out _);
            return Ok(item);
        }
        catch (SyncApiException e) when (e.Status != HttpStatusCode.InsufficientStorage)
        {
            _uploads.TryRemove(id, out _);
            throw;
        }
        finally
        {
            upload.StopFinishing();
        }
    }

    // ---- events ----

    private async Task<HttpResponseMessage> EventsAsync(CancellationToken ct)
    {
        var stream = new ChannelStream();
        _streams[stream] = true; // before the cursors are read: nothing in between is missed
        var account = await _server.GetAccountAsync(ct);
        Send(stream, "hello", new { cursor = account.Cursor, cursors = account.Spaces.ToDictionary(s => s.Id, _ => account.Cursor) });
        var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        res.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return res;
    }

    private void Broadcast(string name, object data)
    {
        foreach (var stream in _streams.Keys) Send(stream, name, data);
    }

    private static void Send(ChannelStream stream, string name, object data) =>
        stream.Send($"event: {name}\ndata: {JsonSerializer.Serialize(data, Json)}\n\n");

    // ---- helpers ----

    private static HttpResponseMessage Ok<T>(T body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(HttpStatusCode status, string? code, SyncItem? item = null) =>
        Ok(new { statusCode = (int)status, message = $"{(int)status} {code}", code, item }, status);

    private static HttpResponseMessage Plain(HttpStatusCode status, string text) => new(status) { Content = new StringContent(text) };

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) || request.Content?.Headers.TryGetValues(name, out values) == true
            ? string.Join(",", values!) : null;

    private static DateTimeOffset? ModifiedAt(string? value) =>
        value is null ? null : DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    private static string? Text(JsonElement body, string key) =>
        body.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Dictionary<string, string> Query(Uri uri) => uri.Query.TrimStart('?')
        .Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
        .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]), StringComparer.Ordinal);
}
