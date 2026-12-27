using Microsoft.Extensions.Time.Testing;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Placeholders.Tests;

public sealed class PlaceholderEngineTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Root = "root";
    private const string Top = "Meine Dateien";

    private readonly FakeTimeProvider _time = new(T0);
    private readonly InMemoryFileSystem _fs = new();
    private readonly FakePlaceholders _ph;
    private readonly LocalState _state = LocalState.InMemory();
    private readonly FakeAccountView _view = new();
    private readonly PlaceholderEngine _engine;
    private readonly List<string> _contentNeeded = [];
    private readonly List<(string ItemId, Exception Error)> _applyFailures = [];
    /// <summary>Set by tests that expect <see cref="PlaceholderEngine.ApplyFailed"/>; otherwise it fails the test.</summary>
    private bool _expectApplyFailures;

    public PlaceholderEngineTests()
    {
        _ph = new FakePlaceholders(_fs);
        _engine = new PlaceholderEngine(_fs, _ph, _state, _view, _time);
        _engine.ContentNeeded += _contentNeeded.Add;
        _engine.ApplyFailed += (id, ex) =>
        {
            if (!_expectApplyFailures) throw new Xunit.Sdk.XunitException($"apply failed for {id}: {ex}");
            _applyFailures.Add((id, ex));
        };
        _view.Spaces.Add(Space(SyncIds.PersonalSpace, Root, Top));
        _fs.Hydrator = id => System.Text.Encoding.UTF8.GetBytes($"{id} v{_view.Items[id].Version}");
    }

    public void Dispose()
    {
        _engine.Dispose();
        _state.Dispose();
    }

    // ----- remote → local -----

    [Fact]
    public void New_remote_file_becomes_dehydrated_placeholder()
    {
        Start();
        var file = Add(File("f1", Root, "plan.txt", size: 42));

        _engine.OnRemoteChanged([new ItemChange(null, file)]);

        var node = _fs.Find($"{Top}/plan.txt")!;
        Assert.Equal("f1", node.PlaceholderId);
        Assert.False(node.Hydrated);
        Assert.True(node.InSync);
        Assert.Equal(42, node.Size);
        Assert.Equal(T0.UtcTicks, node.Mtime);
        var entry = _state.GetByItem("f1")!;
        Assert.Equal($"{Top}/plan.txt", entry.Path);
        Assert.Equal(1, entry.SyncedVersion);
        Assert.Equal("f1 v1", _fs.ReadText($"{Top}/plan.txt"));
    }

    [Fact]
    public void Changes_in_unpopulated_folder_are_ignored()
    {
        Add(Folder("d1", Root, "Docs"));
        Start();
        _ph.Calls.Clear();
        var file = Add(File("f1", "d1", "a.txt"));
        var sub = Add(Folder("d2", "d1", "Sub"));

        _engine.OnRemoteChanged([new ItemChange(null, file), new ItemChange(null, sub)]);

        Assert.Empty(_ph.Calls);
        Assert.Null(_state.GetByItem("f1"));
        Assert.False(_state.GetByItem("d1")!.Populated);
    }

    [Fact]
    public void Remote_rename_moves_placeholder_and_keeps_content()
    {
        Add(Folder("a", Root, "A"));
        Add(Folder("b", Root, "B"));
        var file = Add(File("f1", "a", "plan.txt"));
        Start();
        Open("a");
        Open("b");
        _fs.ReadText($"{Top}/A/plan.txt"); // hydrated
        _ph.Calls.Clear();

        var moved = Add(file with { ParentId = "b", Name = "Plan final.txt" });
        _engine.OnRemoteChanged([new ItemChange(file, moved)]);

        Assert.Null(_fs.Find($"{Top}/A/plan.txt"));
        var node = _fs.Find($"{Top}/B/Plan final.txt")!;
        Assert.True(node.Hydrated);
        Assert.Equal("f1", node.PlaceholderId);
        Assert.Equal([$"Move {Top}/A/plan.txt -> {Top}/B/Plan final.txt"], _ph.Calls);
        Assert.Equal($"{Top}/B/Plan final.txt", _state.GetByItem("f1")!.Path);
    }

    [Fact]
    public void Remote_folder_rename_rebases_children()
    {
        var a = Add(Folder("a", Root, "Alt"));
        Add(Folder("s", "a", "Sub"));
        Add(File("f1", "s", "x.txt"));
        Start();
        Open("a");
        Open("s");

        _engine.OnRemoteChanged([new ItemChange(a, Add(a with { Name = "Neu" }))]);

        Assert.Equal($"{Top}/Neu/Sub/x.txt", _state.GetByItem("f1")!.Path);
        Assert.True(_state.GetByItem("s")!.Populated);
        Assert.NotNull(_fs.Find($"{Top}/Neu/Sub/x.txt"));
    }

    [Fact]
    public void Case_only_rename_is_applied()
    {
        var file = Add(File("f1", Root, "a.txt"));
        Start();

        _engine.OnRemoteChanged([new ItemChange(file, Add(file with { Name = "A.txt" }))]);

        Assert.Equal($"{Top}/A.txt", _fs.Find($"{Top}/A.txt")!.Path);
        Assert.Equal($"{Top}/A.txt", _state.GetByItem("f1")!.Path);
    }

    [Fact]
    public void New_version_dehydrates_clean_file()
    {
        var file = Add(File("f1", Root, "preise.txt", size: 3));
        Start();
        Assert.Equal("f1 v1", _fs.ReadText($"{Top}/preise.txt"));

        var v2 = Add(file with { Version = 2, Size = 10, ModifiedAt = T0.AddHours(1) });
        _engine.OnRemoteChanged([new ItemChange(file, v2)]);

        var node = _fs.Find($"{Top}/preise.txt")!;
        Assert.False(node.Hydrated);
        Assert.Equal(10, node.Size);
        Assert.Equal(2, _state.GetByItem("f1")!.SyncedVersion);
        Assert.Empty(_contentNeeded);
        Assert.Equal("f1 v2", _fs.ReadText($"{Top}/preise.txt"));
    }

    [Fact]
    public void New_version_leaves_locally_modified_file_alone()
    {
        var file = Add(File("f1", Root, "notiz.txt"));
        Start();
        _fs.UserWrite($"{Top}/notiz.txt", "meine Änderung");
        _ph.Calls.Clear();

        _engine.OnRemoteChanged([new ItemChange(file, Add(file with { Version = 2 }))]);

        Assert.Empty(_ph.Calls);
        Assert.Equal("meine Änderung", _fs.ReadText($"{Top}/notiz.txt"));
        Assert.Equal(1, _state.GetByItem("f1")!.SyncedVersion); // the upload sees the conflict
    }

    [Fact]
    public void New_version_of_pinned_file_rehydrates()
    {
        var file = Add(File("f1", Root, "pinned.txt"));
        Start();
        _view.Pins.Add(Root);
        _fs.ReadText($"{Top}/pinned.txt");
        _engine.ContentNeeded += path => _fs.ReadText(path); // the platform hydrates

        _engine.OnRemoteChanged([new ItemChange(file, Add(file with { Version = 2 }))]);

        Assert.Equal([$"{Top}/pinned.txt"], _contentNeeded);
        var node = _fs.Find($"{Top}/pinned.txt")!;
        Assert.True(node.Hydrated);
        Assert.Equal("f1 v2", System.Text.Encoding.UTF8.GetString(node.Content!));
    }

    [Fact]
    public void Remote_delete_removes_clean_file_and_folder()
    {
        var folder = Add(Folder("d1", Root, "Docs"));
        Add(File("f1", "d1", "a.txt"));
        Add(Folder("d2", "d1", "Unopened"));
        Start();
        Open("d1");

        _engine.OnRemoteChanged([new ItemChange(folder, null)]);

        Assert.Null(_fs.Find($"{Top}/Docs"));
        Assert.Null(_state.GetByItem("d1"));
        Assert.Null(_state.GetByItem("f1"));
        Assert.Null(_state.GetByItem("d2"));
        Assert.Empty(_engine.UnsyncedLocalPaths());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the folder was never opened
    public void Remote_delete_leaves_a_link_and_what_is_behind_it(bool opened)
    {
        var folder = Add(Folder("d1", Root, "Docs"));
        Add(File("f1", "d1", "a.txt"));
        Start();
        if (opened) Open("d1");
        _fs.UserLink($"{Top}/Docs/link", "desktop.ini", "secret.txt");

        _engine.OnRemoteChanged([new ItemChange(folder, null)]);

        Assert.NotNull(_fs.Find($"{Top}/Docs/link/desktop.ini")); // an ignored name, deleted inside the sync root
        Assert.NotNull(_fs.Find($"{Top}/Docs/link/secret.txt"));
        Assert.Null(_fs.Find($"{Top}/Docs/a.txt"));
        Assert.Null(_state.GetByItem("d1"));
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Remote_item_with_the_name_of_a_link_gets_another_name()
    {
        Start();
        _fs.UserLink($"{Top}/Docs", "secret.txt");
        var folder = Add(Folder("d1", Root, "Docs"));

        _engine.OnRemoteChanged([new ItemChange(null, folder)]);

        Assert.Equal($"{Top}/Docs (d1)", _state.GetByItem("d1")!.Path);
    }

    [Fact]
    public void Remote_delete_of_dirty_file_keeps_and_reuploads()
    {
        var file = Add(File("f1", Root, "bericht.txt"));
        var folder = Add(Folder("d1", Root, "Docs"));
        Add(File("f2", "d1", "clean.txt"));
        Add(File("f3", "d1", "dirty.txt"));
        Start();
        Open("d1");
        _fs.UserWrite($"{Top}/bericht.txt", "meine Änderung");
        _fs.UserWrite($"{Top}/Docs/dirty.txt", "auch geändert");
        _fs.UserWrite($"{Top}/Docs/neu.txt", "nie hochgeladen");

        _engine.OnRemoteChanged([new ItemChange(file, null), new ItemChange(folder, null)]);

        var kept = _fs.Find($"{Top}/bericht.txt")!;
        Assert.Null(kept.PlaceholderId);
        Assert.Equal("meine Änderung", _fs.ReadText($"{Top}/bericht.txt"));
        Assert.Null(_fs.Find($"{Top}/Docs/clean.txt"));
        Assert.Null(_fs.Find($"{Top}/Docs")!.PlaceholderId);
        Assert.Equal("auch geändert", _fs.ReadText($"{Top}/Docs/dirty.txt"));
        Assert.Equal(
            [$"{Top}/Docs", $"{Top}/Docs/dirty.txt", $"{Top}/Docs/neu.txt", $"{Top}/bericht.txt"],
            _engine.UnsyncedLocalPaths());
        Assert.Null(_state.GetByItem("f1"));
    }

    [Fact]
    public void Move_into_unpopulated_folder_removes_placeholder()
    {
        Add(Folder("d1", Root, "Closed"));
        var file = Add(File("f1", Root, "a.txt"));
        Start();

        _engine.OnRemoteChanged([new ItemChange(file, Add(file with { ParentId = "d1" }))]);

        Assert.Null(_fs.Find($"{Top}/a.txt"));
        Assert.Null(_state.GetByItem("f1"));
    }

    [Fact]
    public void Rename_onto_name_freed_later_in_batch_takes_the_name()
    {
        var old = Add(File("f1", Root, "a.txt"));
        var other = Add(File("f2", Root, "b.txt"));
        Start();

        _engine.OnRemoteChanged([new ItemChange(other, Add(other with { Name = "a.txt" })), new ItemChange(old, null)]);

        Assert.Equal("f2", _fs.Find($"{Top}/a.txt")!.PlaceholderId);
        Assert.Equal($"{Top}/a.txt", _state.GetByItem("f2")!.Path);
        Assert.Null(_state.GetByItem("f1"));
    }

    // ----- names -----

    [Fact]
    public void Server_names_invalid_on_windows_are_mapped()
    {
        Add(File("id-colon", Root, "a:b.txt"));
        Add(File("id-con", Root, "CON.txt"));
        Add(File("id-lower", Root, "a.txt"));
        Add(File("item-0123abcdef", Root, "A.txt"));
        Start();

        Assert.Equal($"{Top}/a：b.txt", _state.GetByItem("id-colon")!.Path);
        Assert.Equal($"{Top}/CON_.txt", _state.GetByItem("id-con")!.Path);
        Assert.Equal($"{Top}/a.txt", _state.GetByItem("id-lower")!.Path);
        Assert.Equal($"{Top}/A (abcdef).txt", _state.GetByItem("item-0123abcdef")!.Path);
        Assert.Equal("A.txt", _state.GetByItem("item-0123abcdef")!.ServerName);
        Assert.NotNull(_fs.Find($"{Top}/A (abcdef).txt"));

        // The same rules apply to remote changes.
        var later = Add(File("late-999999", Root, "a.TXT"));
        _engine.OnRemoteChanged([new ItemChange(null, later)]);
        Assert.Equal($"{Top}/a (999999).TXT", _state.GetByItem("late-999999")!.Path);
    }

    // ----- spaces -----

    [Fact]
    public void Space_added_renamed_removed_updates_top_level()
    {
        Start();
        Assert.True(_fs.Find(Top)!.IsFolder);
        Assert.Equal(Root, _fs.Find(Top)!.PlaceholderId);

        var team = Space("r_team", "r_team_root", "Team");
        _engine.OnSpacesChanged([_view.Spaces[0], team]);
        Assert.Equal("r_team_root", _fs.Find("Team")!.PlaceholderId);
        Assert.False(_state.GetByItem("r_team_root")!.Populated);

        var renamed = new SpaceView(team.Space with { Name = "Team neu" }, "Team neu");
        _engine.OnSpacesChanged([_view.Spaces[0], renamed]);
        Assert.Null(_fs.Find("Team"));
        Assert.Equal("r_team_root", _fs.Find("Team neu")!.PlaceholderId);

        _engine.OnSpacesChanged([_view.Spaces[0]]);
        Assert.Null(_fs.Find("Team neu"));
        Assert.Null(_state.GetByItem("r_team_root"));
        Assert.NotNull(_fs.Find(Top));
    }

    [Fact]
    public void Read_only_space_placeholders_are_read_only()
    {
        var space = Space("r_team", "tr", "Team", canWrite: false);
        _view.Spaces.Add(space);
        Add(File("f1", "tr", "a.txt", space: "r_team"));
        Start();

        Assert.True(_fs.Find("Team")!.ReadOnly);
        var infos = _engine.Populate("tr", TestContext.Current.CancellationToken);
        Assert.Empty(infos); // already populated by Start
        Open("tr");
        Assert.True(_fs.Find("Team/a.txt")!.ReadOnly);
        _engine.OnRemoteChanged([new ItemChange(null, Add(File("f2", "tr", "b.txt", space: "r_team")))]);
        Assert.True(_fs.Find("Team/b.txt")!.ReadOnly);
        Assert.False(_fs.Find($"{Top}/")!.ReadOnly);

        // Write access granted: the whole tree becomes writable.
        _view.Spaces[1] = new SpaceView(space.Space with { CanWrite = true }, "Team");
        _engine.OnSpacesChanged(_view.Spaces);
        Assert.False(_fs.Find("Team")!.ReadOnly);
        Assert.False(_fs.Find("Team/a.txt")!.ReadOnly);
        Assert.False(_fs.Find("Team/b.txt")!.ReadOnly);
    }

    [Fact]
    public void Read_only_state_is_remembered_and_the_tree_touched_only_when_it_changes()
    {
        var space = Space("r_team", "tr", "Team", canWrite: false);
        _view.Spaces.Add(space);
        Add(File("f1", "tr", "a.txt", space: "r_team"));
        Start();
        Assert.True(_fs.Find("Team/a.txt")!.ReadOnly);
        Assert.Equal(true, _state.SpaceReadOnly("r_team"));
        _ph.Calls.Clear();

        _engine.OnSpacesChanged(_view.Spaces);
        using (var restarted = new PlaceholderEngine(_fs, _ph, _state, _view, _time)) restarted.RefreshSpaces();
        Assert.Empty(_ph.Calls);

        // Write access granted while the app was not running.
        _view.Spaces[1] = new SpaceView(space.Space with { CanWrite = true }, "Team");
        using (var restarted = new PlaceholderEngine(_fs, _ph, _state, _view, _time)) restarted.RefreshSpaces();
        Assert.Equal(["SetReadOnly Team False", "SetReadOnly Team/a.txt False"], _ph.Calls);
        Assert.Equal(false, _state.SpaceReadOnly("r_team"));
        Assert.False(_fs.Find("Team/a.txt")!.ReadOnly);

        _view.Spaces.RemoveAt(1);
        _engine.OnSpacesChanged(_view.Spaces);
        Assert.Null(_state.SpaceReadOnly("r_team"));
    }

    [Fact]
    public void Populate_returns_mapped_children_and_marks_populated()
    {
        Add(Folder("d1", Root, "Docs"));
        Add(File("f1", "d1", "x|y.txt", size: 7));
        Add(Folder("d2", "d1", "Sub"));
        Start();

        var infos = _engine.Populate("d1", TestContext.Current.CancellationToken);

        Assert.Equal(["d2", "f1"], infos.Select(i => i.Id).Order(StringComparer.Ordinal));
        var file = infos.Single(i => i.Id == "f1");
        Assert.Equal(new PlaceholderInfo("f1", "x｜y.txt", false, 7, T0, T0, false), file);
        Assert.Equal(new PlaceholderInfo("d2", "Sub", true, 0, T0, T0, false), infos.Single(i => i.Id == "d2"));
        Assert.True(_state.GetByItem("d1")!.Populated);
        Assert.False(_state.GetByItem("d2")!.Populated);
        var entry = _state.GetByItem("f1")!;
        Assert.Equal(new StateEntry($"{Top}/Docs/x｜y.txt", "f1", "x｜y.txt", "x|y.txt", false, T0.UtcTicks, 7, 1, false), entry);
        Assert.Contains("d1", _view.Listed);
        Assert.Throws<InvalidOperationException>(() => _engine.Populate("unknown", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Local_state_survives_reopen()
    {
        var path = Path.Combine(Path.GetTempPath(), $"synclet-local-{Guid.NewGuid():N}.db");
        try
        {
            using (var state = LocalState.Open(path))
                state.Upsert(new StateEntry("A/😀.txt", "f1", "😀.txt", "😀.txt", false, 5, 6, 3, false));
            using (var state = LocalState.Open(path))
            {
                Assert.Equal(5, state.GetByItem("f1")!.LocalMtime);
                state.Rebase("A", "B");
                Assert.Equal("B/😀.txt", state.GetByItem("f1")!.Path);
                Assert.Single(state.Children("B"));
            }
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*")) System.IO.File.Delete(f);
        }
    }

    [Fact]
    public async Task Host_callback_is_applied_while_a_slow_first_listing_runs()
    {
        Add(Folder("d1", Root, "Docs"));
        Start();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _view.ListGate = gate.Task;

        var ct = TestContext.Current.CancellationToken;
        var populate = _engine.PopulateAsync("d1", ct);
        Assert.False(populate.IsCompleted);
        var inFolder = Add(File("f1", "d1", "a.txt")); // committed while the listing runs
        var elsewhere = Add(File("f2", Root, "b.txt"));
        var callback = Task.Run(() => _engine.OnRemoteChanged([new ItemChange(null, inFolder), new ItemChange(null, elsewhere)]), ct);

        await callback.WaitAsync(TimeSpan.FromSeconds(30), ct); // throws TimeoutException when blocked by the listing
        Assert.NotNull(_fs.Find($"{Top}/b.txt"));
        Assert.Null(_state.GetByItem("f1")); // folder not populated yet
        gate.SetResult();
        var infos = await populate;
        Assert.Equal(["f1"], infos.Select(i => i.Id));
        Assert.Equal($"{Top}/Docs/a.txt", _state.GetByItem("f1")!.Path);
    }

    [Fact]
    public void Remote_delete_keeps_a_file_written_between_check_and_delete()
    {
        var file = Add(File("f1", Root, "bericht.txt"));
        Start();
        _fs.ReadText($"{Top}/bericht.txt"); // hydrated, clean
        // A save lands after the engine found the file clean, before the delete: the delete must refuse.
        _ph.DuringDelete = path => _fs.UserWrite(path, "gerade gespeichert");

        _engine.OnRemoteChanged([new ItemChange(file, null)]);

        var kept = _fs.Find($"{Top}/bericht.txt")!;
        Assert.Null(kept.PlaceholderId);
        Assert.Equal("gerade gespeichert", _fs.ReadText($"{Top}/bericht.txt"));
        Assert.Contains($"Delete {Top}/bericht.txt refused", _ph.Calls);
        // Not deleted: a delete by the user right after it is not taken for an echo.
        Assert.False(_engine.Echoes.TryConsume(LocalChangeKind.Deleted, $"{Top}/bericht.txt"));
        Assert.Null(_state.GetByItem("f1"));
        Assert.Equal([$"{Top}/bericht.txt"], _engine.UnsyncedLocalPaths()); // uploaded again as a new file
    }

    [Fact]
    public void Failed_remote_delete_is_applied_by_the_retry_once_the_file_is_closed()
    {
        var file = Add(File("f1", Root, "offen.txt"));
        Start();
        var open = true;
        _ph.FailDelete = _ => open ? new IOException("open in another program", unchecked((int)0x80070020)) : null;

        _view.Items.Remove("f1");
        _engine.OnRemoteChanged([new ItemChange(file, null)]);

        Assert.NotNull(_fs.Find($"{Top}/offen.txt"));
        Assert.NotNull(_state.GetByItem("f1"));
        _engine.RemoveGone("f1"); // still open: the pending retry covers it
        _time.Advance(TimeSpan.FromSeconds(2)); // still open
        Assert.NotNull(_fs.Find($"{Top}/offen.txt"));

        open = false;
        _time.Advance(TimeSpan.FromSeconds(4));

        Assert.Null(_fs.Find($"{Top}/offen.txt"));
        Assert.Null(_state.GetByItem("f1"));
        Assert.Empty(_engine.UnsyncedLocalPaths());
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Failed_apply_is_retried_with_backoff_and_reported_when_it_keeps_failing()
    {
        var file = Add(File("f1", Root, "offen.txt"));
        Start();
        _expectApplyFailures = true;
        var attempts = 0;
        _ph.FailDelete = _ =>
        {
            attempts++;
            return new IOException("open in another program", unchecked((int)0x80070020));
        };
        var deferred = new List<TimeSpan>();
        _engine.ApplyDeferred += (id, _, delay) => deferred.Add(delay);

        _view.Items.Remove("f1");
        _engine.OnRemoteChanged([new ItemChange(file, null)]);

        Assert.Equal(1, attempts);
        Assert.Empty(_applyFailures);
        Assert.Equal(["f1"], _state.Retries());
        var expected = 1;
        foreach (var seconds in new[] { 2, 4, 8, 30 })
        {
            _time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
            Assert.Equal(expected, attempts);
            _time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(++expected, attempts);
            Assert.Empty(_applyFailures);
        }
        _time.Advance(TimeSpan.FromSeconds(60));

        Assert.Equal(6, attempts);
        Assert.Equal("f1", Assert.Single(_applyFailures).ItemId);
        Assert.Equal(new[] { 2, 4, 8, 30, 60 }.Select(s => TimeSpan.FromSeconds(s)), deferred);
        Assert.Equal(["f1"], _state.Retries()); // told, but not forgotten
        for (var i = 0; i < 10; i++) _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(16, attempts);
        Assert.Single(_applyFailures); // told once
        Assert.NotNull(_fs.Find($"{Top}/offen.txt")); // nothing local is lost
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void New_version_of_a_file_open_for_long_is_applied_once_it_closes(bool restart)
    {
        var file = Add(File("f1", Root, "offen.docx"));
        Start();
        _expectApplyFailures = true;
        _fs.ReadText($"{Top}/offen.docx");
        var open = true;
        _ph.FailCall = call => open && call.StartsWith("Update", StringComparison.Ordinal) ? new IOException("open in Word") : null;

        _engine.OnRemoteChanged([new ItemChange(file, Add(file with { Version = 2 }))]);
        for (var i = 0; i < 60; i++) _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(_applyFailures);
        Assert.Equal(1, _state.GetByItem("f1")!.SyncedVersion);

        open = false;
        if (restart)
        {
            _engine.Dispose();
            using var restarted = new PlaceholderEngine(_fs, _ph, _state, _view, _time);
            restarted.RefreshSpaces();
            _time.Advance(TimeSpan.FromSeconds(2));
        }
        else _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(2, _state.GetByItem("f1")!.SyncedVersion);
        Assert.Equal("f1 v2", _fs.ReadText($"{Top}/offen.docx"));
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Pending_retry_is_resumed_after_a_restart()
    {
        var file = Add(File("f1", Root, "offen.txt"));
        Start();
        var open = true;
        _ph.FailDelete = _ => open ? new IOException("open in another program", unchecked((int)0x80070020)) : null;
        _view.Items.Remove("f1");
        _engine.OnRemoteChanged([new ItemChange(file, null)]);

        _engine.Dispose(); // the app stops
        open = false;
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(_fs.Find($"{Top}/offen.txt")); // stopped: not retried
        Assert.Equal(["f1"], _state.Retries());

        using var restarted = new PlaceholderEngine(_fs, _ph, _state, _view, _time);
        restarted.RefreshSpaces();
        Assert.NotNull(_fs.Find($"{Top}/offen.txt")); // not right away, after the first delay
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Null(_fs.Find($"{Top}/offen.txt"));
        Assert.Null(_state.GetByItem("f1"));
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Failed_space_folder_is_retried()
    {
        var engine = new PlaceholderEngine(_fs, new ThrowingOnce(_ph, "Create Team"), _state, _view, _time);
        using (engine)
        {
            _view.Spaces.Add(Space("r_team", "tr", "Team"));
            engine.RefreshSpaces();
            Assert.Null(_fs.Find("Team"));
            Assert.NotNull(_fs.Find(Top));

            _time.Advance(TimeSpan.FromSeconds(2));

            Assert.Equal("tr", _fs.Find("Team")!.PlaceholderId);
            Assert.Empty(_state.Retries());
        }
    }

    [Fact]
    public void Edit_that_keeps_time_and_size_survives_remote_changes()
    {
        var file = Add(File("f1", Root, "a.txt"));
        Start();
        var path = $"{Top}/a.txt";
        Assert.Equal("f1 v1", _fs.ReadText(path));
        _fs.Find(path)!.Size = 5;
        _fs.UserWriteKeepingStamps(path, "local");

        var newer = file with { Version = 2, Size = 9, ContentEtag = "v2" };
        _view.Items["f1"] = newer;
        _engine.OnRemoteChanged([new ItemChange(file, newer)]);
        Assert.Equal("local", _fs.ReadText(path));
        Assert.Equal(1, _state.GetByItem("f1")!.SyncedVersion);

        _view.Items.Remove("f1");
        _engine.OnRemoteChanged([new ItemChange(newer, null)]);
        Assert.Equal("local", _fs.ReadText(path));
        Assert.Equal([path], _engine.UnsyncedLocalPaths());
    }

    [Fact]
    public void Remove_gone_leaves_items_the_server_still_has()
    {
        Add(File("f1", Root, "da.txt"));
        Start();

        _engine.RemoveGone("f1");
        _engine.RemoveGone("unknown");

        Assert.NotNull(_fs.Find($"{Top}/da.txt"));
        Assert.NotNull(_state.GetByItem("f1"));
    }

    [Fact]
    public void Remote_delete_matches_disk_names_that_differ_in_case()
    {
        var folder = Add(Folder("d1", Root, "Docs"));
        Add(File("f1", "d1", "a.txt"));
        Start();
        Open("d1");
        _fs.UserRename($"{Top}/Docs/a.txt", $"{Top}/Docs/A.TXT");
        _fs.UserRename($"{Top}/Docs", $"{Top}/DOCS");

        _engine.OnRemoteChanged([new ItemChange(folder, null)]);

        Assert.Null(_fs.Find($"{Top}/Docs"));
        Assert.Empty(_engine.UnsyncedLocalPaths());
        Assert.Null(_state.GetByItem("f1"));
    }

    [Fact]
    public void Remote_delete_keeps_untracked_nfd_sibling_of_tracked_nfc_file()
    {
        const string nfc = "\u00e9.txt", nfd = "e\u0301.txt";
        var folder = Add(Folder("d1", Root, "Docs"));
        Add(File("f1", "d1", nfc));
        Start();
        Open("d1");
        _fs.UserWrite($"{Top}/Docs/{nfd}", "nie hochgeladen");

        _engine.OnRemoteChanged([new ItemChange(folder, null)]);

        Assert.Null(_fs.Find($"{Top}/Docs/{nfc}"));
        Assert.Equal("nie hochgeladen", _fs.ReadText($"{Top}/Docs/{nfd}"));
        Assert.Null(_fs.Find($"{Top}/Docs")!.PlaceholderId);
        Assert.Equal([$"{Top}/Docs", $"{Top}/Docs/{nfd}"], _engine.UnsyncedLocalPaths());
    }

    [Fact]
    public void Untracked_nfd_sibling_forces_a_suffix_for_a_new_nfc_name()
    {
        Start();
        _fs.UserWrite($"{Top}/e\u0301.txt", "lokal");

        _engine.OnRemoteChanged([new ItemChange(null, Add(File("id-abcdef", Root, "\u00e9.txt")))]);

        Assert.Equal($"{Top}/\u00e9 (abcdef).txt", _state.GetByItem("id-abcdef")!.Path);
    }

    [Fact]
    public void Case_only_rename_ignores_disk_case_of_the_item_itself()
    {
        var file = Add(File("f1", Root, "a.txt"));
        Start();
        _fs.UserRename($"{Top}/a.txt", $"{Top}/A.TXT");

        _engine.OnRemoteChanged([new ItemChange(file, Add(file with { Name = "A.txt" }))]);

        Assert.Equal($"{Top}/A.txt", _state.GetByItem("f1")!.Path);
        Assert.Equal($"{Top}/A.txt", _fs.Find($"{Top}/A.txt")!.Path);
    }

    [Fact]
    public void Move_into_read_only_space_moves_and_sets_read_only()
    {
        _view.Spaces.Add(Space("r_team", "tr", "Team", canWrite: false));
        var file = Add(File("f1", Root, "a.txt"));
        Start();
        _ph.Calls.Clear();

        _engine.OnRemoteChanged([new ItemChange(file, Add(file with { ParentId = "tr", SpaceId = "r_team" }))]);

        Assert.Equal([$"Move {Top}/a.txt -> Team/a.txt", "SetReadOnly Team/a.txt True"], _ph.Calls);
        Assert.True(_fs.Find("Team/a.txt")!.ReadOnly);
    }

    [Fact]
    public void Populate_announces_pinned_new_files()
    {
        Add(Folder("d1", Root, "Docs"));
        Add(File("f1", "d1", "a.txt"));
        Add(Folder("d2", "d1", "Sub"));
        Start();
        _view.Pins.Add("d1");

        Open("d1");

        Assert.Equal([$"{Top}/Docs/a.txt"], _contentNeeded);
    }

    [Fact]
    public void Suffixed_long_name_does_not_split_a_surrogate_pair()
    {
        var name = new string('x', 241) + "😀y.txt";
        Add(File("first", Root, name));
        Add(File("zz-abcdef", Root, name.ToUpperInvariant()));
        Start();

        Assert.Equal($"{Top}/{new string('X', 241)} (abcdef).TXT", _state.GetByItem("zz-abcdef")!.Path);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("..\\..\\evil.txt")]
    [InlineData("..")]
    [InlineData("C:\\Windows\\evil.txt")]
    [InlineData("/etc/evil.txt")]
    public void Hostile_server_names_stay_inside_their_folder(string name)
    {
        Start();
        var file = Add(File("f1", Root, "ok.txt"));

        _engine.OnRemoteChanged([new ItemChange(null, file)]);
        _engine.OnRemoteChanged([new ItemChange(file, Add(file with { Name = name }))]); // renamed to it
        _engine.OnRemoteChanged([new ItemChange(null, Add(File("f2-abcdef", Root, name)))]); // and created with it

        foreach (var id in new[] { "f1", "f2-abcdef" })
        {
            var entry = _state.GetByItem(id)!;
            Assert.Equal($"{Top}/{entry.LocalName}", entry.Path);
            Assert.DoesNotContain(entry.LocalName, c => c is '/' or '\\' or ':');
            Assert.False(entry.LocalName is "." or "..");
            Assert.Equal(id, _fs.Find(entry.Path)!.PlaceholderId);
        }
    }

    [Fact]
    public void Suffixed_name_with_a_long_extension_stays_within_the_limit()
    {
        var name = "a." + new string('x', 250);
        Add(File("first", Root, name));
        Add(File("zz-abcdef", Root, name.ToUpperInvariant()));
        Start();

        var local = _state.GetByItem("zz-abcdef")!.LocalName;
        Assert.InRange(local.Length, 1, 255);
        Assert.StartsWith(" (abcdef).XXX", local);
    }

    [Fact]
    public void Failing_change_is_reported_and_the_batch_continues()
    {
        var failures = new List<string>();
        using var engine = new PlaceholderEngine(_fs, new ThrowingOnce(_ph, "Create Meine Dateien/bad.txt"), _state, _view, _time);
        engine.ApplyFailed += (id, _) => failures.Add(id);
        engine.RefreshSpaces();
        foreach (var info in engine.Populate(Root, TestContext.Current.CancellationToken)) _ph.Create(Top, info);

        engine.OnRemoteChanged([
            new ItemChange(null, Add(File("bad", Root, "bad.txt"))),
            new ItemChange(null, Add(File("good", Root, "good.txt")))]);

        Assert.Empty(failures); // tried again first
        Assert.Null(_state.GetByItem("bad"));
        Assert.NotNull(_fs.Find($"{Top}/good.txt"));
        Assert.Equal(["bad"], _state.Retries());

        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Empty(failures);
        Assert.Equal("bad", _fs.Find($"{Top}/bad.txt")!.PlaceholderId);
        Assert.NotNull(_state.GetByItem("bad"));
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Abandoned_listing_is_returned_again()
    {
        Add(Folder("d1", Root, "Docs"));
        Add(File("f1", "d1", "a.txt"));
        Add(File("f2", "d1", "b.txt"));
        Start();
        var infos = _engine.Populate("d1", TestContext.Current.CancellationToken);
        // Windows created only a.txt.
        _ph.Create($"{Top}/Docs", infos.Single(i => i.Id == "f1"));

        _engine.AbandonCreated("d1", ["f1", "f2"]);

        Assert.False(_state.GetByItem("d1")!.Populated);
        Assert.False(_state.IsUnconfirmed("f2"));
        Assert.Null(_state.GetByItem("f2"));
        Assert.NotNull(_state.GetByItem("f1")); // on disk: kept
        Assert.False(_state.IsUnconfirmed("f1"));
        var again = _engine.Populate("d1", TestContext.Current.CancellationToken);
        Assert.Equal(["f2"], again.Select(i => i.Id));
        Assert.True(_state.GetByItem("d1")!.Populated);
    }

    // ----- name swaps -----

    [Fact]
    public void Names_swapped_in_one_batch_get_no_suffix()
    {
        var a = Add(File("id-aaaaaa", Root, "a.txt"));
        var b = Add(File("id-bbbbbb", Root, "b.txt"));
        Start();
        _fs.ReadText($"{Top}/a.txt"); // hydrated

        _engine.OnRemoteChanged([
            new ItemChange(a, Add(a with { Name = "b.txt" })),
            new ItemChange(b, Add(b with { Name = "a.txt" }))]);

        Assert.Equal($"{Top}/b.txt", _state.GetByItem("id-aaaaaa")!.Path);
        Assert.Equal($"{Top}/a.txt", _state.GetByItem("id-bbbbbb")!.Path);
        Assert.Equal("id-aaaaaa", _fs.Find($"{Top}/b.txt")!.PlaceholderId);
        Assert.True(_fs.Find($"{Top}/b.txt")!.Hydrated);
        Assert.Equal("id-bbbbbb", _fs.Find($"{Top}/a.txt")!.PlaceholderId);
        Assert.Equal([$"{Top}/a.txt", $"{Top}/b.txt"], _fs.GetChildren(Top).Select(e => e.Path).Order(StringComparer.Ordinal));
        Assert.Equal(["a.txt", "b.txt"], _state.Children(Top).Select(e => e.ServerName));
        Assert.Empty(_state.Retries());
        Assert.Empty(_engine.UnsyncedLocalPaths());
    }

    [Fact]
    public void Names_rotated_in_one_batch_get_no_suffix()
    {
        Add(Folder("d1", Root, "A"));
        Add(Folder("d2", Root, "B"));
        var x = Add(File("id-xxxxxx", "d1", "x.txt"));
        var y = Add(File("id-yyyyyy", "d2", "x.txt"));
        var p = Add(File("id-pppppp", Root, "p.txt"));
        var q = Add(File("id-qqqqqq", Root, "q.txt"));
        var r = Add(File("id-rrrrrr", Root, "r.txt"));
        Start();
        Open("d1");
        Open("d2");

        _engine.OnRemoteChanged([
            new ItemChange(x, Add(x with { ParentId = "d2" })),
            new ItemChange(y, Add(y with { ParentId = "d1" })),
            new ItemChange(p, Add(p with { Name = "q.txt" })),
            new ItemChange(q, Add(q with { Name = "r.txt" })),
            new ItemChange(r, Add(r with { Name = "p.txt" }))]);

        Assert.Equal($"{Top}/B/x.txt", _state.GetByItem("id-xxxxxx")!.Path);
        Assert.Equal($"{Top}/A/x.txt", _state.GetByItem("id-yyyyyy")!.Path);
        Assert.Equal($"{Top}/q.txt", _state.GetByItem("id-pppppp")!.Path);
        Assert.Equal($"{Top}/r.txt", _state.GetByItem("id-qqqqqq")!.Path);
        Assert.Equal($"{Top}/p.txt", _state.GetByItem("id-rrrrrr")!.Path);
        Assert.Equal("id-rrrrrr", _fs.Find($"{Top}/p.txt")!.PlaceholderId);
        Assert.Equal("id-xxxxxx", _fs.Find($"{Top}/B/x.txt")!.PlaceholderId);
        Assert.Equal([$"{Top}/A", $"{Top}/B", $"{Top}/p.txt", $"{Top}/q.txt", $"{Top}/r.txt"],
            _fs.GetChildren(Top).Select(e => e.Path).Order(StringComparer.Ordinal));
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Item_moved_aside_whose_new_folder_goes_away_is_kept_under_a_real_name()
    {
        var d = Add(Folder("d1", Root, "Docs"));
        var a = Add(File("id-aaaaaa", Root, "a.txt"));
        var b = Add(File("id-bbbbbb", Root, "b.txt"));
        Start();
        Open("d1");
        _fs.UserWrite($"{Top}/b.txt", "geändert");

        _view.Items.Remove("d1");
        _engine.OnRemoteChanged([
            new ItemChange(d, null),
            new ItemChange(a, Add(a with { Name = "b.txt" })),
            new ItemChange(b, Add(b with { ParentId = "d1" }))]);

        Assert.Equal($"{Top}/b.txt", _state.GetByItem("id-aaaaaa")!.Path);
        Assert.Equal("geändert", _fs.ReadText($"{Top}/b (bbbbbb).txt"));
        Assert.Equal([$"{Top}/b (bbbbbb).txt"], _engine.UnsyncedLocalPaths());
        Assert.DoesNotContain(_fs.GetChildren(Top), e => e.Path.Contains(".synclet", StringComparison.Ordinal));
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Item_left_at_a_temporary_name_is_moved_on_by_its_retry()
    {
        var a = Add(File("id-aaaaaa", Root, "a.txt"));
        var b = Add(File("id-bbbbbb", Root, "b.txt"));
        Start();
        var engine = new PlaceholderEngine(_fs, new ThrowingOnce(_ph, "Move Meine Dateien/.synclet-tmp-swap-bbbbbb -> Meine Dateien/a.txt"),
            _state, _view, _time);
        using (engine)
        {
            engine.OnRemoteChanged([
                new ItemChange(a, Add(a with { Name = "b.txt" })),
                new ItemChange(b, Add(b with { Name = "a.txt" }))]);
            Assert.Equal($"{Top}/.synclet-tmp-swap-bbbbbb", _state.GetByItem("id-bbbbbb")!.Path);
            Assert.Equal(["id-bbbbbb"], _state.Retries());

            _time.Advance(TimeSpan.FromSeconds(2));

            Assert.Equal($"{Top}/a.txt", _state.GetByItem("id-bbbbbb")!.Path);
            Assert.Equal($"{Top}/b.txt", _state.GetByItem("id-aaaaaa")!.Path);
            Assert.Equal("a.txt", _state.GetByItem("id-bbbbbb")!.LocalName);
            Assert.Empty(_state.Retries());
        }
    }

    [Fact]
    public void Item_renamed_aside_before_a_stop_gets_its_name_back_at_the_start()
    {
        Add(File("id-aaaaaa", Root, "a.txt"));
        Add(File("id-bbbbbb", Root, "b.txt"));
        Start();
        _engine.Dispose();
        // Stopped after the temporary rename on disk, before the entry followed.
        _state.MarkRetry("id-bbbbbb");
        _fs.UserRename($"{Top}/b.txt", $"{Top}/.synclet-tmp-swap-bbbbbb");

        using var restarted = new PlaceholderEngine(_fs, _ph, _state, _view, _time);
        restarted.RefreshSpaces();

        Assert.Equal("id-bbbbbb", _fs.Find($"{Top}/b.txt")!.PlaceholderId);
        Assert.Null(_fs.Find($"{Top}/.synclet-tmp-swap-bbbbbb"));
        Assert.Equal($"{Top}/b.txt", _state.GetByItem("id-bbbbbb")!.Path);
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(_state.Retries());
        Assert.Equal($"{Top}/b.txt", _state.GetByItem("id-bbbbbb")!.Path);
    }

    [Fact]
    public void Item_renamed_aside_before_a_stop_whose_name_was_taken_is_moved_on_by_its_retry()
    {
        Add(File("id-bbbbbb", Root, "b.txt"));
        Start();
        _engine.Dispose();
        _state.MarkRetry("id-bbbbbb");
        _fs.UserRename($"{Top}/b.txt", $"{Top}/.synclet-tmp-swap-bbbbbb");
        _fs.UserWrite($"{Top}/b.txt", "neu"); // a new file of the user's took the name

        using var restarted = new PlaceholderEngine(_fs, _ph, _state, _view, _time);
        restarted.RefreshSpaces();
        Assert.Equal($"{Top}/.synclet-tmp-swap-bbbbbb", _state.GetByItem("id-bbbbbb")!.Path);
        Assert.Null(_state.Get($"{Top}/b.txt")); // untracked: the scan uploads it as a new file
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal($"{Top}/b (bbbbbb).txt", _state.GetByItem("id-bbbbbb")!.Path);
        Assert.Equal("id-bbbbbb", _fs.Find($"{Top}/b (bbbbbb).txt")!.PlaceholderId);
        Assert.Equal("neu", _fs.ReadText($"{Top}/b.txt"));
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Entry_at_a_temporary_name_is_never_given_up()
    {
        var a = Add(File("id-aaaaaa", Root, "a.txt"));
        var b = Add(File("id-bbbbbb", Root, "b.txt"));
        Start();
        _expectApplyFailures = true;
        var stuck = true;
        _ph.FailCall = call => stuck && call.StartsWith($"Move {Top}/.synclet-tmp-swap-", StringComparison.Ordinal)
            ? new IOException("open in another program") : null;

        _engine.OnRemoteChanged([
            new ItemChange(a, Add(a with { Name = "b.txt" })),
            new ItemChange(b, Add(b with { Name = "a.txt" }))]);
        for (var i = 0; i < 600; i++) _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal("id-bbbbbb", Assert.Single(_applyFailures).ItemId); // told once
        Assert.Equal(["id-bbbbbb"], _state.Retries());
        stuck = false;
        _time.Advance(TimeSpan.FromSeconds(60));

        Assert.Equal($"{Top}/a.txt", _state.GetByItem("id-bbbbbb")!.Path);
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Cross_space_move_retried_after_a_restart_gets_the_read_only_state()
    {
        _view.Spaces.Add(Space("r_team", "tr", "Team", canWrite: false));
        var file = Add(File("f1", Root, "a.txt"));
        Start();
        var failed = false;
        _ph.FailCall = call =>
        {
            if (failed || !call.StartsWith("Move ", StringComparison.Ordinal)) return null;
            failed = true;
            return new IOException("open in another program");
        };

        _engine.OnRemoteChanged([new ItemChange(file, Add(file with { ParentId = "tr", SpaceId = "r_team" }))]);
        Assert.Equal($"{Top}/a.txt", _state.GetByItem("f1")!.Path);
        _engine.Dispose();

        using var restarted = new PlaceholderEngine(_fs, _ph, _state, _view, _time);
        restarted.RefreshSpaces();
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal("Team/a.txt", _state.GetByItem("f1")!.Path);
        Assert.True(_fs.Find("Team/a.txt")!.ReadOnly);
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Suffix_goes_away_once_the_name_is_free()
    {
        var upper = Add(File("id-aaaaaa", Root, "Plan.txt"));
        var lower = Add(File("id-bbbbbb", Root, "plan.txt")); // two files on the server, one name on Windows
        Start();
        Assert.Equal($"{Top}/plan (bbbbbb).txt", _state.GetByItem("id-bbbbbb")!.Path);

        _view.Items.Remove(upper.Id);
        _engine.OnRemoteChanged([new ItemChange(upper, null)]);

        Assert.Equal($"{Top}/plan.txt", _state.GetByItem(lower.Id)!.Path);
        Assert.Equal(lower.Id, _fs.Find($"{Top}/plan.txt")!.PlaceholderId);
        Assert.Single(_fs.GetChildren(Top));
    }

    [Fact]
    public void Suffix_that_cut_a_long_extension_goes_away_too()
    {
        var name = "a." + new string('x', 253);
        var upper = Add(File("id-aaaaaa", Root, name.ToUpperInvariant()));
        var lower = Add(File("id-bbbbbb", Root, name));
        Start();
        Assert.NotEqual($"{Top}/{name}", _state.GetByItem(lower.Id)!.Path);

        _view.Items.Remove(upper.Id);
        _engine.OnRemoteChanged([new ItemChange(upper, null)]);

        Assert.Equal($"{Top}/{name}", _state.GetByItem(lower.Id)!.Path);
    }

    [Fact]
    public void Suffix_goes_away_when_the_other_item_is_renamed()
    {
        var a = Add(File("id-aaaaaa", Root, "a.txt"));
        var b = Add(File("id-bbbbbb", Root, "A.txt"));
        Start();
        Assert.Equal($"{Top}/a.txt", _state.GetByItem(a.Id)!.Path);

        _engine.OnRemoteChanged([new ItemChange(a, Add(a with { Name = "c.txt" }))]);

        Assert.Equal($"{Top}/A.txt", _state.GetByItem(b.Id)!.Path);
        Assert.Equal($"{Top}/c.txt", _state.GetByItem(a.Id)!.Path);
    }

    [Fact]
    public void Suffix_of_a_changed_file_stays_until_its_change_is_uploaded()
    {
        var a = Add(File("id-aaaaaa", Root, "a.txt"));
        var b = Add(File("id-bbbbbb", Root, "A.txt"));
        Start();
        var tagged = $"{Top}/A (bbbbbb).txt";
        _fs.UserWrite(tagged, "geändert"); // its upload reads the file at this path

        _view.Items.Remove(a.Id);
        _engine.OnRemoteChanged([new ItemChange(a, null)]);

        Assert.Equal("geändert", _fs.ReadText(tagged));
        Assert.Equal(tagged, _state.GetByItem(b.Id)!.Path);
    }

    [Fact]
    public void Suffix_the_server_name_itself_has_stays()
    {
        var a = Add(File("id-aaaaaa", Root, "a.txt"));
        var b = Add(File("id-bbbbbb", Root, "a (bbbbbb).txt"));
        Start();

        _view.Items.Remove(a.Id);
        _engine.OnRemoteChanged([new ItemChange(a, null)]);

        Assert.Equal($"{Top}/a (bbbbbb).txt", _state.GetByItem(b.Id)!.Path);
    }

    [Fact]
    public void Suffix_stays_while_a_kept_local_file_holds_the_name()
    {
        var a = Add(File("id-aaaaaa", Root, "a.txt"));
        var b = Add(File("id-bbbbbb", Root, "A.txt"));
        Start();
        _fs.UserWrite($"{Top}/a.txt", "nur hier");

        _view.Items.Remove(a.Id);
        _engine.OnRemoteChanged([new ItemChange(a, null)]);

        Assert.Equal("nur hier", _fs.ReadText($"{Top}/a.txt"));
        Assert.Equal($"{Top}/A (bbbbbb).txt", _state.GetByItem(b.Id)!.Path);
    }

    [Fact]
    public void Swap_that_fell_back_to_a_suffix_ends_with_the_plain_names()
    {
        var a = Add(File("id-aaaaaa", Root, "a.txt"));
        var b = Add(File("id-bbbbbb", Root, "b.txt"));
        Start();
        // b.txt cannot be moved aside at first (open in a program): a gets a suffix, b follows by its retry.
        using var engine = new PlaceholderEngine(_fs, new ThrowingOnce(_ph, $"Move {Top}/b.txt -> {Top}/.synclet-tmp-swap-bbbbbb"),
            _state, _view, _time);
        engine.OnRemoteChanged([
            new ItemChange(a, Add(a with { Name = "b.txt" })),
            new ItemChange(b, Add(b with { Name = "a.txt" }))]);

        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal($"{Top}/b.txt", _state.GetByItem(a.Id)!.Path);
        Assert.Equal($"{Top}/a.txt", _state.GetByItem(b.Id)!.Path);
        Assert.Empty(_state.Retries());
    }

    [Fact]
    public void Name_taken_by_an_item_that_stays_still_gets_a_suffix()
    {
        var a = Add(File("id-aaaaaa", Root, "a.txt"));
        var b = Add(File("id-bbbbbb", Root, "b.txt"));
        Start();

        // b.txt gets a new version but keeps its name: no swap, the usual suffix.
        _engine.OnRemoteChanged([
            new ItemChange(a, Add(a with { Name = "b.txt" })),
            new ItemChange(b, Add(b with { Version = 2 }))]);

        Assert.Equal($"{Top}/b (aaaaaa).txt", _state.GetByItem("id-aaaaaa")!.Path);
        Assert.Equal($"{Top}/b.txt", _state.GetByItem("id-bbbbbb")!.Path);
    }

    // ----- removed spaces -----

    [Fact]
    public void Removed_space_keeps_local_changes_and_reports_them_once()
    {
        _view.Spaces.Add(Space("r_team", "tr", "Team"));
        Add(Folder("d1", "tr", "Docs", space: "r_team"));
        Add(File("f1", "d1", "geändert.txt", space: "r_team"));
        Add(File("f2", "tr", "sauber.txt", space: "r_team"));
        Start();
        Open("d1");
        _fs.UserWrite("Team/Docs/geändert.txt", "lokal geändert");
        _fs.UserWrite("Team/neu.txt", "nie hochgeladen");
        var problems = new List<LocalProblem>();
        _engine.Problem += problems.Add;

        _view.Spaces.RemoveAt(1);
        _engine.OnSpacesChanged(_view.Spaces);

        Assert.Equal([
            new LocalProblem("Team/Docs/geändert.txt", LocalProblemCodes.SpaceRemovedLocalFiles),
            new LocalProblem("Team/neu.txt", LocalProblemCodes.SpaceRemovedLocalFiles)], problems);
        Assert.Equal("lokal geändert", _fs.ReadText("Team/Docs/geändert.txt"));
        Assert.Equal("nie hochgeladen", _fs.ReadText("Team/neu.txt"));
        Assert.Null(_fs.Find("Team/sauber.txt"));
        Assert.Equal(["Team", "Team/Docs", "Team/Docs/geändert.txt", "Team/neu.txt"], _engine.UnsyncedLocalPaths());

        _engine.OnSpacesChanged(_view.Spaces);
        _engine.RefreshSpaces();
        Assert.Equal(2, problems.Count);
    }

    [Fact]
    public void Removed_clean_space_reports_nothing()
    {
        _view.Spaces.Add(Space("r_team", "tr", "Team"));
        Add(File("f2", "tr", "sauber.txt", space: "r_team"));
        Start();
        var problems = new List<LocalProblem>();
        _engine.Problem += problems.Add;

        _view.Spaces.RemoveAt(1);
        _engine.OnSpacesChanged(_view.Spaces);

        Assert.Null(_fs.Find("Team"));
        Assert.Empty(problems);
    }

    // ----- harness -----

    /// <summary>Applies the spaces and opens the personal space root (as Explorer would).</summary>
    private void Start()
    {
        _engine.RefreshSpaces();
        foreach (var v in _view.Spaces) Open(v.Space.RootId);
    }

    /// <summary>Populates a folder and creates the returned placeholders (Windows' TRANSFER_PLACEHOLDERS).</summary>
    private void Open(string folderId)
    {
        var infos = _engine.Populate(folderId, TestContext.Current.CancellationToken);
        var path = _state.GetByItem(folderId)!.Path;
        foreach (var info in infos) _ph.Create(path, info);
    }

    private ItemRecord Add(ItemRecord item)
    {
        _view.Items[item.Id] = item;
        return item;
    }

    private static SpaceView Space(string id, string rootId, string name, bool canWrite = true) =>
        new(new SyncSpace(id, id == SyncIds.PersonalSpace ? "personal" : "team", name, rootId, canWrite, null), name);

    private static ItemRecord Folder(string id, string parent, string name, string space = SyncIds.PersonalSpace) =>
        new(id, space, parent, name, true, 0, null, "e1", null, null, T0, T0, new SyncCapabilities(), false);

    private static ItemRecord File(string id, string parent, string name, long size = 5, string space = SyncIds.PersonalSpace) =>
        new(id, space, parent, name, false, size, 1, "e1", "v1", null, T0, T0, new SyncCapabilities(), false);

    /// <summary>Throws (not an IOException) on the first call whose record matches.</summary>
    private sealed class ThrowingOnce(FakePlaceholders inner, string failOn) : IPlaceholderProvider
    {
        private bool _thrown;

        private void Check(string call)
        {
            if (_thrown || call != failOn) return;
            _thrown = true;
            throw new InvalidOperationException("boom");
        }

        public void Create(string parentPath, PlaceholderInfo info)
        {
            Check($"Create {RelPath.Combine(parentPath, info.Name)}");
            inner.Create(parentPath, info);
        }

        public void Update(string path, PlaceholderInfo info, bool dehydrate) => inner.Update(path, info, dehydrate);
        public void Move(string fromPath, string toPath)
        {
            Check($"Move {fromPath} -> {toPath}");
            inner.Move(fromPath, toPath);
        }

        public void Delete(string path) => inner.Delete(path);
        public void Revert(string path) => inner.Revert(path);
        public void ConvertToPlaceholder(string path, PlaceholderInfo info) => inner.ConvertToPlaceholder(path, info);
        public void SetReadOnly(string path, bool readOnly) => inner.SetReadOnly(path, readOnly);
        public void SetInSync(string path, bool inSync) => inner.SetInSync(path, inSync);
    }
}
