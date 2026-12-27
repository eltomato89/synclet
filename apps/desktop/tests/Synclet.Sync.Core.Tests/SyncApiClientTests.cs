using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

public class SyncApiClientTests
{
    private const string Space = "6f1c2a3b-0000-4000-8000-000000000001";
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    private readonly StubHttpHandler _stub = new();
    private readonly SyncApiClient _api;

    public SyncApiClientTests() =>
        _api = new SyncApiClient(new HttpClient(_stub), new Uri("https://files.example.com/"), "syd_token",
            new FixedTimeProvider(Now));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string ItemJson = """
        {"id":"f_1","parentId":"root","type":"file","kind":"file","name":"a.txt","size":3,"mime":"text/plain",
         "version":2,"sha256":"ab","etag":"v2","contentEtag":"v2","createdAt":"2026-10-15T07:08:09.123Z",
         "modifiedAt":"2026-10-15T07:08:10.000Z","documentId":"f_1",
         "capabilities":{"read":true,"write":true,"rename":true,"move":true,"delete":true,"addChildren":false}}
        """;

    private const string AccountJson = """
        {"userId":"u1","email":null,"displayName":"Jens","organizationId":"srv:u1","organizationName":"Synclet",
         "slug":"jens","canWrite":true,"areas":{"personal":true},"quotaBytes":0,"usedBytes":12,
         "maxUploadBytes":1073741824,"cursor":"42"}
        """;

    [Fact]
    public async Task Account_without_spaces_gets_personal_space()
    {
        _stub.Respond(HttpStatusCode.OK, AccountJson);

        var account = await _api.GetAccountAsync(Ct);

        Assert.Equal("https://files.example.com/api/sync/v1/account", _stub.Last.Uri.AbsoluteUri);
        Assert.Equal("Bearer syd_token", _stub.Last.Header("Authorization"));
        Assert.Equal(new SyncSpace("personal", "personal", "Meine Dateien", "root", true, null), Assert.Single(account.Spaces));
        Assert.Equal("jens", account.Slug);
        Assert.Null(account.Email);
        Assert.Equal(1073741824, account.MaxUploadBytes);
        Assert.Equal("42", account.Cursor);
    }

    [Fact]
    public async Task Account_with_spaces_keeps_them()
    {
        _stub.Respond(HttpStatusCode.OK, AccountJson.Replace("\"cursor\":\"42\"", """
            "cursor":"42","spaces":[{"id":"personal","kind":"personal","name":"Meine Dateien","rootId":"root","canWrite":true,"status":"available"},
            {"id":"93ab","kind":"external","name":"NAS","rootId":"r_93ab","canWrite":false,"status":"missing"}]
            """));

        var account = await _api.GetAccountAsync(Ct);

        Assert.Equal(2, account.Spaces.Count);
        Assert.False(account.Spaces[1].IsAvailable);
        Assert.True(account.Spaces[0].IsAvailable);
    }

