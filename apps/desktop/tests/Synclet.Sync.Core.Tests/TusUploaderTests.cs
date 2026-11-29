using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

public class TusUploaderTests
{
    private static readonly Uri Origin = new("https://files.example.com/");
    private static readonly DateTimeOffset Mtime = new(2026, 10, 15, 7, 8, 9, 123, TimeSpan.Zero);
    private static readonly TusTarget Target = TusTarget.New("root", "big.bin");
    private const int Chunk = 16 << 20;

    private readonly FakeTusServer _server = new();
    private readonly MemoryTusStateStore _state = new();
    private readonly FakeTimeProvider _fake = new();
    private readonly SignalTime _time;

    public TusUploaderTests() => _time = new SignalTime(_fake);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TusUploader Uploader(int chunk = Chunk) =>
        new(new HttpClient(_server), Origin, "syd_token", _state, _time, chunk);

    private static byte[] Data(int length) => Enumerable.Range(0, length).Select(i => (byte)(i % 251)).ToArray();

    private Task<SyncItem> Upload(byte[] data, TusUploader? uploader = null, TusTarget? target = null, IProgress<long>? progress = null) =>
        (uploader ?? Uploader()).UploadAsync(target ?? Target, new MemoryStream(data), data.Length, Mtime, progress, Ct);

    [Fact]
    public async Task Creates_and_patches_in_16_MiB_chunks()
    {
        var data = new byte[(33 << 20)];
        var item = await Upload(data);

        Assert.Equal("f_new", item.Id);
        var post = _server.Of("POST").Single();
        Assert.Equal("https://files.example.com/api/sync/v1/uploads", post.Uri.ToString());
        Assert.Equal(data.Length.ToString(), post.Header("Upload-Length"));
        Assert.Equal("1.0.0", post.Header("Tus-Resumable"));
        Assert.Equal("Bearer syd_token", post.Header("Authorization"));
        var meta = post.Header("Upload-Metadata")!.Split(',').ToDictionary(p => p.Split(' ')[0],
            p => Encoding.UTF8.GetString(Convert.FromBase64String(p.Split(' ')[1])));
        Assert.Equal("big.bin", meta["name"]);
        Assert.Equal("root", meta["parentId"]);
        Assert.Equal("rename", meta["onConflict"]);
        Assert.Equal("2026-10-15T07:08:09.123Z", meta["modifiedAt"]);

        var patches = _server.Of("PATCH").ToList();
        Assert.Equal([Chunk, Chunk, 1 << 20], patches.Select(p => p.Body.Length));
        Assert.Equal(["0", Chunk.ToString(), (2 * Chunk).ToString()], patches.Select(p => p.Header("Upload-Offset")));
        Assert.All(patches, p => Assert.Equal("application/offset+octet-stream", p.Header("Content-Type")));
        Assert.Empty(_state.Entries); // Forgotten after completion.
    }

    [Fact]
    public async Task Sends_the_right_bytes_and_reports_progress()
    {
        var data = Data(10_000);
        var seen = new List<long>();
        await Upload(data, Uploader(4096), progress: new Progress(seen.Add));

        Assert.Equal(data, _server.Of("PATCH").SelectMany(p => p.Body).ToArray());
        Assert.Equal([0L, 4096, 8192, 10_000], seen);
    }

    [Fact]
    public async Task Resumes_from_head_offset_after_restart()
    {
        var data = Data(10_000);
        _server.Uploads["u1"] = new FakeTusServer.Upload(data.Length) { Offset = 4096 };
        var key = TusUploader.Key(Target, data.Length, Mtime);
        _state.Set(key, "/api/sync/v1/uploads/u1", data.Length, Mtime);
        _state.Set(TusUploader.SlotKey(Target), key, data.Length, Mtime);

        await Upload(data, Uploader(4096));

        Assert.Empty(_server.Of("POST"));
        Assert.Equal(HttpMethod.Head, _server.Requests[0].Method);
        var patches = _server.Of("PATCH").ToList();
        Assert.Equal("4096", patches[0].Header("Upload-Offset"));
        Assert.Equal(data[4096..], patches.SelectMany(p => p.Body).ToArray());
    }

