using System.Globalization;
using System.Net;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.State;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

public sealed class MirrorSyncTests : IDisposable
{
    private static readonly CultureInfo De = new("de-DE");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeSyncServer _server = new();
    private readonly SyncStateDb _db = SyncStateDb.InMemory();
    private readonly RecordingHost _host = new();
    private readonly MirrorSync _sync;

    public MirrorSyncTests() => _sync = new MirrorSync(_server, _db, _host);

    public void Dispose() => _db.Dispose();

    private async Task ReloadAsync() => await _sync.ReloadSpacesAsync(await _server.GetAccountAsync(Ct), De, Ct);

    /// <summary>Spaces stored and the personal root listed; calls and notifications cleared.</summary>
    private async Task StartAsync(params string[] listed)
    {
        await ReloadAsync();
        await _sync.ListChildrenAsync(SyncIds.PersonalRoot, Ct);
        foreach (var id in listed) await _sync.ListChildrenAsync(id, Ct);
        _server.Calls.Clear();
        _host.Clear();
    }

    private Task DrainAsync(params string[] spaces) =>
        _sync.DrainAsync(spaces.Length == 0 ? [SyncIds.PersonalSpace] : spaces, Ct);

    private IEnumerable<string> ChildNames(string id) => _db.GetChildren(id).Select(c => c.Name);

