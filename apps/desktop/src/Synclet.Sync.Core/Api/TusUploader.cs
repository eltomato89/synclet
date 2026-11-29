using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Synclet.Sync.Core.Api;

/// <summary>What a tus upload creates: a new file in a folder, or the new content of an existing file (SYNC_API §7).</summary>
public sealed partial record TusTarget
{
    private TusTarget(string description, Func<(string Key, string Value)[]> metadata)
    {
        Description = description;
        Metadata = metadata;
    }

    /// <summary>Stable text identifying the target, part of the resume key.</summary>
    internal string Description { get; }

    internal Func<(string Key, string Value)[]> Metadata { get; }

    /// <summary>A new file <paramref name="name"/> in <paramref name="parentId"/>; <c>rename</c> is the tus default.</summary>
    public static TusTarget New(string parentId, string name, string onConflict = OnConflict.Rename) =>
        new($"new\n{parentId}\n{name}\n{onConflict}",
            () => [("name", name), ("parentId", parentId), ("onConflict", onConflict)]);

    /// <summary>New content for file <paramref name="itemId"/> based on content etag <paramref name="ifMatch"/> (<c>v&lt;n&gt;</c> only).</summary>
    public static TusTarget Replace(string itemId, string ifMatch)
    {
        if (!IsReplaceEtag(ifMatch)) throw new ArgumentException("tus replace needs a content etag v<n>; use PUT otherwise.", nameof(ifMatch));
        return new($"replace\n{itemId}\n{ifMatch}", () => [("itemId", itemId), ("ifMatch", ifMatch)]);
    }

    /// <summary>True for <c>v&lt;n&gt;</c>: the only <c>ifMatch</c> the tus endpoint accepts.</summary>
    public static bool IsReplaceEtag(string? ifMatch) => ifMatch != null && ReplaceEtag().IsMatch(ifMatch);

    [GeneratedRegex(@"^v[0-9]+$")]
    private static partial Regex ReplaceEtag();
}

/// <summary>Resumable upload client of <c>&lt;origin&gt;/api/sync/v1/uploads</c> (tus 1.0, SYNC_API §7).</summary>
public sealed class TusUploader
{
    public const int ChunkSize = 16 << 20;
    public const int MaxLockedRetries = 5;
    public const int MaxOffsetResyncs = 3;
    public static readonly TimeSpan LockedDelay = TimeSpan.FromSeconds(2);

    private const int MaxRestarts = 3;
    private const int ItemFetchAttempts = 3;
    private static readonly TimeSpan ItemFetchDelay = TimeSpan.FromSeconds(1);

    private readonly HttpClient _http;
    private readonly Uri _origin;
    private readonly string _token;
    private readonly ITusStateStore _state;
    private readonly TimeProvider _time;
    private readonly int _chunkSize;

    /// <param name="chunkSize">Bytes per PATCH; tests use small values.</param>
    public TusUploader(HttpClient http, Uri origin, string token, ITusStateStore state, TimeProvider time, int chunkSize = ChunkSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
        _http = http;
        _origin = origin;
        _token = token;
        _state = state;
        _time = time;
        _chunkSize = chunkSize;
        Endpoint = new Uri(origin, "/api/sync/v1/uploads");
    }

    public Uri Endpoint { get; }

    /// <summary>
    /// Uploads <paramref name="length"/> bytes of <paramref name="content"/> (read from its start; positioned
    /// to the server's offset by seeking, or by reading on when it cannot seek). Resumes a stored upload of the
    /// same target, size and mtime. Returns the published item.
    /// </summary>
    public async Task<SyncItem> UploadAsync(TusTarget target, Stream content, long length, DateTimeOffset? modifiedAt,
        IProgress<long>? progress, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        DateTimeOffset? mtime = modifiedAt is { } m ? TruncateToMilliseconds(m) : null; // null: no mtime metadata, fixed key part
        var key = Key(target, length, mtime);
        var slot = SlotKey(target);

        await DropSupersededAsync(slot, key, ct).ConfigureAwait(false);

        var resyncs = 0;
        var source = new SourceCursor();
        var buffer = new byte[(int)Math.Min(_chunkSize, Math.Max(length, 1))];
        for (var restarts = 0; ; restarts++)
        {
            var (location, offset, done) = await OpenAsync(target, key, slot, length, mtime, ct).ConfigureAwait(false);
            if (done != null)
            {
                _state.Remove(key);
                _state.Remove(slot);
                progress?.Report(length);
                return done;
            }

            try
            {
                var item = await SendChunksAsync(location!, offset, content, source, length, buffer, progress, () => Forget(key, slot), resyncs, ct)
                    .ConfigureAwait(false);
                if (item != null)
                {
                    Forget(key, slot);
                    return item;
                }
                // The upload vanished (404/410): create it again.
                Forget(key, slot);
                if (restarts + 1 >= MaxRestarts)
                    throw new SyncApiException(HttpStatusCode.NotFound, null, "The tus upload keeps disappearing.", null, null);
            }
            catch (SyncApiException e) when (DropsUpload(e))
            {
                Forget(key, slot);
                throw;
            }
        }
    }

