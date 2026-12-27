using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

/// <summary>
/// The whole account runtime as the platforms compose it (<see cref="SyncAccountRuntime.Create"/>: API client, tus,
/// event stream, database file) against the in-memory server behind its HTTP routes, on the real clock.
/// </summary>
public sealed class HttpEndToEndTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("synclet-http-").FullName;
    private readonly FakeSyncServer _server = new();
    private readonly FakeServerHttp _http;
    private readonly HttpClient _client;
    private readonly RecordingHost _host = new();
    private SyncStateDb _db = null!;
    private SyncAccountRuntime _runtime = null!;

    public HttpEndToEndTests()
    {
        _http = new FakeServerHttp(_server);
        _client = new HttpClient(_http) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public ValueTask InitializeAsync()
    {
        _db = SyncStateDb.Open(Path.Combine(_dir, "sync.db"));
        var account = new Account("srv1:u1", "0123456789abcdef", new Uri("https://sync.example"), "u1", "anna", "Anna", "Annas PC",
            DateTimeOffset.UtcNow);
        _runtime = SyncAccountRuntime.Create(account, FakeServerHttp.Token, _db, _host, new CultureInfo("de-DE"), "Windows", _client);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        _db.Dispose();
        _client.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task StartAsync()
    {
        await _runtime.StartAsync(Ct);
        await _runtime.ListChildrenAsync(SyncIds.PersonalRoot, Ct);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not met in time");
            await Task.Delay(20, Ct);
        }
    }

    private string LocalFile(string name, byte[] content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private async Task<UploadResult> UploadAsync(UploadRequest request)
    {
        var done = new TaskCompletionSource<UploadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(UploadResult r) => done.TrySetResult(r);
        _runtime.UploadCompleted += Completed;
        try
        {
            _runtime.EnqueueUpload(request);
            return await done.Task.WaitAsync(Wait, Ct);
        }
        finally
        {
            _runtime.UploadCompleted -= Completed;
        }
    }

    private async Task<string> DownloadAsync(string id, long offset = 0, long? length = null)
    {
        using var content = new MemoryStream();
        await _runtime.DownloadAsync(id, content, offset, length, Ct);
        return System.Text.Encoding.UTF8.GetString(content.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the program keeps the file open for writing
    public async Task Large_file_changed_between_two_chunks_is_not_published_half(bool writerStaysOpen)
    {
        await StartAsync();
        var bytes = new byte[SyncApiClient.DirectUploadLimit + TusUploader.ChunkSize / 2]; // three chunks
        Random.Shared.NextBytes(bytes);
        var path = LocalFile("a.bin", bytes);
        await using var writer = writerStaysOpen
            ? new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete) : null;
        var patches = 0;
        _http.Intercept = r =>
        {
            if (!r.StartsWith("PATCH", StringComparison.Ordinal) || Interlocked.Increment(ref patches) != 2) return null;
            // In place, same size: the start (sent already) and the end.
            bytes[0] ^= 1;
            bytes[^1] ^= 1;
            var file = writer ?? new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            file.WriteByte(bytes[0]);
            file.Position = bytes.Length - 1;
            file.WriteByte(bytes[^1]);
            file.Flush();
            if (writer is null) file.Dispose();
            return null;
        };

        var result = await UploadAsync(new UploadRequest("k1", null, SyncIds.PersonalRoot, "a.bin", path, null));

        Assert.Equal("a.bin", result.Item.Name);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), _server[result.Item.Id].Sha256);
        Assert.Equal(1, _server[result.Item.Id].Version);
        Assert.Equal(2 + 3, patches); // given up before the last chunk, then sent again as a whole
    }

    [Fact]
    public async Task Files_travel_both_ways()
    {
        const string awkward = "Übersicht 100% + #1 & é.txt";
        var team = _server.AddSpace("Familie");
        var remote = _server.AddFile("root", "plan.txt", "0123456789");
        await StartAsync();
        Assert.Equal(["Meine Dateien", "Familie"], _runtime.GetSpaceViews().Select(v => v.DisplayName));
        Assert.Equal("0123456789", await DownloadAsync(remote.Id));
        Assert.Equal("345", await DownloadAsync(remote.Id, 3, 3));

        // Remote changes come through the event stream.
        await Eventually(() => _runtime.Status.State == SyncState.Idle);
        _server.Rename(remote.Id, awkward);
        await Eventually(() => _runtime.GetItem(remote.Id)?.Name == awkward);
        await Eventually(() => _host.Changes.Any(c => c.New?.Name == awkward && !c.Local));

        var folder = await _runtime.CreateFolderAsync("root", "Neu & schön", Ct);
        await _runtime.ListChildrenAsync(folder.Id, Ct);
        var uploaded = (await UploadAsync(new UploadRequest("k1", null, folder.Id, awkward, LocalFile("a", "lokal"u8.ToArray()), null))).Item;
        Assert.Equal((awkward, folder.Id, "lokal"), (uploaded.Name, uploaded.ParentId, _server.ContentText(uploaded.Id)));
        var moved = await _runtime.MoveAsync(uploaded.Id, _server.RootOf(team), "Umgezogen.txt", Ct);
        Assert.Equal((team, "Umgezogen.txt"), (_server[moved.Id].SpaceId, _server[moved.Id].Name));
        await _runtime.DeleteAsync(remote.Id, Ct);
        Assert.False(_server.Exists(remote.Id));
        Assert.Null(_runtime.GetItem(remote.Id));
    }

    [Fact]
    public async Task Edit_on_both_sides_keeps_the_local_version_as_conflict_copy()
    {
        var file = _server.AddFile("root", "Bericht.docx", "alt");
        await StartAsync();
        _server.Write(file.Id, "vom Server");

        var result = await UploadAsync(new UploadRequest("k1", file.Id, "root", "Bericht.docx", LocalFile("b", "lokal"u8.ToArray()), "v1"));

        Assert.Equal(file.Id, result.ServerVersionOf);
        Assert.Equal("vom Server", _server.ContentText(file.Id));
        Assert.StartsWith("Bericht (Konflikt Annas PC", result.ConflictCopy!.Name);
        Assert.Equal("lokal", _server.ContentText(result.ConflictCopy.Id));
        await Eventually(() => _host.Changes.Any(c => c.New is { Version: 2 } n && n.Id == file.Id && !c.Local));
    }

    [Fact]
    public async Task Large_files_go_through_tus_and_resume_after_a_broken_connection()
    {
        await StartAsync();
        var content = RandomNumberGenerator.GetBytes((int)SyncApiClient.DirectUploadLimit + 5);
        var path = LocalFile("gross", content);
        var patches = 0;
        _http.Intercept = request => request.StartsWith("PATCH uploads/", StringComparison.Ordinal) && ++patches == 2
            ? throw new HttpRequestException("connection reset") : null;

        var created = (await UploadAsync(new UploadRequest("k1", null, "root", "groß & schön.bin", path, null))).Item;

        Assert.Equal("groß & schön.bin", created.Name);
        Assert.True(content.AsSpan().SequenceEqual(_server.Content(created.Id)));
        Assert.Equal(4, patches); // 3 blocks and the broken request: the first block was not sent again

        content[0] ^= 1;
        File.WriteAllBytes(path, content);
        var replaced = (await UploadAsync(new UploadRequest("k1", created.Id, "root", created.Name, path, created.ContentEtag))).Item;
        Assert.Equal((created.Id, 2L), (replaced.Id, replaced.Version));
        Assert.True(content.AsSpan().SequenceEqual(_server.Content(created.Id)));
    }

    private SyncApiClient Client() => SyncApiClient.Create(_client, new Uri("https://sync.example"), FakeServerHttp.Token, _db);

    private static byte[] LargeContent() => RandomNumberGenerator.GetBytes((int)SyncApiClient.DirectUploadLimit + 5);

    [Fact]
    public async Task Large_file_above_the_upload_limit_is_reported_and_not_retried()
    {
        await StartAsync();
        _server.MaxUploadBytes = SyncApiClient.DirectUploadLimit;
        var failed = new TaskCompletionSource<SyncApiException>(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.UploadFailed += (_, e) => failed.TrySetResult(e);

        _runtime.EnqueueUpload(new UploadRequest("k1", null, "root", "gross.bin", LocalFile("gross", LargeContent()), null));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await failed.Task.WaitAsync(Wait, Ct)).Status);
        await Eventually(() => _runtime.Status.PendingUploads == 0);
    }

    [Fact]
    public async Task Large_upload_that_found_the_storage_full_at_the_end_is_not_sent_again()
    {
        var content = LargeContent();
        using var file = new MemoryStream(content);
        var patches = 0;
        _http.Intercept = request =>
        {
            if (request.StartsWith("PATCH uploads/", StringComparison.Ordinal) && ++patches == 1) _server.FreeBytes = 10; // full meanwhile
            return null;
        };

        var full = await Assert.ThrowsAsync<SyncApiException>(() => Client().UploadNewAsync("root", "gross.bin", file, content.Length, null, OnConflict.Fail, null, Ct));
        Assert.Equal((HttpStatusCode.InsufficientStorage, SyncErrorCodes.InsufficientStorage), (full.Status, full.Code));
        var sent = patches;
        _server.FreeBytes = content.Length;
        file.Position = 0;
        var item = await Client().UploadNewAsync("root", "gross.bin", file, content.Length, null, OnConflict.Fail, null, Ct);

        Assert.True(content.AsSpan().SequenceEqual(_server.Content(item.Id)));
        Assert.Equal(sent + 1, patches); // only the empty request that publishes it
    }

    [Fact]
    public async Task Upload_resumed_while_the_server_publishes_it_waits_and_finds_the_result()
    {
        var content = LargeContent();
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeCallAsync = async call =>
        {
            if (!call.StartsWith("upload", StringComparison.Ordinal)) return;
            publishing.TrySetResult();
            await publish.Task;
        };
        using var first = new MemoryStream(content);
        using var second = new MemoryStream(content);
        var running = Client().UploadNewAsync("root", "gross.bin", first, content.Length, null, OnConflict.Fail, null, Ct);
        await publishing.Task.WaitAsync(Wait, Ct);
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _http.Intercept = request =>
        {
            if (request.StartsWith("PATCH uploads/", StringComparison.Ordinal)) locked.TrySetResult();
            return null;
        };

        // The client lost the connection and resumes: 423 until the item is there.
        var resumed = Client().UploadNewAsync("root", "gross.bin", second, content.Length, null, OnConflict.Fail, null, Ct);
        await locked.Task.WaitAsync(Wait, Ct);
        Assert.False(resumed.IsCompleted);
        publish.SetResult();

        var item = await running;
        var clash = await Assert.ThrowsAsync<SyncApiException>(() => resumed);
        Assert.Equal((SyncErrorCodes.NameConflict, item.Id), (clash.Code, clash.Item?.Id)); // the upload queue takes this as its result
        Assert.Equal(item.Sha256, clash.Item!.Sha256);
    }

    [Fact]
    public async Task Refused_name_is_reported_and_not_retried()
    {
        await StartAsync();
        var failed = new TaskCompletionSource<SyncApiException>(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.UploadFailed += (_, e) => failed.TrySetResult(e);

        _runtime.EnqueueUpload(new UploadRequest("k1", null, "root", "a:b.txt", LocalFile("c", [1]), null));

        var error = await failed.Task.WaitAsync(Wait, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, SyncErrorCodes.InvalidName), (error.Status, error.Code));
        await Eventually(() => _runtime.Status.PendingUploads == 0);
    }

    [Fact]
    public async Task Expired_cursor_lists_again_and_a_missing_space_is_skipped()
    {
        var team = _server.AddSpace("Familie");
        var gone = _server.AddFile("root", "weg.txt");
        await StartAsync();
        await _runtime.ListChildrenAsync(_server.RootOf(team), Ct);
        await Eventually(() => _runtime.Status.State == SyncState.Idle);

        _server.SetMissing(team);
        _http.Intercept = request => request == "GET changes" ? throw new HttpRequestException("offline") : null;
        _server.Delete(gone.Id);
        var added = _server.AddFile("root", "neu.txt");
        await Eventually(() => _runtime.Status.State == SyncState.Offline);
        _server.ExpireCursors(SyncIds.PersonalSpace);
        _http.Intercept = null;
        _runtime.RequestSync();

        await Eventually(() => _runtime.GetItem(added.Id) is not null && _runtime.GetItem(gone.Id) is null);
        await Eventually(() => _runtime.Status.State == SyncState.Idle);
        Assert.False(_runtime.GetSpaceViews().Single(v => v.Space.Id == team).Space.IsAvailable);
    }

    [Fact]
    public async Task Revoked_device_signs_out()
    {
        await StartAsync();

        _http.Revoke();
        _runtime.RequestSync();

        await Eventually(() => _runtime.Status.State == SyncState.SignedOut);
    }
}