    [Fact]
    public async Task First_listing_loads_all_pages_and_marks_listed()
    {
        _server.PageSize = 2;
        _server.AddFolder("root", "Bilder");
        _server.AddFolder("root", "Belege");
        foreach (var n in new[] { "a.txt", "b.txt", "c.txt" }) _server.AddFile("root", n, n);
        await ReloadAsync();

        var children = await _sync.ListChildrenAsync("root", Ct);

        Assert.Equal(["Belege", "Bilder", "a.txt", "b.txt", "c.txt"], children.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal(3, _server.Calls.Count(c => c.StartsWith("children root", StringComparison.Ordinal)));
        Assert.True(_db.GetItem("root")!.Listed);
        Assert.All(children, c => Assert.False(c.Listed));
        Assert.Equal(5, _db.GetChildren("root").Count);
        // The space cursor is taken before the first page and stored with the listing.
        Assert.True(_server.Calls.IndexOf("cursor personal") < _server.Calls.IndexOf("children root"));
        Assert.NotNull(_db.GetCursor(SyncIds.PersonalSpace));
        Assert.Empty(_host.ChangeEvents);
    }

    [Fact]
    public async Task Listing_uses_cursor_of_first_page()
    {
        _server.PageSize = 2;
        var folder = _server.AddFolder("root", "Akten");
        var a = _server.AddFile(folder.Id, "a.txt");
        _server.AddFile(folder.Id, "b.txt");
        _server.AddFile(folder.Id, "c.txt");
        await StartAsync();
        string? added = null;
        _server.BeforeCall = c =>
        {
            if (added is null && c.StartsWith($"children {folder.Id} ", StringComparison.Ordinal))
            {
                _server.Rename(a.Id, "a2.txt"); // already returned on page 1
                added = _server.AddFile(folder.Id, "z.txt").Id; // also returned on page 2
            }
        };

        await _sync.ListChildrenAsync(folder.Id, Ct);
        Assert.Equal("a.txt", _db.GetItem(a.Id)!.Name);
        _server.BeforeCall = null;

        await DrainAsync();

        Assert.Equal(["a2.txt", "b.txt", "c.txt", "z.txt"], ChildNames(folder.Id));
        var change = Assert.Single(_host.Changes);
        Assert.Equal("a.txt", change.Old!.Name);
        Assert.Equal("a2.txt", change.New!.Name);
        Assert.NotNull(added);
    }

    [Fact]
    public async Task Second_listing_comes_from_db()
    {
        _server.AddFile("root", "a.txt");
        await StartAsync();

        var again = await _sync.ListChildrenAsync("root", Ct);

        Assert.Equal("a.txt", Assert.Single(again).Name);
        Assert.Empty(_server.Calls);
    }

    [Fact]
    public async Task Upsert_under_unlisted_folder_is_not_stored()
    {
        var unlisted = _server.AddFolder("root", "Archiv");
        await StartAsync();
        var hidden = _server.AddFile(unlisted.Id, "alt.txt");
        var visible = _server.AddFile("root", "neu.txt");

        await DrainAsync();

        Assert.Null(_db.GetItem(hidden.Id));
        var change = Assert.Single(_host.Changes);
        Assert.Null(change.Old);
        Assert.Equal(visible.Id, change.New!.Id);
        Assert.Equal("root", change.New.ParentId);
    }

    [Fact]
    public async Task Upsert_with_parent_on_later_page_is_kept()
    {
        var folder = _server.AddFolder("root", "Projekte");
        await StartAsync(folder.Id);
        _server.PageSize = 1;
        var file = _server.AddFile(folder.Id, "plan.txt");
        _server.Rename(folder.Id, "Projekte 2026"); // the folder's upsert comes after the file's

        await DrainAsync();

        Assert.Equal(2, _server.Calls.Count(c => c.StartsWith("changes personal", StringComparison.Ordinal)));
        Assert.Equal(folder.Id, _db.GetItem(file.Id)!.ParentId);
        Assert.Equal("Projekte 2026", _db.GetItem(folder.Id)!.Name);
        Assert.True(_db.GetItem(folder.Id)!.Listed);
        Assert.Equal(2, _host.Changes.Count);
        Assert.Single(_host.ChangeEvents);
    }

    [Fact]
    public async Task Unknown_parent_is_fetched_when_its_parent_is_listed()
    {
        await StartAsync();
        var folder = _server.AddFolder("root", "Neu");
        var file = _server.AddFile(folder.Id, "x.txt");
        var cursor = _db.GetCursor(SyncIds.PersonalSpace)!;
        // The drain sees only the file (e.g. the folder's upsert was in an earlier, lost round).
        var page = await _server.GetChangesAsync(SyncIds.PersonalSpace, cursor, Ct);
        var api = new FilteringApi(_server, c => c.Item?.Id != folder.Id);
        var sync = new MirrorSync(api, _db, _host);

        await sync.DrainAsync([SyncIds.PersonalSpace], Ct);

        Assert.Equal(2, page.Changes.Count);
        Assert.Contains($"item {folder.Id}", _server.Calls);
        Assert.Equal("Neu", _db.GetItem(folder.Id)!.Name);
        Assert.Null(_db.GetItem(file.Id)); // its parent is not listed
        Assert.Equal(folder.Id, Assert.Single(_host.Changes).New!.Id);
    }

    [Fact]
    public async Task Move_into_unlisted_folder_reports_removal()
    {
        var unlisted = _server.AddFolder("root", "Archiv");
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        _server.Move(file.Id, unlisted.Id);

        await DrainAsync();

        Assert.Null(_db.GetItem(file.Id));
        var change = Assert.Single(_host.Changes);
        Assert.Equal(file.Id, change.Old!.Id);
        Assert.Null(change.New);
    }

    [Fact]
    public async Task Unknown_delete_is_ignored()
    {
        await StartAsync();
        var before = _db.GetCursor(SyncIds.PersonalSpace);
        var temp = _server.AddFile("root", "tmp.txt");
        _server.Delete(temp.Id);

        await DrainAsync();

        Assert.Empty(_host.ChangeEvents);
        Assert.Null(_db.GetItem(temp.Id));
        Assert.NotEqual(before, _db.GetCursor(SyncIds.PersonalSpace));
    }

    [Fact]
    public async Task Folder_delete_removes_subtree()
    {
        var folder = _server.AddFolder("root", "Alt");
        var sub = _server.AddFolder(folder.Id, "Unter");
        var x = _server.AddFile(folder.Id, "x.txt");
        var z = _server.AddFile(sub.Id, "z.txt");
        await StartAsync(folder.Id, sub.Id);
        _db.Pin(z.Id, SyncIds.PersonalSpace);
        _server.Delete(folder.Id);

        await DrainAsync();

        Assert.All(new[] { folder.Id, sub.Id, x.Id, z.Id }, id => Assert.Null(_db.GetItem(id)));
        Assert.Empty(_db.GetPins());
        var change = Assert.Single(_host.Changes);
        Assert.Equal(folder.Id, change.Old!.Id);
        Assert.Null(change.New);
    }

    [Fact]
    public async Task Cross_space_move_is_reported_as_move()
    {
        var team = _server.AddSpace("Familie");
        var teamRoot = _server.RootOf(team);
        var file = _server.AddFile("root", "a.txt", "hallo");
        await StartAsync(teamRoot);
        _server.MoveToSpace(file.Id, teamRoot);

        await DrainAsync(SyncIds.PersonalSpace, team);

        var change = Assert.Single(_host.Changes);
        Assert.Equal(SyncIds.PersonalSpace, change.Old!.SpaceId);
        Assert.Equal("root", change.Old.ParentId);
        Assert.Equal(team, change.New!.SpaceId);
        Assert.Equal(teamRoot, change.New.ParentId);
        Assert.Equal(team, _db.GetItem(file.Id)!.SpaceId);
    }

    [Fact]
    public async Task Cross_space_move_drained_in_two_rounds_keeps_item()
    {
        var team = _server.AddSpace("Familie");
        var teamRoot = _server.RootOf(team);
        var file = _server.AddFile("root", "a.txt");
        await StartAsync(teamRoot);
        _server.MoveToSpace(file.Id, teamRoot);

        await DrainAsync(team);
        await DrainAsync(SyncIds.PersonalSpace); // the old space's delete arrives later

        Assert.Equal(team, _db.GetItem(file.Id)!.SpaceId);
        var change = Assert.Single(_host.Changes);
        Assert.NotNull(change.Old);
        Assert.NotNull(change.New);
    }

    [Fact]
    public async Task Cursor_expired_relists_and_reports_differences()
    {
        var folder = _server.AddFolder("root", "Akten");
        var unlisted = _server.AddFolder("root", "Archiv");
        var x = _server.AddFile(folder.Id, "x.txt");
        var y = _server.AddFile(folder.Id, "y.txt");
        var same = _server.AddFile(folder.Id, "same.txt");
        await StartAsync(folder.Id);
        var oldCursor = _db.GetCursor(SyncIds.PersonalSpace);
        _server.Rename(x.Id, "x2.txt");
        _server.Delete(y.Id);
        var w = _server.AddFile(folder.Id, "w.txt");
        var hidden = _server.AddFile(unlisted.Id, "q.txt");
        _server.ExpireCursors(SyncIds.PersonalSpace);

        await DrainAsync();

        Assert.Equal(["same.txt", "w.txt", "x2.txt"], ChildNames(folder.Id));
        Assert.Equal(x.Id, _db.Lookup(folder.Id, "x2.txt")!.Id);
        Assert.Null(_db.GetItem(hidden.Id));
        Assert.True(_db.GetItem(folder.Id)!.Listed);
        Assert.False(_db.GetItem(unlisted.Id)!.Listed);
        var changes = _host.Changes;
        Assert.Equal(3, changes.Count);
        Assert.Contains(changes, c => c.Old?.Id == x.Id && c.New?.Name == "x2.txt");
        Assert.Contains(changes, c => c.Old?.Id == y.Id && c.New is null);
        Assert.Contains(changes, c => c.Old is null && c.New?.Id == w.Id);
        Assert.DoesNotContain(changes, c => c.New?.Id == same.Id);
        Assert.NotEqual(oldCursor, _db.GetCursor(SyncIds.PersonalSpace));

        _server.Calls.Clear();
        await DrainAsync();
        Assert.Equal($"changes personal {_db.GetCursor(SyncIds.PersonalSpace)}", Assert.Single(_server.Calls));
    }

    [Fact]
    public async Task Missing_space_keeps_cursor_and_skips()
    {
        var nas = _server.AddSpace("NAS", "external");
        var nasRoot = _server.RootOf(nas);
        await StartAsync(nasRoot);
        var cursor = _db.GetCursor(nas);
        var offline = _server.AddFile(nasRoot, "nas.txt");
        var online = _server.AddFile("root", "here.txt");
        _server.SetMissing(nas);

        await DrainAsync(SyncIds.PersonalSpace, nas);

        Assert.Equal(cursor, _db.GetCursor(nas));
        Assert.Null(_db.GetItem(offline.Id));
        Assert.Equal(online.Id, Assert.Single(_host.Changes).New!.Id);
        Assert.Contains(_db.GetSpaces(), s => s.Id == nas);

        _server.SetMissing(nas, false);
        await DrainAsync(nas);
        Assert.NotNull(_db.GetItem(offline.Id));
    }

    [Fact]
    public async Task Cursor_is_saved_only_after_apply()
    {
        await StartAsync();
        var cursor = _db.GetCursor(SyncIds.PersonalSpace);
        _server.PageSize = 1;
        var a = _server.AddFile("root", "a.txt");
        var b = _server.AddFile("root", "b.txt");
        var pages = 0;
        _server.BeforeCall = c =>
        {
            if (c.StartsWith("changes personal", StringComparison.Ordinal) && ++pages == 2)
                throw new SyncApiException(HttpStatusCode.BadGateway, null, "bad gateway", null, null);
        };

        var e = await Assert.ThrowsAsync<SyncApiException>(() => DrainAsync());

        Assert.True(e.IsTransient);
        Assert.Equal(cursor, _db.GetCursor(SyncIds.PersonalSpace));
        Assert.Null(_db.GetItem(a.Id));
        Assert.Empty(_host.ChangeEvents);

        _server.BeforeCall = null;
        await DrainAsync();
        Assert.NotNull(_db.GetItem(a.Id));
        Assert.NotNull(_db.GetItem(b.Id));
        Assert.Single(_host.ChangeEvents);
    }

    [Fact]
    public async Task Failing_space_does_not_block_other_spaces()
    {
        var team = _server.AddSpace("Familie");
        var teamRoot = _server.RootOf(team);
        await StartAsync(teamRoot);
        var teamCursor = _db.GetCursor(team);
        var file = _server.AddFile("root", "a.txt");
        _server.AddFile(teamRoot, "b.txt");
        _server.BeforeCall = c =>
        {
            if (c.StartsWith($"changes {team}", StringComparison.Ordinal))
                throw new SyncApiException(0, null, "connection reset", null, null);
        };

        await Assert.ThrowsAsync<SyncApiException>(() => DrainAsync(SyncIds.PersonalSpace, team));

        Assert.NotNull(_db.GetItem(file.Id));
        Assert.Equal(teamCursor, _db.GetCursor(team));
    }

    [Fact]
    public async Task Space_removed_drops_items_and_pins()
    {
        var team = _server.AddSpace("Familie");
        var teamRoot = _server.RootOf(team);
        var file = _server.AddFile(teamRoot, "a.txt");
        await StartAsync(teamRoot);
        _db.Pin(file.Id, team);
        _server.RemoveSpace(team);

        await ReloadAsync();

        Assert.DoesNotContain(_db.GetSpaces(), s => s.Id == team);
        Assert.Null(_db.GetItem(file.Id));
        Assert.Null(_db.GetItem(teamRoot));
        Assert.Empty(_db.GetPins());
        var spaces = Assert.Single(_host.SpaceEvents);
        Assert.Equal(SyncIds.PersonalSpace, Assert.Single(spaces).Space.Id);
    }

    [Fact]
    public async Task Drain_of_removed_space_drops_it()
    {
        var team = _server.AddSpace("Familie");
        var teamRoot = _server.RootOf(team);
        var file = _server.AddFile(teamRoot, "a.txt");
        await StartAsync(teamRoot);
        _server.RemoveSpace(team);

        await DrainAsync(SyncIds.PersonalSpace, team);

        Assert.DoesNotContain(_db.GetSpaces(), s => s.Id == team);
        Assert.Null(_db.GetItem(file.Id));
        Assert.Equal(SyncIds.PersonalSpace, Assert.Single(Assert.Single(_host.SpaceEvents)).Space.Id);
        Assert.Empty(_host.ChangeEvents);
    }

    [Fact]
    public async Task Space_rename_reports_spaces_changed()
    {
        var team = _server.AddSpace("Meine Dateien");
        await ReloadAsync();
        var first = Assert.Single(_host.SpaceEvents);
        Assert.Equal(["Meine Dateien", "Meine Dateien (2)"], first.Select(v => v.DisplayName));
        Assert.Equal(team, first[1].Space.Id);

        await ReloadAsync();
        Assert.Single(_host.SpaceEvents); // unchanged: no event

        _server.RenameSpace(team, "Familie");
        await ReloadAsync();
        Assert.Equal(2, _host.SpaceEvents.Count);
        Assert.Equal(["Meine Dateien", "Familie"], _host.SpaceEvents[1].Select(v => v.DisplayName));
        Assert.Equal("Familie", _db.GetSpaces().Single(s => s.Id == team).Name);

        _server.SetMissing(team);
        await ReloadAsync();
        Assert.Equal(3, _host.SpaceEvents.Count);
        Assert.False(_host.SpaceEvents[2][1].Space.IsAvailable);
        Assert.Equal(_host.SpaceEvents[2], _sync.GetSpaceViews());
    }

    [Fact]
    public async Task New_space_is_added_without_loading()
    {
        await StartAsync();
        var team = _server.AddSpace("Familie");

        await ReloadAsync();

        Assert.Contains(_db.GetSpaces(), s => s.Id == team);
        Assert.Null(_db.GetCursor(team));
        Assert.Equal(["account"], _server.Calls);
        Assert.Equal(2, Assert.Single(_host.SpaceEvents).Count);

        await DrainAsync(team); // nothing loaded yet: no cursor, no request
        Assert.Equal(["account"], _server.Calls);
    }

    [Fact]
    public async Task Rename_by_display_name_change_is_applied()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        // A sibling's display name changes (§4.3): same id, same etag, new name.
        _server.Rename(file.Id, "a (2).txt");

        await DrainAsync();

        Assert.Equal("a (2).txt", _db.GetItem(file.Id)!.Name);
        var change = Assert.Single(_host.Changes);
        Assert.Equal("a.txt", change.Old!.Name);
        Assert.Equal("a (2).txt", change.New!.Name);
        Assert.Equal(change.Old.Etag, change.New.Etag);
    }