    [Fact]
    public async Task Unknown_fields_and_ops_are_ignored()
    {
        _stub.Respond(HttpStatusCode.OK, $$"""
            {"changes":[{"op":"upsert","item":{{ItemJson.Replace("\"size\":3", "\"size\":3,\"future\":{\"x\":1}")}}},
                        {"op":"teleport","id":"f_9"},
                        {"op":"delete","id":"f_2","extra":true}],
             "cursor":"7","hasMore":false,"novel":[1,2]}
            """);

        var page = await _api.GetChangesAsync("personal", "5", Ct);

        Assert.Equal(2, page.Changes.Count);
        Assert.Equal("upsert", page.Changes[0].Op);
        var item = page.Changes[0].Item!;
        Assert.Equal("f_1", item.Id);
        Assert.False(item.IsFolder);
        Assert.Equal("personal", item.SpaceOrPersonal);
        Assert.Equal(2, item.Version);
        Assert.True(item.Capabilities.Write);
        Assert.False(item.Capabilities.AddChildren);
        Assert.Equal(new DateTimeOffset(2026, 10, 15, 7, 8, 9, 123, TimeSpan.Zero), item.CreatedAt);
        Assert.Equal(new SyncChange("delete", null, "f_2"), page.Changes[1]);
        Assert.Equal("7", page.Cursor);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task Personal_changes_send_no_space_parameter()
    {
        _stub.Respond(HttpStatusCode.OK, """{"changes":[],"cursor":"5","hasMore":false}""")
            .Respond(HttpStatusCode.OK, """{"changes":[],"cursor":"9","hasMore":true}""")
            .Respond(HttpStatusCode.OK, """{"cursor":"3"}""")
            .Respond(HttpStatusCode.OK, """{"cursor":"4"}""");

        await _api.GetChangesAsync("personal", "5", Ct);
        Assert.Equal("/api/sync/v1/changes?cursor=5&limit=500", _stub.Last.Uri.PathAndQuery);

        await _api.GetChangesAsync(Space, "8", Ct);
        Assert.Equal($"/api/sync/v1/changes?space={Space}&cursor=8&limit=500", _stub.Last.Uri.PathAndQuery);

        Assert.Equal("3", await _api.GetCursorAsync("personal", Ct));
        Assert.Equal("/api/sync/v1/cursor", _stub.Last.Uri.PathAndQuery);

        Assert.Equal("4", await _api.GetCursorAsync(Space, Ct));
        Assert.Equal($"/api/sync/v1/cursor?space={Space}", _stub.Last.Uri.PathAndQuery);
    }

    [Fact]
    public async Task Children_are_paged_with_limit_500()
    {
        _stub.Respond(HttpStatusCode.OK, $$"""{"items":[{{ItemJson}}],"nextPageToken":"p2","cursor":"11"}""")
            .Respond(HttpStatusCode.OK, """{"items":[],"nextPageToken":null,"cursor":"11"}""");

        var first = await _api.ListChildrenAsync("root", null, Ct);
        Assert.Equal("/api/sync/v1/items/root/children?limit=500", _stub.Last.Uri.PathAndQuery);
        Assert.Equal("p2", first.NextPageToken);
        Assert.Equal("11", first.Cursor);
        Assert.Single(first.Items);

        var second = await _api.ListChildrenAsync("root", "p2", Ct);
        Assert.Equal("/api/sync/v1/items/root/children?pageToken=p2&limit=500", _stub.Last.Uri.PathAndQuery);
        Assert.Null(second.NextPageToken);
    }

    [Fact]
    public async Task Error_body_maps_code_status_and_item()
    {
        _stub.Respond(HttpStatusCode.PreconditionFailed,
            $$"""{"statusCode":412,"message":"If-Match does not match","code":"conflict","item":{{ItemJson}}}""");

        var ex = await Assert.ThrowsAsync<SyncApiException>(() =>
            _api.ReplaceContentAsync("f_1", "v1", new MemoryStream([1, 2, 3]), 3, null, null, Ct));

        Assert.Equal(HttpStatusCode.PreconditionFailed, ex.Status);
        Assert.Equal("conflict", ex.Code);
        Assert.Equal("If-Match does not match", ex.Message);
        Assert.Equal("v2", ex.Item!.Etag);
        Assert.False(ex.IsTransient);
        Assert.False(ex.IsAuthFailure);
    }

    [Fact]
    public async Task Error_without_json_body_keeps_status()
    {
        _stub.Respond(HttpStatusCode.RequestEntityTooLarge, "<html><body>413 Request Entity Too Large</body></html>", "text/html");

        var ex = await Assert.ThrowsAsync<SyncApiException>(() =>
            _api.UploadNewAsync("root", "big.bin", new MemoryStream([1]), 1, null, "fail", null, Ct));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, ex.Status);
        Assert.Null(ex.Code);
        Assert.Null(ex.Item);
        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task Message_array_is_joined()
    {
        _stub.Respond(HttpStatusCode.BadRequest, """{"statusCode":400,"message":["a","b"],"code":"invalid_request"}""");

        var ex = await Assert.ThrowsAsync<SyncApiException>(() => _api.GetItemAsync("x", Ct));

        Assert.Equal("invalid_request", ex.Code);
        Assert.Equal("a; b", ex.Message);
    }

    [Fact]
    public async Task Retry_after_seconds_and_http_date_are_parsed()
    {
        _stub.Respond(HttpStatusCode.TooManyRequests, """{"statusCode":429,"message":"slow down","code":"rate_limited"}""",
                configure: r => r.Headers.TryAddWithoutValidation("Retry-After", "30"))
            .Respond(HttpStatusCode.TooManyRequests, """{"statusCode":429,"message":"slow down","code":"rate_limited"}""",
                configure: r => r.Headers.TryAddWithoutValidation("Retry-After", "Sun, 29 Nov 2026 10:01:30 GMT"));

        var seconds = await Assert.ThrowsAsync<SyncApiException>(() => _api.GetAccountAsync(Ct));
        var date = await Assert.ThrowsAsync<SyncApiException>(() => _api.GetAccountAsync(Ct));

        Assert.Equal(TimeSpan.FromSeconds(30), seconds.RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(90), date.RetryAfter);
        Assert.True(seconds.IsTransient);
    }

    [Theory]
    [InlineData(401, "unauthorized", false, true, false)]
    [InlineData(401, "device_revoked", false, true, true)]
    [InlineData(423, null, true, false, false)]
    [InlineData(429, "rate_limited", true, false, false)]
    [InlineData(500, null, true, false, false)]
    [InlineData(502, null, true, false, false)]
    [InlineData(503, null, true, false, false)]
    [InlineData(503, "space_unavailable", false, false, false)]
    [InlineData(507, "insufficient_storage", true, false, false)]
    [InlineData(404, "not_found", false, false, false)]
    [InlineData(410, "cursor_expired", false, false, false)]
    public void Exception_classification(int status, string? code, bool transient, bool auth, bool revoked)
    {
        var ex = new SyncApiException((HttpStatusCode)status, code, "m", null, null);
        Assert.Equal(transient, ex.IsTransient);
        Assert.Equal(auth, ex.IsAuthFailure);
        Assert.Equal(revoked, ex.IsDeviceRevoked);
    }

    [Fact]
    public async Task Transport_errors_are_transient_and_cancellation_is_not_wrapped()
    {
        _stub.Respond(_ => throw new HttpRequestException("connection refused"));

        var ex = await Assert.ThrowsAsync<SyncApiException>(() => _api.GetAccountAsync(Ct));
        Assert.True(ex.IsTransport);
        Assert.True(ex.IsTransient);
        Assert.IsType<HttpRequestException>(ex.InnerException);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _api.GetAccountAsync(cts.Token));
    }