    [Fact]
    public async Task Changed_size_or_mtime_terminates_stored_upload()
    {
        var old = Data(5000);
        _server.Uploads["u1"] = new FakeTusServer.Upload(old.Length) { Offset = 100 };
        var oldKey = TusUploader.Key(Target, old.Length, Mtime);
        _state.Set(oldKey, "/api/sync/v1/uploads/u1", old.Length, Mtime);
        _state.Set(TusUploader.SlotKey(Target), oldKey, old.Length, Mtime);

        await Upload(Data(6000), Uploader(4096)); // Another size under the same target.

        var delete = Assert.Single(_server.Of("DELETE"));
        Assert.Equal("/api/sync/v1/uploads/u1", delete.Uri.AbsolutePath);
        Assert.Single(_server.Of("POST"));
        Assert.DoesNotContain(_server.Requests, r => r.Method == HttpMethod.Head);
        Assert.Empty(_state.Entries);
    }

    [Fact]
    public async Task Changed_mtime_terminates_stored_upload()
    {
        var data = Data(5000);
        _server.Uploads["u1"] = new FakeTusServer.Upload(data.Length) { Offset = 100 };
        var oldKey = TusUploader.Key(Target, data.Length, Mtime);
        _state.Set(oldKey, "/api/sync/v1/uploads/u1", data.Length, Mtime);
        _state.Set(TusUploader.SlotKey(Target), oldKey, data.Length, Mtime);

        await Uploader(4096).UploadAsync(Target, new MemoryStream(data), data.Length, Mtime.AddSeconds(5), null, Ct);

        Assert.Equal("/api/sync/v1/uploads/u1", Assert.Single(_server.Of("DELETE")).Uri.AbsolutePath);
        Assert.Single(_server.Of("POST"));
        Assert.Empty(_state.Entries);
    }

    [Fact]
    public async Task Stored_upload_with_other_length_on_the_server_is_terminated()
    {
        var data = Data(6000);
        _server.Uploads["u1"] = new FakeTusServer.Upload(1234) { Offset = 100 };
        _state.Set(TusUploader.Key(Target, data.Length, Mtime), "/api/sync/v1/uploads/u1", data.Length, Mtime);

        await Upload(data, Uploader(4096));

        Assert.Equal(["HEAD", "DELETE", "POST"], _server.Requests.Take(3).Select(r => r.Method.Method));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task Head_404_or_410_starts_over(HttpStatusCode status)
    {
        var data = Data(5000);
        _state.Set(TusUploader.Key(Target, data.Length, Mtime), "/api/sync/v1/uploads/gone", data.Length, Mtime);
        _server.Interceptors.Add(r => r.Method == HttpMethod.Head ? FakeTusServer.Plain(status) : null);

        await Upload(data, Uploader(4096));

        Assert.Single(_server.Of("POST"));
        Assert.Equal(data, _server.Of("PATCH").SelectMany(p => p.Body).ToArray());
    }

    [Fact]
    public async Task Locked_423_is_retried_five_times_at_2s()
    {
        var locked = 0;
        _server.Interceptors.Add(r => r.Method.Method == "PATCH" && locked++ < 5 ? FakeTusServer.Plain(HttpStatusCode.Locked) : null);

        var task = Upload(Data(100));
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(TimeSpan.FromSeconds(2), await _time.NextTimer(Ct)); // Armed after the 423 came back.
            Assert.Equal(i + 2, _server.Requests.Count); // POST + (i + 1) PATCH
            _fake.Advance(TimeSpan.FromSeconds(2));
        }
        Assert.Equal("f_new", (await task).Id);
        Assert.Equal(6, _server.Of("PATCH").Count());
    }

    [Fact]
    public async Task Locked_423_gives_up_after_five_retries()
    {
        _server.Interceptors.Add(r => r.Method.Method == "PATCH" ? FakeTusServer.Plain(HttpStatusCode.Locked) : null);

        var task = Upload(Data(100));
        for (var i = 0; i < 5; i++)
        {
            await _time.NextTimer(Ct);
            _fake.Advance(TimeSpan.FromSeconds(2));
        }
        var ex = await Assert.ThrowsAsync<SyncApiException>(() => task);
        Assert.Equal(HttpStatusCode.Locked, ex.Status);
        Assert.True(ex.IsTransient);
        Assert.Equal(6, _server.Of("PATCH").Count());
        Assert.NotEmpty(_state.Entries); // Still resumable.
    }