    [Fact]
    public async Task Concurrent_first_listings_share_one_load()
    {
        _server.AddFile("root", "a.txt");
        await ReloadAsync();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeCallAsync = async c =>
        {
            if (c == "children root")
            {
                reached.TrySetResult();
                await release.Task;
            }
        };

        var first = _sync.ListChildrenAsync("root", Ct);
        await reached.Task.WaitAsync(Ct);
        var second = _sync.ListChildrenAsync("root", Ct);
        release.SetResult();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(1, _server.Calls.Count(c => c == "children root"));
        Assert.Equal(results[0], results[1]);
        Assert.Equal("a.txt", Assert.Single(results[0]).Name);
    }

    [Fact]
    public async Task Drain_fetches_during_listing_and_applies_after_it()
    {
        var folder = _server.AddFolder("root", "Akten");
        await StartAsync();
        var file = _server.AddFile(folder.Id, "x.txt");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeCallAsync = async c =>
        {
            if (c == $"children {folder.Id}")
            {
                reached.TrySetResult();
                await release.Task;
            }
        };
        var listing = _sync.ListChildrenAsync(folder.Id, Ct);
        await reached.Task.WaitAsync(Ct);

        var drain = DrainAsync();

        // Fetched while the listing runs, but not applied before it committed.
        Assert.Contains(_server.Calls, c => c.StartsWith("changes", StringComparison.Ordinal));
        Assert.False(drain.IsCompleted);
        release.SetResult();
        await listing;
        await drain;
        Assert.Equal(folder.Id, _db.GetItem(file.Id)!.ParentId);
    }