    [Theory]
    [InlineData("v3", "\"v3\"")]
    [InlineData("\"v3\"", "\"v3\"")]
    [InlineData("*", "*")]
    [InlineData("W/\"t1\"", "W/\"t1\"")]
    public async Task If_match_is_quoted_unless_star_or_weak(string given, string sent)
    {
        _stub.Respond(HttpStatusCode.OK, ItemJson).Respond(HttpStatusCode.NoContent).Respond(HttpStatusCode.OK, ItemJson);

        await _api.PatchItemAsync("f_1", "b.txt", null, given, Ct);
        Assert.Equal(sent, _stub.Last.Header("If-Match"));
        Assert.Equal("""{"name":"b.txt"}""", _stub.Last.BodyText);
        Assert.Equal(HttpMethod.Patch, _stub.Last.Method);

        await _api.DeleteItemAsync("f_1", given, Ct);
        Assert.Equal(sent, _stub.Last.Header("If-Match"));

        await _api.ReplaceContentAsync("f_1", given, new MemoryStream(), 0, null, null, Ct);
        Assert.Equal(sent, _stub.Last.Header("If-Match"));
    }

    [Fact]
    public async Task Optional_if_match_is_omitted()
    {
        _stub.Respond(HttpStatusCode.OK, ItemJson).Respond(HttpStatusCode.NoContent);

        await _api.PatchItemAsync("f_1", null, "d_2", null, Ct);
        Assert.Null(_stub.Last.Header("If-Match"));
        Assert.Equal("""{"parentId":"d_2"}""", _stub.Last.BodyText);

        await _api.DeleteItemAsync("f_1", null, Ct);
        Assert.Null(_stub.Last.Header("If-Match"));
        Assert.Equal(HttpMethod.Delete, _stub.Last.Method);
        Assert.Equal("/api/sync/v1/items/f_1", _stub.Last.Uri.PathAndQuery);
    }

    [Fact]
    public async Task Path_and_query_values_are_strictly_percent_encoded()
    {
        _stub.Respond(HttpStatusCode.OK, ItemJson).Respond(HttpStatusCode.Created, ItemJson);

        await _api.GetItemAsync("a+b ü", Ct);
        Assert.Equal("/api/sync/v1/items/a%2Bb%20%C3%BC", _stub.Last.Uri.PathAndQuery);

        await _api.UploadNewAsync("d_1", "a+b ü", new MemoryStream([1]), 1, null, "rename", null, Ct);
        Assert.Equal("/api/sync/v1/items/upload?parentId=d_1&name=a%2Bb%20%C3%BC&onConflict=rename", _stub.Last.Uri.PathAndQuery);
    }

    [Fact]
    public async Task Create_folder_posts_json()
    {
        _stub.Respond(HttpStatusCode.Created, ItemJson);

        await _api.CreateFolderAsync("root", "Neu", "fail", Ct);

        Assert.Equal(HttpMethod.Post, _stub.Last.Method);
        Assert.Equal("/api/sync/v1/items", _stub.Last.Uri.PathAndQuery);
        Assert.Equal("""{"parentId":"root","type":"folder","name":"Neu","onConflict":"fail"}""", _stub.Last.BodyText);
        Assert.StartsWith("application/json", _stub.Last.Header("Content-Type"));
    }