    [Fact]
    public async Task Locked_423_counter_resets_after_a_successful_chunk()
    {
        var data = Data(300);
        var locksAt = new Dictionary<string, int>();
        _server.Interceptors.Add(r =>
        {
            if (r.Method.Method != "PATCH" || r.Header("Upload-Offset") is not ("0" or "100")) return null;
            var n = locksAt.GetValueOrDefault(r.Header("Upload-Offset")!);
            locksAt[r.Header("Upload-Offset")!] = n + 1;
            return n < 4 ? FakeTusServer.Plain(HttpStatusCode.Locked) : null; // 4 + 4 > 5, but never 5 in a row.
        });

        var task = Upload(data, Uploader(100));
        for (var i = 0; i < 8; i++)
        {
            await _time.NextTimer(Ct);
            _fake.Advance(TimeSpan.FromSeconds(2));
        }
        Assert.Equal("f_new", (await task).Id);
    }

    [Fact]
    public async Task Non_seekable_source_skips_only_the_missing_bytes_on_forward_resync()
    {
        var data = Data(10_000);
        var injected = false;
        _server.Interceptors.Add(r =>
        {
            if (r.Method.Method != "PATCH" || injected || r.Header("Upload-Offset") != "4096") return null;
            injected = true;
            _server.Uploads["u1"].Offset = 8192; // The server is ahead of what we sent.
            return FakeTusServer.Plain(HttpStatusCode.Conflict, "Upload-Offset mismatch");
        });

        await Uploader(4096).UploadAsync(Target, new ForwardOnlyStream(data), data.Length, Mtime, null, Ct);

        Assert.Equal(["0", "4096", "8192"], _server.Of("PATCH").Select(p => p.Header("Upload-Offset")));
        Assert.Equal(data[8192..], _server.Of("PATCH").Last().Body);
    }

    [Fact]
    public async Task Non_seekable_source_resumes_from_head_offset()
    {
        var data = Data(10_000);
        _server.Uploads["u1"] = new FakeTusServer.Upload(data.Length) { Offset = 4096 };
        var key = TusUploader.Key(Target, data.Length, Mtime);
        _state.Set(key, "/api/sync/v1/uploads/u1", data.Length, Mtime);
        _state.Set(TusUploader.SlotKey(Target), key, data.Length, Mtime);

        await Uploader(4096).UploadAsync(Target, new ForwardOnlyStream(data), data.Length, Mtime, null, Ct);

        Assert.Equal(data[4096..], _server.Of("PATCH").SelectMany(p => p.Body).ToArray());
    }

    [Fact]
    public async Task Lost_item_fetch_after_completion_forgets_the_upload_and_reports_transient_error()
    {
        _server.CompleteWithoutBody = true;
        _server.Interceptors.Add(r => r.Method == HttpMethod.Get ? FakeTusServer.Plain(HttpStatusCode.BadGateway) : null);

        var task = Upload(Data(100));
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(TimeSpan.FromSeconds(1), await _time.NextTimer(Ct));
            _fake.Advance(TimeSpan.FromSeconds(1));
        }
        var ex = await Assert.ThrowsAsync<SyncApiException>(() => task);