    [Fact]
    public async Task First_listing_completes_while_drain_fetches()
    {
        var folder = _server.AddFolder("root", "Akten");
        _server.AddFile(folder.Id, "x.txt");
        await StartAsync();
        var created = _server.AddFile("root", "neu.txt");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeCallAsync = async c =>
        {
            if (c.StartsWith("changes personal", StringComparison.Ordinal))
            {
                reached.TrySetResult();
                await release.Task;
            }
        };
        var drain = DrainAsync();
        await reached.Task.WaitAsync(Ct);

        var children = await _sync.ListChildrenAsync(folder.Id, Ct);

        Assert.Equal("x.txt", Assert.Single(children).Name);
        Assert.False(drain.IsCompleted);
        release.SetResult();
        await drain;
        Assert.NotNull(_db.GetItem(created.Id));
    }

    [Fact]
    public async Task Host_callback_can_list_unlisted_folder()
    {
        await StartAsync();
        var folder = _server.AddFolder("root", "Neu");
        _server.AddFile(folder.Id, "x.txt");
        IReadOnlyList<ItemRecord>? listed = null;
        var finished = false;
        _host.OnChanges = changes =>
        {
            if (changes.FirstOrDefault(c => c.New?.Id == folder.Id) is null) return;
            // Synchronously, like a platform callback that must answer before returning.
            var listing = _sync.ListChildrenAsync(folder.Id, Ct);
            finished = ((IAsyncResult)listing).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            if (finished) listed = listing.Result;
        };

        await DrainAsync();

        Assert.True(finished, "the callback's listing deadlocked");
        Assert.Equal("x.txt", Assert.Single(listed!).Name);
        Assert.True(_db.GetItem(folder.Id)!.Listed);
    }

