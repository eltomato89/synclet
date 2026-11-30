using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Synclet.Sync.Core.Api;

/// <summary>HTTP client of the Sync API v1 (<c>&lt;origin&gt;/api/sync/v1/</c>) with the device token.</summary>
public sealed class SyncApiClient : ISyncApi
{
    /// <summary>Uploads above this size go through tus (SYNC_API §7) instead of one request.</summary>
    public const long DirectUploadLimit = 32L << 20;

    /// <summary>Page size of <c>/children</c> and <c>/changes</c>.</summary>
    public const int PageSize = 500;

    private const int BufferSize = 81920;
    private static readonly MediaTypeHeaderValue OctetStream = new("application/octet-stream");

    private readonly HttpClient _http;
    private readonly string _token;
    private readonly TimeProvider _time;
    private readonly Uri _origin;
    private readonly ITusStateStore _tusState;

    /// <param name="http">Shared client without <c>BaseAddress</c>; not disposed here. Use <see cref="SyncHttp.CreateClient"/>
    /// (the default 100 s <see cref="HttpClient.Timeout"/> breaks large transfers).</param>
    /// <param name="origin">Server origin, see <see cref="ServerUrl.Normalize"/>.</param>
    /// <param name="deviceToken">Device token <c>syd_…</c>.</param>
    /// <param name="time">Clock for <c>Retry-After</c> dates; default <see cref="TimeProvider.System"/>.</param>
    /// <param name="tusState">Where interrupted tus uploads are remembered; default: in memory only.</param>
    public SyncApiClient(HttpClient http, Uri origin, string deviceToken, TimeProvider? time = null, ITusStateStore? tusState = null)
    {
        _http = http;
        _origin = origin;
        _tusState = tusState ?? new InMemoryTusStateStore();
        _token = deviceToken;
        _time = time ?? TimeProvider.System;
        BaseUri = new Uri(origin, "/api/sync/v1/");
    }

    /// <summary>
    /// The client as the platforms should build it: interrupted tus uploads are remembered in <paramref name="db"/>
    /// (so they resume after a restart instead of starting over). <paramref name="http"/>: see <see cref="SyncHttp.CreateClient"/>.
    /// </summary>
    public static SyncApiClient Create(HttpClient http, Uri origin, string deviceToken, State.SyncStateDb db, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        return new SyncApiClient(http, origin, deviceToken, time, db);
    }

    /// <summary><c>&lt;origin&gt;/api/sync/v1/</c>.</summary>
    public Uri BaseUri { get; }

    /// <summary>Where interrupted tus uploads are remembered.</summary>
    public ITusStateStore TusState => _tusState;

    // ---- Account, devices ----

    public Task<SyncAccount> GetAccountAsync(CancellationToken ct = default) =>
        GetJsonAsync("account", SyncJsonContext.Default.SyncAccount, ct);

    public Task UnregisterCurrentDeviceAsync(CancellationToken ct = default) =>
        SendNoContentAsync(Request(HttpMethod.Delete, "devices/current"), ct);

    // ---- Items, changes ----

    public Task<SyncItem> GetItemAsync(string id, CancellationToken ct = default) =>
        GetJsonAsync("items/" + Escape(id), SyncJsonContext.Default.SyncItem, ct);

    public async Task<ChildrenPage> ListChildrenAsync(string id, string? pageToken, CancellationToken ct = default)
    {
        var page = await GetJsonAsync($"items/{Escape(id)}/children" + Query(("pageToken", pageToken), ("limit", PageSizeText)),
            SyncJsonContext.Default.ChildrenPage, ct).ConfigureAwait(false);
        return page.Items is null ? page with { Items = [] } : page;
    }

    public async Task<string> GetCursorAsync(string spaceId, CancellationToken ct = default) =>
        (await GetJsonAsync("cursor" + Query(("space", SpaceParameter(spaceId))), SyncJsonContext.Default.CursorResponse, ct)
            .ConfigureAwait(false)).Cursor;

    public async Task<ChangesPage> GetChangesAsync(string spaceId, string cursor, CancellationToken ct = default)
    {
        var page = await GetJsonAsync(
            "changes" + Query(("space", SpaceParameter(spaceId)), ("cursor", cursor), ("limit", PageSizeText)),
            SyncJsonContext.Default.ChangesPage, ct).ConfigureAwait(false);
        // A newer server may report ops this client does not know: drop them, like malformed entries.
        var known = (page.Changes ?? []).Where(c =>
            (c.Op == SyncIds.Upsert && c.Item != null) || (c.Op == SyncIds.Delete && c.Id != null)).ToList();
        return page with { Changes = known };
    }

    public Task<SyncItem> CreateFolderAsync(string parentId, string name, string onConflict, CancellationToken ct = default)
    {
        var req = Request(HttpMethod.Post, "items");
        req.Content = JsonContent.Create(new CreateFolderRequest(parentId, SyncIds.Folder, name, onConflict),
            SyncJsonContext.Default.CreateFolderRequest);
        return SendJsonAsync(req, SyncJsonContext.Default.SyncItem, ct);
    }