        Assert.True(ex.IsTransient);
        Assert.Contains("f_new", ex.Message);
        Assert.Equal(3, _server.Of("GET").Count());
        Assert.Empty(_state.Entries); // The upload is published: the next attempt must not resume it.
    }

    [Fact]
    public async Task Item_fetch_recovers_after_a_transient_error()
    {
        _server.CompleteWithoutBody = true;
        var failed = false;
        _server.Interceptors.Add(r => r.Method == HttpMethod.Get && !failed && (failed = true) ? FakeTusServer.Plain(HttpStatusCode.BadGateway) : null);

        var task = Upload(Data(100));
        await _time.NextTimer(Ct);
        _fake.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal("f_new", (await task).Id);
        Assert.Empty(_state.Entries);
    }

    [Fact]
    public async Task Without_mtime_the_key_is_stable_and_no_metadata_is_sent()
    {
        var data = Data(100);
        _server.Interceptors.Add(r => r.Method.Method == "PATCH" ? FakeTusServer.Plain(HttpStatusCode.InternalServerError) : null);
        await Assert.ThrowsAsync<SyncApiException>(() => Uploader().UploadAsync(Target, new MemoryStream(data), data.Length, null, null, Ct));
        _server.Interceptors.Clear();

        await Uploader().UploadAsync(Target, new MemoryStream(data), data.Length, null, null, Ct);

        Assert.Single(_server.Of("POST")); // The second call resumed.
        Assert.DoesNotContain("modifiedAt", _server.Of("POST").Single().Header("Upload-Metadata")!);
    }

    [Fact]
    public async Task Offset_mismatch_409_resyncs_via_head()
    {
        var data = Data(10_000);
        var injected = false;
        _server.Interceptors.Add(r =>
        {
            if (r.Method.Method != "PATCH" || injected || r.Header("Upload-Offset") != "4096") return null;
            injected = true;
            _server.Uploads["u1"].Offset = 8192; // The server got further than we knew.
            return FakeTusServer.Plain(HttpStatusCode.Conflict, "Upload-Offset mismatch");
        });

        await Upload(data, Uploader(4096));

        Assert.Equal(["0", "4096", "8192"], _server.Of("PATCH").Select(p => p.Header("Upload-Offset")));
        Assert.Single(_server.Of("HEAD"));
    }

    [Fact]
    public async Task Offset_mismatch_409_resyncs_at_most_3_times()
    {
        _server.Interceptors.Add(r => r.Method.Method == "PATCH" ? FakeTusServer.Plain(HttpStatusCode.Conflict, "mismatch") : null);

        var ex = await Assert.ThrowsAsync<SyncApiException>(() => Upload(Data(100)));

        Assert.Equal(HttpStatusCode.Conflict, ex.Status);
        Assert.Equal(3, _server.Of("HEAD").Count());
        Assert.Equal(4, _server.Of("PATCH").Count());
    }

    [Fact]
    public async Task Completion_returns_item_from_body_or_X_Synclet_Item()
    {
        var fromBody = await Upload(Data(10));
        Assert.Equal("f_new", fromBody.Id);
        Assert.Empty(_server.Of("GET"));

        _server.CompleteWithoutBody = true;
        var fromHeader = await Upload(Data(10));
        Assert.Equal("f_new", fromHeader.Id);
        var get = Assert.Single(_server.Of("GET"));
        Assert.Equal("/api/sync/v1/items/f_new", get.Uri.AbsolutePath);
    }

    [Fact]
    public async Task Empty_file_completes_on_post()
    {
        var item = await Upload([]);

        Assert.Equal("f_new", item.Id);
        Assert.Equal(["POST"], _server.Requests.Select(r => r.Method.Method));
        Assert.Equal("0", _server.Last().Header("Upload-Length"));
        Assert.Empty(_state.Entries);
    }

    [Fact]
    public async Task Location_on_other_origin_is_rejected()
    {
        _server.Interceptors.Add(r => r.Method == HttpMethod.Post
            ? new HttpResponseMessage(HttpStatusCode.Created) { Headers = { { "Location", "https://evil.example.net/up/1" } } }
            : null);

        var ex = await Assert.ThrowsAsync<SyncApiException>(() => Upload(Data(10)));

        Assert.True(ex.IsTransport);
        Assert.Single(_server.Requests); // The token went nowhere else.
        Assert.Empty(_state.Entries);
    }

    [Fact]
    public async Task Stored_location_on_other_origin_is_not_used()
    {
        var data = Data(10);
        _state.Set(TusUploader.Key(Target, data.Length, Mtime), "https://evil.example.net/up/1", data.Length, Mtime);

        await Assert.ThrowsAsync<SyncApiException>(() => Upload(data));

        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Replace_412_at_completion_throws_conflict_with_item()
    {
        var target = TusTarget.Replace("f_1", "v1");
        _server.Interceptors.Add(r => r.Method.Method == "PATCH"
            ? FakeTusServer.Json(HttpStatusCode.PreconditionFailed,
                $$"""{"statusCode":412,"message":"stale","code":"conflict","item":{{FakeTusServer.ItemJson}}}""")
            : null);

        var ex = await Assert.ThrowsAsync<SyncApiException>(() => Upload(Data(100), target: target));

        Assert.Equal(HttpStatusCode.PreconditionFailed, ex.Status);
        Assert.Equal(SyncErrorCodes.Conflict, ex.Code);
        Assert.Equal("f_new", ex.Item?.Id);
        Assert.Empty(_state.Entries); // The server dropped the upload.
        var meta = Encoding.UTF8.GetString(Convert.FromBase64String(
            _server.Of("POST").Single().Header("Upload-Metadata")!.Split(',').Single(p => p.StartsWith("ifMatch ")).Split(' ')[1]));
        Assert.Equal("v1", meta);
    }

    [Fact]
    public async Task Server_error_at_completion_keeps_the_upload_resumable()
    {
        _server.Interceptors.Add(r => r.Method.Method == "PATCH" ? FakeTusServer.Plain(HttpStatusCode.InsufficientStorage) : null);

        var ex = await Assert.ThrowsAsync<SyncApiException>(() => Upload(Data(100)));

        Assert.Equal(HttpStatusCode.InsufficientStorage, ex.Status);
        Assert.Equal(2, _state.Entries.Count);
    }

    [Fact]
    public void Replace_target_accepts_only_content_etags()
    {
        Assert.Throws<ArgumentException>(() => TusTarget.Replace("f_1", "*"));
        Assert.Throws<ArgumentException>(() => TusTarget.Replace("f_1", "\"v1\""));
        Assert.NotNull(TusTarget.Replace("f_1", "v12"));
    }

    [Fact]
    public async Task Api_client_routes_large_uploads_through_tus()
    {
        var api = new SyncApiClient(new HttpClient(_server), Origin, "syd_token", _time);
        var length = SyncApiClient.DirectUploadLimit + 1;

        var item = await api.UploadNewAsync("root", "big.bin", new ZeroStream(length), length, Mtime, "fail", null, Ct);

        Assert.Equal("f_new", item.Id);
        Assert.Equal("/api/sync/v1/uploads", _server.Of("POST").Single().Uri.AbsolutePath);
        Assert.Equal(3, _server.Of("PATCH").Count());
    }

    [Fact]
    public async Task Api_client_replaces_large_files_via_tus_only_with_version_etag()
    {
        var api = new SyncApiClient(new HttpClient(_server), Origin, "syd_token", _time);
        var length = SyncApiClient.DirectUploadLimit + 1;

        await api.ReplaceContentAsync("f_1", "v3", new ZeroStream(length), length, Mtime, null, Ct);
        Assert.Single(_server.Of("POST"));

        _server.Interceptors.Add(r => r.Method == HttpMethod.Put ? FakeTusServer.Json(HttpStatusCode.OK, FakeTusServer.ItemJson) : null);
        await api.ReplaceContentAsync("f_1", "*", new ZeroStream(length), length, Mtime, null, Ct);
        Assert.Single(_server.Of("PUT"));
        Assert.Single(_server.Of("POST"));
    }

    /// <summary>Wraps the fake clock and reports the due time of every timer that gets armed.</summary>
    private sealed class SignalTime(FakeTimeProvider inner) : TimeProvider
    {
        private readonly global::System.Threading.Channels.Channel<TimeSpan> _armed = global::System.Threading.Channels.Channel.CreateUnbounded<TimeSpan>();

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            if (dueTime != Timeout.InfiniteTimeSpan) _armed.Writer.TryWrite(dueTime);
            return timer;
        }

        public async Task<TimeSpan> NextTimer(CancellationToken ct) => await _armed.Reader.ReadAsync(ct);
    }

    private sealed class ForwardOnlyStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Progress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private sealed class ZeroStream(long length) : Stream
    {
        private long _pos;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => _pos = value; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - _pos);
            Array.Clear(buffer, offset, n);
            _pos += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