    [Fact]
    public async Task Not_found_without_code_is_a_generic_failure()
    {
        var team = _server.AddSpace("Familie");
        await StartAsync(_server.RootOf(team));
        _server.BeforeCall = c =>
        {
            if (c.StartsWith($"changes {team}", StringComparison.Ordinal))
                throw new SyncApiException(HttpStatusCode.NotFound, null, "Cannot GET", null, null);
        };

        var e = await Assert.ThrowsAsync<SyncApiException>(() => DrainAsync(team));

        Assert.Null(e.Code);
        Assert.Contains(_db.GetSpaces(), s => s.Id == team);
        Assert.NotNull(_db.GetItem(_server.RootOf(team)));
        Assert.Empty(_host.SpaceEvents);
    }

    [Fact]
    public async Task Coalesced_pages_keep_journal_order()
    {
        await StartAsync();
        _server.PageSize = 1;
        var a = _server.AddFile("root", "a.txt");
        var b = _server.AddFile("root", "b.txt");
        var pages = 0;
        _server.BeforeCall = c =>
        {
            if (c.StartsWith("changes personal", StringComparison.Ordinal) && ++pages == 2) _server.Write(a.Id, "neu");
        };

        await DrainAsync();

        Assert.Equal(3, pages);
        Assert.Equal([b.Id, a.Id], _host.Changes.Select(c => c.New!.Id));
        Assert.Equal(2, _db.GetItem(a.Id)!.Version);
    }

    [Fact]
    public async Task Unknown_parent_on_later_page_is_not_fetched()
    {
        await StartAsync();
        _server.PageSize = 1;
        var folder = _server.AddFolder("root", "Neu");
        var file = _server.AddFile(folder.Id, "x.txt");
        _server.Rename(folder.Id, "Neu 2"); // page 1: the file (parent unknown), page 2: the folder

        await DrainAsync();

        Assert.Equal("Neu 2", _db.GetItem(folder.Id)!.Name);
        Assert.Null(_db.GetItem(file.Id)); // the new folder is not listed
        Assert.DoesNotContain($"item {folder.Id}", _server.Calls);
        Assert.Equal(folder.Id, Assert.Single(_host.Changes).New!.Id);
    }

    [Fact]
    public async Task Waiting_listing_can_be_cancelled()
    {
        await ReloadAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeCallAsync = c => c == "children root" ? release.Task : Task.CompletedTask;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var listing = _sync.ListChildrenAsync("root", cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listing);
        release.SetResult();
        Assert.Empty(await _sync.ListChildrenAsync("root", Ct));
    }

    [Fact]
    public async Task Throwing_host_callback_is_reported_and_the_rest_is_delivered()
    {
        var team = _server.AddSpace("Familie");
        await StartAsync(_server.RootOf(team));
        var failures = new List<Exception>();
        _sync.HostCallbackFailed += failures.Add;
        _host.OnChanges = _ => throw new InvalidOperationException("platform broke");
        _server.AddFile("root", "a.txt");
        _server.RemoveSpace(team);

        await DrainAsync(SyncIds.PersonalSpace, team); // the callback's exception does not surface here

        Assert.Equal("platform broke", Assert.Single(failures).Message);
        Assert.Single(_host.ChangeEvents);
        Assert.Single(_host.SpaceEvents); // queued after the throwing one, still delivered
        Assert.Contains("a.txt", ChildNames("root"));
    }

    [Fact]
    public async Task Throwing_host_callback_does_not_mask_the_drain_failure()
    {
        var team = _server.AddSpace("Familie");
        await StartAsync(_server.RootOf(team));
        var failures = new List<Exception>();
        _sync.HostCallbackFailed += failures.Add;
        _host.OnChanges = _ => throw new InvalidOperationException("platform broke");
        _server.AddFile("root", "a.txt");
        _server.BeforeCall = c =>
        {
            if (c.StartsWith($"changes {team}", StringComparison.Ordinal))
                throw new SyncApiException(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden, "no", null, null);
        };

        var e = await Assert.ThrowsAsync<SyncApiException>(() => DrainAsync(SyncIds.PersonalSpace, team));

        Assert.Equal(SyncErrorCodes.Forbidden, e.Code);
        Assert.Single(failures);
    }

    [Fact]
    public async Task Apply_stores_written_items_and_reports_them()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        var folder = await _server.CreateFolderAsync("root", "Neu", OnConflict.Fail, Ct);
        var hidden = _server.AddFolder(folder.Id, "Tief");

        await _sync.ApplyAsync([new SyncChange(SyncIds.Upsert, folder, null), new SyncChange(SyncIds.Upsert, hidden, null)], Ct);
        await _sync.ApplyAsync([new SyncChange(SyncIds.Delete, null, file.Id), new SyncChange(SyncIds.Delete, null, "f_9999")], Ct);

        Assert.NotNull(_db.GetItem(folder.Id));
        Assert.Null(_db.GetItem(hidden.Id)); // its parent is not listed
        Assert.Null(_db.GetItem(file.Id));
        Assert.Equal(2, _host.Changes.Count);
        Assert.Contains(_host.Changes, c => c.Old is null && c.New?.Id == folder.Id);
        Assert.Contains(_host.Changes, c => c.Old?.Id == file.Id && c.New is null);