    // ---- Create / resume ----

    private async Task<(Uri? Location, long Offset, SyncItem? Done)> OpenAsync(TusTarget target, string key, string slot,
        long length, DateTimeOffset? mtime, CancellationToken ct)
    {
        if (_state.Get(key) is { } stored)
        {
            var location = ResolveLocation(stored);
            using var head = await SendAsync(Build(HttpMethod.Head, location), ct).ConfigureAwait(false);
            if (head.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                Forget(key, slot);
            }
            else if (!head.IsSuccessStatusCode)
            {
                throw await Fail(head, ct).ConfigureAwait(false);
            }
            else if (HeaderLong(head, "Upload-Offset") is { } offset && offset <= length
                     && (HeaderLong(head, "Upload-Length") ?? length) == length)
            {
                return (location, offset, null);
            }
            else
            {
                // The server's idea of the upload does not match this file: terminate it and start over.
                await TerminateAsync(location, ct).ConfigureAwait(false);
                Forget(key, slot);
            }
        }

        using var req = Build(HttpMethod.Post, Endpoint);
        req.Headers.TryAddWithoutValidation("Upload-Length", length.ToString(CultureInfo.InvariantCulture));
        req.Headers.TryAddWithoutValidation("Upload-Metadata", MetadataHeader(target, mtime));
        using var res = await SendAsync(req, ct).ConfigureAwait(false);
        if (res.StatusCode != HttpStatusCode.Created) throw await Fail(res, ct).ConfigureAwait(false);

        if (length == 0) return (null, 0, await ReadItemAsync(res, ct).ConfigureAwait(false));

        var created = res.Headers.Location?.OriginalString
            ?? throw new SyncApiException(res.StatusCode, null, "tus: Location missing.", null, null);
        var uri = ResolveLocation(created);
        _state.Set(key, created, length, mtime ?? DateTimeOffset.UnixEpoch);
        _state.Set(slot, key, length, mtime ?? DateTimeOffset.UnixEpoch); // slot -> key -> location
        return (uri, 0, null);
    }

    /// <summary>A stored upload of the same target with another size or mtime is obsolete: terminate it.</summary>
    private async Task DropSupersededAsync(string slot, string key, CancellationToken ct)
    {
        if (_state.Get(slot) is not { } oldKey || oldKey == key) return;
        try
        {
            if (_state.Get(oldKey) is { } location)
                await TerminateAsync(ResolveLocation(location), ct).ConfigureAwait(false);
        }
        catch (SyncApiException e) when (!e.IsAuthFailure)
        {
            // Best effort: the server expires unfinished uploads after 24 h.
        }
        _state.Remove(oldKey);
        _state.Remove(slot);
    }