    public Task<SyncItem> PatchItemAsync(string id, string? name, string? parentId, string? ifMatch, CancellationToken ct = default)
    {
        var req = Request(HttpMethod.Patch, "items/" + Escape(id), ifMatch);
        req.Content = JsonContent.Create(new PatchItemRequest(name, parentId), SyncJsonContext.Default.PatchItemRequest);
        return SendJsonAsync(req, SyncJsonContext.Default.SyncItem, ct);
    }

    public Task DeleteItemAsync(string id, string? ifMatch, CancellationToken ct = default) =>
        SendNoContentAsync(Request(HttpMethod.Delete, "items/" + Escape(id), ifMatch), ct);

    // ---- Content ----

    public async Task<long> DownloadAsync(string id, Stream destination, long offset, long? length, string? ifRange,
        IProgress<long>? progress, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (length is < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0) return 0; // An empty range would be 416.

        var ranged = offset > 0 || length.HasValue;
        // Only an open-ended resume may restart at zero, which needs to empty the destination.
        if (ranged && !length.HasValue && !destination.CanSeek)
            throw new ArgumentException("Resuming a download needs a seekable destination.", nameof(destination));

        using var req = Request(HttpMethod.Get, $"items/{Escape(id)}/content");
        if (ranged)
        {
            req.Headers.Range = new RangeHeaderValue(offset, length.HasValue ? offset + length.Value - 1 : null);
            if (ifRange != null) req.Headers.TryAddWithoutValidation("If-Range", QuoteEtag(ifRange));
        }

        using var res = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        long? limit = length;
        if (res.StatusCode == HttpStatusCode.PartialContent)
        {
            if (res.Content.Headers.ContentRange?.From is { } from && from != offset)
                throw new SyncApiException(res.StatusCode, null, $"Server sent bytes from {from} instead of {offset}.", null, null);
        }
        else if (length.HasValue)
        {
            // A bounded range answered with the whole file: If-Range failed (the content changed) or the
            // server ignores Range. Nothing is written; the caller refetches the item's metadata.
            throw new SyncApiException(res.StatusCode, SyncErrorCodes.RangeIgnored,
                "The server answered a range request with the whole file.", null, null);
        }
        else if (ranged)
        {
            // A resume was not honored (the file changed, If-Range failed): the body is the whole file.
            destination.SetLength(0);
            destination.Position = 0;
            limit = null;
        }

        await using var body = await Transport(() => res.Content.ReadAsStreamAsync(ct), ct).ConfigureAwait(false);
        return await CopyAsync(body, destination, limit, progress, ct).ConfigureAwait(false);
    }

    public Task<SyncItem> ReplaceContentAsync(string id, string ifMatch, Stream content, long length, DateTimeOffset? modifiedAt,
        IProgress<long>? progress, CancellationToken ct = default)
    {
        // tus replaces only against a content etag v<n>; anything else (e.g. "*") stays a plain PUT.
        if (length > DirectUploadLimit && TusTarget.IsReplaceEtag(ifMatch))
            return UploadWithTusAsync(TusTarget.Replace(id, ifMatch), content, length, modifiedAt, progress, ct);
        var req = Request(HttpMethod.Put, $"items/{Escape(id)}/content", ifMatch);
        req.Content = UploadContent(content, length, modifiedAt, progress);
        return SendJsonAsync(req, SyncJsonContext.Default.SyncItem, ct);
    }

    public Task<SyncItem> UploadNewAsync(string parentId, string name, Stream content, long length, DateTimeOffset? modifiedAt,
        string onConflict, IProgress<long>? progress, CancellationToken ct = default)
    {
        if (length > DirectUploadLimit)
            return UploadWithTusAsync(TusTarget.New(parentId, name, onConflict), content, length, modifiedAt, progress, ct);
        var req = Request(HttpMethod.Post,
            "items/upload" + Query(("parentId", parentId), ("name", name), ("onConflict", onConflict)));
        req.Content = UploadContent(content, length, modifiedAt, progress);
        return SendJsonAsync(req, SyncJsonContext.Default.SyncItem, ct);
    }

    /// <summary>Resumable path for large files (SYNC_API §7).</summary>
    private Task<SyncItem> UploadWithTusAsync(TusTarget target, Stream content, long length, DateTimeOffset? modifiedAt,
        IProgress<long>? progress, CancellationToken ct) =>
        new TusUploader(_http, _origin, _token, _tusState, _time)
            .UploadAsync(target, content, length, modifiedAt, progress, ct);

    // ---- Helpers ----

    private static readonly string PageSizeText = PageSize.ToString(CultureInfo.InvariantCulture);

