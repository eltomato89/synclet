using System.Globalization;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

public sealed class PinManagerTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeSyncServer _server = new();
    private readonly SyncStateDb _db = SyncStateDb.InMemory();
    private readonly RecordingHost _host = new();
    private readonly MirrorSync _sync;
    private readonly PinManager _pins;

    public PinManagerTests()
    {
        _sync = new MirrorSync(_server, _db, _host);
        _pins = new PinManager(_sync, _db);
    }

    public void Dispose() => _db.Dispose();

    private async Task StartAsync()
    {
        await _sync.ReloadSpacesAsync(await _server.GetAccountAsync(Ct), new CultureInfo("de-DE"), Ct);
        await _sync.ListChildrenAsync(SyncIds.PersonalRoot, Ct);
        _host.Clear();
    }

    private Task DrainAsync() => _sync.DrainAsync([SyncIds.PersonalSpace], Ct);

    [Fact]
    public async Task Pinning_a_folder_lists_its_subtree()
    {
        var a = _server.AddFolder("root", "A");
        var b = _server.AddFolder(a.Id, "B");
        var f = _server.AddFile(b.Id, "f.txt", "x");
        _server.AddFile(a.Id, "g.txt", "y");
        await StartAsync();

        await _pins.PinAsync(a.Id, Ct);

        Assert.True(_db.GetItem(a.Id)!.Listed);
        Assert.True(_db.GetItem(b.Id)!.Listed);
        Assert.Contains(f.Id, _pins.PinnedFiles().Select(x => x.Id));
        Assert.Equal(2, _pins.PinnedFiles().Count);
        Assert.Equal([a.Id], _db.GetPins());
    }

    [Fact]
    public async Task Pinning_a_space_root_and_a_file_works()
    {
        var spaceId = _server.AddSpace("Team");
        var root = _server.RootOf(spaceId);
        var f = _server.AddFile(root, "r.txt");
        var mine = _server.AddFile("root", "m.txt");
        await _sync.ReloadSpacesAsync(await _server.GetAccountAsync(Ct), new CultureInfo("de-DE"), Ct);
        await _sync.ListChildrenAsync("root", Ct);

        await _pins.PinAsync(root, Ct);
        await _pins.PinAsync(mine.Id, Ct);

        Assert.Equal([f.Id, mine.Id], _pins.PinnedFiles().Select(x => x.Id).Order(StringComparer.Ordinal));
        Assert.Equal(spaceId, _db.GetItem(root)!.SpaceId);
    }

    [Fact]
    public async Task Child_of_pinned_folder_is_pinned()
    {
        var a = _server.AddFolder("root", "A");
        var b = _server.AddFolder(a.Id, "B");
        var f = _server.AddFile(b.Id, "f.txt");
        var other = _server.AddFile("root", "o.txt");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);

        Assert.True(_pins.IsPinned(a.Id));
        Assert.True(_pins.IsPinned(b.Id));
        Assert.True(_pins.IsPinned(f.Id));
        Assert.False(_pins.IsPinned(other.Id));
        Assert.False(_pins.IsPinned("unknown"));
    }

    [Fact]
    public async Task New_version_under_pin_needs_content()
    {
        var a = _server.AddFolder("root", "A");
        var f = _server.AddFile(a.Id, "f.txt", "1");
        var outside = _server.AddFile("root", "o.txt", "1");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);
        await _sync.ListChildrenAsync("root", Ct);
        _server.Write(f.Id, "2");
        _server.Write(outside.Id, "2");
        await DrainAsync();

        Assert.Equal([f.Id], _pins.FilesNeedingContent(_host.Changes));
    }

    [Fact]
    public async Task Rename_under_pin_needs_no_content()
    {
        var a = _server.AddFolder("root", "A");
        var b = _server.AddFolder(a.Id, "B");
        var f = _server.AddFile(a.Id, "f.txt");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);
        _server.Rename(f.Id, "g.txt");
        _server.Move(f.Id, b.Id);
        await DrainAsync();

        Assert.NotEmpty(_host.Changes);
        Assert.Empty(_pins.FilesNeedingContent(_host.Changes));
    }

    [Fact]
    public async Task Moving_a_file_into_a_pin_needs_content()
    {
        var a = _server.AddFolder("root", "A");
        var f = _server.AddFile("root", "f.txt");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);
        _server.Move(f.Id, a.Id);
        await DrainAsync();

        Assert.Equal([f.Id], _pins.FilesNeedingContent(_host.Changes));
    }

    [Fact]
    public async Task New_file_in_pinned_folder_is_listed_and_needs_content()
    {
        var a = _server.AddFolder("root", "A");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);
        var file = _server.AddFile(a.Id, "new.txt");
        var sub = _server.AddFolder(a.Id, "Sub");
        var deep = _server.AddFile(sub.Id, "deep.txt");
        await DrainAsync();

        var changes = _host.Changes;
        Assert.Contains(file.Id, _pins.FilesNeedingContent(changes));
        Assert.False(_db.GetItem(sub.Id)!.Listed);

        var found = await _pins.ExpandPinsAsync(changes, Ct);

        Assert.True(_db.GetItem(sub.Id)!.Listed);
        Assert.Equal([deep.Id], found);
        // Its future children are stored from now on.
        var later = _server.AddFile(sub.Id, "later.txt");
        _host.Clear();
        await DrainAsync();
        Assert.NotNull(_db.GetItem(later.Id));
        Assert.Equal([later.Id], _pins.FilesNeedingContent(_host.Changes));
    }

    [Fact]
    public async Task Folder_moved_into_pin_is_walked_as_a_whole()
    {
        var a = _server.AddFolder("root", "A");
        var m = _server.AddFolder("root", "M");
        var f = _server.AddFile(m.Id, "f.txt");
        await StartAsync();
        await _sync.ListChildrenAsync(m.Id, Ct);
        await _pins.PinAsync(a.Id, Ct);
        _server.Move(m.Id, a.Id);
        await DrainAsync();

        var found = await _pins.ExpandPinsAsync(_host.Changes, Ct);

        Assert.Equal([f.Id], found);
    }

    [Fact]
    public async Task Deleted_pinned_folder_drops_pin()
    {
        var a = _server.AddFolder("root", "A");
        var b = _server.AddFolder(a.Id, "B");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);
        await _pins.PinAsync(b.Id, Ct);
        _server.Delete(a.Id);
        await DrainAsync();

        Assert.Empty(_db.GetPins());
        Assert.False(_pins.IsPinned(a.Id));
        Assert.Empty(_pins.PinnedFiles());
    }

    [Fact]
    public async Task OnRemoved_drops_pins_of_the_ids()
    {
        var a = _server.AddFolder("root", "A");
        var b = _server.AddFolder("root", "B");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);
        await _pins.PinAsync(b.Id, Ct);

        _pins.OnRemoved([a.Id, "unknown"]);

        Assert.Equal([b.Id], _db.GetPins());
    }

    [Fact]
    public async Task Unpin_keeps_records()
    {
        var a = _server.AddFolder("root", "A");
        var f = _server.AddFile(a.Id, "f.txt");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);

        _pins.Unpin(a.Id);

        Assert.False(_pins.IsPinned(f.Id));
        Assert.Empty(_pins.PinnedFiles());
        Assert.NotNull(_db.GetItem(f.Id));
        Assert.True(_db.GetItem(a.Id)!.Listed);
    }

    [Fact]
    public async Task Unpinning_a_child_of_a_pinned_folder_is_a_no_op()
    {
        var a = _server.AddFolder("root", "A");
        var f = _server.AddFile(a.Id, "f.txt");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);

        _pins.Unpin(f.Id);

        Assert.True(_pins.IsPinned(f.Id));
        Assert.Equal([f.Id], _pins.PinnedFiles().Select(x => x.Id));
    }

    [Fact]
    public async Task Pins_follow_a_cross_space_move()
    {
        var spaceId = _server.AddSpace("Team");
        var teamRoot = _server.RootOf(spaceId);
        var a = _server.AddFolder("root", "A");
        var b = _server.AddFolder(a.Id, "B");
        var f = _server.AddFile(b.Id, "f.txt");
        await _sync.ReloadSpacesAsync(await _server.GetAccountAsync(Ct), new CultureInfo("de-DE"), Ct);
        await _sync.ListChildrenAsync("root", Ct);
        await _sync.ListChildrenAsync(teamRoot, Ct);
        await _pins.PinAsync(a.Id, Ct);
        await _pins.PinAsync(b.Id, Ct);
        _host.Clear();
        _server.Move(a.Id, teamRoot);
        await _sync.DrainAsync([SyncIds.PersonalSpace, spaceId], Ct);

        var found = await _pins.ExpandPinsAsync(_host.Changes, Ct);

        Assert.Equal(spaceId, _db.GetItem(b.Id)!.SpaceId);
        Assert.Equal([a.Id, b.Id], _db.GetPins(spaceId).Order(StringComparer.Ordinal));
        Assert.Empty(_db.GetPins(SyncIds.PersonalSpace));
        Assert.Empty(found); // already pinned before the move: content is present
        Assert.True(_pins.IsPinned(f.Id));
    }

    [Fact]
    public async Task Expand_does_not_walk_listed_pinned_folders_again()
    {
        var a = _server.AddFolder("root", "A");
        var b = _server.AddFolder(a.Id, "B");
        _server.AddFile(b.Id, "f.txt");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);
        _server.Rename(b.Id, "B2");
        await DrainAsync();
        _server.Calls.Clear();

        var found = await _pins.ExpandPinsAsync(_host.Changes, Ct);

        Assert.Empty(found);
        Assert.Empty(_server.Calls);
    }

    [Fact]
    public async Task Local_changes_need_no_content()
    {
        var a = _server.AddFolder("root", "A");
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);
        _host.Clear();
        var uploaded = _server.AddFile(a.Id, "eigen.txt", "lokal");

        await _sync.ApplyAsync([new SyncChange(SyncIds.Upsert, uploaded, null)], Ct);

        var change = Assert.Single(_host.Changes);
        Assert.True(change.Local);
        Assert.Empty(_pins.FilesNeedingContent(_host.Changes));
        // The same change as a remote one (the server version after an upload conflict) needs content.
        Assert.Equal([uploaded.Id], _pins.FilesNeedingContent([change with { Local = false }]));
    }

    [Fact]
    public async Task Local_move_of_a_file_into_a_pin_needs_content()
    {
        var a = _server.AddFolder("root", "A");
        var f = _server.AddFile("root", "f.txt", "x"); // not pinned: may be dehydrated locally
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);
        _host.Clear();
        var moved = await _server.PatchItemAsync(f.Id, null, a.Id, null, Ct);

        await _sync.ApplyAsync([new SyncChange(SyncIds.Upsert, moved, null)], Ct);

        var change = Assert.Single(_host.Changes);
        Assert.True(change.Local);
        Assert.Equal([f.Id], _pins.FilesNeedingContent(_host.Changes));
    }

    [Fact]
    public async Task Expand_skips_a_folder_that_left_the_mirror_meanwhile()
    {
        var a = _server.AddFolder("root", "A");
        var elsewhere = _server.AddFolder("root", "Woanders"); // stored, never listed
        await StartAsync();
        await _pins.PinAsync(a.Id, Ct);
        var c1 = _server.AddFolder(a.Id, "C1");
        var c2 = _server.AddFolder(c1.Id, "C2");
        var c3 = _server.AddFolder(c1.Id, "C3");
        var f = _server.AddFile(c2.Id, "f.txt");
        _host.Clear();
        await DrainAsync();
        _server.BeforeCall = call =>
        {
            if (call != $"children {c2.Id}") return;
            // Meanwhile C3 moved below a folder that is not listed (as a concurrent drain would apply it).
            _server.Move(c3.Id, elsewhere.Id);
            _db.DeleteSubtree(c3.Id);
        };

        var found = await _pins.ExpandPinsAsync(_host.Changes, Ct);

        Assert.Equal([f.Id], found);
        Assert.Null(_db.GetItem(c3.Id));
    }

    [Fact]
    public async Task CompletePins_finishes_an_interrupted_pin_and_returns_pinned_files()
    {
        var a = _server.AddFolder("root", "A");
        var b = _server.AddFolder(a.Id, "B");
        var f = _server.AddFile(b.Id, "f.txt");
        var g = _server.AddFile(a.Id, "g.txt");
        await StartAsync();
        await _sync.ListChildrenAsync(a.Id, Ct);
        _db.Pin(a.Id, SyncIds.PersonalSpace); // pin stored, subtree walk never finished
        Assert.False(_db.GetItem(b.Id)!.Listed);

        var files = await _pins.CompletePinsAsync(Ct);

        Assert.True(_db.GetItem(b.Id)!.Listed);
        Assert.Equal([f.Id, g.Id], files.Order(StringComparer.Ordinal));
    }
}
