using System.Net;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.State;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

public sealed class UploadQueueTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LocalMtime = new(2026, 2, 27, 14, 30, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("synclet-upload-").FullName;
    private readonly FakeSyncServer _server = new();
    private readonly TrackingTimeProvider _clock = new(Start);
    private readonly ZonedTime _time;
    private readonly Channel<UploadResult> _done = Channel.CreateUnbounded<UploadResult>();
    private readonly Channel<(UploadRequest Request, SyncApiException Error)> _failed =
        Channel.CreateUnbounded<(UploadRequest, SyncApiException)>();
    private readonly CancellationTokenSource _stop = new();
    private SyncStateDb _db;
    private UploadQueue? _queue;
    private Task? _run;

    public UploadQueueTests()
    {
        // UTC+1 without daylight saving: 08:00Z is 09:00 local on every platform.
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test+1", TimeSpan.FromHours(1), "Test+1", "Test+1");
        _time = new ZonedTime(_clock, zone);
        _db = SyncStateDb.Open(Path.Combine(_dir, "state.db"), _time);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _db.Dispose();
        _stop.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private UploadQueue Queue => _queue ??= new UploadQueue(_server, _db, _time, "DevTux", "Linux");

    private void Run(Func<UploadResult, Task>? completed = null) => _run = Queue.RunAsync(
        completed ?? (r => _done.Writer.WriteAsync(r).AsTask()),
        (r, e) => _failed.Writer.WriteAsync((r, e)).AsTask(),
        _stop.Token);

    private async Task StopAsync()
    {
        if (_run is null) return;
        await _stop.CancelAsync();
        await _run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        _run = null;
    }

    private async Task<UploadResult> NextResultAsync() =>
        await _done.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);

    private async Task<(UploadRequest Request, SyncApiException Error)> NextFailureAsync() =>
        await _failed.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);

    /// <summary>Completes once the queue is empty (<c>completed</c> runs before the entry is removed).</summary>
    private async Task WaitEmptyAsync()
    {
        var empty = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (Queue.Pending == 0) empty.TrySetResult();
        }
        Queue.Changed += Check;
        try
        {
            Check();
            await empty.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        finally
        {
            Queue.Changed -= Check;
        }
    }

    private string LocalFile(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, LocalMtime.UtcDateTime);
        return path;
    }

    private static UploadRequest New(string key, string parentId, string name, string path) =>
        new(key, null, parentId, name, path, null);

    private static UploadRequest Replace(string key, SyncItem item, string path, string? baseEtag = null) =>
        new(key, item.Id, item.ParentId, item.Name, path, baseEtag ?? item.ContentEtag);

    private static SyncApiException Error(HttpStatusCode status, string? code) => new(status, code, $"{(int)status}", null, null);

    /// <summary>
    /// The file is saved again (<paramref name="again"/> queued) once the server has read the first upload completely and
    /// before it answers. A save before that ends the attempt (<see cref="File_changed_between_hash_and_upload_is_not_published_half"/>).
    /// </summary>
    private void SaveAgainOnceSent(string path, string text, UploadRequest again)
    {
        var saved = false;
        Queue.Progress += p =>
        {
            if (saved || p.Ended || p.BytesSent != p.BytesTotal) return;
            saved = true;
            File.WriteAllText(path, text);
            Queue.Enqueue(again);
        };
    }

    private int Uploads(string prefix) => _server.Calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));

    [Fact]
    public async Task New_file_uploads_once()
    {
        var path = LocalFile("Bericht.docx", "lokal");
        Queue.Enqueue(New("k1", "root", "Bericht.docx", path));
        Assert.Equal(1, Queue.Pending);

        Run();
        var result = await NextResultAsync();

        Assert.Equal("Bericht.docx", result.Item.Name);
        Assert.Equal("lokal", _server.ContentText(result.Item.Id));
        Assert.Equal(LocalMtime, _server[result.Item.Id].ModifiedAt);
        Assert.Null(result.ConflictCopy);
        Assert.Null(result.ServerVersionOf);
        Assert.Equal("k1", result.Request.Key);
        Assert.Equal(["upload root/Bericht.docx fail"], _server.Calls);
        await WaitEmptyAsync();
    }

    [Fact]
    public async Task Name_conflict_with_identical_file_reuses_it()
    {
        var existing = _server.AddFile("root", "Bericht.docx", "lokal");
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        var result = await NextResultAsync();

        Assert.Equal(existing.Id, result.Item.Id);
        Assert.Null(result.ConflictCopy);
        Assert.Equal(["upload root/Bericht.docx fail"], _server.Calls);
        Assert.Equal(1, _server[existing.Id].Version);
    }

    [Fact]
    public async Task Name_conflict_with_other_file_renames()
    {
        var existing = _server.AddFile("root", "Bericht.docx", "fremd");
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        var result = await NextResultAsync();

        Assert.Equal("Bericht (2).docx", result.Item.Name);
        Assert.Equal("lokal", _server.ContentText(result.Item.Id));
        Assert.Equal("fremd", _server.ContentText(existing.Id));
        Assert.Equal(["upload root/Bericht.docx fail", "upload root/Bericht.docx rename"], _server.Calls);
    }

    [Fact]
    public async Task Replace_uploads_with_if_match()
    {
        var item = _server.AddFile("root", "Bericht.docx", "alt");
        Queue.Enqueue(Replace("k1", item, LocalFile("Bericht.docx", "neu")));

        Run();
        var result = await NextResultAsync();

        Assert.Equal(item.Id, result.Item.Id);
        Assert.Equal("v2", result.Item.ContentEtag);
        Assert.Equal("neu", _server.ContentText(item.Id));
        Assert.Equal(LocalMtime, _server[item.Id].ModifiedAt);
        Assert.Equal([$"put {item.Id} If-Match v1"], _server.Calls);
    }

    [Fact]
    public async Task Replace_conflict_uploads_conflict_copy_and_flags_server_version()
    {
        var folder = _server.AddFolder("root", "Akten");
        var item = _server.AddFile(folder.Id, "Bericht.docx", "original");
        _server.Write(item.Id, "vom Server");
        Queue.Enqueue(Replace("k1", item, LocalFile("Bericht.docx", "lokal"), baseEtag: "v1"));

        Run();
        var result = await NextResultAsync();

        Assert.NotNull(result.ConflictCopy);
        Assert.Equal("Bericht (Konflikt DevTux 2026-03-01 09-00).docx", result.ConflictCopy.Name);
        Assert.Equal(folder.Id, result.ConflictCopy.ParentId);
        Assert.Equal("lokal", _server.ContentText(result.ConflictCopy.Id));
        Assert.Equal(item.Id, result.ServerVersionOf);
        Assert.Equal(item.Id, result.Item.Id);
        Assert.Equal("v2", result.Item.ContentEtag);
        Assert.Equal("vom Server", _server.ContentText(item.Id));
    }

    [Fact]
    public async Task Conflict_copy_keeps_its_name_when_retried()
    {
        _clock.Advance(TimeSpan.FromSeconds(59)); // 09:00:59 local: the retry runs in the next minute
        var item = _server.AddFile("root", "Bericht.docx", "original");
        _server.Write(item.Id, "vom Server");
        var failOnce = true;
        _server.BeforeCall = c =>
        {
            if (failOnce && c.StartsWith("upload", StringComparison.Ordinal))
            {
                failOnce = false;
                throw Error(HttpStatusCode.BadGateway, null);
            }
        };
        Queue.Enqueue(Replace("k1", item, LocalFile("Bericht.docx", "lokal"), baseEtag: "v1"));

        Run();
        await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(2), Ct);
        _clock.Advance(TimeSpan.FromSeconds(2));
        var result = await NextResultAsync();

        Assert.Equal("Bericht (Konflikt DevTux 2026-03-01 09-00).docx", result.ConflictCopy!.Name);
        Assert.Equal(2, Uploads("upload root/Bericht (Konflikt DevTux 2026-03-01 09-00).docx"));
    }

    [Fact]
    public async Task Replace_conflict_with_identical_content_is_not_a_conflict()
    {
        var item = _server.AddFile("root", "Bericht.docx", "original");
        _server.Write(item.Id, "gleich");
        Queue.Enqueue(Replace("k1", item, LocalFile("Bericht.docx", "gleich"), baseEtag: "v1"));

        Run();
        var result = await NextResultAsync();

        Assert.Null(result.ConflictCopy);
        Assert.Null(result.ServerVersionOf);
        Assert.Equal(item.Id, result.Item.Id);
        Assert.Equal("v2", result.Item.ContentEtag);
        Assert.Equal([$"put {item.Id} If-Match v1"], _server.Calls);
    }

    [Fact]
    public async Task Replace_with_the_unchanged_server_content_sends_nothing()
    {
        var item = _server.AddFile("root", "a.txt", "same");
        _db.UpsertItems([item]);
        var path = LocalFile("a.txt", "same");
        File.SetLastWriteTimeUtc(path, item.ModifiedAt.UtcDateTime);
        Queue.Enqueue(Replace("k1", item, path));

        Run();
        var result = await NextResultAsync();

        Assert.Equal((item.Id, "v1"), (result.Item.Id, result.Item.ContentEtag));
        Assert.Equal([$"item {item.Id}"], _server.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Large_file_is_hashed_only_when_its_content_must_be_compared(bool conflict)
    {
        var item = _server.AddFile("root", "a.bin", "old");
        var path = Path.Combine(_dir, "a.bin");
        await using (var file = File.Create(path)) file.SetLength(SyncApiClient.DirectUploadLimit + 1);
        var hashed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Queue.Hashing = hashed.Enqueue;
        Queue.Enqueue(Replace("k1", item, path, conflict ? "v0" : null));

        Run();
        var result = await NextResultAsync();

        Assert.Equal(conflict, result.ConflictCopy is not null);
        Assert.Equal(SyncApiClient.DirectUploadLimit + 1, (result.ConflictCopy ?? result.Item).Size);
        Assert.Empty(hashed); // the server's version has another size
    }

    [Fact]
    public async Task Large_file_with_the_content_of_the_server_is_not_sent_again()
    {
        var path = Path.Combine(_dir, "a.bin");
        await using (var file = File.Create(path)) file.SetLength(SyncApiClient.DirectUploadLimit + 1);
        var item = _server.AddFile("root", "a.bin", new string('\0', (int)SyncApiClient.DirectUploadLimit + 1));
        var hashed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Queue.Hashing = hashed.Enqueue;
        Queue.Enqueue(Replace("k1", item, path, "v0"));

        Run();
        var result = await NextResultAsync();

        Assert.Null(result.ConflictCopy);
        Assert.Equal("v1", result.Item.ContentEtag);
        Assert.Single(hashed);
    }

    [Fact]
    public async Task Replace_of_deleted_file_uploads_as_new()
    {
        var folder = _server.AddFolder("root", "Akten");
        var item = _server.AddFile(folder.Id, "Bericht.docx", "alt");
        _server.Delete(item.Id);
        Queue.Enqueue(Replace("k1", item, LocalFile("Bericht.docx", "neu")));

        Run();
        var result = await NextResultAsync();

        Assert.NotEqual(item.Id, result.Item.Id);
        Assert.Equal(folder.Id, result.Item.ParentId);
        Assert.Equal("Bericht.docx", result.Item.Name);
        Assert.Equal("neu", _server.ContentText(result.Item.Id));
        Assert.Null(result.ConflictCopy);
        Assert.Equal([$"put {item.Id} If-Match v1", $"upload {folder.Id}/Bericht.docx fail"], _server.Calls);
    }

    [Fact]
    public async Task Replace_with_deleted_parent_uploads_to_space_root()
    {
        var space = _server.AddSpace("Team");
        var root = _server.RootOf(space);
        var folder = _server.AddFolder(root, "Akten");
        var item = _server.AddFile(folder.Id, "Bericht.docx", "alt");
        _db.ReplaceSpaces((await _server.GetAccountAsync(Ct)).Spaces);
        _db.UpsertItems([_server[root], folder, item]);
        _server.Delete(folder.Id);
        _server.Calls.Clear();
        Queue.Enqueue(Replace("k1", item, LocalFile("Bericht.docx", "neu")));

        Run();
        var result = await NextResultAsync();

        Assert.Equal(root, result.Item.ParentId);
        Assert.Equal("neu", _server.ContentText(result.Item.Id));
        Assert.Equal([$"put {item.Id} If-Match v1", $"upload {folder.Id}/Bericht.docx fail", $"upload {root}/Bericht.docx fail"],
            _server.Calls);
    }

    [Fact]
    public async Task Replace_whose_folder_left_the_mirror_too_stays_in_its_space()
    {
        var space = _server.AddSpace("Team");
        var root = _server.RootOf(space);
        var folder = _server.AddFolder(root, "sub");
        var item = _server.AddFile(folder.Id, "a.txt", "old");
        _db.ReplaceSpaces((await _server.GetAccountAsync(Ct)).Spaces);
        _db.UpsertItems([_server[root], folder, item]);
        Queue.Enqueue(Replace("k1", item, LocalFile("a.txt", "new")));
        _server.Delete(folder.Id);
        _db.DeleteSubtree(folder.Id);

        Run();
        var result = await NextResultAsync();

        Assert.Equal(root, result.Item.ParentId);
    }

    [Theory]
    [InlineData(0, false)] // no connection: the account's state shows it
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(429, true)]
    public async Task Server_or_connection_errors_are_never_given_up(int status, bool reported)
    {
        var failing = true;
        _server.BeforeCall = c =>
        {
            if (failing && c.StartsWith("upload", StringComparison.Ordinal))
                throw status == 0 ? SyncApiException.Transport(new HttpRequestException("offline")) : Error((HttpStatusCode)status, null);
        };
        var blocked = 0;
        Queue.Blocked += (_, _) => Interlocked.Increment(ref blocked);
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        foreach (var seconds in new[] { 2, 4, 8, 16, 32, 64, 128, 256, 300, 300, 300, 300 })
        {
            await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(seconds), Ct);
            Assert.Equal(1, Queue.Pending);
            if (seconds < 300) Assert.Equal(0, Volatile.Read(ref blocked));
            _clock.Advance(TimeSpan.FromSeconds(seconds));
        }
        await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(300), Ct);
        Assert.False(_failed.Reader.TryRead(out _));
        Assert.Equal(reported, Volatile.Read(ref blocked) > 0);

        failing = false;
        _clock.Advance(TimeSpan.FromSeconds(300));
        Assert.Equal("lokal", _server.ContentText((await NextResultAsync()).Item.Id));
        await WaitEmptyAsync();
    }

    [Fact]
    public async Task Repeated_not_found_is_given_up_after_10_whatever_failed_before()
    {
        var calls = 0;
        _server.BeforeCall = c =>
        {
            if (!c.StartsWith("upload", StringComparison.Ordinal)) return;
            throw ++calls <= 2 ? Error(HttpStatusCode.BadGateway, null) : Error(HttpStatusCode.NotFound, SyncErrorCodes.NotFound);
        };
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        foreach (var seconds in new[] { 2, 4, 8, 16, 32, 64, 128, 256, 300, 300, 300 })
        {
            await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(seconds), Ct);
            Assert.Equal(1, Queue.Pending);
            _clock.Advance(TimeSpan.FromSeconds(seconds));
        }
        var (request, error) = await NextFailureAsync();

        Assert.Equal("k1", request.Key);
        Assert.Equal(HttpStatusCode.NotFound, error.Status);
        Assert.Equal(12, Uploads("upload"));
        await WaitEmptyAsync();
        Assert.Empty(_db.NextDueUploads(DateTimeOffset.MaxValue, 10));
    }

    [Fact]
    public async Task Transient_error_then_success_completes()
    {
        var fails = 2;
        _server.BeforeCall = c =>
        {
            if (fails > 0 && c.StartsWith("upload", StringComparison.Ordinal))
            {
                fails--;
                throw Error(HttpStatusCode.TooManyRequests, SyncErrorCodes.RateLimited);
            }
        };
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(2), Ct);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(4), Ct);
        _clock.Advance(TimeSpan.FromSeconds(4));
        var result = await NextResultAsync();

        Assert.Equal("Bericht.docx", result.Item.Name);
        Assert.Equal(3, Uploads("upload"));
        await WaitEmptyAsync();
    }

    [Fact]
    public async Task Too_large_fails_immediately()
    {
        _server.MaxUploadBytes = 4;
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        var (_, error) = await NextFailureAsync();

        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, SyncErrorCodes.TooLarge), (error.Status, error.Code));
        Assert.Equal(1, Uploads("upload"));
        await WaitEmptyAsync();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, SyncErrorCodes.InvalidName)]
    [InlineData(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden)]
    public async Task Permanent_errors_fail_immediately(HttpStatusCode status, string code)
    {
        var item = _server.AddFile("root", "Bericht.docx", "alt");
        _server.BeforeCall = c =>
        {
            if (c.StartsWith("put", StringComparison.Ordinal)) throw Error(status, code);
        };
        Queue.Enqueue(Replace("k1", item, LocalFile("Bericht.docx", "neu")));

        Run();
        var (_, error) = await NextFailureAsync();

        Assert.Equal(status, error.Status);
        Assert.Equal(code, error.Code);
        Assert.Equal(1, Uploads("put"));
        await WaitEmptyAsync();
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, SyncErrorCodes.SpaceUnavailable)]
    [InlineData(HttpStatusCode.InsufficientStorage, SyncErrorCodes.InsufficientStorage)]
    public async Task Unavailable_space_or_full_storage_waits_without_giving_up(HttpStatusCode status, string code)
    {
        var blocked = new List<string>();
        Queue.Blocked += (r, e) => { lock (blocked) blocked.Add($"{r.Key} {(int)e.Status} {e.Code}"); };
        var fails = MaxAttemptsPlus2;
        _server.BeforeCall = c =>
        {
            if (fails > 0 && c.StartsWith("upload", StringComparison.Ordinal))
            {
                fails--;
                throw Error(status, code);
            }
        };
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        for (var i = 0; i < MaxAttemptsPlus2; i++)
        {
            await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(300), Ct);
            var row = _db.GetUploadByKey("k1")!;
            Assert.Equal(0, row.Attempts);
            Assert.Equal(code, row.LastError);
            _clock.Advance(TimeSpan.FromSeconds(300));
        }
        var result = await NextResultAsync();

        Assert.Equal("lokal", _server.ContentText(result.Item.Id));
        Assert.Equal(MaxAttemptsPlus2 + 1, Uploads("upload"));
        lock (blocked) Assert.Equal(Enumerable.Repeat($"k1 {(int)status} {code}", MaxAttemptsPlus2), blocked);
        Assert.False(_failed.Reader.TryRead(out _));
        await WaitEmptyAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upload_waits_until_the_server_has_space_again(bool replace)
    {
        var item = _server.AddFile("root", "a.txt", "old");
        _server.FreeBytes = 4;
        var path = LocalFile("a.txt", "local");
        Queue.Enqueue(replace ? Replace("k1", item, path) : New("k1", "root", "new.txt", path));

        Run();
        await _clock.WaitForTimerAsync(UploadQueue.BlockedRetry, Ct);
        Assert.Equal(SyncErrorCodes.InsufficientStorage, _db.GetUploadByKey("k1")!.LastError);
        Assert.Equal("old", _server.ContentText(item.Id));

        _server.FreeBytes = 5;
        _clock.Advance(UploadQueue.BlockedRetry);
        var result = await NextResultAsync();

        Assert.Equal("local", _server.ContentText(result.Item.Id));
        Assert.Equal(0, _server.FreeBytes);
        Assert.False(_failed.Reader.TryRead(out _));
    }

    private const int MaxAttemptsPlus2 = UploadQueue.MaxAttempts + 2;

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, SyncErrorCodes.InvalidRequest)]
    [InlineData(HttpStatusCode.MethodNotAllowed, null)]
    [InlineData(HttpStatusCode.Conflict, SyncErrorCodes.InvalidMove)]
    [InlineData(HttpStatusCode.Gone, null)]
    [InlineData(HttpStatusCode.UnprocessableEntity, null)]
    public async Task Other_client_errors_fail_immediately(HttpStatusCode status, string? code)
    {
        _server.BeforeCall = c =>
        {
            if (c.StartsWith("upload", StringComparison.Ordinal)) throw Error(status, code);
        };
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        var (_, error) = await NextFailureAsync();

        Assert.Equal(status, error.Status);
        Assert.Equal(1, Uploads("upload"));
        await WaitEmptyAsync();
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout, null)]
    [InlineData(HttpStatusCode.NotFound, SyncErrorCodes.NotFound)]
    [InlineData(HttpStatusCode.Locked, null)]
    [InlineData(HttpStatusCode.TooManyRequests, SyncErrorCodes.RateLimited)]
    [InlineData(HttpStatusCode.Conflict, null)] // tus offset mismatch (plain text) after its resyncs
    public async Task Retryable_client_errors_back_off(HttpStatusCode status, string? code)
    {
        var fails = 1;
        _server.BeforeCall = c =>
        {
            if (fails > 0 && c.StartsWith("upload", StringComparison.Ordinal))
            {
                fails--;
                throw Error(status, code);
            }
        };
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(1, _db.GetUploadByKey("k1")!.Attempts);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await NextResultAsync();

        Assert.Equal(2, Uploads("upload"));
        Assert.False(_failed.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Raw_network_errors_are_retried()
    {
        var errors = new Queue<Exception>([new HttpRequestException("reset"), new TaskCanceledException("timeout")]);
        _server.BeforeCall = c =>
        {
            if (errors.Count > 0 && c.StartsWith("upload", StringComparison.Ordinal)) throw errors.Dequeue();
        };
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(2), Ct);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(4), Ct);
        _clock.Advance(TimeSpan.FromSeconds(4));
        await NextResultAsync();

        Assert.Equal(3, Uploads("upload"));
    }

    [Fact]
    public async Task Error_during_shutdown_costs_no_attempt()
    {
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeCall = c =>
        {
            if (!c.StartsWith("upload", StringComparison.Ordinal)) return;
            _stop.Cancel();
            called.TrySetResult();
            throw new HttpRequestException("connection torn down");
        };
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        await called.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await StopAsync(); // waits for the worker

        var row = _db.GetUploadByKey("k1")!;
        Assert.Equal(0, row.Attempts);
        Assert.Null(row.LastError);
        Assert.Equal(1, Uploads("upload"));
        Assert.False(_failed.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Superseded_entry_that_fails_is_not_reported()
    {
        var path = LocalFile("Bericht.docx", "erste Fassung");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeCallAsync = async _ =>
        {
            if (entered.Task.IsCompleted) return;
            entered.TrySetResult();
            await release.Task;
            throw Error(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden);
        };
        Queue.Enqueue(New("k1", "root", "Bericht.docx", path));

        Run();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Queue.Enqueue(New("k1", "root", "Bericht.docx", path));
        release.SetResult();
        var result = await NextResultAsync();

        Assert.Equal("erste Fassung", _server.ContentText(result.Item.Id));
        Assert.False(_failed.Reader.TryRead(out _));
        await WaitEmptyAsync();
    }

    [Fact]
    public async Task Throwing_callback_does_not_stop_the_queue()
    {
        var errors = Channel.CreateUnbounded<Exception>();
        Queue.CallbackError += e => errors.Writer.TryWrite(e);
        var handlerThrew = false;
        Queue.Changed += () =>
        {
            if (handlerThrew) return;
            handlerThrew = true;
            throw new InvalidOperationException("handler");
        };
        Queue.Enqueue(New("k1", "root", "a.txt", LocalFile("a.txt", "a")));

        Run(_ => throw new InvalidOperationException("callback"));
        // The Changed handler fails once (on Enqueue), the completed callback on every upload.
        while ((await errors.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct)).Message != "callback") { }
        await WaitEmptyAsync();
        Queue.Enqueue(New("k2", "root", "b.txt", LocalFile("b.txt", "b")));
        await WaitEmptyAsync();

        Assert.Equal(["upload root/a.txt fail", "upload root/b.txt fail"], _server.Calls);
        Assert.False(_run!.IsCompleted);
        Assert.True(handlerThrew);
    }

    [Fact]
    public async Task Missing_local_file_drops_entry()
    {
        Queue.Enqueue(New("k1", "root", "weg.docx", Path.Combine(_dir, "weg.docx")));

        Run();
        await WaitEmptyAsync();
        await StopAsync();

        Assert.Empty(_server.Calls);
        Assert.False(_done.Reader.TryRead(out _));
        Assert.False(_failed.Reader.TryRead(out _));
    }

    [Fact]
    public async Task File_held_open_by_an_editor_still_uploads()
    {
        var path = LocalFile("Bericht.docx", "lokal");
        await using var editor = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Queue.Enqueue(New("k1", "root", "Bericht.docx", path));

        Run();
        var result = await NextResultAsync();

        Assert.Equal("lokal", _server.ContentText(result.Item.Id));
    }

    [Theory]
    [InlineData("zweite!", false)]
    [InlineData("zweite!", true)] // size and time stay: only the content tells
    [InlineData("eine längere Fassung", false)]
    public async Task File_changed_between_hash_and_upload_is_not_published_half(string second, bool keepTime)
    {
        var path = LocalFile("a.txt", "erste F");
        var changed = false;
        _server.BeforeCall = c =>
        {
            if (changed || !c.StartsWith("upload", StringComparison.Ordinal)) return;
            changed = true;
            File.WriteAllText(path, second);
            if (keepTime) File.SetLastWriteTimeUtc(path, LocalMtime.UtcDateTime);
        };
        Queue.Enqueue(New("k1", "root", "a.txt", path));

        Run();
        await _clock.WaitForTimerAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(1, Queue.Pending);
        Assert.False(_done.Reader.TryRead(out _));
        _clock.Advance(TimeSpan.FromSeconds(2));
        var result = await NextResultAsync();

        Assert.Equal("a.txt", result.Item.Name); // the first attempt left nothing on the server
        Assert.Equal(second, _server.ContentText(result.Item.Id));
        Assert.Equal(File.GetLastWriteTimeUtc(path), result.LocalModifiedAt!.Value.UtcDateTime);
        Assert.False(_failed.Reader.TryRead(out _));
    }

    [Fact]
    public async Task File_written_all_the_time_backs_off_and_does_not_hold_up_others()
    {
        var path = LocalFile("log.txt", "0");
        var writes = 0;
        var writing = true;
        _server.BeforeCall = c =>
        {
            if (writing && c.Contains("log.txt", StringComparison.Ordinal)) File.WriteAllText(path, $"Zeile {++writes}");
        };
        var blocked = new System.Collections.Concurrent.ConcurrentQueue<SyncApiException>();
        Queue.Blocked += (_, e) => blocked.Enqueue(e);
        Queue.Enqueue(New("log", "root", "log.txt", path));

        Run();
        for (var n = 0; n < UploadQueue.MaxAttempts; n++)
        {
            var wait = UploadQueue.Backoff(n);
            await _clock.WaitForTimerAsync(wait, Ct);
            Assert.Equal(n + 1, writes);
            Assert.Equal(n + 1 == UploadQueue.MaxAttempts ? 1 : 0, blocked.Count);
            // A newer save of the file is queued: it waits as well instead of starting over.
            Queue.Enqueue(New("log", "root", "log.txt", path));
            await _clock.WaitForTimerAsync(wait, Ct);
            Assert.Equal(n + 1, writes);
            // Other files go on.
            Queue.Enqueue(New($"k{n}", "root", $"{n}.txt", LocalFile($"{n}.txt", "x")));
            Assert.Equal($"{n}.txt", (await NextResultAsync()).Item.Name);
            await _clock.WaitForTimerAsync(wait, Ct);
            if (n + 1 == UploadQueue.MaxAttempts) writing = false;
            _clock.Advance(wait);
        }

        var result = await NextResultAsync();
        await WaitEmptyAsync();
        Assert.Equal($"Zeile {writes}", _server.ContentText(result.Item.Id));
        Assert.Equal(SyncErrorCodes.FileChanging, blocked.Single().Code);
        Assert.False(_failed.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Cancelled_entry_is_not_uploaded()
    {
        Queue.Enqueue(New("k1", "root", "a.txt", LocalFile("a.txt", "a")));
        Queue.Enqueue(New("k2", "root", "b.txt", LocalFile("b.txt", "b")));
        Queue.Cancel("k1");
        Queue.Cancel("unknown");

        Run();
        var result = await NextResultAsync();
        await WaitEmptyAsync();

        Assert.Equal("k2", result.Request.Key);
        Assert.Equal(["upload root/b.txt fail"], _server.Calls);
    }

    [Fact]
    public async Task Later_enqueue_with_same_key_replaces_pending()
    {
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("alt.tmp", "erste Fassung")));
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("neu.tmp", "zweite Fassung")));
        Assert.Equal(1, Queue.Pending);

        Run();
        var result = await NextResultAsync();
        await StopAsync();

        Assert.Equal("zweite Fassung", _server.ContentText(result.Item.Id));
        Assert.Equal(["upload root/Bericht.docx fail"], _server.Calls);
        Assert.False(_done.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Enqueue_while_in_flight_uploads_again_on_top_of_the_first()
    {
        var item = _server.AddFile("root", "Bericht.docx", "alt");
        var path = LocalFile("Bericht.docx", "erste Fassung");
        // An editor saves again before the first upload returned; the platform still knows only v1.
        SaveAgainOnceSent(path, "zweite Fassung", Replace("k1", item, path));
        Queue.Enqueue(Replace("k1", item, path));

        Run();
        var first = await NextResultAsync();
        var second = await NextResultAsync();

        Assert.Equal("v2", first.Item.ContentEtag);
        Assert.Equal("v3", second.Item.ContentEtag);
        Assert.Null(second.ConflictCopy);
        Assert.Equal("zweite Fassung", _server.ContentText(item.Id));
        Assert.Equal([$"put {item.Id} If-Match v1", $"put {item.Id} If-Match v2"], _server.Calls);
        await WaitEmptyAsync();
    }

    [Fact]
    public async Task Enqueue_while_new_file_in_flight_replaces_the_uploaded_file()
    {
        var path = LocalFile("Bericht.docx", "erste Fassung");
        SaveAgainOnceSent(path, "zweite Fassung", New("k1", "root", "Bericht.docx", path));
        Queue.Enqueue(New("k1", "root", "Bericht.docx", path));

        Run();
        var first = await NextResultAsync();
        var second = await NextResultAsync();

        Assert.Equal(first.Item.Id, second.Item.Id);
        Assert.Equal("v2", second.Item.ContentEtag);
        Assert.Equal("zweite Fassung", _server.ContentText(first.Item.Id));
        Assert.Equal(["upload root/Bericht.docx fail", $"put {first.Item.Id} If-Match v1"], _server.Calls);
    }


    [Fact]
    public async Task Superseded_conflict_does_not_ask_for_a_reload_and_the_newer_save_gets_its_own_copy()
    {
        var item = _server.AddFile("root", "Bericht.docx", "original");
        _server.Write(item.Id, "vom Server");
        var path = LocalFile("Bericht.docx", "erste Fassung");
        var firstSaved = File.GetLastWriteTimeUtc(path);
        // Saved again just after the conflict copy was sent; the platform still knows only v1.
        SaveAgainOnceSent(path, "zweite Fassung", Replace("k1", item, path, baseEtag: "v1"));
        Queue.Enqueue(Replace("k1", item, path, baseEtag: "v1"));

        Run();
        var first = await NextResultAsync();
        var second = await NextResultAsync();

        // A reload of the server version would overwrite the second save: not asked for.
        Assert.NotNull(first.ConflictCopy);
        Assert.Equal("erste Fassung", _server.ContentText(first.ConflictCopy.Id));
        Assert.Null(first.ServerVersionOf);
        Assert.Equal(firstSaved, first.LocalModifiedAt!.Value.UtcDateTime); // which save it was
        // The second save conflicts with the server version itself (not rebased onto it) and keeps its content.
        Assert.NotNull(second.ConflictCopy);
        Assert.NotEqual(first.ConflictCopy.Id, second.ConflictCopy.Id);
        Assert.Equal("zweite Fassung", _server.ContentText(second.ConflictCopy.Id));
        Assert.Equal(item.Id, second.ServerVersionOf);
        Assert.Equal("vom Server", _server.ContentText(item.Id));
        Assert.Equal(2, Uploads($"put {item.Id} If-Match v1"));
        await WaitEmptyAsync();
    }

    /// <summary>Stores the personal root as listed in the mirror, with <paramref name="children"/>.</summary>
    private async Task ListRootAsync(params SyncItem[] children)
    {
        _db.ReplaceSpaces((await _server.GetAccountAsync(Ct)).Spaces);
        _db.UpsertItems([_server["root"], .. children]);
        _db.MarkListed("root", true);
        _server.Calls.Clear();
    }

    [Fact]
    public async Task Name_taken_in_the_mirror_by_other_content_renames_without_sending_twice()
    {
        var existing = _server.AddFile("root", "Bericht.docx", "fremd");
        await ListRootAsync(existing);
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        var result = await NextResultAsync();

        Assert.Equal("Bericht (2).docx", result.Item.Name);
        Assert.Equal("lokal", _server.ContentText(result.Item.Id));
        Assert.Equal(["upload root/Bericht.docx rename"], _server.Calls);
    }

    [Fact]
    public async Task Name_taken_in_the_mirror_by_the_same_content_reuses_the_server_item()
    {
        var existing = _server.AddFile("root", "Bericht.docx", "lokal");
        await ListRootAsync(existing);
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        var result = await NextResultAsync();

        Assert.Equal(existing.Id, result.Item.Id);
        Assert.Equal([$"item {existing.Id}"], _server.Calls);
    }

    [Fact]
    public async Task Same_content_in_a_stale_mirror_but_changed_on_the_server_renames()
    {
        var existing = _server.AddFile("root", "Bericht.docx", "lokal");
        await ListRootAsync(existing);
        _server.Write(existing.Id, "inzwischen anders");
        _server.Calls.Clear();
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        var result = await NextResultAsync();

        Assert.Equal("Bericht (2).docx", result.Item.Name);
        Assert.Equal([$"item {existing.Id}", "upload root/Bericht.docx rename"], _server.Calls);
    }

    [Fact]
    public async Task Progress_is_reported_and_ends_once()
    {
        var events = new List<UploadProgress>();
        Queue.Progress += p =>
        {
            lock (events) events.Add(p);
        };
        Queue.Enqueue(New("k1", "root", "Bericht.docx", LocalFile("Bericht.docx", "lokal")));

        Run();
        await NextResultAsync();
        await WaitEmptyAsync();

        UploadProgress[] seen;
        lock (events) seen = events.ToArray();
        Assert.Equal([(0L, false), (5L, false), (5L, true)], seen.Select(p => (p.BytesSent, p.Ended)));
        Assert.All(seen, p => Assert.Equal(("k1", "Bericht.docx", 5L), (p.Request.Key, p.Name, p.BytesTotal)));
    }

    [Fact]
    public async Task Queue_survives_restart()
    {
        var path = LocalFile("Bericht.docx", "lokal");
        Queue.Enqueue(New("k1", "root", "Bericht.docx", path));
        _db.Dispose();
        _db = SyncStateDb.Open(Path.Combine(_dir, "state.db"), _time);
        _queue = null;
        Assert.Equal(1, Queue.Pending);

        Run();
        var result = await NextResultAsync();

        Assert.Equal("lokal", _server.ContentText(result.Item.Id));
        Assert.Equal("k1", result.Request.Key);
        Assert.Equal("Bericht.docx", result.Request.Name);
        Assert.Equal(path, result.Request.LocalPath);
        await WaitEmptyAsync();
    }

    [Fact]
    public async Task At_most_two_uploads_run_at_once()
    {
        var running = 0;
        var maxRunning = 0;
        var gates = Channel.CreateUnbounded<TaskCompletionSource>();
        _server.BeforeCallAsync = async _ =>
        {
            var now = Interlocked.Increment(ref running);
            lock (gates) maxRunning = Math.Max(maxRunning, now);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gates.Writer.TryWrite(gate);
            await gate.Task;
            Interlocked.Decrement(ref running);
        };
        for (var i = 0; i < 5; i++)
            Queue.Enqueue(New($"k{i}", "root", $"Datei {i}.txt", LocalFile($"{i}.txt", $"Inhalt {i}")));

        Run();
        // The fake server is not thread-safe: release one held upload at a time and wait for its result.
        var held = new Queue<TaskCompletionSource>();
        var names = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            while (held.Count < Math.Min(2, 5 - i))
                held.Enqueue(await gates.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Equal(held.Count, Volatile.Read(ref running));
            held.Dequeue().SetResult();
            names.Add((await NextResultAsync()).Item.Name);
        }

        Assert.Equal(2, maxRunning);
        Assert.Equal(Enumerable.Range(0, 5).Select(i => $"Datei {i}.txt"), names.Order(StringComparer.Ordinal));
        Assert.Equal(5, _server.Calls.Count);
        await WaitEmptyAsync();
    }

    /// <summary>A clock with a fixed local time zone, timers tracked by <see cref="TrackingTimeProvider"/>.</summary>
    private sealed class ZonedTime(TrackingTimeProvider inner, TimeZoneInfo zone) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => zone;
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(callback, state, dueTime, period);
    }
}