    /// <summary>The personal space is requested without <c>space</c>, like servers before Phase 4 expect.</summary>
    private static string? SpaceParameter(string spaceId) => spaceId == SyncIds.PersonalSpace ? null : spaceId;

    /// <summary>RFC 3986 percent-encoding of one path segment or query value (<c>+</c> → <c>%2B</c>, space → <c>%20</c>).</summary>
    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static string Query(params (string Key, string? Value)[] parts)
    {
        var items = parts.Where(p => p.Value != null).Select(p => $"{p.Key}={Escape(p.Value!)}").ToList();
        return items.Count == 0 ? "" : "?" + string.Join('&', items);
    }

    /// <summary><c>v3</c> → <c>"v3"</c>; <c>*</c>, quoted and weak (<c>W/"…"</c>) values stay as they are.</summary>
    internal static string QuoteEtag(string etag) =>
        etag == "*" || etag.StartsWith('"') || etag.StartsWith("W/", StringComparison.Ordinal) ? etag : $"\"{etag}\"";

    private HttpRequestMessage Request(HttpMethod method, string relative, string? ifMatch = null)
    {
        var req = new HttpRequestMessage(method, new Uri(BaseUri, relative));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (ifMatch != null) req.Headers.TryAddWithoutValidation("If-Match", QuoteEtag(ifMatch));
        return req;
    }

    private static StreamContent UploadContent(Stream content, long length, DateTimeOffset? modifiedAt, IProgress<long>? progress)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var body = new StreamContent(new UploadStream(content, length, progress), BufferSize);
        body.Headers.ContentType = OctetStream;
        body.Headers.ContentLength = length;
        if (modifiedAt is { } m)
            body.Headers.TryAddWithoutValidation("X-Synclet-Modified-At",
                m.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        return body;
    }

    private Task<T> GetJsonAsync<T>(string relative, JsonTypeInfo<T> type, CancellationToken ct) =>
        SendJsonAsync(Request(HttpMethod.Get, relative), type, ct);

    private async Task<T> SendJsonAsync<T>(HttpRequestMessage req, JsonTypeInfo<T> type, CancellationToken ct)
    {
        using (req)
        {
            using var res = await SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            try
            {
                return await res.Content.ReadFromJsonAsync(type, ct).ConfigureAwait(false)
                    ?? throw new JsonException("Empty response body.");
            }
            catch (JsonException e)
            {
                throw new SyncApiException(res.StatusCode, null, "Unexpected response: " + e.Message, null, null, e);
            }
        }
    }

    private async Task SendNoContentAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using (req)
        using (await SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false)) { }
    }

    /// <summary>Sends the request; error statuses become <see cref="SyncApiException"/>.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, HttpCompletionOption completion, CancellationToken ct)
    {
        var res = await Transport(() => _http.SendAsync(req, completion, ct), ct).ConfigureAwait(false);
        if (res.IsSuccessStatusCode) return res;
        using (res) throw await SyncApiException.FromResponseAsync(res, _time, ct).ConfigureAwait(false);
    }

    /// <summary>Network failures (also an HttpClient timeout) become transport errors; caller cancellation stays.</summary>
    private static async Task<T> Transport<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw SyncApiException.Transport(e);
        }
        catch (HttpRequestException e)
        {
            throw SyncApiException.Transport(e);
        }
        catch (IOException e)
        {
            throw SyncApiException.Transport(e);
        }
    }

    private static async Task<long> CopyAsync(Stream source, Stream destination, long? limit, IProgress<long>? progress,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long written = 0;
            while (limit is not { } max || written < max)
            {
                var want = (int)Math.Min(BufferSize, (limit ?? long.MaxValue) - written);
                // Only reads from the network count as transport errors, not writes to the destination.
                var read = await Transport(() => source.ReadAsync(buffer.AsMemory(0, want), ct).AsTask(), ct).ConfigureAwait(false);
                if (read == 0) break;
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                written += read;
                progress?.Report(written);
            }
            await destination.FlushAsync(ct).ConfigureAwait(false);
            return written;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Reads exactly <c>length</c> bytes of the caller's stream (not disposed), reporting the total so far.
    /// A source that ends early fails the request instead of sending a short body.
    /// </summary>
    private sealed class UploadStream(Stream inner, long length, IProgress<long>? progress) : Stream
    {
        private long _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _sent; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            Count(inner.Read(buffer, offset, Want(count)), count);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Count(await inner.ReadAsync(buffer[..Want(buffer.Length)], ct).ConfigureAwait(false), buffer.Length);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        private int Want(int count) => (int)Math.Min(count, length - _sent);

        private int Count(int read, int requested)
        {
            if (read == 0 && requested > 0 && _sent < length)
                throw new IOException($"The upload source ended after {_sent} of {length} bytes.");
            _sent += read;
            if (read > 0) progress?.Report(_sent);
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { } // The caller owns the source stream.
    }
}