    [Fact]
    public async Task Unregister_deletes_current_device()
    {
        _stub.Respond(HttpStatusCode.NoContent);

        await _api.UnregisterCurrentDeviceAsync(Ct);

        Assert.Equal(HttpMethod.Delete, _stub.Last.Method);
        Assert.Equal("/api/sync/v1/devices/current", _stub.Last.Uri.PathAndQuery);
    }

    [Fact]
    public async Task Download_sends_range_and_if_range()
    {
        _stub.RespondBytes(HttpStatusCode.PartialContent, [4, 5, 6],
            r => r.Content.Headers.ContentRange = new ContentRangeHeaderValue(3, 5, 10));
        var dest = Expandable(1, 2, 3);
        var reported = new List<long>();

        var n = await _api.DownloadAsync("f_1", dest, 3, 3, "v2", new SyncProgress(reported.Add), Ct);

        Assert.Equal(3, n);
        Assert.Equal("bytes=3-5", _stub.Last.Header("Range"));
        Assert.Equal("\"v2\"", _stub.Last.Header("If-Range"));
        Assert.Equal("/api/sync/v1/items/f_1/content", _stub.Last.Uri.PathAndQuery);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, dest.ToArray());
        Assert.Equal(3, reported[^1]);
    }

    [Fact]
    public async Task Download_from_offset_without_length_sends_open_range()
    {
        _stub.RespondBytes(HttpStatusCode.PartialContent, [9],
            r => r.Content.Headers.ContentRange = new ContentRangeHeaderValue(7, 7, 8));
        var dest = new MemoryStream();

        await _api.DownloadAsync("f_1", dest, 7, null, null, null, Ct);

        Assert.Equal("bytes=7-", _stub.Last.Header("Range"));
        Assert.Null(_stub.Last.Header("If-Range"));
    }

    [Fact]
    public async Task Download_of_whole_file_sends_no_range()
    {
        _stub.RespondBytes(HttpStatusCode.OK, [1, 2]);
        var dest = new MemoryStream();

        Assert.Equal(2, await _api.DownloadAsync("f_1", dest, 0, null, "v2", null, Ct));

        Assert.Null(_stub.Last.Header("Range"));
        Assert.Null(_stub.Last.Header("If-Range"));
        Assert.Equal(new byte[] { 1, 2 }, dest.ToArray());
    }

    [Fact]
    public async Task Download_200_instead_of_206_restarts_at_zero()
    {
        _stub.RespondBytes(HttpStatusCode.OK, [7, 8, 9, 10]);
        var dest = Expandable(1, 2, 3);

        var n = await _api.DownloadAsync("f_1", dest, 3, null, "v1", null, Ct);

        Assert.Equal(4, n);
        Assert.Equal(new byte[] { 7, 8, 9, 10 }, dest.ToArray());
    }

    [Fact]
    public async Task Download_200_for_bounded_range_writes_nothing_and_throws()
    {
        _stub.RespondBytes(HttpStatusCode.OK, [7, 8, 9, 10]);
        var dest = Expandable(1, 2, 3);

        var ex = await Assert.ThrowsAsync<SyncApiException>(() => _api.DownloadAsync("f_1", dest, 3, 2, "v1", null, Ct));

        Assert.Equal(HttpStatusCode.OK, ex.Status);
        Assert.Equal("range_ignored", ex.Code);
        Assert.False(ex.IsTransient);
        Assert.Equal(new byte[] { 1, 2, 3 }, dest.ToArray());
    }

    [Fact]
    public async Task Resume_into_unseekable_destination_is_rejected_before_sending()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _api.DownloadAsync("f_1", new UnseekableStream(), 3, null, "v1", null, Ct));
        Assert.Empty(_stub.Requests);
    }

    [Fact]
    public async Task Missing_children_items_become_empty()
    {
        _stub.Respond(HttpStatusCode.OK, """{"nextPageToken":null,"cursor":"1"}""");

        var page = await _api.ListChildrenAsync("root", null, Ct);

        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task Broken_error_body_keeps_status()
    {
        _stub.Respond(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StreamContent(new FailingStream()) });

        // Downloads read headers first, so the error body is read (and breaks) while mapping the error.
        var ex = await Assert.ThrowsAsync<SyncApiException>(() => _api.DownloadAsync("f_1", new MemoryStream(), 0, null, null, null, Ct));

        Assert.Equal(HttpStatusCode.BadGateway, ex.Status);
        Assert.Null(ex.Code);
    }

    [Fact]
    public async Task Upload_sets_octet_stream_and_modified_at_header()
    {
        _stub.Respond(HttpStatusCode.Created, ItemJson).Respond(HttpStatusCode.OK, ItemJson);
        var modified = new DateTimeOffset(2026, 10, 15, 9, 8, 9, 123, TimeSpan.FromHours(2));
        var reported = new List<long>();

        var created = await _api.UploadNewAsync("root", "a.txt", new MemoryStream([1, 2, 3, 4]), 3, modified, "fail",
            new SyncProgress(reported.Add), Ct);

        Assert.Equal("f_1", created.Id);
        Assert.Equal(HttpMethod.Post, _stub.Last.Method);
        Assert.Equal("application/octet-stream", _stub.Last.Header("Content-Type"));
        Assert.Equal("3", _stub.Last.Header("Content-Length"));
        Assert.Equal("2026-10-15T07:08:09.123Z", _stub.Last.Header("X-Synclet-Modified-At"));
        Assert.Equal(new byte[] { 1, 2, 3 }, _stub.Last.Body);
        Assert.Equal(3, reported[^1]);

        await _api.ReplaceContentAsync("f_1", "v2", new MemoryStream([5]), 1, null, null, Ct);
        Assert.Equal(HttpMethod.Put, _stub.Last.Method);
        Assert.Equal("/api/sync/v1/items/f_1/content", _stub.Last.Uri.PathAndQuery);
        Assert.Equal("application/octet-stream", _stub.Last.Header("Content-Type"));
        Assert.Null(_stub.Last.Header("X-Synclet-Modified-At"));
    }

    [Fact]
    public async Task Short_upload_stream_fails()
    {
        var ex = await Assert.ThrowsAsync<SyncApiException>(() =>
            _api.UploadNewAsync("root", "a.txt", new MemoryStream([1]), 3, null, "fail", null, Ct));
        Assert.True(ex.IsTransport);
    }

    [Theory]
    [InlineData("files.example.com", "https://files.example.com/")]
    [InlineData("  https://files.example.com/some/path?q=1  ", "https://files.example.com/")]
    [InlineData("HTTPS://Files.Example.com:8443", "https://files.example.com:8443/")]
    [InlineData("192.168.1.5:8443", "https://192.168.1.5:8443/")]
    [InlineData("localhost:8443", "https://localhost:8443/")]
    [InlineData("http://127.8.9.1", "http://127.8.9.1/")]
    [InlineData("http://loopback", "http://localhost/")]
    [InlineData("http://localhost:8080", "http://localhost:8080/")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080/")]
    [InlineData("http://[::1]:8080", "http://[::1]:8080/")]
    public void ServerUrl_normalizes(string input, string expected) =>
        Assert.Equal(expected, ServerUrl.Normalize(input).AbsoluteUri);

    [Theory]
    [InlineData("http://example.com")]
    [InlineData("http://8.8.8.8")]
    [InlineData("http://192.168.1.5:8080")]
    [InlineData("http://10.0.0.2")]
    [InlineData("http://172.16.0.1")]
    [InlineData("http://nas.local")]
    [InlineData("http://localhost.example.com")]
    [InlineData("http://127.0.0.1.example.com")]
    [InlineData("HTTP://192.168.1.5")]
    [InlineData("http://[fd00::1]")]
    public void ServerUrl_allows_http_only_for_this_device(string input) =>
        Assert.Throws<HttpsRequiredException>(() => ServerUrl.Normalize(input));

    [Theory]
    [InlineData("ftp://files.example.com")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://")]
    [InlineData("https://u:p@files.example.com")]
    [InlineData("u@files.example.com")]
    public void ServerUrl_rejects(string input) =>
        Assert.Throws<ArgumentException>(() => ServerUrl.Normalize(input));

    /// <summary>A writable, growable stream positioned at its end (<c>new MemoryStream(byte[])</c> cannot grow).</summary>
    private static MemoryStream Expandable(params byte[] bytes)
    {
        var stream = new MemoryStream();
        stream.Write(bytes);
        return stream;
    }

    private sealed class UnseekableStream : MemoryStream
    {
        public override bool CanSeek => false;
    }

    private sealed class FailingStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromException<int>(new IOException("connection reset"));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Task.FromException<int>(new IOException("connection reset"));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>Synchronous IProgress (Progress&lt;T&gt; posts to the thread pool).</summary>
    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