public sealed class DebouncerTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly List<string> _fired = [];

    private Debouncer<string> Create() =>
        new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15), _time, k => { lock (_fired) _fired.Add(k); });

    [Fact]
    public void Fires_after_quiet_period()
    {
        using var debouncer = Create();
        debouncer.Touch("a");
        _time.Advance(TimeSpan.FromMilliseconds(1500));
        debouncer.Touch("a");
        _time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Empty(_fired);

        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(["a"], _fired);
        Assert.Equal(0, debouncer.Pending);

        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(["a"], _fired);
    }

    [Fact]
    public void Fires_after_max_even_when_touched()
    {
        using var debouncer = Create();
        debouncer.Touch("a");
        for (var i = 1; i <= 14; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            debouncer.Touch("a");
        }
        _time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Empty(_fired);

        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(["a"], _fired);

        // The next touch starts a new period.
        debouncer.Touch("a");
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(["a", "a"], _fired);
    }

    [Fact]
    public void Keys_are_independent()
    {
        using var debouncer = Create();
        debouncer.Touch("a");
        _time.Advance(TimeSpan.FromSeconds(1));
        debouncer.Touch("b");
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["a"], _fired);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["a", "b"], _fired);
    }

    [Fact]
    public void Exception_in_fire_goes_to_on_error()
    {
        var errors = new List<Exception>();
        using var debouncer = new Debouncer<string>(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15), _time,
            k => throw new InvalidOperationException(k), errors.Add);
        debouncer.Touch("a");
        _time.Advance(TimeSpan.FromSeconds(2));
        debouncer.Touch("b");
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(["a", "b"], errors.Select(e => e.Message));
    }

    [Fact]
    public void Dispose_drops_pending_keys()
    {
        var debouncer = Create();
        debouncer.Touch("a");
        debouncer.Dispose();
        _time.Advance(TimeSpan.FromSeconds(20));
        Assert.Empty(_fired);
    }
}