    private async Task TerminateAsync(Uri location, CancellationToken ct)
    {
        using var res = await SendAsync(Build(HttpMethod.Delete, location), ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode && res.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
            throw await Fail(res, ct).ConfigureAwait(false);
    }

    // ---- Transfer ----

    /// <summary>Null when the upload is gone on the server (404/410).</summary>
    private async Task<SyncItem?> SendChunksAsync(Uri location, long offset, Stream content, SourceCursor source, long length,
        byte[] buffer, IProgress<long>? progress, Action completed, int resyncs, CancellationToken ct)
    {
        progress?.Report(offset);
        var locked = 0;
        var chunk = 0;
        var chunkOffset = offset;

        while (true)
        {
            if (chunk == 0 && offset < length)
            {
                await MoveToAsync(content, source, offset, ct).ConfigureAwait(false);
                chunk = (int)Math.Min(buffer.Length, length - offset);
                await ReadExactlyAsync(content, buffer, chunk, offset, ct).ConfigureAwait(false);
                source.Position += chunk;
                chunkOffset = offset;
            }

            using var req = Build(new HttpMethod("PATCH"), location);
            req.Headers.TryAddWithoutValidation("Upload-Offset", offset.ToString(CultureInfo.InvariantCulture));
            req.Content = new ByteArrayContent(buffer, 0, chunk);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
            using var res = await SendAsync(req, ct).ConfigureAwait(false);

            switch (res.StatusCode)
            {
                case HttpStatusCode.OK or HttpStatusCode.Created:
                    progress?.Report(length);
                    return await ReadItemAsync(res, ct, completed).ConfigureAwait(false);

                case HttpStatusCode.NoContent:
                    offset = HeaderLong(res, "Upload-Offset")
                        ?? throw new SyncApiException(res.StatusCode, null, "tus: Upload-Offset missing.", null, null);
                    if (offset != chunkOffset + chunk)
                        throw new SyncApiException(res.StatusCode, null, "tus: unexpected Upload-Offset.", null, null);
                    progress?.Report(offset);
                    chunk = 0;
                    locked = 0; // Counts consecutive 423s only.
                    break;

                case HttpStatusCode.Locked:
                    if (++locked > MaxLockedRetries) throw await Fail(res, ct).ConfigureAwait(false);
                    await Task.Delay(LockedDelay, _time, ct).ConfigureAwait(false);
                    break;

                case HttpStatusCode.NotFound or HttpStatusCode.Gone:
                    return null;

                case HttpStatusCode.Conflict when !HasJsonCode(res):
                    // Wrong offset (plain-text tus error): ask the server where it is.
                    if (++resyncs > MaxOffsetResyncs) throw await Fail(res, ct).ConfigureAwait(false);
                    var head = await HeadOffsetAsync(location, ct).ConfigureAwait(false);
                    if (head is not { } serverOffset) return null;
                    if (serverOffset < 0 || serverOffset > length)
                        throw new SyncApiException(res.StatusCode, null, "tus: server offset out of range.", null, null);
                    offset = serverOffset;
                    chunk = 0;
                    break;

                default:
                    throw await Fail(res, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<long?> HeadOffsetAsync(Uri location, CancellationToken ct)
    {
        using var res = await SendAsync(Build(HttpMethod.Head, location), ct).ConfigureAwait(false);
        if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        if (!res.IsSuccessStatusCode) throw await Fail(res, ct).ConfigureAwait(false);
        return HeaderLong(res, "Upload-Offset")
            ?? throw new SyncApiException(res.StatusCode, null, "tus: Upload-Offset missing.", null, null);
    }

    /// <summary>The completing response carries the item as JSON; otherwise <c>X-Synclet-Item</c> names it (§7.4).</summary>
    /// <remarks>
    /// <paramref name="completed"/> runs before the fallback <c>GET</c>: once the server published the file the
    /// stored upload is useless, and keeping it would make the next attempt create a second upload (a duplicate
    /// under <c>onConflict=rename</c>). Residual risk: if the connection drops after the server completed but before
    /// the response arrives, the next attempt cannot know and the stored upload (404/410 on HEAD) starts over.
    /// </remarks>
    private async Task<SyncItem> ReadItemAsync(HttpResponseMessage res, CancellationToken ct, Action? completed = null)
    {
        try
        {
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (text.TrimStart().StartsWith('{') &&
                JsonSerializer.Deserialize(text, SyncJsonContext.Default.SyncItem) is { Id.Length: > 0 } item)
                return item;
        }
        catch (JsonException)
        {
            // Fall through to the header.
        }

        if (!res.Headers.TryGetValues("X-Synclet-Item", out var ids) || ids.FirstOrDefault() is not { Length: > 0 } id)
            throw new SyncApiException(res.StatusCode, null, "tus: completed upload without item.", null, null);

        completed?.Invoke();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await GetItemAsync(id, ct).ConfigureAwait(false);
            }
            catch (SyncApiException e) when (e.IsTransient)
            {
                if (attempt >= ItemFetchAttempts)
                    throw new SyncApiException(e.Status, e.Code, $"The upload completed as item {id}, but it could not be fetched: {e.Message}",
                        null, e.RetryAfter, e);
            }
            await Task.Delay(ItemFetchDelay, _time, ct).ConfigureAwait(false);
        }
    }

    private async Task<SyncItem> GetItemAsync(string id, CancellationToken ct)
    {
        using var get = Build(HttpMethod.Get, new Uri(_origin, "/api/sync/v1/items/" + Uri.EscapeDataString(id)));
        using var itemRes = await SendAsync(get, ct).ConfigureAwait(false);
        if (!itemRes.IsSuccessStatusCode) throw await Fail(itemRes, ct).ConfigureAwait(false);
        try
        {
            return await itemRes.Content.ReadFromJsonAsync(SyncJsonContext.Default.SyncItem, ct).ConfigureAwait(false)
                ?? throw new JsonException("Empty response body.");
        }
        catch (JsonException e)
        {
            throw new SyncApiException(itemRes.StatusCode, null, "Unexpected response: " + e.Message, null, null, e);
        }
    }

    // ---- Helpers ----

    /// <summary>Client errors at the completion (conflict, parent gone, too large) drop the upload on the server too.</summary>
    private static bool DropsUpload(SyncApiException e) =>
        (int)e.Status is >= 400 and < 500
        && e.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Locked or HttpStatusCode.TooManyRequests
            or HttpStatusCode.RequestTimeout);

    private void Forget(string key, string slot)
    {
        _state.Remove(key);
        _state.Remove(slot);
    }

    private static bool HasJsonCode(HttpResponseMessage res) =>
        res.Content.Headers.ContentType?.MediaType == "application/json";

    private HttpRequestMessage Build(HttpMethod method, Uri uri)
    {
        var req = new HttpRequestMessage(method, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        req.Headers.TryAddWithoutValidation("Tus-Resumable", "1.0.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        // The token must never go to another host (stored locations are checked before they are used).
        if (!SameOrigin(req.RequestUri!))
            throw new SyncApiException(0, null, "tus: upload URL on another origin.", null, null);
        try
        {
            return await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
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

    private async Task<SyncApiException> Fail(HttpResponseMessage res, CancellationToken ct) =>
        await SyncApiException.FromResponseAsync(res, _time, ct).ConfigureAwait(false);

    private Uri ResolveLocation(string location)
    {
        var uri = new Uri(_origin, location);
        if (!SameOrigin(uri)) throw new SyncApiException(0, null, "tus: Location on another origin.", null, null);
        return uri;
    }

    private bool SameOrigin(Uri uri) =>
        string.Equals(uri.Scheme, _origin.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Host, _origin.Host, StringComparison.OrdinalIgnoreCase)
        && uri.Port == _origin.Port;

    private static long? HeaderLong(HttpResponseMessage res, string name) =>
        res.Headers.TryGetValues(name, out var v) && long.TryParse(v.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n : null;

    private static DateTimeOffset TruncateToMilliseconds(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeMilliseconds(value.ToUnixTimeMilliseconds());

    private static string MetadataHeader(TusTarget target, DateTimeOffset? mtime) =>
        string.Join(',', target.Metadata()
            .Concat(mtime is { } m ? [("modifiedAt", m.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))] : [])
            .Select(p => $"{p.Item1} {Convert.ToBase64String(Encoding.UTF8.GetBytes(p.Item2))}"));

    /// <summary>Resume key: <c>sha256(target + length + modifiedAt)</c>.</summary>
    public static string Key(TusTarget target, long length, DateTimeOffset? modifiedAt) =>
        Hash($"{target.Description}\n{length.ToString(CultureInfo.InvariantCulture)}\n{(modifiedAt?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) ?? "none")}");

    /// <summary>Points to the key of the latest upload of a target whatever its size and mtime, to find obsolete ones.</summary>
    public static string SlotKey(TusTarget target) => "target:" + Hash(target.Description);

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Where the (possibly non-seekable) source stands, relative to its start at the first call.</summary>
    private sealed class SourceCursor
    {
        public long Position;
    }

    /// <summary>Positions the source at <paramref name="offset"/>: seeks, or reads on when it cannot seek.</summary>
    private static async Task MoveToAsync(Stream content, SourceCursor source, long offset, CancellationToken ct)
    {
        if (content.CanSeek)
        {
            content.Position = offset;
            source.Position = offset;
            return;
        }
        if (offset < source.Position) throw new IOException("The upload source cannot rewind to the server's offset.");
        var scratch = new byte[81920];
        while (source.Position < offset)
        {
            var n = await content.ReadAsync(scratch.AsMemory(0, (int)Math.Min(scratch.Length, offset - source.Position)), ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("The upload source ended before the resume offset.");
            source.Position += n;
        }
    }

    private static async Task ReadExactlyAsync(Stream content, byte[] buffer, int count, long offset, CancellationToken ct)
    {
        try
        {
            await content.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw new IOException($"The upload source ended before {offset + count} bytes.");
        }
    }
}
