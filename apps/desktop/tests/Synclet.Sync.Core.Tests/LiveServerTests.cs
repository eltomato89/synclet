using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Synclet.Sync.Core.Api;

namespace Synclet.Sync.Core.Tests;

/// <summary>
/// Runs the API client against a real Synclet server. Skipped unless <c>SYNCLET_LIVE_URL</c> (server origin,
/// no <c>/api</c>) and <c>SYNCLET_LIVE_TOKEN</c> (a device token <c>syd_…</c>) are set; see apps/desktop/README.md.
/// Every test works in its own folder <c>synclet-core-live-&lt;guid&gt;</c> of the personal space and removes it
/// (and its trash entries) at the end, also on failure.
/// </summary>
public sealed class LiveServerTests : IAsyncLifetime
{
    private static readonly string? Url = Environment.GetEnvironmentVariable("SYNCLET_LIVE_URL");
    private static readonly string? Token = Environment.GetEnvironmentVariable("SYNCLET_LIVE_TOKEN");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient _http = null!;
    private SyncApiClient _api = null!;
    private Uri _origin = null!;
    private string? _folderId;
    private string _folderName = "";

    public ValueTask InitializeAsync()
    {
        Assert.SkipUnless(!string.IsNullOrEmpty(Url) && !string.IsNullOrEmpty(Token),
            "SYNCLET_LIVE_URL and SYNCLET_LIVE_TOKEN are not set");
        // Not ServerUrl.Normalize: its http-only-for-local rule would reject host.docker.internal.
        _origin = new Uri(Url!.TrimEnd('/') + "/");
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        _api = new SyncApiClient(_http, _origin, Token!);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_http == null) return; // skipped
        try
        {
            if (_folderId != null)
            {
                try { await _api.DeleteItemAsync(_folderId, null, Ct); }
                catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound) { }
                await PurgeTrashAsync();
            }
        }
        finally { _http.Dispose(); }
    }

    /// <summary>Removes the trash entries of the test folder for good (best effort; entries still being moved answer 409).</summary>
    private async Task PurgeTrashAsync()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var list = await SendAsync(HttpMethod.Get, "trash");
            if (list.StatusCode != HttpStatusCode.OK)
            {
                Console.Error.WriteLine($"warning: GET /api/trash answered {(int)list.StatusCode}; test trash entries not purged");
                return;
            }
            using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync(Ct));
            var busy = false;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var original = e.TryGetProperty("originalPath", out var p) ? p.GetString() : null;
                if (e.GetProperty("itemId").GetString() != _folderId && original?.StartsWith(_folderName + "/", StringComparison.Ordinal) != true) continue;
                using var del = await SendAsync(HttpMethod.Delete, "trash/" + e.GetProperty("id").GetString());
                if (del.StatusCode == HttpStatusCode.Conflict) busy = true;
            }
            if (!busy) return;
            await Task.Delay(500, Ct);
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, new Uri(_origin, "/api/" + path));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return _http.SendAsync(req, Ct);
    }

    private async Task<SyncItem> CreateTestFolderAsync()
    {
        _folderName = "synclet-core-live-" + Guid.NewGuid().ToString("N");
        var folder = await _api.CreateFolderAsync(SyncIds.PersonalRoot, _folderName, OnConflict.Fail, Ct);
        _folderId = folder.Id;
        return folder;
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private async Task<byte[]> DownloadAllAsync(string id)
    {
        using var ms = new MemoryStream();
        await _api.DownloadAsync(id, ms, 0, null, null, null, Ct);
        return ms.ToArray();
    }

    [Fact]
    public async Task Live_account_lists_spaces()
    {
        var account = await _api.GetAccountAsync(Ct);

        Assert.NotEmpty(account.UserId);
        Assert.Contains(":", account.OrganizationId);
        Assert.NotEmpty(account.Cursor);
        var personal = Assert.Single(account.Spaces, s => s.Id == SyncIds.PersonalSpace);
        Assert.Equal(SyncIds.PersonalRoot, personal.RootId);
        Assert.Equal(SyncIds.PersonalSpace, account.Spaces[0].Id);
        Assert.All(account.Spaces, s => { Assert.NotEmpty(s.Id); Assert.NotEmpty(s.Name); Assert.NotEmpty(s.RootId); });
    }

    [Fact]
    public async Task Live_roundtrip_create_upload_replace_conflict_delete()
    {
        var folder = await CreateTestFolderAsync();
        Assert.True(folder.IsFolder);

        // Names that need escaping in a URL path/query.
        var name = "Bericht #1 & 50% (äöü) +x.txt";
        var v1 = Encoding.UTF8.GetBytes("version one");
        var created = await _api.UploadNewAsync(folder.Id, name, new MemoryStream(v1), v1.Length, DateTimeOffset.UtcNow.AddMinutes(-5),
            OnConflict.Fail, null, Ct);
        Assert.Equal(name, created.Name);
        Assert.Equal(v1.Length, created.Size);
        Assert.Equal(Sha256Hex(v1), created.Sha256);
        Assert.Equal(v1, await DownloadAllAsync(created.Id));

        // Same name with onConflict=fail: 409 name_conflict with the existing sibling.
        var dup = await Assert.ThrowsAsync<SyncApiException>(() =>
            _api.UploadNewAsync(folder.Id, name, new MemoryStream(v1), v1.Length, null, OnConflict.Fail, null, Ct));
        Assert.Equal(HttpStatusCode.Conflict, dup.Status);
        Assert.Equal(SyncErrorCodes.NameConflict, dup.Code);
        Assert.Equal(created.Id, dup.Item?.Id);

        // Replace with the current content etag, then listing sees the new content.
        var v2 = Encoding.UTF8.GetBytes("version two, longer");
        var replaced = await _api.ReplaceContentAsync(created.Id, created.ContentEtag!, new MemoryStream(v2), v2.Length, null, null, Ct);
        Assert.Equal(Sha256Hex(v2), replaced.Sha256);
        Assert.NotEqual(created.ContentEtag, replaced.ContentEtag);
        Assert.Equal(v2, await DownloadAllAsync(created.Id));
        var page = await _api.ListChildrenAsync(folder.Id, null, Ct);
        Assert.Equal(replaced.Etag, Assert.Single(page.Items).Etag);

        // A stale etag: 412 conflict carrying the current server state; the file is untouched.
        var v3 = Encoding.UTF8.GetBytes("stale write");
        var conflict = await Assert.ThrowsAsync<SyncApiException>(() =>
            _api.ReplaceContentAsync(created.Id, created.ContentEtag!, new MemoryStream(v3), v3.Length, null, null, Ct));
        Assert.Equal(HttpStatusCode.PreconditionFailed, conflict.Status);
        Assert.Equal(SyncErrorCodes.Conflict, conflict.Code);
        Assert.Equal(replaced.ContentEtag, conflict.Item?.ContentEtag);
        Assert.Equal(v2, await DownloadAllAsync(created.Id));

        // Range download.
        // Known follow-up: right after a replace the server may answer If-Range with the whole file (200), because the
        // stat cache of a Docker Desktop bind mount makes onDiskMatchesRow false (apps/server/src/sync/http-content.ts).
        // The client reports that as range_ignored; the caller refetches the metadata and asks again. Anything else fails at once.
        var etag = replaced.ContentEtag;
        using var part = new MemoryStream();
        for (var attempt = 1; ; attempt++)
        {
            part.SetLength(0);
            try
            {
                Assert.Equal(3, await _api.DownloadAsync(created.Id, part, 8, 3, etag, null, Ct));
                break;
            }
            catch (SyncApiException e) when (e.Code == SyncErrorCodes.RangeIgnored && attempt < 5)
            {
                await Task.Delay(500, Ct);
                etag = (await _api.GetItemAsync(created.Id, Ct)).ContentEtag;
            }
        }
        Assert.Equal("two", Encoding.UTF8.GetString(part.ToArray()));

        // Rename, then delete the file.
        var renamed = await _api.PatchItemAsync(created.Id, "umbenannt.txt", null, replaced.Etag, Ct);
        Assert.Equal("umbenannt.txt", renamed.Name);
        await _api.DeleteItemAsync(created.Id, renamed.Etag, Ct);
        var gone = await Assert.ThrowsAsync<SyncApiException>(() => _api.GetItemAsync(created.Id, Ct));
        Assert.Equal(HttpStatusCode.NotFound, gone.Status);
        Assert.Empty((await _api.ListChildrenAsync(folder.Id, null, Ct)).Items);
    }

    [Fact]
    public async Task Live_events_deliver_changes_within_3s()
    {
        var folder = await CreateTestFolderAsync();
        var events = new EventStream(_http, _origin, Token!);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        var connected = new TaskCompletionSource();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long baseline = long.MaxValue; // events only count once it is set to the cursor read right before the write

        var reader = Task.Run(async () =>
        {
            await foreach (var e in events.RunAsync(cts.Token))
            {
                if (e is SyncEvent.Hello) connected.TrySetResult();
                else if (e is SyncEvent.Changes c && c.Space == SyncIds.PersonalSpace && long.Parse(c.Cursor) > Interlocked.Read(ref baseline))
                {
                    changed.TrySetResult();
                    return;
                }
            }
        }, cts.Token);

        await connected.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        // Let the events of the setup folder settle (coalesced to one per 250 ms), then take the cursor.
        await Task.Delay(1000, Ct);
        Interlocked.Exchange(ref baseline, long.Parse(await _api.GetCursorAsync(SyncIds.PersonalSpace, Ct)));
        var sw = Stopwatch.StartNew();
        await _api.CreateFolderAsync(folder.Id, "ereignis", OnConflict.Fail, Ct);
        var winner = await Task.WhenAny(changed.Task, Task.Delay(TimeSpan.FromSeconds(3), Ct));
        sw.Stop();
        try
        {
            Assert.True(winner == changed.Task, "no changes event within 3 s of the mutation");
        }
        finally
        {
            await cts.CancelAsync();
            try { await reader; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Live_tus_upload_of_40_MiB()
    {
        var folder = await CreateTestFolderAsync();
        var data = new byte[40 << 20];
        new Random(4711).NextBytes(data);
        Assert.True(data.Length > SyncApiClient.DirectUploadLimit);

        var item = await _api.UploadNewAsync(folder.Id, "gross.bin", new MemoryStream(data), data.Length, DateTimeOffset.UtcNow,
            OnConflict.Fail, null, Ct);

        Assert.Equal(data.Length, item.Size);
        Assert.Equal(Sha256Hex(data), item.Sha256);
        Assert.Equal(Sha256Hex(data), Sha256Hex(await DownloadAllAsync(item.Id)));

        // Replace through tus as well.
        data[123] ^= 0xFF;
        var replaced = await _api.ReplaceContentAsync(item.Id, item.ContentEtag!, new MemoryStream(data), data.Length, null, null, Ct);
        Assert.Equal(Sha256Hex(data), replaced.Sha256);
    }
}
