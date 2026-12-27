using System.Globalization;
using System.Net;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

public sealed class RuntimeTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeSyncServer _server = new();
    private readonly HoldingApi _api;
    private readonly SyncStateDb _db;
    private readonly RecordingHost _host = new();
    private readonly TrackingTimeProvider _time = new(Start);
    private readonly FakeEventSource _events = new();
    private readonly SyncAccountRuntime _runtime;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "synclet-rt-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _needed = [];
    /// <summary>Raised after <see cref="_needed"/> grew (a waiter re-checks; ContentNeeded itself could race with the recording).</summary>
    private event Action? NeededChanged;

    public RuntimeTests()
    {
        _db = SyncStateDb.InMemory(_time);
        _api = new HoldingApi(_server);
        var account = new Account("srv1:u1", "0123456789abcdef", new Uri("https://sync.example"), "u1", "anna", "Anna",
            "Annas PC", Start);
        _runtime = new SyncAccountRuntime(account, _api, _events, _db, _host, _time, new CultureInfo("de-DE"),
            "Annas PC", "Linux");
        _runtime.ContentNeeded += files =>
        {
            lock (_needed) _needed.AddRange(files);
            NeededChanged?.Invoke();
        };
        Directory.CreateDirectory(_dir);
    }

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        _db.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    // ---------------- helpers ----------------

    private async Task StartAsync(params string[] listed)
    {
        await _runtime.StartAsync(Ct);
        await _runtime.ListChildrenAsync(SyncIds.PersonalRoot, Ct);
        foreach (var id in listed) await _runtime.ListChildrenAsync(id, Ct);
        lock (_server.Calls) _server.Calls.Clear();
        _host.Clear();
    }

    private int CallCount(Func<string, bool> match)
    {
        lock (_server.Calls) return _server.Calls.Count(match);
    }

    private int CallCount(string prefix) => CallCount(c => c.StartsWith(prefix, StringComparison.Ordinal));

    private string[] Needed()
    {
        lock (_needed) return _needed.ToArray();
    }

    /// <summary>
    /// Waits (without sleeping) until <paramref name="done"/> holds; re-checked on every status change, recorded
    /// ContentNeeded and host notification. A condition that becomes true in the middle of a round (the mirror is written before the
    /// round ends and before the host is told) must include what the assertions after it read, e.g. the Idle state.
    /// </summary>
    private async Task WaitUntilAsync(Func<bool> done)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(SyncStatus _)
        {
            try { if (done()) signal.TrySetResult(); } catch (Exception e) { signal.TrySetException(e); }
        }
        void Recheck() => Check(null!);
        _runtime.StatusChanged += Check;
        NeededChanged += Recheck;
        _host.Notified += Recheck;
        try
        {
            Check(_runtime.Status);
            await signal.Task.WaitAsync(Timeout, Ct);
        }
        catch (TimeoutException e)
        {
            // What the runtime did, to tell a lost wakeup from a wrong expectation.
            var status = _runtime.Status;
            string[] calls;
            lock (_server.Calls) calls = _server.Calls.ToArray();
            throw new TimeoutException($"Condition not met. State {status.State}, pending uploads {status.PendingUploads}, "
                + $"problems [{string.Join("; ", status.Problems.Select(p => $"{p.Code} {p.Path}: {p.Message}"))}], "
                + $"calls [{string.Join(" | ", calls)}], needed [{string.Join(", ", Needed())}]", e);
        }
        finally
        {
            _runtime.StatusChanged -= Check;
            NeededChanged -= Recheck;
            _host.Notified -= Recheck;
        }
    }

    /// <summary>
    /// Waits until the host was told of a matching change. A write that returned has committed the mirror, but the
    /// notification may still be delivered by another thread that was delivering at the time (MirrorSync outbox).
    /// </summary>
    private Task WaitForHostChangeAsync(Func<ItemChange, bool> match) => WaitUntilAsync(() => _host.Changes.Any(match));

    private Task WaitForStateAsync(SyncState state) => WaitUntilAsync(() => _runtime.Status.State == state);

    private bool Has(string parentId, string name) => _db.Lookup(parentId, name) is not null;

    private string LocalFile(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>
    /// Barrier for the pin worker: a remote file in the pinned folder, drained; once it is needed, every pin work
    /// queued before (the start's pin completion, earlier changes) was handled. Returns that file.
    /// </summary>
    private async Task<SyncItem> PinWorkDoneAsync(string pinnedFolder)
    {
        var barrier = _server.AddFile(pinnedFolder, "barrier-" + Guid.NewGuid().ToString("N") + ".txt");
        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
        await WaitUntilAsync(() => Needed().Contains(barrier.Id));
        return barrier;
    }

    private static SyncApiException Error(HttpStatusCode status, string? code) => new(status, code, $"{(int)status} {code}", null, null);

    // ---------------- tests ----------------

    [Fact]
    public async Task Hello_drains_all_spaces()
    {
        var team = _server.AddSpace("Team");
        var teamRoot = _server.RootOf(team);
        await StartAsync(teamRoot);
        _server.AddFile("root", "a.txt");
        _server.AddFile(teamRoot, "b.txt");
        var connected = 0;
        _runtime.Connected += () => connected++;

        await _events.PushAsync(new SyncEvent.Hello("0", new Dictionary<string, string>()));
        Assert.Equal(1, connected);
        // The round has ended (Idle after the mirror got both) and the host was told.
        await WaitUntilAsync(() => Has("root", "a.txt") && Has(teamRoot, "b.txt") && _runtime.Status.State == SyncState.Idle
            && _host.Changes.Any(c => c.New?.Name == "a.txt"));

        Assert.Equal(1, CallCount("account"));
        Assert.Equal(1, CallCount("changes personal "));
        Assert.Equal(1, CallCount($"changes {team} "));
        Assert.Contains(_host.Changes, c => c.New?.Name == "a.txt");
        Assert.Equal(SyncState.Idle, _runtime.Status.State);
        Assert.Equal(Start, _runtime.Status.LastSync);
    }

    [Fact]
    public async Task Changes_event_drains_only_that_space()
    {
        var team = _server.AddSpace("Team");
        var teamRoot = _server.RootOf(team);
        await StartAsync(teamRoot);
        _server.AddFile("root", "a.txt");
        _server.AddFile(teamRoot, "b.txt");

        await _events.PushAsync(new SyncEvent.Changes(team, "999"));
        await WaitUntilAsync(() => Has(teamRoot, "b.txt"));

        Assert.Equal(0, CallCount("changes personal "));
        Assert.Equal(0, CallCount("account"));
        Assert.False(Has("root", "a.txt"));
    }

    [Fact]
    public async Task Changes_event_with_known_cursor_is_skipped()
    {
        var team = _server.AddSpace("Team");
        var teamRoot = _server.RootOf(team);
        await StartAsync(teamRoot);
        var known = _db.GetCursor(SyncIds.PersonalSpace)!;
        _server.AddFile("root", "a.txt");

        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, known));
        // A later event as a barrier: once it is handled, the first one was too.
        _server.AddFile(teamRoot, "b.txt");
        await _events.PushAsync(new SyncEvent.Changes(team, "999"));
        await WaitUntilAsync(() => Has(teamRoot, "b.txt"));

        Assert.Equal(0, CallCount("changes personal "));
        Assert.False(Has("root", "a.txt"));
    }

    [Fact]
    public async Task Account_event_reloads_spaces()
    {
        await StartAsync();
        Assert.Single(_runtime.GetSpaceViews());
        var team = _server.AddSpace("Projekte");

        await _events.PushAsync(new SyncEvent.AccountChanged());
        // The round has ended (Idle after the spaces were stored) and the host was told.
        await WaitUntilAsync(() => _runtime.GetSpaceViews().Count == 2 && _runtime.Status.State == SyncState.Idle
            && _host.SpaceEvents.Count > 0);

        Assert.Equal(1, CallCount("account"));
        Assert.Contains(_runtime.GetSpaceViews(), v => v.Space.Id == team);
        Assert.Contains(_host.SpaceEvents.Last(), v => v.Space.Id == team);
    }

    [Fact]
    public async Task Polls_every_60s_while_disconnected_and_stops_when_connected()
    {
        await StartAsync();
        _server.AddFile("root", "a.txt");

        await _time.WaitForTimerAsync(SyncAccountRuntime.PollInterval, Ct);
        _time.Advance(SyncAccountRuntime.PollInterval);
        await WaitUntilAsync(() => Has("root", "a.txt"));
        Assert.Equal(1, CallCount("changes personal "));

        _server.AddFile("root", "b.txt");
        await _time.WaitForTimerAsync(SyncAccountRuntime.PollInterval, Ct);
        _time.Advance(SyncAccountRuntime.PollInterval);
        await WaitUntilAsync(() => Has("root", "b.txt"));
        Assert.Equal(2, CallCount("changes personal "));

        await _events.PushAsync(new SyncEvent.Connected());
        _server.AddFile("root", "c.txt");
        _time.Advance(SyncAccountRuntime.PollInterval);
        _time.Advance(SyncAccountRuntime.PollInterval);
        // Barrier: an account round runs after anything the timers could have requested.
        await _events.PushAsync(new SyncEvent.AccountChanged());
        await WaitUntilAsync(() => CallCount("account") == 1 && _runtime.Status.State == SyncState.Idle);

        Assert.Equal(2, CallCount("changes personal "));
        Assert.False(Has("root", "c.txt"));

        // Disconnected again: polling resumes.
        await _events.PushAsync(new SyncEvent.Disconnected(null));
        await _time.WaitForTimerAsync(SyncAccountRuntime.PollInterval, Ct);
        _time.Advance(SyncAccountRuntime.PollInterval);
        await WaitUntilAsync(() => Has("root", "c.txt"));
    }

    [Fact]
    public async Task Request_sync_reloads_account_and_drains_every_space()
    {
        var team = _server.AddSpace("Team");
        await StartAsync(_server.RootOf(team));
        await _events.PushAsync(new SyncEvent.Connected());
        _server.AddFile("root", "a.txt");
        _server.AddFile(_server.RootOf(team), "t.txt");

        _runtime.RequestSync();

        await WaitUntilAsync(() => Has("root", "a.txt") && Has(_server.RootOf(team), "t.txt")
            && _runtime.Status.State == SyncState.Idle);
        Assert.Equal(1, CallCount("account"));
        Assert.Equal(1, CallCount("changes personal "));
        Assert.Equal(1, CallCount($"changes {team} "));
    }

    [Fact]
    public async Task Account_reload_every_15_minutes()
    {
        await StartAsync();
        await _events.PushAsync(new SyncEvent.Connected());

        await _time.WaitForTimerAsync(SyncAccountRuntime.AccountInterval, Ct);
        _time.Advance(SyncAccountRuntime.AccountInterval);
        await WaitUntilAsync(() => CallCount("account") == 1 && _runtime.Status.State == SyncState.Idle);

        await _time.WaitForTimerAsync(SyncAccountRuntime.AccountInterval, Ct);
        _time.Advance(SyncAccountRuntime.AccountInterval);
        await WaitUntilAsync(() => CallCount("account") == 2 && _runtime.Status.State == SyncState.Idle);
    }

    /// <summary>
    /// Over plain http anyone on the network can forge the answer, and SignedOut makes the platform delete local data.
    /// On this computer (loopback) nobody is in between.
    /// </summary>
    [Theory]
    [InlineData("http://192.168.1.10:3000", SyncState.AuthRequired)]
    [InlineData("http://localhost:3000", SyncState.SignedOut)]
    public async Task Device_revoked_over_plain_http_only_asks_for_a_new_sign_in(string origin, SyncState expected)
    {
        await using var runtime = new SyncAccountRuntime(_runtime.Account with { Origin = new Uri(origin) }, _api, _events, _db,
            _host, _time, new CultureInfo("de-DE"), "Annas PC", "Linux");
        _server.BeforeCall = _ => throw Error(HttpStatusCode.Unauthorized, SyncErrorCodes.DeviceRevoked);

        await Assert.ThrowsAsync<SyncApiException>(() => runtime.CreateFolderAsync("root", "Neu", Ct));

        Assert.Equal(expected, runtime.Status.State);
    }

    [Fact]
    public async Task Device_revoked_signs_out()
    {
        await StartAsync();
        var token = await _events.Started.WaitAsync(Timeout, Ct);
        _server.BeforeCall = c =>
        {
            if (c == "account") throw Error(HttpStatusCode.Unauthorized, SyncErrorCodes.DeviceRevoked);
        };

        await _events.PushAsync(new SyncEvent.AccountChanged());
        await WaitForStateAsync(SyncState.SignedOut);
        await _runtime.StopAsync().WaitAsync(Timeout, Ct);

        Assert.True(token.IsCancellationRequested);
        // The platform removes the data, not the runtime.
        Assert.NotEmpty(_db.GetSpaces());
        Assert.NotNull(_db.GetItem(SyncIds.PersonalRoot));
    }

    [Fact]
    public async Task Other_401_requires_auth_and_keeps_data()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        var token = await _events.Started.WaitAsync(Timeout, Ct);
        _server.BeforeCall = c =>
        {
            if (c.StartsWith("changes ", StringComparison.Ordinal)) throw Error(HttpStatusCode.Unauthorized, SyncErrorCodes.Unauthorized);
        };

        await _events.PushAsync(new SyncEvent.Hello("0", new Dictionary<string, string>()));
        await WaitForStateAsync(SyncState.AuthRequired);
        await _runtime.StopAsync().WaitAsync(Timeout, Ct);

        Assert.True(token.IsCancellationRequested);
        Assert.NotNull(_db.GetItem(file.Id));
        Assert.Equal(SyncState.AuthRequired, _runtime.Status.State);
        // Stopped: the timers no longer trigger anything.
        var calls = CallCount(_ => true);
        _time.Advance(SyncAccountRuntime.AccountInterval);
        Assert.Equal(calls, CallCount(_ => true));
    }

    [Fact]
    public async Task Event_stream_401_requires_auth()
    {
        await StartAsync();
        _events.Fail(Error(HttpStatusCode.Unauthorized, SyncErrorCodes.Unauthorized));
        await WaitForStateAsync(SyncState.AuthRequired);
    }

    [Fact]
    public async Task Transient_error_sets_offline_then_recovers()
    {
        await StartAsync();
        var failing = true;
        _server.BeforeCall = c =>
        {
            if (failing && (c.StartsWith("changes ", StringComparison.Ordinal) || c.StartsWith("mkdir ", StringComparison.Ordinal)))
                throw SyncApiException.Transport(new HttpRequestException("down"));
        };
        _server.AddFile("root", "a.txt");

        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
        await WaitForStateAsync(SyncState.Offline);
        Assert.Empty(_runtime.Status.Problems);

        // A write of the platform fails the same way: Offline, and the caller sees the error.
        var e = await Assert.ThrowsAsync<SyncApiException>(() => _runtime.CreateFolderAsync("root", "Neu", Ct));
        Assert.True(e.IsTransient);
        Assert.Equal(SyncState.Offline, _runtime.Status.State);

        failing = false;
        await _time.WaitForTimerAsync(SyncAccountRuntime.PollInterval, Ct);
        _time.Advance(SyncAccountRuntime.PollInterval);
        await WaitUntilAsync(() => Has("root", "a.txt") && _runtime.Status.State == SyncState.Idle);
    }

    [Fact]
    public async Task Exclude_during_pin_work_keeps_the_file_out_of_content_needed()
    {
        var folder = _server.AddFolder("root", "Akten");
        await StartAsync();
        await _runtime.PinAsync(folder.Id, Ct);
        await PinWorkDoneAsync(folder.Id);
        var added = _server.AddFile(folder.Id, "neu.txt");
        var sub = _server.AddFolder(folder.Id, "Unter");
        var deep = _server.AddFile(sub.Id, "tief.txt");
        // The pin worker has computed its files (neu.txt among them) and lists the new folder: "Free up space" on
        // neu.txt arrives right then.
        _server.BeforeCall = call =>
        {
            if (call == $"children {sub.Id}") _runtime.Exclude(added.Id);
        };

        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
        await WaitUntilAsync(() => Needed().Contains(deep.Id));

        _server.BeforeCall = null;
        Assert.DoesNotContain(added.Id, Needed());
        Assert.False(_runtime.IsPinned(added.Id));
    }

    [Fact]
    public async Task Pinned_change_raises_content_needed()
    {
        var folder = _server.AddFolder("root", "Akten");
        var first = _server.AddFile(folder.Id, "eins.txt");
        await StartAsync();

        await _runtime.PinAsync(folder.Id, Ct);
        Assert.Equal([first.Id], Needed().Distinct()); // the start's pin completion may report it too
        Assert.True(_runtime.IsPinned(first.Id));

        var added = _server.AddFile(folder.Id, "zwei.txt");
        var sub = _server.AddFolder(folder.Id, "Neu");
        var deep = _server.AddFile(sub.Id, "drei.txt");
        var outside = _server.AddFile("root", "frei.txt");
        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
        await WaitUntilAsync(() => Needed().Contains(added.Id) && Needed().Contains(deep.Id));

        Assert.DoesNotContain(outside.Id, Needed());
        Assert.True(_db.GetItem(sub.Id)!.Listed);
    }

    [Fact]
    public async Task Pins_are_completed_at_start()
    {
        var folder = _server.AddFolder("root", "Akten");
        var file = _server.AddFile(folder.Id, "eins.txt");
        // Pinned by an earlier run whose listing never happened.
        _db.ReplaceSpaces((await _server.GetAccountAsync(Ct)).Spaces);
        _db.UpsertItems([_server["root"]]);
        _db.MarkListed("root", true);
        _db.SetCursor(SyncIds.PersonalSpace, await _server.GetCursorAsync(SyncIds.PersonalSpace, Ct));
        _db.UpsertItems([_server[folder.Id]]);
        _db.Pin(folder.Id, SyncIds.PersonalSpace);

        await _runtime.StartAsync(Ct);
        await WaitUntilAsync(() => Needed().Contains(file.Id));
        Assert.True(_db.GetItem(folder.Id)!.Listed);
    }

    [Fact]
    public async Task Upload_completion_updates_mirror_and_raises_event()
    {
        await StartAsync();
        var done = new TaskCompletionSource<(UploadResult Result, ItemRecord? Stored)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.UploadCompleted += r => done.TrySetResult((r, _db.GetItem(r.Item.Id)));

        _runtime.EnqueueUpload(new UploadRequest("k1", null, "root", "neu.txt", LocalFile("neu.txt", "hallo"), null));
        var (result, stored) = await done.Task.WaitAsync(Timeout, Ct);

        Assert.NotNull(stored); // in the mirror before the event
        Assert.Equal("neu.txt", stored.Name);
        Assert.Equal("hallo", _server.ContentText(result.Item.Id));
        await WaitForHostChangeAsync(c => c.Old is null && c.New?.Id == result.Item.Id);
        // Then its space is drained; the drain finds nothing new to report.
        await WaitUntilAsync(() => CallCount("changes personal ") == 1 && _runtime.Status is { State: SyncState.Idle, PendingUploads: 0 });
        Assert.Single(_host.Changes, c => c.New?.Id == result.Item.Id);
    }

    [Fact]
    public async Task Own_upload_into_a_pinned_folder_is_local_and_needs_no_content()
    {
        var folder = _server.AddFolder("root", "Akten");
        await StartAsync();
        await _runtime.PinAsync(folder.Id, Ct);
        await PinWorkDoneAsync(folder.Id);
        var done = new TaskCompletionSource<UploadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.UploadCompleted += r => done.TrySetResult(r);

        _runtime.EnqueueUpload(new UploadRequest("k1", null, folder.Id, "neu.txt", LocalFile("neu.txt", "hallo"), null));
        var result = await done.Task.WaitAsync(Timeout, Ct);
        await WaitForHostChangeAsync(c => c is { Old: null, Local: true } && c.New?.Id == result.Item.Id);
        // A later remote file in the same pin is needed; pin work runs in order, so the upload's was handled before.
        var remote = await PinWorkDoneAsync(folder.Id);

        Assert.DoesNotContain(result.Item.Id, Needed());
        Assert.Contains(_host.Changes, c => c is { Local: false } && c.New?.Id == remote.Id);
    }

    [Fact]
    public async Task Upload_conflict_reports_the_server_version_as_remote_and_needs_its_content()
    {
        var folder = _server.AddFolder("root", "Akten");
        var file = _server.AddFile(folder.Id, "a.txt", "original");
        await StartAsync();
        await _runtime.PinAsync(folder.Id, Ct);
        await PinWorkDoneAsync(folder.Id);
        _server.Write(file.Id, "vom Server"); // not drained: the mirror still knows v1
        var done = new TaskCompletionSource<UploadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.UploadCompleted += r => done.TrySetResult(r);
        lock (_needed) _needed.Clear();

        _runtime.EnqueueUpload(new UploadRequest("k1", file.Id, folder.Id, "a.txt", LocalFile("a.txt", "lokal"), "v1"));
        var result = await done.Task.WaitAsync(Timeout, Ct);
        Assert.Equal(file.Id, result.ServerVersionOf);
        await WaitUntilAsync(() => Needed().Contains(file.Id));
        var remote = await PinWorkDoneAsync(folder.Id);

        Assert.DoesNotContain(result.ConflictCopy!.Id, Needed());
        await WaitForHostChangeAsync(c => c is { Local: false } && c.New is { Version: 2 } && c.New.Id == file.Id);
        await WaitForHostChangeAsync(c => c is { Old: null, Local: true } && c.New?.Id == result.ConflictCopy.Id);
    }

    [Fact]
    public async Task Move_and_delete_send_the_stored_etag()
    {
        var folder = _server.AddFolder("root", "Ordner");
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();

        await _runtime.MoveAsync(folder.Id, null, "Umbenannt", Ct);
        await _runtime.DeleteAsync(file.Id, Ct);

        Assert.Equal([$"patch {folder.Id} {folder.Etag}", $"delete {file.Id} v1"], _api.IfMatches);
    }

    [Fact]
    public async Task Move_of_an_item_changed_on_the_server_applies_the_server_state_and_throws()
    {
        var folder = _server.AddFolder("root", "Ordner");
        await StartAsync();
        _server.Rename(folder.Id, "Fremd"); // new etag, not drained

        var e = await Assert.ThrowsAsync<SyncApiException>(() => _runtime.MoveAsync(folder.Id, null, "Meins", Ct));

        Assert.Equal(HttpStatusCode.PreconditionFailed, e.Status);
        Assert.Equal("Fremd", _db.GetItem(folder.Id)!.Name);
        Assert.Equal("Fremd", _server[folder.Id].Name);
        await WaitForHostChangeAsync(c => c is { Local: false } && c.Old?.Name == "Ordner" && c.New?.Name == "Fremd");
    }

    [Fact]
    public async Task Delete_of_a_file_changed_on_the_server_keeps_it_and_throws()
    {
        var file = _server.AddFile("root", "a.txt", "alt");
        await StartAsync();
        _server.Write(file.Id, "neu"); // v2, not drained

        var e = await Assert.ThrowsAsync<SyncApiException>(() => _runtime.DeleteAsync(file.Id, Ct));

        Assert.Equal(HttpStatusCode.PreconditionFailed, e.Status);
        Assert.True(_server.Exists(file.Id));
        Assert.Equal("v2", _db.GetItem(file.Id)!.ContentEtag);
        await WaitForHostChangeAsync(c => c is { Local: false } && c.New?.ContentEtag == "v2");
    }

    [Fact]
    public async Task Upload_reports_transfer_with_progress()
    {
        await StartAsync();
        var reporting = new TaskCompletionSource<IProgress<long>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.BeforeUpload = async progress =>
        {
            reporting.TrySetResult(progress!);
            await release.Task;
        };

        _runtime.EnqueueUpload(new UploadRequest("k1", null, "root", "neu.txt", LocalFile("neu.txt", "hallo welt"), null));
        try
        {
            var progress = await reporting.Task.WaitAsync(Timeout, Ct);
            await WaitUntilAsync(() => _runtime.Status.Transfers.Count == 1);
            var t = _runtime.Status.Transfers[0];
            Assert.Equal(("k1", "neu.txt", TransferDirection.Upload, 0L, (long?)10), (t.ItemId, t.Name, t.Direction, t.BytesDone, t.BytesTotal));

            progress.Report(4); // the first report raises the status
            await WaitUntilAsync(() => _runtime.Status.Transfers is [{ BytesDone: 4 }]);
            progress.Report(6); // within ProgressInterval: no raise, but the snapshot holds it
            Assert.Equal(6, _runtime.Status.Transfers[0].BytesDone);
            _time.Advance(SyncAccountRuntime.ProgressInterval);
            progress.Report(7);
            await WaitUntilAsync(() => _runtime.Status.Transfers is [{ BytesDone: 7 }]);
        }
        finally
        {
            release.TrySetResult(); // also on failure: a held upload would block the runtime's disposal
        }
        await WaitUntilAsync(() => _runtime.Status is { Transfers.Count: 0, PendingUploads: 0 });
    }

    [Fact]
    public async Task Create_composes_the_runtime_from_the_account()
    {
        var account = new Account("srv1:u1", "0123456789abcdef", new Uri("https://sync.example"), "u1", "anna", "Anna",
            "Annas PC", Start);
        using var http = new HttpClient(new StubHttpHandler());
        await using var runtime = SyncAccountRuntime.Create(account, "syd_token", _db, _host, new CultureInfo("de-DE"), "Linux", http, _time);

        Assert.Same(account, runtime.Account);
        Assert.Equal(SyncState.Starting, runtime.Status.State);
    }

    [Fact]
    public async Task Write_methods_update_the_mirror_at_once()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();

        var folder = await _runtime.CreateFolderAsync("root", "Neu", Ct);
        Assert.NotNull(_runtime.Lookup("root", "Neu"));
        Assert.Equal("Neu", folder.Name);
        var moved = await _runtime.MoveAsync(file.Id, folder.Id, "b.txt", Ct);
        Assert.Equal((folder.Id, "b.txt"), (moved.ParentId, moved.Name));
        Assert.Null(_runtime.GetItem(file.Id)); // moved below a folder that is not listed
        await _runtime.ListChildrenAsync(folder.Id, Ct);
        Assert.Equal(["b.txt"], _runtime.GetChildren(folder.Id).Select(c => c.Name));
        await _runtime.DeleteAsync(folder.Id, Ct);
        Assert.Null(_runtime.GetItem(folder.Id));

        await WaitForHostChangeAsync(c => c.Old is null && c.New?.Id == folder.Id);
        await WaitForHostChangeAsync(c => c.Old?.Id == folder.Id && c.New is null);
    }

    [Fact]
    public async Task Download_reports_transfer()
    {
        var file = _server.AddFile("root", "a.txt", "hallo welt");
        await StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeCallAsync = c => c.StartsWith("download ", StringComparison.Ordinal) ? release.Task : Task.CompletedTask;

        using var target = new MemoryStream();
        var download = _runtime.DownloadAsync(file.Id, target, ct: Ct);
        await WaitUntilAsync(() => _runtime.Status.Transfers.Count == 1);
        var t = _runtime.Status.Transfers[0];
        Assert.Equal((file.Id, "a.txt", TransferDirection.Download, 0L, (long?)10), (t.ItemId, t.Name, t.Direction, t.BytesDone, t.BytesTotal));

        release.SetResult();
        Assert.Equal(10, await download.WaitAsync(Timeout, Ct));
        await WaitUntilAsync(() => _runtime.Status.Transfers.Count == 0);
        Assert.Equal("hallo welt", System.Text.Encoding.UTF8.GetString(target.ToArray()));
    }

    [Fact]
    public async Task Stale_drain_does_not_revert_a_local_move()
    {
        var file = _server.AddFile("root", "a.txt");
        var folder = _server.AddFolder("root", "Ziel");
        await StartAsync(folder.Id);
        _server.Rename(file.Id, "a1.txt"); // the drain fetches the file, still in root
        var fetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.AfterChanges = (_, page) => page.Changes.Count > 0 && fetched.TrySetResult() ? release.Task : Task.CompletedTask;

        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
        await fetched.Task.WaitAsync(Timeout, Ct);
        await _runtime.MoveAsync(file.Id, folder.Id, null, Ct);
        Assert.Equal(folder.Id, _db.GetItem(file.Id)!.ParentId);
        release.SetResult();
        await WaitUntilAsync(() => _runtime.Status.State == SyncState.Idle);

        Assert.Equal(folder.Id, _db.GetItem(file.Id)!.ParentId);
        Assert.Equal(folder.Id, _host.Changes.Last(c => c.New?.Id == file.Id || c.Old?.Id == file.Id).New?.ParentId);

        // The next drain applies the journal entries of the move: the state stays.
        var reported = _host.Changes.Count;
        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
        await WaitUntilAsync(() => CallCount("changes personal ") == 2 && _runtime.Status.State == SyncState.Idle);
        Assert.Equal((folder.Id, "a1.txt"), (_db.GetItem(file.Id)!.ParentId, _db.GetItem(file.Id)!.Name));
        Assert.DoesNotContain(_host.Changes.Skip(reported), c => c.New?.Id == file.Id && c.New.ParentId != folder.Id);
    }

    [Fact]
    public async Task Stop_waits_for_the_first_round()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeCallAsync = c => c == "account" && entered.TrySetResult() ? release.Task : Task.CompletedTask;

        var start = _runtime.StartAsync(Ct);
        await entered.Task.WaitAsync(Timeout, Ct);
        var stop = _runtime.StopAsync();
        Assert.False(stop.IsCompleted);

        release.SetResult();
        await stop.WaitAsync(Timeout, Ct);
        await start.WaitAsync(Timeout, Ct);
        Assert.False(_events.Started.IsCompleted); // stopped before the loops started
    }

    [Fact]
    public async Task Repeated_round_failures_are_one_problem()
    {
        await StartAsync();
        var failing = true;
        _server.BeforeCall = c =>
        {
            if (failing && c.StartsWith("changes ", StringComparison.Ordinal)) throw Error(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden);
        };

        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
        await WaitUntilAsync(() => _runtime.Status is { State: SyncState.Error, Problems.Count: 1 });
        for (var i = 2; i <= 4; i++)
        {
            await _time.WaitForTimerAsync(SyncAccountRuntime.PollInterval, Ct);
            _time.Advance(SyncAccountRuntime.PollInterval);
            var n = i;
            await WaitUntilAsync(() => CallCount("changes personal ") == n && _runtime.Status.State == SyncState.Error);
        }
        Assert.Equal(SyncErrorCodes.Forbidden, Assert.Single(_runtime.Status.Problems).Code);

        failing = false;
        await _time.WaitForTimerAsync(SyncAccountRuntime.PollInterval, Ct);
        _time.Advance(SyncAccountRuntime.PollInterval);
        await WaitUntilAsync(() => _runtime.Status is { State: SyncState.Idle, Problems.Count: 0 });
    }

    [Fact]
    public async Task Status_handler_may_wait_for_another_thread_that_changes_the_status()
    {
        await StartAsync();
        var request = new UploadRequest("k1", null, "root", "x.txt", LocalFile("x.txt", "x"), null);
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var once = 0;
        _runtime.StatusChanged += _ =>
        {
            // Like a synchronous marshal to a UI thread that is itself busy in a runtime call.
            if (Interlocked.Exchange(ref once, 1) == 0)
                result.TrySetResult(Task.Run(() => _runtime.EnqueueUpload(request)).Wait(TimeSpan.FromSeconds(5)));
        };

        await _events.PushAsync(new SyncEvent.AccountChanged());
        Assert.True(await result.Task.WaitAsync(Timeout, Ct));
    }

    [Fact]
    public async Task Reconnecting_retries_waiting_uploads_at_once()
    {
        await StartAsync();
        var offline = true;
        _server.BeforeCall = c =>
        {
            if (offline && c.StartsWith("upload ", StringComparison.Ordinal))
                throw SyncApiException.Transport(new HttpRequestException("offline"));
        };
        _runtime.EnqueueUpload(new UploadRequest("k1", null, "root", "x.txt", LocalFile("x.txt", "x"), null));
        await _time.WaitForTimerAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(1, _runtime.Status.PendingUploads);

        offline = false;
        await _events.PushAsync(new SyncEvent.Hello("c", new Dictionary<string, string>()));

        await WaitUntilAsync(() => _runtime.Status.PendingUploads == 0); // the clock did not move
        Assert.Equal(2, CallCount("upload "));
    }

    [Fact]
    public async Task Blocked_upload_is_one_problem_per_key()
    {
        var team = _server.AddSpace("Team");
        var teamRoot = _server.RootOf(team);
        await StartAsync(teamRoot);
        _server.SetMissing(team);

        _runtime.EnqueueUpload(new UploadRequest("k1", null, teamRoot, "x.txt", LocalFile("x.txt", "x"), null));
        await WaitUntilAsync(() => _runtime.Status.Problems.Count == 1);
        Assert.Equal(SyncErrorCodes.SpaceUnavailable, _runtime.Status.Problems[0].Code);

        await _time.WaitForTimerAsync(UploadQueue.BlockedRetry, Ct);
        _time.Advance(UploadQueue.BlockedRetry);
        await WaitUntilAsync(() => CallCount("upload ") == 2 && _runtime.Status.PendingUploads == 1);
        await _time.WaitForTimerAsync(UploadQueue.BlockedRetry, Ct); // deferred again
        Assert.Single(_runtime.Status.Problems);

        _server.SetMissing(team, false);
        _time.Advance(UploadQueue.BlockedRetry);
        await WaitUntilAsync(() => _runtime.Status.PendingUploads == 0);
        Assert.Empty(_runtime.Status.Problems);
    }

    [Fact]
    public async Task Upload_failure_raises_UploadFailed_and_leaves_showing_it_to_the_handler()
    {
        await StartAsync();
        _server.BeforeCall = c =>
        {
            if (c.StartsWith("upload ", StringComparison.Ordinal)) throw Error(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden);
        };
        var failed = new TaskCompletionSource<(UploadRequest Request, SyncApiException Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _runtime.UploadFailed += (r, e) => failed.TrySetResult((r, e));

        var request = new UploadRequest("k1", null, "root", "x.txt", LocalFile("x.txt", "x"), null);
        _runtime.EnqueueUpload(request);
        var (raised, error) = await failed.Task.WaitAsync(Timeout, Ct);

        Assert.Equal(request, raised);
        Assert.Equal(HttpStatusCode.Forbidden, error.Status);
        await WaitUntilAsync(() => _runtime.Status.PendingUploads == 0);
        Assert.Empty(_runtime.Status.Problems); // the platform shows it (once)
    }

    [Fact]
    public async Task Upload_failure_without_handler_is_a_problem_with_path()
    {
        await StartAsync();
        _server.BeforeCall = c =>
        {
            if (c.StartsWith("upload ", StringComparison.Ordinal)) throw Error(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden);
        };
        var path = LocalFile("x.txt", "x");

        _runtime.EnqueueUpload(new UploadRequest("k1", null, "root", "x.txt", path, null));
        await WaitUntilAsync(() => _runtime.Status.Problems.Count == 1);

        var problem = Assert.Single(_runtime.Status.Problems);
        Assert.Equal((path, SyncErrorCodes.Forbidden), (problem.Path, problem.Code));
        await WaitUntilAsync(() => _runtime.Status.PendingUploads == 0);
        Assert.Single(_runtime.Status.Problems); // still shown
    }

    [Fact]
    public async Task Upload_failed_handler_error_is_a_problem()
    {
        await StartAsync();
        _server.BeforeCall = c =>
        {
            if (c.StartsWith("upload ", StringComparison.Ordinal)) throw Error(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden);
        };
        _runtime.UploadFailed += (_, _) => throw new InvalidOperationException("platform broke");

        _runtime.EnqueueUpload(new UploadRequest("k1", null, "root", "x.txt", LocalFile("x.txt", "x"), null));
        await WaitUntilAsync(() => _runtime.Status.Problems.Any(p => p.Code == "upload_callback"));
        Assert.Contains(_runtime.Status.Problems, p => p.Code == SyncErrorCodes.Forbidden);
    }

    [Fact]
    public async Task Abandoned_refetch_is_one_keyed_problem_with_path()
    {
        var folder = _server.AddFolder("root", "Akten");
        var file = _server.AddFile(folder.Id, "a.txt");
        await StartAsync(folder.Id);
        _server.BeforeCall = c =>
        {
            if (c == $"item {file.Id}") throw Error(HttpStatusCode.InternalServerError, null);
        };

        await AbandonRefetchAsync(file.Id, "lokal.txt");
        var problem = Assert.Single(_runtime.Status.Problems);
        Assert.Equal("Meine Dateien/Akten/lokal.txt", problem.Path);
        Assert.Equal("http_500", problem.Code);
        Assert.Contains("lokal.txt", problem.Message, StringComparison.Ordinal);

        // Abandoned again: the same problem, updated in place.
        await AbandonRefetchAsync(file.Id, "lokal2.txt");
        problem = Assert.Single(_runtime.Status.Problems);
        Assert.Equal("Meine Dateien/Akten/lokal2.txt", problem.Path);
        Assert.Contains("lokal2.txt", problem.Message, StringComparison.Ordinal);

        // The server changes the item again: its state arrives, the problem is cleared.
        _server.BeforeCall = null;
        _server.Rename(file.Id, "neu.txt");
        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
        await WaitUntilAsync(() => _db.GetItem(file.Id)?.Name == "neu.txt" && _runtime.Status is { State: SyncState.Idle, Problems.Count: 0 });
    }

    /// <summary>
    /// A local rename during a drain's fetch, then a remote one: the drain skips the id and refetches it; the refetch
    /// fails (BeforeCall) in <see cref="MirrorSync.MaxRefetchAttempts"/> drains and is given up. Returns once the
    /// last drain's round finished and the abandonment is reported.
    /// </summary>
    private async Task AbandonRefetchAsync(string fileId, string localName)
    {
        var once = 0;
        _server.BeforeCallAsync = async c =>
        {
            if (!c.StartsWith("changes personal ", StringComparison.Ordinal) || Interlocked.Exchange(ref once, 1) != 0) return;
            await _runtime.MoveAsync(fileId, null, localName, Ct);
            _server.Rename(fileId, "fern.txt");
        };
        var fetches = CallCount("item " + fileId);
        for (var i = 1; i <= MirrorSync.MaxRefetchAttempts; i++)
        {
            await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
            var expected = i < MirrorSync.MaxRefetchAttempts ? SyncState.Offline : SyncState.Idle; // a 500 is transient
            await WaitUntilAsync(() => CallCount("item " + fileId) == fetches + i && _runtime.Status.State == expected);
        }
        await WaitUntilAsync(() => _runtime.Status.Problems.Any(p => p.Path?.EndsWith("/" + localName, StringComparison.Ordinal) == true));
        _server.BeforeCallAsync = null;
    }

    [Fact]
    public async Task Problems_are_capped_at_50()
    {
        await StartAsync();
        _server.BeforeCall = c =>
        {
            if (c.StartsWith("upload ", StringComparison.Ordinal)) throw Error(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden);
        };

        for (var i = 0; i < 60; i++)
        {
            var path = LocalFile($"f{i}.txt", "x");
            var expected = Math.Min(i + 1, SyncStatus.MaxProblems);
            _runtime.EnqueueUpload(new UploadRequest($"k{i}", null, "root", $"f{i}.txt", path, null));
            await WaitUntilAsync(() => _runtime.Status.Problems.FirstOrDefault()?.Path == path);
            Assert.Equal(expected, _runtime.Status.Problems.Count);
        }

        var problems = _runtime.Status.Problems;
        Assert.Equal(SyncStatus.MaxProblems, problems.Count);
        Assert.Equal(Path.Combine(_dir, "f59.txt"), problems[0].Path); // newest first
        Assert.Equal(Path.Combine(_dir, "f10.txt"), problems[^1].Path);
        Assert.All(problems, p => Assert.Equal(SyncErrorCodes.Forbidden, p.Code));
    }

    [Fact]
    public async Task Changes_the_host_did_not_take_are_reported_again_after_a_restart()
    {
        var folder = _server.AddFolder("root", "Docs");
        var gone = _server.AddFile("root", "weg.txt");
        var renamed = _server.AddFile("root", "alt.txt");
        var taken = _server.AddFile("root", "ok.txt");
        await StartAsync(folder.Id);
        _server.Write(taken.Id, "v2");
        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "998"));
        await WaitForHostChangeAsync(c => c.New?.Id == taken.Id);
        await WaitUntilAsync(() => _runtime.Status.State == SyncState.Idle);

        // The process ends after the commit, before (or while) the host applied the round.
        _host.OnChanges = _ => throw new InvalidOperationException("killed");
        var added = _server.AddFile(folder.Id, "neu.txt");
        _server.Delete(gone.Id);
        await _server.PatchItemAsync(renamed.Id, "neu.txt", null, null, Ct);
        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
        await WaitUntilAsync(() => _runtime.Status.Problems.Any(p => p.Code == "host_callback"));
        await _runtime.DisposeAsync();

        var host = new RecordingHost();
        await using (var restarted = NewRuntime(host))
        {
            await restarted.StartAsync(Ct);
            Assert.Equal(new[] { added.Id, gone.Id, renamed.Id }.Order(StringComparer.Ordinal),
                host.Changes.Select(c => (c.New ?? c.Old)!.Id).Order(StringComparer.Ordinal));
            var delete = host.Changes.Single(c => c.New is null);
            Assert.Equal((gone.Id, "weg.txt"), (delete.Old!.Id, delete.Old.Name));
            Assert.Equal("neu.txt", host.Changes.Single(c => c.New?.Id == renamed.Id).New!.Name);
        }

        // Taken now: not reported a third time.
        var third = new RecordingHost();
        await using var again = NewRuntime(third);
        await again.StartAsync(Ct);
        Assert.Empty(third.Changes);
    }

    private SyncAccountRuntime NewRuntime(RecordingHost host) => new(_runtime.Account, _api, new FakeEventSource(), _db, host, _time,
        new CultureInfo("de-DE"), "Annas PC", "Linux");

    [Fact]
    public async Task Host_callback_failure_becomes_a_problem()
    {
        await StartAsync();
        _host.OnChanges = _ => throw new InvalidOperationException("platform broke");
        _server.AddFile("root", "a.txt");

        await _events.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999"));
        await WaitUntilAsync(() => _runtime.Status.Problems.Any(p => p.Code == "host_callback"));
        await WaitUntilAsync(() => _runtime.Status.State == SyncState.Idle);
        Assert.True(Has("root", "a.txt"));
    }
}