        _host.Clear();
        await DrainAsync(); // the journal repeats these entries: nothing new
        Assert.Empty(_host.Changes);
    }

    [Fact]
    public async Task Apply_reports_local_changes_and_drains_remote_ones()
    {
        await StartAsync();
        var mine = await _server.CreateFolderAsync("root", "Meins", OnConflict.Fail, Ct);
        await _sync.ApplyAsync([new SyncChange(SyncIds.Upsert, mine, null)], Ct);
        var server = _server.AddFile("root", "server.txt");
        await _sync.ApplyAsync([new SyncChange(SyncIds.Upsert, server, null)], local: false, Ct);
        var theirs = _server.AddFolder("root", "Fremd");
        await DrainAsync();

        Assert.True(Assert.Single(_host.Changes, c => c.New?.Id == mine.Id).Local);
        Assert.False(Assert.Single(_host.Changes, c => c.New?.Id == server.Id).Local);
        Assert.False(Assert.Single(_host.Changes, c => c.New?.Id == theirs.Id).Local);
    }

    [Fact]
    public async Task Stale_drain_does_not_resurrect_a_local_delete()
    {
        var file = _server.AddFile("root", "a.txt");
        var api = new HoldingApi(_server);
        var sync = new MirrorSync(api, _db, _host);
        await sync.ReloadSpacesAsync(await _server.GetAccountAsync(Ct), De, Ct);
        await sync.ListChildrenAsync("root", Ct);
        _server.Rename(file.Id, "b.txt");
        var fetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.AfterChanges = (_, page) => page.Changes.Count > 0 && fetched.TrySetResult() ? release.Task : Task.CompletedTask;

        var drain = sync.DrainAsync([SyncIds.PersonalSpace], Ct);
        await fetched.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await _server.DeleteItemAsync(file.Id, null, Ct);
        await sync.ApplyAsync([new SyncChange(SyncIds.Delete, null, file.Id)], Ct);
        _host.Clear();
        release.SetResult();
        await drain;

        Assert.Null(_db.GetItem(file.Id));
        Assert.Empty(_host.Changes);
        await sync.DrainAsync([SyncIds.PersonalSpace], Ct); // applies the journal's delete: nothing to do
        Assert.Null(_db.GetItem(file.Id));
        Assert.Empty(_host.Changes);
    }

    [Fact]
    public async Task Skipped_id_is_refetched_after_the_drain()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        var once = 0;
        _server.BeforeCallAsync = async c =>
        {
            if (!c.StartsWith("changes personal", StringComparison.Ordinal) || Interlocked.Exchange(ref once, 1) != 0) return;
            // Inside the fetch window: a local rename reaches the server and the mirror, then a remote rename follows;
            // both are coalesced into the page this call returns.
            var local = await _server.PatchItemAsync(file.Id, "lokal.txt", null, null, Ct);
            await _sync.ApplyAsync([new SyncChange(SyncIds.Upsert, local, null)], Ct);
            _server.Rename(file.Id, "fern.txt");
        };

        await DrainAsync();

        Assert.Equal("fern.txt", _db.GetItem(file.Id)!.Name);
        Assert.Equal("fern.txt", _host.Changes.Last(c => c.New?.Id == file.Id).New!.Name);
        Assert.Contains($"item {file.Id}", _server.Calls);
    }

    [Fact]
    public async Task Skipped_id_deleted_meanwhile_is_removed()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        var once = 0;
        _server.BeforeCallAsync = async c =>
        {
            if (!c.StartsWith("changes personal", StringComparison.Ordinal) || Interlocked.Exchange(ref once, 1) != 0) return;
            var local = await _server.PatchItemAsync(file.Id, "lokal.txt", null, null, Ct);
            await _sync.ApplyAsync([new SyncChange(SyncIds.Upsert, local, null)], Ct);
            _server.Delete(file.Id);
        };

        await DrainAsync();

        Assert.Null(_db.GetItem(file.Id));
        Assert.Contains(_host.Changes, c => c.Old?.Id == file.Id && c.New is null);
    }

    /// <summary>
    /// In the first <c>changes</c> call of <paramref name="spaceId"/>: a local rename reaches the server and the
    /// mirror, then a remote rename follows; both are coalesced into the page the call returns.
    /// </summary>
    private void LocalThenRemoteRenameInFetchWindow(string spaceId, string fileId)
    {
        var once = 0;
        _server.BeforeCallAsync = async c =>
        {
            if (!c.StartsWith($"changes {spaceId}", StringComparison.Ordinal) || Interlocked.Exchange(ref once, 1) != 0) return;
            var local = await _server.PatchItemAsync(fileId, "lokal.txt", null, null, Ct);
            await _sync.ApplyAsync([new SyncChange(SyncIds.Upsert, local, null)], Ct);
            _server.Rename(fileId, "fern.txt");
        };
    }

    [Fact]
    public async Task Failed_refetch_is_retried_by_the_next_drain()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        LocalThenRemoteRenameInFetchWindow(SyncIds.PersonalSpace, file.Id);
        var fail = true;
        _server.BeforeCall = c =>
        {
            if (fail && c == $"item {file.Id}") throw SyncApiException.Transport(new HttpRequestException("down"));
        };

        var e = await Assert.ThrowsAsync<SyncApiException>(() => DrainAsync());
        Assert.True(e.IsTransport);
        Assert.Equal("lokal.txt", _db.GetItem(file.Id)!.Name);

        fail = false;
        await DrainAsync(); // no new journal entries: only the pending refetch
        Assert.Equal("fern.txt", _db.GetItem(file.Id)!.Name);

        _server.Calls.Clear();
        await DrainAsync(); // resolved: not fetched again
        Assert.DoesNotContain($"item {file.Id}", _server.Calls);
    }

    [Fact]
    public async Task Refetch_of_unavailable_space_is_retried_by_the_next_drain()
    {
        var team = _server.AddSpace("Familie");
        var root = _server.RootOf(team);
        var file = _server.AddFile(root, "a.txt");
        await StartAsync(root);
        LocalThenRemoteRenameInFetchWindow(team, file.Id);
        _server.BeforeCall = c =>
        {
            if (c == $"item {file.Id}") _server.SetMissing(team);
        };

        await DrainAsync(team); // 503 is no error, the id stays pending
        Assert.Equal("lokal.txt", _db.GetItem(file.Id)!.Name);

        _server.BeforeCall = null;
        _server.SetMissing(team, false);
        await DrainAsync(team);
        Assert.Equal("fern.txt", _db.GetItem(file.Id)!.Name);
    }

    [Fact]
    public async Task Refetch_failures_are_applied_per_id_and_the_lowest_id_is_thrown()
    {
        var a = _server.AddFile("root", "a.txt");
        var b = _server.AddFile("root", "b.txt");
        await StartAsync();
        var once = 0;
        _server.BeforeCallAsync = async c =>
        {
            if (!c.StartsWith("changes personal", StringComparison.Ordinal) || Interlocked.Exchange(ref once, 1) != 0) return;
            foreach (var f in new[] { a, b })
            {
                var local = await _server.PatchItemAsync(f.Id, "lokal-" + f.Name, null, null, Ct);
                await _sync.ApplyAsync([new SyncChange(SyncIds.Upsert, local, null)], Ct);
                _server.Rename(f.Id, "fern-" + f.Name);
            }
        };
        var (low, high) = string.CompareOrdinal(a.Id, b.Id) < 0 ? (a, b) : (b, a);
        _server.BeforeCall = c =>
        {
            if (c == $"item {low.Id}") throw new SyncApiException(HttpStatusCode.InternalServerError, null, "low", null, null);
        };

        var e = await Assert.ThrowsAsync<SyncApiException>(() => DrainAsync());

        Assert.Equal("low", e.Message);
        Assert.Equal("fern-" + high.Name, _db.GetItem(high.Id)!.Name); // applied despite the other failure
        Assert.Equal("lokal-" + low.Name, _db.GetItem(low.Id)!.Name);
    }

    private static SyncApiException ServerError() => new(HttpStatusCode.InternalServerError, null, "boom", null, null);

    [Fact]
    public async Task Cancellation_during_refetch_keeps_the_id_pending()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        LocalThenRemoteRenameInFetchWindow(SyncIds.PersonalSpace, file.Id);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _server.BeforeCall = c =>
        {
            if (c != $"item {file.Id}" || cts.IsCancellationRequested) return;
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sync.DrainAsync([SyncIds.PersonalSpace], cts.Token));
        Assert.Equal("lokal.txt", _db.GetItem(file.Id)!.Name);

        _server.BeforeCall = null;
        _server.Calls.Clear();
        await DrainAsync();
        Assert.Contains($"item {file.Id}", _server.Calls);
        Assert.Equal("fern.txt", _db.GetItem(file.Id)!.Name);
    }

    [Fact]
    public async Task Pending_id_deleted_remotely_is_cleared_by_its_404()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        LocalThenRemoteRenameInFetchWindow(SyncIds.PersonalSpace, file.Id);
        _server.BeforeCall = c =>
        {
            if (c == $"item {file.Id}") throw ServerError();
        };
        await Assert.ThrowsAsync<SyncApiException>(() => DrainAsync());

        _server.BeforeCall = null;
        _server.Delete(file.Id);
        await DrainAsync(); // the journal's delete and the refetch's 404

        Assert.Null(_db.GetItem(file.Id));
        _server.Calls.Clear();
        await DrainAsync();
        Assert.DoesNotContain($"item {file.Id}", _server.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pending_ids_of_a_removed_space_are_dropped(bool byReload)
    {
        var team = _server.AddSpace("Familie");
        var root = _server.RootOf(team);
        var file = _server.AddFile(root, "a.txt");
        await StartAsync(root);
        LocalThenRemoteRenameInFetchWindow(team, file.Id);
        _server.BeforeCall = c =>
        {
            if (c == $"item {file.Id}") throw ServerError();
        };
        await Assert.ThrowsAsync<SyncApiException>(() => DrainAsync(team));

        _server.RemoveSpace(team);
        if (byReload) await ReloadAsync();
        else await DrainAsync(team); // changes answer 404: the drain drops the space
        Assert.DoesNotContain(_db.GetSpaces(), s => s.Id == team);

        _server.Calls.Clear();
        await DrainAsync(SyncIds.PersonalSpace, team);
        Assert.DoesNotContain($"item {file.Id}", _server.Calls);
    }

    [Fact]
    public async Task Pending_ids_are_refetched_only_by_drains_of_their_reachable_space()
    {
        var team = _server.AddSpace("Familie");
        var root = _server.RootOf(team);
        var file = _server.AddFile(root, "a.txt");
        await StartAsync(root);
        LocalThenRemoteRenameInFetchWindow(team, file.Id);
        _server.BeforeCall = c =>
        {
            if (c == $"item {file.Id}") throw ServerError();
        };
        await Assert.ThrowsAsync<SyncApiException>(() => DrainAsync(team));

        _server.Calls.Clear();
        await DrainAsync(SyncIds.PersonalSpace); // another space: neither fetched nor failing
        Assert.DoesNotContain($"item {file.Id}", _server.Calls);

        _server.SetMissing(team);
        await DrainAsync(team); // 503 in this round: skipped
        Assert.DoesNotContain($"item {file.Id}", _server.Calls);

        _server.SetMissing(team, false);
        _server.BeforeCall = null;
        await DrainAsync(team);
        Assert.Contains($"item {file.Id}", _server.Calls);
        Assert.Equal("fern.txt", _db.GetItem(file.Id)!.Name);
    }

    [Fact]
    public async Task Permanent_refetch_error_drops_the_id()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        LocalThenRemoteRenameInFetchWindow(SyncIds.PersonalSpace, file.Id);
        _server.BeforeCall = c =>
        {
            if (c == $"item {file.Id}") throw new SyncApiException(HttpStatusCode.Forbidden, "forbidden", "no", null, null);
        };

        await DrainAsync(); // not an error: the id's next journal entry corrects it
        Assert.Equal("lokal.txt", _db.GetItem(file.Id)!.Name);

        _server.Calls.Clear();
        await DrainAsync();
        Assert.DoesNotContain($"item {file.Id}", _server.Calls);
    }

    [Fact]
    public async Task Failing_refetch_is_abandoned_after_max_attempts()
    {
        var file = _server.AddFile("root", "a.txt");
        await StartAsync();
        LocalThenRemoteRenameInFetchWindow(SyncIds.PersonalSpace, file.Id);
        _server.BeforeCall = c =>
        {
            if (c == $"item {file.Id}") throw ServerError();
        };
        var abandoned = new List<(string Id, Exception Error)>();
        _sync.RefetchAbandoned += (id, e) => abandoned.Add((id, e));

        for (var i = 1; i < MirrorSync.MaxRefetchAttempts; i++)
            await Assert.ThrowsAsync<SyncApiException>(() => DrainAsync());
        Assert.Empty(abandoned);

        await DrainAsync(); // the last attempt fails too: dropped and reported, the drain succeeds
        var (abandonedId, error) = Assert.Single(abandoned);
        Assert.Equal(file.Id, abandonedId);
        Assert.Equal("boom", error.Message);

        _server.Calls.Clear();
        await DrainAsync();
        Assert.DoesNotContain($"item {file.Id}", _server.Calls);
        Assert.Single(abandoned);
    }

    /// <summary>Passes everything through but drops change entries the filter rejects.</summary>
    private sealed class FilteringApi(FakeSyncServer inner, Func<SyncChange, bool> keep) : ISyncApi
    {
        public Task<SyncAccount> GetAccountAsync(CancellationToken ct = default) => inner.GetAccountAsync(ct);
        public Task<SyncItem> GetItemAsync(string id, CancellationToken ct = default) => inner.GetItemAsync(id, ct);
        public Task<ChildrenPage> ListChildrenAsync(string id, string? pageToken, CancellationToken ct = default) =>
            inner.ListChildrenAsync(id, pageToken, ct);
        public Task<string> GetCursorAsync(string spaceId, CancellationToken ct = default) => inner.GetCursorAsync(spaceId, ct);

        public async Task<ChangesPage> GetChangesAsync(string spaceId, string cursor, CancellationToken ct = default)
        {
            var page = await inner.GetChangesAsync(spaceId, cursor, ct);
            return page with { Changes = page.Changes.Where(keep).ToList() };
        }

        public Task<long> DownloadAsync(string id, Stream destination, long offset, long? length, string? ifRange,
            IProgress<long>? progress, CancellationToken ct = default) =>
            inner.DownloadAsync(id, destination, offset, length, ifRange, progress, ct);
        public Task<SyncItem> ReplaceContentAsync(string id, string ifMatch, Stream content, long length,
            DateTimeOffset? modifiedAt, IProgress<long>? progress, CancellationToken ct = default) =>
            inner.ReplaceContentAsync(id, ifMatch, content, length, modifiedAt, progress, ct);
        public Task<SyncItem> UploadNewAsync(string parentId, string name, Stream content, long length,
            DateTimeOffset? modifiedAt, string onConflict, IProgress<long>? progress, CancellationToken ct = default) =>
            inner.UploadNewAsync(parentId, name, content, length, modifiedAt, onConflict, progress, ct);
        public Task<SyncItem> CreateFolderAsync(string parentId, string name, string onConflict, CancellationToken ct = default) =>
            inner.CreateFolderAsync(parentId, name, onConflict, ct);
        public Task<SyncItem> PatchItemAsync(string id, string? name, string? parentId, string? ifMatch, CancellationToken ct = default) =>
            inner.PatchItemAsync(id, name, parentId, ifMatch, ct);
        public Task DeleteItemAsync(string id, string? ifMatch, CancellationToken ct = default) => inner.DeleteItemAsync(id, ifMatch, ct);
        public Task UnregisterCurrentDeviceAsync(CancellationToken ct = default) => inner.UnregisterCurrentDeviceAsync(ct);
    }
}
