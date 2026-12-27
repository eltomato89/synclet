using System.Net;
using Microsoft.Extensions.Time.Testing;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Placeholders.Tests;

public sealed class LocalChangeProcessorTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Root = "root";
    private const string Top = "Meine Dateien";
    private const string TeamRoot = "r_team";
    private const string Team = "Team";

    private readonly FakeTimeProvider _time = new(T0);
    private readonly InMemoryFileSystem _fs = new();
    private readonly FakePlaceholders _ph;
    private readonly LocalState _state = LocalState.InMemory();
    private readonly FakeAccountView _view = new();
    private readonly FakeAccountActions _actions;
    private PlaceholderEngine _engine;
    private LocalChangeProcessor _processor;
    private readonly List<LocalProblem> _problems = [];
    private readonly List<LocalProblem> _resolved = [];
    private readonly List<LocalProblem> _engineProblems = [];
    private readonly List<string> _failures = [];

    public LocalChangeProcessorTests()
    {
        _ph = new FakePlaceholders(_fs);
        _actions = new FakeAccountActions(_view);
        (_engine, _processor) = Create();
        _view.Spaces.Add(Space(SyncIds.PersonalSpace, Root, Top));
        _fs.Hydrator = id => System.Text.Encoding.UTF8.GetBytes($"{id} v{_view.Items[id].Version}");
    }

    public void Dispose()
    {
        _processor.Dispose();
        _engine.Dispose();
        Assert.Empty(_state.Retries()); // no failed apply waiting for a retry
        _state.Dispose();
        Assert.Empty(_failures);
    }

    // ----- new items -----

    [Fact]
    public async Task New_local_file_uploads_and_becomes_placeholder()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");

        await Settle(1);
        Assert.Empty(_actions.Calls); // still debouncing
        await Settle(1);

        Assert.Equal([$"Upload {Top}/neu.txt"], _actions.Calls);
        var request = _actions.Uploads.Single();
        Assert.Equal(new UploadRequest($"{Top}/neu.txt", null, Root, "neu.txt", $"C:/sync/{Top}/neu.txt", null), request);

        // The runtime reports the new item to the engine before the completion: no second copy appears.
        _actions.Complete(request, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();

        var node = _fs.Find($"{Top}/neu.txt")!;
        Assert.Equal("u1", node.PlaceholderId);
        Assert.True(node.InSync);
        Assert.Equal([$"{Top}/neu.txt"], _fs.All.Select(n => n.Path).Where(p => p != Top));
        var entry = _state.GetByItem("u1")!;
        Assert.Equal($"{Top}/neu.txt", entry.Path);
        Assert.Equal(1, entry.SyncedVersion);
        Assert.Equal(node.Mtime, entry.LocalMtime);

        await Settle(20);
        Assert.Single(_actions.Calls); // clean: nothing more to upload
    }

    [Fact]
    public async Task Links_are_not_uploaded()
    {
        Start();
        _fs.UserCreateFolder($"{Top}/Neu");
        _fs.UserLink($"{Top}/Neu/innen", "secret.txt");
        _fs.UserLink($"{Top}/link", "secret.txt");
        await _processor.ScanAsync();
        await Settle(5);

        Assert.Equal(["CreateFolder root Neu"], _actions.Calls);
    }

    [Fact]
    public async Task Replacing_a_folder_by_a_link_does_not_delete_it_on_the_server()
    {
        _view.Items["d1"] = Folder("d1", Root, "Docs");
        Start();
        _fs.UserDelete($"{Top}/Docs");
        _fs.UserLink($"{Top}/Docs", "a.txt"); // moved to another drive, a junction in its place
        await _processor.ScanAsync();
        await Settle(10);

        Assert.Empty(_actions.Calls);
        Assert.NotNull(_fs.Find($"{Top}/Docs/a.txt"));
    }

    [Fact]
    public async Task Failed_adoption_is_retried_and_a_change_meanwhile_becomes_a_new_version()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var request = _actions.Uploads.Single();
        FailOnce($"Convert {Top}/neu.txt");

        _actions.Complete(request, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();
        Assert.Null(_state.GetByItem("u1"));
        Write($"{Top}/neu.txt", "hallo, geändert", LocalChangeKind.Changed); // touched before the retry
        await Settle(1.5);
        Assert.Single(_actions.Uploads); // never uploaded as a second new item
        await Settle(5);

        Assert.Equal($"{Top}/neu.txt", _state.GetByItem("u1")!.Path);
        Assert.Equal([$"Upload {Top}/neu.txt", $"Upload {Top}/neu.txt u1 v1"], _actions.Calls);
        Assert.Single(_view.Items.Values, i => i.Name == "neu.txt");
        Assert.Equal([$"{Top}/neu.txt"], _fs.All.Select(n => n.Path).Where(p => p != Top));
        Assert.Empty(_state.PendingAdoptions());
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Failed_adoption_survives_a_restart()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var request = _actions.Uploads.Single();
        FailOnce($"Convert {Top}/neu.txt");
        _actions.Complete(request, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();
        Assert.Single(_state.PendingAdoptions());

        Restart();
        await _processor.ScanAsync();
        await Settle(3);

        Assert.Equal($"{Top}/neu.txt", _state.GetByItem("u1")!.Path);
        Assert.Equal("u1", _fs.Find($"{Top}/neu.txt")!.PlaceholderId);
        Assert.Single(_actions.Calls); // no second upload
        Assert.Empty(_state.PendingAdoptions());
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Failed_adoption_of_a_deleted_file_releases_the_claim()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var request = _actions.Uploads.Single();
        FailOnce($"Convert {Top}/neu.txt");
        _actions.Complete(request, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();

        Delete($"{Top}/neu.txt");
        await Settle(5);

        // The server item is shown again (as a placeholder); nothing is deleted on the server.
        Assert.Equal("u1", _fs.Find($"{Top}/neu.txt")!.PlaceholderId);
        Assert.Equal($"{Top}/neu.txt", _state.GetByItem("u1")!.Path);
        Assert.Single(_actions.Calls);
        Assert.Empty(_state.PendingAdoptions());
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Failed_adoption_of_a_renamed_file_follows_it()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var request = _actions.Uploads.Single();
        FailOnce($"Convert {Top}/neu.txt");
        _actions.Complete(request, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();

        Rename($"{Top}/neu.txt", $"{Top}/anders.txt");
        await Settle(5);

        Assert.Equal($"{Top}/anders.txt", _state.GetByItem("u1")!.Path);
        Assert.Equal("anders.txt", _view.Items["u1"].Name); // the item follows the file
        Assert.Equal([$"Upload {Top}/neu.txt", "Move u1 - anders.txt"], _actions.Calls);
        Assert.Equal([$"{Top}/anders.txt"], _fs.All.Select(n => n.Path).Where(p => p != Top));
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Adoption_failing_after_the_rename_claims_the_new_name()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var request = _actions.Uploads.Single();
        FailOnce($"Convert {Top}/neu 2.txt");

        // The server took another name: the file is renamed to it, then the conversion fails.
        _actions.Complete(request, File("u1", Root, "neu 2.txt", size: 5));
        await _processor.WhenIdleAsync();
        RemoteEdit("u1"); // a remote change of the item meanwhile
        await _processor.WhenIdleAsync();

        Assert.Equal([$"{Top}/neu 2.txt"], _fs.All.Select(n => n.Path).Where(p => p != Top));
        await Settle(5);
        Assert.Equal($"{Top}/neu 2.txt", _state.GetByItem("u1")!.Path);
        Assert.DoesNotContain(_fs.All, n => n.Path.Contains('('));
        Assert.Single(_actions.Uploads);
        TakeFailure("access denied");
    }

    private const int PendingAdoptionReport = 5; // LocalChangeProcessor.AdoptReportAfter

    /// <summary>Uploads a new file, completes it as u1 and lets its adoption fail once (on <paramref name="failOn"/>).</summary>
    private async Task<UploadRequest> PendingAdoptionAsync(string serverName = "neu.txt", string? failOn = null)
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var request = _actions.Uploads.Single();
        FailOnce(failOn ?? $"Convert {Top}/{serverName}");
        _actions.Complete(request, File("u1", Root, serverName, size: 5));
        await _processor.WhenIdleAsync();
        Assert.Null(_state.GetByItem("u1"));
        return request;
    }

    [Fact]
    public async Task Pending_adoption_of_a_clean_file_is_reloaded_when_the_server_has_a_newer_version()
    {
        await PendingAdoptionAsync();
        RemoteEdit("u1"); // another device saved v2 meanwhile

        await Settle(5);

        var entry = _state.GetByItem("u1")!;
        Assert.Equal(2, entry.SyncedVersion);
        Assert.False(_fs.Find($"{Top}/neu.txt")!.Hydrated); // the uploaded v1 gave way to v2 (it is on the server)
        Assert.Equal("u1 v2", _fs.ReadText($"{Top}/neu.txt"));
        Assert.Single(_actions.Calls); // nothing uploaded over v2
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Pending_adoption_of_a_changed_file_uploads_on_the_uploaded_base_when_the_server_has_a_newer_version()
    {
        await PendingAdoptionAsync();
        RemoteEdit("u1");
        Write($"{Top}/neu.txt", "meine Änderung", LocalChangeKind.Changed);

        await Settle(5);

        Assert.Equal(1, _state.GetByItem("u1")!.SyncedVersion);
        Assert.Equal([$"Upload {Top}/neu.txt", $"Upload {Top}/neu.txt u1 v1"], _actions.Calls); // a conflict on the server, not an overwrite
        Assert.Equal("meine Änderung", _fs.ReadText($"{Top}/neu.txt"));
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Pending_adoption_follows_a_remote_move()
    {
        Add(Folder("d1", Root, "Docs"));
        await PendingAdoptionAsync();
        Open("d1");
        var old = _view.Items["u1"];
        var moved = old with { ParentId = "d1" };
        _view.Items["u1"] = moved;
        _engine.OnRemoteChanged([new ItemChange(old, moved)]);

        await Settle(5);

        Assert.Equal($"{Top}/Docs/neu.txt", _state.GetByItem("u1")!.Path);
        Assert.Equal("hallo", _fs.ReadText($"{Top}/Docs/neu.txt"));
        Assert.Equal([$"{Top}/Docs", $"{Top}/Docs/neu.txt"], _fs.All.Select(n => n.Path).Where(p => p != Top).Order(StringComparer.Ordinal));
        Assert.Single(_actions.Calls);
        Assert.Empty(_state.PendingAdoptions());
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Pending_adoption_of_an_item_deleted_on_the_server_keeps_the_file_local()
    {
        await PendingAdoptionAsync();
        var old = _view.Items["u1"];
        _view.Items.Remove("u1");
        _engine.OnRemoteChanged([new ItemChange(old, null)]);

        await Settle(30);

        Assert.Equal("hallo", _fs.ReadText($"{Top}/neu.txt"));
        Assert.Null(_fs.Find($"{Top}/neu.txt")!.PlaceholderId);
        Assert.Single(_actions.Calls); // not uploaded again by itself
        Assert.Equal([new LocalProblem($"{Top}/neu.txt", LocalProblemCodes.DeletedOnServerKeptLocal)], _problems);

        Restart();
        await _processor.ScanAsync();
        await Settle(5);
        Assert.Single(_actions.Calls); // not after a restart either

        Write($"{Top}/neu.txt", "wieder da", LocalChangeKind.Changed);
        await Settle(3);
        Assert.Equal([$"Upload {Top}/neu.txt", $"Upload {Top}/neu.txt"], _actions.Calls); // changed: a new item
        Assert.Single(_problems);
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Pending_adoption_holds_its_claim_when_a_later_request_of_the_file_fails()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        Write($"{Top}/neu.txt", "hallo, mehr", LocalChangeKind.Changed);
        await Settle(2);
        Assert.Equal(2, _actions.Uploads.Count);
        FailOnce($"Move {Top}/neu.txt -> {Top}/neu 2.txt");

        _actions.Complete(_actions.Uploads[0], File("u1", Root, "neu 2.txt", size: 5));
        await _processor.WhenIdleAsync();
        _actions.FailUpload(_actions.Uploads[1], new SyncApiException(0, null, "offline", null, null));
        await _processor.WhenIdleAsync();
        RemoteEdit("u1");
        await _processor.WhenIdleAsync();

        Assert.Equal([$"{Top}/neu.txt"], _fs.All.Select(n => n.Path).Where(p => p != Top)); // no second copy
        Assert.DoesNotContain(_problems, p => p.Code == LocalProblemCodes.UploadFailed); // it is on the server
        await Settle(5);
        var entry = _state.GetByItem("u1")!;
        Assert.Equal($"{Top}/neu 2.txt", entry.Path);
        Assert.Equal("hallo, mehr", _fs.ReadText(entry.Path));
        Assert.Equal($"Upload {Top}/neu 2.txt u1 v1", _actions.Calls[^1]); // the newer content follows as a new version
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Pending_adoption_whose_rename_failed_is_claimed_under_the_server_name_too()
    {
        await PendingAdoptionAsync("neu 2.txt", failOn: $"Move {Top}/neu.txt -> {Top}/neu 2.txt");
        RemoteEdit("u1");
        await _processor.WhenIdleAsync();

        Assert.Equal([$"{Top}/neu.txt"], _fs.All.Select(n => n.Path).Where(p => p != Top)); // no "neu 2.txt" placeholder
        await Settle(5);
        Assert.Equal($"{Top}/neu 2.txt", _state.GetByItem("u1")!.Path);
        Assert.Equal([$"{Top}/neu 2.txt"], _fs.All.Select(n => n.Path).Where(p => p != Top));
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Adoption_failing_again_and_again_is_reported_once_and_cleared_on_success()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var request = _actions.Uploads.Single();
        var failing = true;
        var attempts = 0;
        _ph.FailCall = c =>
        {
            if (c != $"Convert {Top}/neu.txt") return null;
            attempts++;
            return failing ? new IOException("access denied") : null;
        };
        var resolved = new List<LocalProblem>();
        _processor.ProblemResolved += resolved.Add;

        _actions.Complete(request, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();
        await Settle(2 + 4 + 8 + 30 + 15); // 5 attempts (each a round after its delay)
        Assert.Equal(PendingAdoptionReport, attempts);
        Assert.Equal([new LocalProblem($"{Top}/neu.txt", LocalProblemCodes.AdoptFailed)], _problems);
        await Settle(200); // retried every minute, reported once
        Assert.True(attempts >= PendingAdoptionReport + 3);
        Assert.Single(_problems);
        Assert.Null(_state.GetByItem("u1"));

        failing = false;
        await Settle(61);

        Assert.Equal($"{Top}/neu.txt", _state.GetByItem("u1")!.Path);
        Assert.Equal([new LocalProblem($"{Top}/neu.txt", LocalProblemCodes.AdoptFailed)], resolved);
        Assert.Single(_actions.Calls);
        _failures.RemoveAll(f => f.Contains("access denied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reported_failing_adoption_is_resolved_when_the_user_deletes_the_file()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var request = _actions.Uploads.Single();
        _ph.FailCall = c => c == $"Convert {Top}/neu.txt" ? new IOException("access denied") : null;
        var resolved = new List<LocalProblem>();
        _processor.ProblemResolved += resolved.Add;
        _actions.Complete(request, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();
        await Settle(2 + 4 + 8 + 30 + 15);
        Assert.Equal([new LocalProblem($"{Top}/neu.txt", LocalProblemCodes.AdoptFailed)], _problems);
        Assert.Single(_state.PendingAdoptions());

        Delete($"{Top}/neu.txt");
        await Settle(70);

        Assert.Equal([new LocalProblem($"{Top}/neu.txt", LocalProblemCodes.AdoptFailed)], resolved);
        Assert.Empty(_state.PendingAdoptions());
        _ph.FailCall = null;
        _failures.RemoveAll(f => f.Contains("access denied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pending_adoption_waits_while_its_item_is_missing_from_the_mirror()
    {
        await PendingAdoptionAsync();
        var item = _view.Items["u1"];
        _view.Items.Remove("u1"); // not in the mirror for a while (no delete reported)

        await Settle(40);
        Assert.Single(_state.PendingAdoptions());
        Assert.Single(_actions.Calls);

        _view.Items["u1"] = item;
        await Settle(40);

        Assert.Equal($"{Top}/neu.txt", _state.GetByItem("u1")!.Path);
        Assert.Empty(_state.PendingAdoptions());
        Assert.Single(_actions.Calls);
        TakeFailure("access denied");
    }

    /// <summary>The next provider call with this text throws once (access denied).</summary>
    private void FailOnce(string call)
    {
        var failed = false;
        _ph.FailCall = c =>
        {
            if (failed || c != call) return null;
            failed = true;
            return new IOException("access denied");
        };
    }

    /// <summary>Exactly one processor error with this message was raised (expected); it is taken from the failures.</summary>
    private void TakeFailure(string message)
    {
        Assert.Single(_failures, f => f.StartsWith("processor:", StringComparison.Ordinal) && f.Contains(message, StringComparison.Ordinal));
        _failures.RemoveAll(f => f.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Kept_files_of_a_removed_space_are_not_reported_as_account_level()
    {
        _view.Spaces.Add(Space("r_t", TeamRoot, Team));
        Start();
        Write($"{Team}/neu.txt", "nie hochgeladen");
        _view.Spaces.RemoveAt(1);
        _engine.OnSpacesChanged(_view.Spaces);

        _processor.Add(new LocalChange(LocalChangeKind.Changed, $"{Team}/neu.txt"));
        await Settle(5);

        Assert.Empty(_actions.Uploads);
        Assert.DoesNotContain(_problems, p => p.Code == LocalProblemCodes.AccountLevel);
        Assert.Equal("nie hochgeladen", _fs.ReadText($"{Team}/neu.txt"));
    }

    [Fact]
    public async Task New_folder_with_content_uploads_tree()
    {
        Start();
        _fs.UserCreateFolder($"{Top}/Projekt");
        _fs.UserCreateFolder($"{Top}/Projekt/Sub");
        _fs.UserWrite($"{Top}/Projekt/a.txt", "a");
        _fs.UserWrite($"{Top}/Projekt/Sub/b.txt", "b");
        _fs.UserWrite($"{Top}/Projekt/Thumbs.db", "x");
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/Projekt"));

        await Settle(2);

        Assert.Equal(
            ["CreateFolder root Projekt", "CreateFolder n1 Sub", $"Upload {Top}/Projekt/a.txt", $"Upload {Top}/Projekt/Sub/b.txt"],
            _actions.Calls);
        Assert.Equal("n1", _fs.Find($"{Top}/Projekt")!.PlaceholderId);
        Assert.Equal("n2", _fs.Find($"{Top}/Projekt/Sub")!.PlaceholderId);
        Assert.True(_state.GetByItem("n1")!.Populated);
        Assert.Equal("n1", _actions.Uploads.Single(u => u.Name == "a.txt").ParentId);
        Assert.Equal("n2", _actions.Uploads.Single(u => u.Name == "b.txt").ParentId);
        Assert.Equal(6, _fs.All.Count()); // no placeholder next to the new folders
    }

    // ----- changed files -----

    [Fact]
    public async Task Local_edit_replaces_with_if_match()
    {
        Add(File("f1", Root, "notiz.txt") with { Version = 3, ContentEtag = "v3" });
        Start();
        Write($"{Top}/notiz.txt", "neuer Inhalt", LocalChangeKind.Changed);

        await Settle(2);

        Assert.Equal([$"Upload {Top}/notiz.txt f1 v3"], _actions.Calls);
        _actions.Complete(_actions.Uploads[0], File("f1", Root, "notiz.txt", size: 12) with { Version = 4, ContentEtag = "v4" });
        await _processor.WhenIdleAsync();

        var entry = _state.GetByItem("f1")!;
        Assert.Equal(4, entry.SyncedVersion);
        var node = _fs.Find($"{Top}/notiz.txt")!;
        Assert.Equal((node.Mtime, node.Size), (entry.LocalMtime, entry.LocalSize));
        Assert.True(node.InSync);
        Assert.True(node.Hydrated); // the new version came from here
    }

    [Fact]
    public async Task Edit_of_a_file_deleted_on_the_server_is_uploaded_to_its_folder_and_adopted()
    {
        _view.Spaces.Add(Space("team", TeamRoot, Team));
        _view.Items["d1"] = Folder("d1", TeamRoot, "sub", space: "team");
        var file = Add(File("f1", "d1", "a.txt", space: "team"));
        Start();
        Open("d1");
        var path = $"{Team}/sub/a.txt";
        Write(path, "edited", LocalChangeKind.Changed);
        await Settle(3);
        var request = Assert.Single(_actions.Uploads);
        // Where to and under which name it is created again when the item is gone.
        Assert.Equal(("f1", "d1", "a.txt"), (request.ItemId, request.ParentId, request.Name));

        _view.Items.Remove("f1");
        _engine.OnRemoteChanged([new ItemChange(file, null)]);
        _actions.Complete(request, File("u1", "d1", "a.txt", size: 6, space: "team"));
        await Settle(10);

        Assert.Equal("u1", _state.Get(path)!.ItemId);
        Assert.Equal(["sub", "a.txt"], _fs.All.Select(n => n.Path).Where(p => p.StartsWith($"{Team}/")).Select(RelPath.Name));
        Assert.Single(_actions.Uploads);
    }

    [Fact]
    public async Task Office_save_pattern_is_one_replace()
    {
        Add(File("f1", Root, "Bericht.docx"));
        Start();
        var doc = $"{Top}/Bericht.docx";
        Assert.True(_processor.Policy.CanRename(doc, $"{Top}/~WRL0001.tmp").Allowed); // NOTIFY_RENAME lets Word do it

        // Word: owner file, new content into a temp file, original → ~WRL, temp → original, ~WRL and owner deleted.
        Write($"{Top}/~$Bericht.docx", "owner");
        Write($"{Top}/~WRD0000.tmp", "neue Fassung");
        _processor.Add(new LocalChange(LocalChangeKind.Changed, $"{Top}/~WRD0000.tmp"));
        Rename(doc, $"{Top}/~WRL0001.tmp");
        Rename($"{Top}/~WRD0000.tmp", doc);
        Delete($"{Top}/~WRL0001.tmp");
        Delete($"{Top}/~$Bericht.docx");

        await Settle(10);

        Assert.Equal([$"Upload {doc} f1 v1"], _actions.Calls);
        _actions.Complete(_actions.Uploads[0], File("f1", Root, "Bericht.docx", size: 12) with { Version = 2 });
        await _processor.WhenIdleAsync();
        var node = _fs.Find(doc)!;
        Assert.Equal("f1", node.PlaceholderId); // the temp file became the placeholder of the same item
        Assert.True(node.InSync);
        Assert.Equal(2, _state.GetByItem("f1")!.SyncedVersion);
        await Settle(20);
        Assert.Single(_actions.Calls);
    }

    [Fact]
    public async Task Gtk_style_temp_rename_is_one_replace()
    {
        Add(File("f1", Root, "notes.txt"));
        Start();
        var file = $"{Top}/notes.txt";

        Write($"{Top}/.goutputstream-ABC123", "neu");
        Write($"{Top}/notes.txt~", "backup");
        _fs.UserReplace($"{Top}/.goutputstream-ABC123", file);
        _processor.Add(new LocalChange(LocalChangeKind.Renamed, file, $"{Top}/.goutputstream-ABC123"));

        await Settle(10);

        Assert.Equal([$"Upload {file} f1 v1"], _actions.Calls);
        Assert.Equal("f1", _state.Get(file)!.ItemId);
    }

    // ----- deletes -----

    [Fact]
    public async Task Delete_waits_5s_and_survives_quick_recreate()
    {
        Add(File("f1", Root, "weg.txt"));
        Add(File("f2", Root, "bleibt.txt"));
        Start();

        Delete($"{Top}/weg.txt");
        Delete($"{Top}/bleibt.txt");
        await Settle(3);
        Write($"{Top}/bleibt.txt", "wieder da"); // recreated after 3 s (a slow save)
        await Settle(1.5);
        Assert.Empty(_actions.Calls); // missing for 4.5 s: not yet

        await Settle(10);

        Assert.Equal(["Delete f1", $"Upload {Top}/bleibt.txt f2 v1"], _actions.Calls.Order());
        Assert.Null(_state.GetByItem("f1"));
        Assert.Equal($"{Top}/bleibt.txt", _state.GetByItem("f2")!.Path);
    }

    [Fact]
    public async Task Placeholder_never_created_on_disk_is_not_a_delete()
    {
        Add(File("f1", Root, "da.txt"));
        Add(File("f2", Root, "nie.txt"));
        _engine.RefreshSpaces();
        var infos = _engine.Populate(Root, TestContext.Current.CancellationToken);
        _ph.Create(Top, infos.Single(i => i.Id == "f1")); // Windows created only one of them so far

        Write($"{Top}/neu.txt", "x");
        await _processor.ScanAsync();
        await Settle(20);

        Assert.Equal([$"Upload {Top}/neu.txt"], _actions.Calls);
        Assert.NotNull(_state.GetByItem("f2"));

        // Created later and confirmed by Windows: now its disappearance is a delete.
        _ph.Create(Top, infos.Single(i => i.Id == "f2"));
        _engine.ConfirmCreated(["f2"]);
        _fs.UserDelete($"{Top}/nie.txt");
        await _processor.ScanAsync();
        await Settle(10);
        Assert.Contains("Delete f2", _actions.Calls);
    }

    // ----- renames and moves -----

    [Fact]
    public async Task Local_rename_patches_name()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        _ph.Calls.Clear();

        Rename($"{Top}/a.txt", $"{Top}/b：c.txt"); // full-width colon: ":" on the server

        await Settle(10);

        Assert.Equal(["Move f1 - b:c.txt"], _actions.Calls);
        var entry = _state.GetByItem("f1")!;
        Assert.Equal($"{Top}/b：c.txt", entry.Path);
        Assert.Equal("b：c.txt", entry.LocalName);
        Assert.Equal("b:c.txt", entry.ServerName);
        Assert.DoesNotContain(_ph.Calls, c => c.StartsWith("Move", StringComparison.Ordinal)); // the echo moved nothing
        Assert.Equal("f1", _fs.Find($"{Top}/b：c.txt")!.PlaceholderId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renamed_file_still_follows_the_server(bool downloaded)
    {
        var file = Add(File("f1", Root, "alt.txt"));
        Start();
        if (downloaded) _fs.ReadText($"{Top}/alt.txt");
        Rename($"{Top}/alt.txt", $"{Top}/neu.txt");
        await Settle(3);
        Assert.Equal(["Move f1 - neu.txt"], _actions.Calls);

        RemoteEdit("f1");

        Assert.Equal(2, _state.GetByItem("f1")!.SyncedVersion);
        Assert.Equal("f1 v2", _fs.ReadText($"{Top}/neu.txt"));
        await Settle(20);
        Assert.Single(_actions.Calls);
    }

    [Fact]
    public async Task Online_only_file_not_marked_in_sync_is_marked_and_not_downloaded()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        _fs.Find($"{Top}/a.txt")!.InSync = false; // renamed under an earlier version

        await _processor.ScanAsync();
        await Settle(3);

        Assert.Empty(_actions.Calls);
        Assert.True(_fs.Find($"{Top}/a.txt")!.InSync);
        Assert.False(_fs.Find($"{Top}/a.txt")!.Hydrated);
    }

    [Fact]
    public async Task Edit_that_keeps_time_and_size_is_uploaded()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        var path = $"{Top}/a.txt";
        _fs.ReadText(path);
        _fs.UserWriteKeepingStamps(path, "local");
        _processor.Add(new LocalChange(LocalChangeKind.Changed, path));
        await Settle(3);

        Assert.Equal([$"Upload {path} f1 v1"], _actions.Calls);
        Assert.Equal([path], UnsyncedFiles.List(_fs, _state));
        _actions.Complete(_actions.Uploads[0], _view.Items["f1"] with { Version = 2, ContentEtag = "v2" });
        await Settle(20);
        Assert.True(_fs.Find(path)!.InSync);
        Assert.Equal("local", _fs.ReadText(path));
        Assert.Single(_actions.Calls);
        Assert.Empty(UnsyncedFiles.List(_fs, _state));
    }

    [Fact]
    public async Task Move_keeps_server_name()
    {
        Add(Folder("a", Root, "A"));
        Add(Folder("b", Root, "B"));
        Add(File("f1", "a", "x:y.txt"));
        Start();
        Open("a");
        Open("b");

        Rename($"{Top}/A/x：y.txt", $"{Top}/B/x：y.txt");

        await Settle(10);

        Assert.Equal(["Move f1 b -"], _actions.Calls);
        Assert.Equal("x:y.txt", _view.Items["f1"].Name);
        Assert.Equal($"{Top}/B/x：y.txt", _state.GetByItem("f1")!.Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Move_reported_as_delete_and_create_is_a_move(bool folder)
    {
        // Windows reports a move to another folder this way; only a rename within a folder is a rename event.
        Add(Folder("a", Root, "A"));
        Add(Folder("b", Root, "B"));
        Add(folder ? Folder("x1", "a", "x") : File("x1", "a", "x"));
        if (folder) Add(File("f1", "x1", "inhalt.txt"));
        Start();
        Open("a");
        Open("b");
        if (folder) Open("x1");

        _fs.UserRename($"{Top}/A/x", $"{Top}/B/x");
        _processor.Add(new LocalChange(LocalChangeKind.Deleted, $"{Top}/A/x"));
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/B/x"));
        await Settle(20);

        Assert.Equal(["Move x1 b -"], _actions.Calls);
        Assert.Equal($"{Top}/B/x", _state.GetByItem("x1")!.Path);
        if (folder) Assert.Equal($"{Top}/B/x/inhalt.txt", _state.GetByItem("f1")!.Path);
    }

    [Fact]
    public async Task Move_and_rename_before_the_round_is_one_move()
    {
        Add(Folder("b", Root, "B"));
        Add(File("f1", Root, "a.txt"));
        Start();
        Open("b");

        _fs.UserRename($"{Top}/a.txt", $"{Top}/B/a.txt");
        _processor.Add(new LocalChange(LocalChangeKind.Deleted, $"{Top}/a.txt"));
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/B/a.txt"));
        Rename($"{Top}/B/a.txt", $"{Top}/B/neu.txt");
        await Settle(20);

        Assert.Equal(["Move f1 b neu.txt"], _actions.Calls);
    }

    [Fact]
    public async Task Moves_and_renames_made_while_stopped_are_found_by_the_scan()
    {
        Add(Folder("d1", Root, "Docs"));
        Add(Folder("b", Root, "B"));
        // More than the limit for deletes: moved items are not missing.
        for (var i = 0; i <= LocalChangeProcessor.MassDeleteLimit; i++) Add(File($"f{i}", "d1", $"{i}.txt"));
        Add(File("g1", Root, "alt.txt"));
        Start();
        Open("d1");
        Open("b");
        _fs.UserRename($"{Top}/Docs", $"{Top}/B/Docs");
        _fs.UserRename($"{Top}/alt.txt", $"{Top}/neu.txt");

        await _processor.ScanAsync();
        await Settle(20);

        Assert.Equal(["Move d1 b -", "Move g1 - neu.txt"], _actions.Calls.Order(StringComparer.Ordinal));
        Assert.Equal($"{Top}/B/Docs/0.txt", _state.GetByItem("f0")!.Path);
        Assert.Empty(_problems);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Online_only_file_moved_over_a_synced_file_replaces_it_and_is_never_deleted(bool whileStopped)
    {
        _view.Items["d1"] = Folder("d1", Root, "Docs");
        _view.Items["f1"] = File("f1", Root, "a.txt", size: 7);
        _view.Items["f2"] = File("f2", "d1", "b.txt");
        Start();
        Open("d1");

        ReplaceBy($"{Top}/a.txt", $"{Top}/Docs/b.txt", report: !whileStopped);
        if (whileStopped)
        {
            Restart();
            await _processor.ScanAsync();
        }
        await Settle(20);

        // The content of f1 exists only on the server: it must not be deleted before (or instead of) the move.
        Assert.Equal(["Delete f2", "Move f1 d1 b.txt"], _actions.Calls);
        Assert.Equal($"{Top}/Docs/b.txt", _state.GetByItem("f1")!.Path);
        Assert.Null(_state.GetByItem("f2"));
        Assert.Equal("f1 v1", _fs.ReadText($"{Top}/Docs/b.txt"));
        Assert.Empty(_problems);
    }

    [Theory]
    [InlineData("Delete f2")]
    [InlineData("Move f1 - b.txt")]
    public async Task Online_only_file_moved_over_a_synced_file_offline_waits(string failing)
    {
        _view.Items["f1"] = File("f1", Root, "a.txt", size: 7);
        _view.Items["f2"] = File("f2", Root, "b.txt");
        Start();
        Write($"{Top}/b.txt", "edited", LocalChangeKind.Changed);
        await Settle(3);
        _actions.Calls.Clear();
        _actions.Fail = c => c == failing ? new SyncApiException(0, null, "offline", null, null) : null;

        ReplaceBy($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(20);
        Assert.DoesNotContain("Delete f1", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("Upload", StringComparison.Ordinal));

        _actions.Fail = null;
        await Settle(40);
        Assert.Equal("Move f1 - b.txt", _actions.Calls[^1]);
        Assert.DoesNotContain("Delete f1", _actions.Calls);
        Assert.Empty(_actions.Queued); // the edit of the replaced file is not uploaded any more
        Assert.Equal("f1 v1", _fs.ReadText($"{Top}/b.txt"));
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Online_only_file_moved_over_a_synced_file_goes_back_when_the_server_refuses()
    {
        _view.Items["f1"] = File("f1", Root, "a.txt", size: 7);
        _view.Items["f2"] = File("f2", Root, "b.txt");
        Start();
        _actions.Fail = c => c == "Delete f2" ? new SyncApiException(HttpStatusCode.Forbidden, null, "no", null, null) : null;

        ReplaceBy($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(20);

        Assert.Equal(["Delete f2"], _actions.Calls);
        Assert.Equal("f1 v1", _fs.ReadText($"{Top}/a.txt"));
        Assert.Equal("f2 v1", _fs.ReadText($"{Top}/b.txt"));
        Assert.Equal([new LocalProblem($"{Top}/a.txt", LocalProblemCodes.DeleteFailed)], _problems);
    }

    [Fact]
    public async Task Downloaded_file_moved_over_a_synced_file_is_a_new_version_of_it()
    {
        _view.Items["f1"] = File("f1", Root, "a.txt", size: 7);
        _view.Items["f2"] = File("f2", Root, "b.txt");
        Start();
        _fs.ReadText($"{Top}/a.txt");

        ReplaceBy($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(20);

        Assert.Equal([$"Upload {Top}/b.txt f2 v1", "Delete f1"], _actions.Calls);
    }

    [Fact]
    public async Task Move_into_new_folder_creates_it_and_moves()
    {
        Add(File("f1", Root, "a.txt"));
        Start();

        _fs.UserCreateFolder($"{Top}/Neu");
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/Neu"));
        Rename($"{Top}/a.txt", $"{Top}/Neu/a.txt");

        await Settle(10);

        Assert.Equal(["CreateFolder root Neu", "Move f1 n1 -"], _actions.Calls);
        Assert.Equal($"{Top}/Neu/a.txt", _state.GetByItem("f1")!.Path);
    }

    [Fact]
    public async Task Folder_rename_during_upload_adopts_at_new_path()
    {
        Add(Folder("d1", Root, "Alt"));
        Start();
        Open("d1");
        Write($"{Top}/Alt/neu.txt", "hallo");
        await Settle(2);
        var first = Assert.Single(_actions.Uploads);

        Rename($"{Top}/Alt", $"{Top}/Neu"); // while the upload runs (it already read the file)
        await Settle(2);

        // Queued again under the same key with the new path: the queue replaces a pending request or follows a
        // running one; never a second item.
        Assert.Equal([$"Upload {Top}/Alt/neu.txt", "Move d1 - Neu", $"Upload {Top}/Alt/neu.txt"], _actions.Calls);
        var second = _actions.Uploads[1];
        Assert.Equal(first with { LocalPath = $"C:/sync/{Top}/Neu/neu.txt" }, second);

        _actions.Complete(first, File("u1", "d1", "neu.txt", size: 5));
        await _processor.WhenIdleAsync();
        var node = _fs.Find($"{Top}/Neu/neu.txt")!;
        Assert.Equal("u1", node.PlaceholderId);
        Assert.True(node.InSync);
        Assert.Equal($"{Top}/Neu/neu.txt", _state.GetByItem("u1")!.Path);

        // The follower, pointed at the uploaded item by the queue.
        _actions.Complete(second with { ItemId = "u1", ParentId = "d1", Name = "neu.txt", BaseEtag = "v1" },
            File("u1", "d1", "neu.txt", size: 5) with { Version = 2, ContentEtag = "v2" });
        await Settle(20);
        Assert.Equal(3, _actions.Calls.Count);
        Assert.Equal([$"{Top}/Neu", $"{Top}/Neu/neu.txt"], _fs.All.Select(n => n.Path).Where(p => p.StartsWith($"{Top}/", StringComparison.Ordinal)));
        Assert.Empty(_state.Uploads());
    }

    [Fact]
    public async Task Rename_of_queued_new_file_rebuilds_its_request()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = Assert.Single(_actions.Uploads);

        Rename($"{Top}/neu.txt", $"{Top}/anders.txt");
        await Settle(10);
        Assert.Single(_actions.Uploads); // still queued: no second request (it could become a second item)

        // The request was running and created the item under the old name: the item follows the file.
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await Settle(3);
        Assert.Equal([$"Upload {Top}/neu.txt", "Move u1 - anders.txt"], _actions.Calls);
        Assert.Equal("anders.txt", _view.Items["u1"].Name);
        Assert.Equal("u1", _fs.Find($"{Top}/anders.txt")!.PlaceholderId);
        Assert.Null(_fs.Find($"{Top}/neu.txt"));
        Assert.Equal($"{Top}/anders.txt", _state.GetByItem("u1")!.Path);
        Assert.Equal("anders.txt", _state.GetByItem("u1")!.ServerName);
    }

    [Fact]
    public async Task Move_of_queued_new_file_into_other_folder_rebuilds_its_request()
    {
        Add(Folder("b", Root, "B"));
        Start();
        Open("b");
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);

        Rename($"{Top}/neu.txt", $"{Top}/B/neu.txt");
        await Settle(10);
        Assert.Single(_actions.Uploads);

        // Not started before the move: the queue dropped it (file gone) without a completion. Then it is queued
        // again from the file's new place (at the next poll, which backs off while the request stays queued).
        _actions.Queued.Clear();
        await Settle(LocalChangeProcessor.QueuedPollMax.TotalSeconds);
        Assert.Equal(new UploadRequest($"{Top}/B/neu.txt", null, "b", "neu.txt", $"C:/sync/{Top}/B/neu.txt", null), _actions.Uploads[1]);
        _actions.Complete(_actions.Uploads[1], File("u1", "b", "neu.txt", size: 5));
        await Settle(20);
        Assert.Equal(2, _actions.Calls.Count);
        Assert.Equal("u1", _fs.Find($"{Top}/B/neu.txt")!.PlaceholderId);
        Assert.Empty(_state.Uploads());
    }

    [Fact]
    public async Task Move_of_queued_new_file_into_read_only_space_stays_local()
    {
        _view.Spaces.Add(Space("team", TeamRoot, Team, canWrite: false));
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);

        var first = _actions.Uploads.Single();
        Rename($"{Top}/neu.txt", $"{Team}/neu.txt");
        await Settle(20);

        Assert.Single(_actions.Uploads);
        Assert.Equal([new LocalProblem($"{Team}/neu.txt", LocalProblemCodes.ReadOnly)], _problems);
        Assert.Empty(_state.Uploads());
        Assert.NotNull(_fs.Find($"{Team}/neu.txt"));

        // It was already running: the server copy appears at the old place, and the user is told why.
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await Settle(5);
        Assert.Equal("u1", _fs.Find($"{Top}/neu.txt")!.PlaceholderId);
        Assert.Equal(new LocalProblem($"{Team}/neu.txt", LocalProblemCodes.UploadedBeforeMove), _problems[^1]);
        Assert.Single(_actions.Uploads);
    }

    [Fact]
    public async Task Rename_after_upload_finished_in_queue_gives_one_item()
    {
        Add(Folder("b", Root, "B"));
        Start();
        Open("b");
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = _actions.Uploads.Single();

        // The queue finished the upload, its completion is still behind the round that sees the move.
        Rename($"{Top}/neu.txt", $"{Top}/B/anders.txt");
        _actions.Queued.Remove(first.Key);
        await Settle(2);
        Assert.Single(_actions.Uploads);
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await Settle(20);

        Assert.Equal([$"Upload {Top}/neu.txt", "Move u1 b anders.txt"], _actions.Calls);
        var item = Assert.Single(_view.Items.Values, i => !i.IsFolder);
        Assert.Equal(("b", "anders.txt"), (item.ParentId, item.Name));
        Assert.Equal("u1", _fs.Find($"{Top}/B/anders.txt")!.PlaceholderId);
        Assert.Null(_fs.Find($"{Top}/neu.txt"));
    }

    [Fact]
    public async Task Move_into_folder_whose_creation_failed_waits_and_keeps_the_name()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = _actions.Uploads.Single();
        var offline = true;
        _actions.Fail = call => offline && call.StartsWith("CreateFolder", StringComparison.Ordinal)
            ? new SyncApiException(0, null, "offline", null, null) : null;

        _fs.UserCreateFolder($"{Top}/Neu");
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/Neu"));
        Rename($"{Top}/neu.txt", $"{Top}/Neu/neu.txt");
        await Settle(3);
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await Settle(3);

        Assert.NotNull(_fs.Find($"{Top}/Neu/neu.txt")); // not renamed or moved back
        Assert.Equal("u1", _state.Get($"{Top}/Neu/neu.txt")!.ItemId);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("Move", StringComparison.Ordinal));

        offline = false;
        await Settle(LocalChangeProcessor.RetryDelay.TotalSeconds + 5);
        Assert.Contains("Move u1 n1 -", _actions.Calls);
        Assert.Equal("n1", _view.Items["u1"].ParentId);
        Assert.Single(_view.Items.Values, i => !i.IsFolder);
    }

    [Fact]
    public async Task Remote_edit_before_pending_move_keeps_the_users_name()
    {
        Add(Folder("b", Root, "B"));
        Start();
        Open("b");
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = _actions.Uploads.Single();
        Rename($"{Top}/neu.txt", $"{Top}/B/anders.txt");
        await Settle(3);

        // Adopted at the user's place; before the round that moves it, another device changes the content.
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();
        RemoteEdit("u1");
        Assert.NotNull(_fs.Find($"{Top}/B/anders.txt")); // not moved back to the server's place
        await Settle(5);

        Assert.Equal([$"Upload {Top}/neu.txt", "Move u1 b anders.txt"], _actions.Calls);
        Assert.Equal(("b", "anders.txt"), (_view.Items["u1"].ParentId, _view.Items["u1"].Name));
        Assert.NotNull(_fs.Find($"{Top}/B/anders.txt"));
        Assert.Null(_fs.Find($"{Top}/neu.txt"));
        Assert.Null(_fs.Find($"{Top}/B/neu.txt"));
        var entry = _state.GetByItem("u1")!;
        Assert.Equal(($"{Top}/B/anders.txt", "anders.txt", 2L), (entry.Path, entry.ServerName, entry.SyncedVersion));
        Assert.Empty(_state.PendingMoves());
    }

    [Fact]
    public async Task Remote_edit_while_move_waits_for_its_folder_keeps_the_place()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = _actions.Uploads.Single();
        var offline = true;
        _actions.Fail = call => offline && call.StartsWith("CreateFolder", StringComparison.Ordinal)
            ? new SyncApiException(0, null, "offline", null, null) : null;
        _fs.UserCreateFolder($"{Top}/Neu");
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/Neu"));
        Rename($"{Top}/neu.txt", $"{Top}/Neu/neu.txt");
        await Settle(3);
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await Settle(3);

        RemoteEdit("u1");
        await Settle(10);
        Assert.NotNull(_fs.Find($"{Top}/Neu/neu.txt")); // not moved back to the server's place
        Assert.Null(_fs.Find($"{Top}/neu.txt"));

        offline = false;
        await Settle(LocalChangeProcessor.RetryDelay.TotalSeconds + 5);
        Assert.Contains("Move u1 n1 -", _actions.Calls);
        Assert.Equal(("n1", "neu.txt", 2L), (_view.Items["u1"].ParentId, _view.Items["u1"].Name, _view.Items["u1"].Version));
        Assert.Equal($"{Top}/Neu/neu.txt", _state.GetByItem("u1")!.Path);
        Assert.Single(_view.Items.Values, i => !i.IsFolder);
        Assert.Empty(_state.PendingMoves());
    }

    [Fact]
    public async Task Rename_while_move_pending_moves_once_to_the_final_name()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = _actions.Uploads.Single();
        var offline = true;
        _actions.Fail = call => offline && call.StartsWith("CreateFolder", StringComparison.Ordinal)
            ? new SyncApiException(0, null, "offline", null, null) : null;
        _fs.UserCreateFolder($"{Top}/Neu");
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/Neu"));
        Rename($"{Top}/neu.txt", $"{Top}/Neu/neu.txt");
        await Settle(3);
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await Settle(3);

        Rename($"{Top}/Neu/neu.txt", $"{Top}/Neu/final.txt");
        await Settle(5);
        offline = false;
        await Settle(LocalChangeProcessor.RetryDelay.TotalSeconds + 5);

        Assert.Equal(["Move u1 n1 final.txt"], _actions.Calls.Where(c => c.StartsWith("Move", StringComparison.Ordinal)));
        Assert.Equal(("n1", "final.txt"), (_view.Items["u1"].ParentId, _view.Items["u1"].Name));
        Assert.Equal($"{Top}/Neu/final.txt", _state.GetByItem("u1")!.Path);
        Assert.Empty(_state.PendingMoves());
    }

    [Fact]
    public async Task Pending_move_survives_quick_delete_and_restore()
    {
        Add(Folder("b", Root, "B"));
        Start();
        Open("b");
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = _actions.Uploads.Single();
        Rename($"{Top}/neu.txt", $"{Top}/B/anders.txt");
        await Settle(3);
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();

        // Gone for a moment (a round sees it missing), back within the delete grace.
        Delete($"{Top}/B/anders.txt");
        await Settle(2.5);
        Write($"{Top}/B/anders.txt", "hallo");
        await Settle(10);

        Assert.Contains("Move u1 b anders.txt", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("Delete", StringComparison.Ordinal));
        Assert.Equal(("b", "anders.txt"), (_view.Items["u1"].ParentId, _view.Items["u1"].Name));
        Assert.Equal($"{Top}/B/anders.txt", _state.GetByItem("u1")!.Path);
        Assert.Empty(_state.PendingMoves());
    }

    [Fact]
    public async Task Pending_move_into_unopened_folder_survives_its_populate()
    {
        Add(Folder("c", Root, "C"));
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = _actions.Uploads.Single();
        Assert.False(_state.Get($"{Top}/C")!.Populated);
        Rename($"{Top}/neu.txt", $"{Top}/C/neu.txt");
        await Settle(3);
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();

        Open("c"); // before the move is sent: the server lists nothing in C
        Assert.NotNull(_fs.Find($"{Top}/C/neu.txt"));
        await Settle(5);

        Assert.Equal([$"Upload {Top}/neu.txt", "Move u1 c -"], _actions.Calls);
        Assert.NotNull(_fs.Find($"{Top}/C/neu.txt"));
        Assert.Equal($"{Top}/C/neu.txt", _state.GetByItem("u1")!.Path);
        Assert.Equal("c", _view.Items["u1"].ParentId);
    }

    [Fact]
    public async Task Remote_rename_overridden_by_pending_move_is_reported()
    {
        Add(Folder("b", Root, "B"));
        Start();
        Open("b");
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = _actions.Uploads.Single();
        Rename($"{Top}/neu.txt", $"{Top}/B/anders.txt");
        await Settle(3);
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();

        // Another device renames the item before the local move is sent: the local move wins, and that is told.
        var old = _view.Items["u1"];
        var renamed = old with { Name = "fremd.txt" };
        _view.Items["u1"] = renamed;
        _engine.OnRemoteChanged([new ItemChange(old, renamed)]);
        await Settle(5);

        Assert.Equal("Move u1 b anders.txt", _actions.Calls[^1]);
        Assert.NotNull(_fs.Find($"{Top}/B/anders.txt"));
        Assert.Equal([new LocalProblem($"{Top}/B/anders.txt", LocalProblemCodes.LocalMoveWins)], _problems);
    }

    [Fact]
    public async Task Dropped_request_moved_to_read_only_space_is_not_reported_later()
    {
        _view.Spaces.Add(Space("team", TeamRoot, Team, canWrite: false));
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        Rename($"{Top}/neu.txt", $"{Team}/neu.txt");
        await Settle(3);
        Assert.Equal([new LocalProblem($"{Team}/neu.txt", LocalProblemCodes.ReadOnly)], _problems);

        // It had not started: the queue dropped it without a completion.
        _actions.Queued.Clear();
        await Settle(20);

        // A new file under the old name; the queue read it after one more edit (another size than recorded).
        Write($"{Top}/neu.txt", "neu!");
        await Settle(2);
        var second = _actions.Uploads[^1];
        Assert.Equal($"{Top}/neu.txt", second.Key);
        _actions.Complete(second, File("u2", Root, "neu.txt", size: 7));
        await Settle(5);

        Assert.DoesNotContain(_problems, p => p.Code == LocalProblemCodes.UploadedBeforeMove);
        Assert.Equal($"{Top}/neu.txt", _state.GetByItem("u2")!.Path);
    }

    [Fact]
    public async Task Queued_request_of_moved_file_is_polled_with_backoff()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = _actions.Uploads.Single();
        Rename($"{Top}/neu.txt", $"{Top}/anders.txt");
        var before = _actions.IsQueuedCalls;

        await Settle(150); // blocked or backed off in the queue
        Assert.InRange(_actions.IsQueuedCalls - before, 1, 6); // 5, 10, 20, 40, 60 s apart (not every 5 s)
        Assert.Single(_actions.Uploads);

        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await Settle(5);
        Assert.Equal([$"Upload {Top}/neu.txt", "Move u1 - anders.txt"], _actions.Calls);
    }

    [Fact]
    public async Task Move_into_ignored_folder_stays_held_after_60s()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        _fs.UserCreateFolder($"{Top}/$RECYCLE.BIN");

        Rename($"{Top}/a.txt", $"{Top}/$RECYCLE.BIN/a.txt");
        await Settle(70);

        Assert.Empty(_actions.Calls);
        Assert.NotNull(_fs.Find($"{Top}/$RECYCLE.BIN/a.txt")); // not undone
        Assert.Equal([new LocalProblem($"{Top}/$RECYCLE.BIN/a.txt", LocalProblemCodes.IgnoredName)], _problems);
        Assert.Equal($"{Top}/a.txt", _state.GetByItem("f1")!.Path);
    }

    [Fact]
    public async Task Startup_requeues_uploads_the_queue_no_longer_holds()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        _actions.Queued.Clear(); // the completion was lost (crash between upload and callback)

        Restart();
        await Settle(5);

        Assert.Equal([$"Upload {Top}/neu.txt", $"Upload {Top}/neu.txt"], _actions.Calls);
        Assert.Single(_state.Uploads());
    }

    [Fact]
    public async Task Folder_named_with_8_hex_digits_syncs()
    {
        Add(Folder("d1", Root, "Alt"));
        Start();

        _fs.UserCreateFolder($"{Top}/20261130");
        Write($"{Top}/20261130/a.txt", "a");
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/20261130"));
        Rename($"{Top}/Alt", $"{Top}/ABCDEF01");
        await Settle(10);

        Assert.Equal(["CreateFolder root 20261130", "Move d1 - ABCDEF01", $"Upload {Top}/20261130/a.txt"], _actions.Calls.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task File_renamed_to_8_hex_is_released_after_60s()
    {
        Add(File("f1", Root, "bericht.txt"));
        Add(File("f2", Root, "notiz.txt"));
        Start();

        Rename($"{Top}/bericht.txt", $"{Top}/A1B2C3D4");
        Rename($"{Top}/notiz.txt", $"{Top}/Thumbs.db"); // a name the server never accepts
        await Settle(50);
        Assert.Empty(_actions.Calls); // a save could still be in progress
        Assert.Empty(_problems);

        await Settle(20);

        Assert.Equal(["Move f1 - A1B2C3D4"], _actions.Calls);
        Assert.Equal($"{Top}/A1B2C3D4", _state.GetByItem("f1")!.Path);
        Assert.Equal([new LocalProblem($"{Top}/Thumbs.db", LocalProblemCodes.IgnoredName)], _problems);
        Assert.Equal($"{Top}/notiz.txt", _state.GetByItem("f2")!.Path); // not deleted on the server
        await Settle(120);
        Assert.Single(_actions.Calls);
        Assert.Single(_problems);
    }

    [Fact]
    public async Task New_file_changed_during_upload_is_not_marked_in_sync()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var request = Assert.Single(_actions.Uploads);
        _fs.UserWrite($"{Top}/neu.txt", "hallo, länger"); // written again while uploading (event follows)

        _actions.Complete(request, File("u1", Root, "neu.txt", size: 5));
        await _processor.WhenIdleAsync();

        var node = _fs.Find($"{Top}/neu.txt")!;
        Assert.False(node.InSync);
        Assert.Null(node.PlaceholderId); // not converted: Windows may not take it for synced
        var entry = _state.GetByItem("u1")!;
        Assert.Equal(-1, entry.LocalSize); // dirty

        await Settle(3);
        Assert.Equal($"Upload {Top}/neu.txt u1 v1", _actions.Calls[^1]);
        _actions.Complete(_actions.Uploads[^1], File("u1", Root, "neu.txt", size: node.Size) with { Version = 2 });
        await _processor.WhenIdleAsync();
        Assert.Equal("u1", node.PlaceholderId);
        Assert.True(node.InSync);
    }

    [Fact]
    public async Task Restart_between_enqueue_and_completion_uploads_once()
    {
        Add(File("f1", Root, "alt.txt"));
        Start();
        Write($"{Top}/neu.txt", "hallo");
        Write($"{Top}/alt.txt", "geändert", LocalChangeKind.Changed);
        await Settle(2);
        Assert.Equal(2, _actions.Uploads.Count);

        Restart();
        await _processor.ScanAsync();
        await Settle(5);
        Assert.Equal(2, _actions.Calls.Count); // the queued state is known: nothing again

        // The queue (persistent) completes both after the restart.
        _actions.Complete(_actions.Uploads.Single(u => u.ItemId is null), File("u1", Root, "neu.txt", size: 5));
        _actions.Complete(_actions.Uploads.Single(u => u.ItemId == "f1"), File("f1", Root, "alt.txt", size: 9) with { Version = 2 });
        await Settle(20);

        Assert.Equal(2, _actions.Calls.Count);
        Assert.True(_fs.Find($"{Top}/neu.txt")!.InSync);
        Assert.True(_fs.Find($"{Top}/alt.txt")!.InSync);
        Assert.Single(_fs.All, n => n.PlaceholderId == "u1");
        Assert.Empty(_state.Uploads());
    }

    [Fact]
    public async Task Deleting_a_folder_forgets_its_queued_uploads()
    {
        Add(Folder("d1", Root, "Ordner"));
        Start();
        Open("d1");
        Write($"{Top}/Ordner/neu.txt", "x");
        await Settle(2);
        Assert.Single(_state.Uploads());

        Delete($"{Top}/Ordner");
        await Settle(10);

        Assert.Contains("Delete d1", _actions.Calls);
        Assert.Empty(_state.Uploads());
        // The claim is gone: a remote item of that name in a folder of that path is placed again.
        _fs.UserCreateFolder($"{Top}/Ordner");
        _actions.Calls.Clear();
        await _processor.ScanAsync();
        Assert.Equal(["CreateFolder root Ordner"], _actions.Calls);
    }

    [Fact]
    public async Task Failed_move_is_retried_and_never_deletes()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        var offline = true;
        _actions.Fail = call => offline && call.StartsWith("Move", StringComparison.Ordinal)
            ? new SyncApiException(0, null, "offline", null, null) : null;

        Rename($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(20);
        Assert.Equal(["Move f1 - b.txt"], _actions.Calls);
        Assert.Equal($"{Top}/a.txt", _state.GetByItem("f1")!.Path);

        offline = false;
        await Settle(LocalChangeProcessor.RetryDelay.TotalSeconds + 5);

        Assert.Equal(["Move f1 - b.txt", "Move f1 - b.txt"], _actions.Calls);
        Assert.Equal($"{Top}/b.txt", _state.GetByItem("f1")!.Path);
    }

    [Fact]
    public async Task Rename_rejected_by_server_is_undone()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        _actions.Fail = call => call.StartsWith("Move", StringComparison.Ordinal)
            ? new SyncApiException(HttpStatusCode.Conflict, SyncErrorCodes.NameConflict, "taken", null, null) : null;

        Rename($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(20);

        Assert.NotNull(_fs.Find($"{Top}/a.txt"));
        Assert.Null(_fs.Find($"{Top}/b.txt"));
        Assert.Equal($"{Top}/a.txt", _state.GetByItem("f1")!.Path);
        Assert.Equal([new LocalProblem($"{Top}/a.txt", LocalProblemCodes.NameConflict)], _problems);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("Delete", StringComparison.Ordinal));
    }

    // ----- forbidden actions -----

    [Fact]
    public async Task Rename_space_folder_is_denied_and_reverted()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        Assert.Equal(LocalActionDecision.Deny(LocalProblemCodes.SpaceFolder), _processor.Policy.CanRename(Top, "Anders"));
        Assert.Equal(LocalActionDecision.Deny(LocalProblemCodes.SpaceFolder), _processor.Policy.CanRename(Top, null));
        Assert.Equal(LocalActionDecision.Deny(LocalProblemCodes.SpaceFolder), _processor.Policy.CanDelete(Top));
        Assert.True(_processor.Policy.CanRename($"{Top}/a.txt", $"{Top}/b.txt").Allowed);
        Assert.True(_processor.Policy.CanDelete($"{Top}/a.txt").Allowed);

        // Landed on disk anyway: moved back.
        Rename(Top, "Anders");
        await Settle(10);

        Assert.Empty(_actions.Calls);
        Assert.NotNull(_fs.Find($"{Top}/a.txt"));
        Assert.Null(_fs.Find("Anders"));
        Assert.Equal([new LocalProblem(Top, LocalProblemCodes.SpaceFolder)], _problems);
    }

    [Fact]
    public async Task Deleted_space_folder_is_restored()
    {
        Add(File("f1", Root, "a.txt"));
        Start();

        Delete(Top);
        await Settle(10);

        Assert.Empty(_actions.Calls);
        Assert.Equal(Root, _fs.Find(Top)!.PlaceholderId);
        Assert.Equal(Root, _state.Get(Top)!.ItemId);
        Assert.Equal([new LocalProblem(Top, LocalProblemCodes.SpaceFolder)], _problems);
    }

    [Fact]
    public async Task File_in_read_only_space_stays_local_and_reports()
    {
        _view.Spaces.Add(Space("team", TeamRoot, Team, canWrite: false));
        Add(File("t1", TeamRoot, "plan.txt", space: "team"));
        Add(File("f1", Root, "a.txt"));
        Start();
        var policy = _processor.Policy;
        Assert.Equal(LocalProblemCodes.ReadOnly, policy.CanDelete($"{Team}/plan.txt").Reason);
        Assert.Equal(LocalProblemCodes.ReadOnly, policy.CanRename($"{Team}/plan.txt", $"{Team}/p.txt").Reason);
        Assert.Equal(LocalProblemCodes.ReadOnly, policy.CanRename($"{Top}/a.txt", $"{Team}/a.txt").Reason);
        Assert.Equal(LocalProblemCodes.ReadOnly, policy.CanWrite($"{Team}/neu.txt").Reason);

        Write($"{Team}/neu.txt", "lokal");
        Write($"{Team}/plan.txt", "geändert", LocalChangeKind.Changed);
        await Settle(10);

        Assert.Empty(_actions.Calls);
        Assert.Equal("lokal", _fs.ReadText($"{Team}/neu.txt"));
        Assert.Equal("geändert", _fs.ReadText($"{Team}/plan.txt"));
        Assert.Equal(
            [new LocalProblem($"{Team}/neu.txt", LocalProblemCodes.ReadOnly), new LocalProblem($"{Team}/plan.txt", LocalProblemCodes.ReadOnly)],
            _problems.OrderBy(p => p.Path, StringComparer.Ordinal));

        // A deleted read-only file comes back.
        Delete($"{Team}/plan.txt");
        await Settle(10);
        Assert.Equal("t1", _fs.Find($"{Team}/plan.txt")!.PlaceholderId);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public async Task File_at_account_level_stays_local_and_reports()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        Assert.Equal(LocalProblemCodes.AccountLevel, _processor.Policy.CanRename($"{Top}/a.txt", "a.txt").Reason);
        Assert.Equal(LocalProblemCodes.AccountLevel, _processor.Policy.CanWrite("x.txt").Reason);

        Write("notiz.txt", "lokal");
        _fs.UserCreateFolder("Ordner");
        _fs.UserWrite("Ordner/b.txt", "b");
        _processor.Add(new LocalChange(LocalChangeKind.Created, "Ordner"));
        Rename($"{Top}/a.txt", "a.txt"); // moved to the account level anyway: moved back
        await Settle(10);

        Assert.Empty(_actions.Calls);
        Assert.NotNull(_fs.Find("notiz.txt"));
        Assert.NotNull(_fs.Find($"{Top}/a.txt"));
        Assert.Equal(
            [new LocalProblem($"{Top}/a.txt", LocalProblemCodes.AccountLevel), new LocalProblem("Ordner", LocalProblemCodes.AccountLevel),
             new LocalProblem("notiz.txt", LocalProblemCodes.AccountLevel)],
            _problems.OrderBy(p => p.Path, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Ignored_and_temporary_files_are_never_uploaded()
    {
        Start();
        string[] names =
        [
            "Thumbs.db", "desktop.ini", "~$Bericht.docx", "~WRL0001.tmp", ".~lock.Liste.ods#", "notes.txt~",
            ".goutputstream-XY12", "lu12ab.tmp", "._notes.txt",
        ];
        foreach (var name in names) Write($"{Top}/{name}", "x");
        _fs.UserCreateFolder($"{Top}/@eaDir");
        Write($"{Top}/@eaDir/thumb.jpg", "x");

        await Settle(10);
        await _processor.ScanAsync();
        await Settle(10);

        Assert.Empty(_actions.Calls);
        Assert.Empty(_problems);
    }

    [Theory]
    [InlineData("20261130")]
    [InlineData("DEADBEEF.tmp")]
    [InlineData("notes~")]
    [InlineData("lu12ab.tmp")]
    public async Task New_file_with_a_scratch_name_is_uploaded_once_it_stays_unchanged_for_60s(string name)
    {
        Start();
        var path = $"{Top}/{name}";
        Write(path, "Notiz");
        await Settle(50);
        Assert.Empty(_actions.Calls); // could be a save in progress
        Write(path, "Notiz, länger", LocalChangeKind.Changed);
        await Settle(50);
        Assert.Empty(_actions.Calls); // written meanwhile: waits anew

        await Settle(20);
        Assert.Equal([$"Upload {path}"], _actions.Calls);
        _actions.Complete(_actions.Uploads.Single(), File("u1", Root, name, size: _fs.Find(path)!.Size));
        await Settle(130);

        Assert.Equal("u1", _fs.Find(path)!.PlaceholderId);
        Assert.Single(_actions.Calls);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Scratch_file_that_goes_away_is_never_uploaded()
    {
        Start();
        Write($"{Top}/A1B2C3D4", "halb");
        await Settle(10);
        Delete($"{Top}/A1B2C3D4");
        await Settle(120);

        Assert.Empty(_actions.Calls);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Files_that_only_programs_name_are_never_uploaded()
    {
        Start();
        foreach (var name in new[] { "~WRD0000.tmp", ".goutputstream-XY12", "~$a.docx", "Thumbs.db" }) Write($"{Top}/{name}", "x");
        await Settle(120);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public async Task Folder_with_a_backup_name_is_uploaded_with_its_content()
    {
        Start();
        _fs.UserCreateFolder($"{Top}/backup~");
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/backup~"));
        Write($"{Top}/backup~/a.txt", "x");
        await Settle(70);

        Assert.Equal([$"CreateFolder {Root} backup~", $"Upload {Top}/backup~/a.txt"], _actions.Calls);
    }

    [Fact]
    public async Task Scratch_name_in_a_renamed_folder_is_uploaded_from_its_new_place()
    {
        Add(Folder("d1", Root, "A"));
        Start();
        Open("d1");
        Write($"{Top}/A/20261130", "Notiz");
        await Settle(10);

        Rename($"{Top}/A", $"{Top}/B");
        await Settle(70);

        Assert.Equal($"C:/sync/{Top}/B/20261130", Assert.Single(_actions.Uploads).LocalPath);
    }

    [Fact]
    public async Task Unsynced_files_include_every_file_the_server_does_not_have()
    {
        Add(File("f1", Root, "gleich.txt"));
        Add(File("f2", Root, "geändert.txt"));
        Start();
        Write($"{Top}/geändert.txt", "neu", LocalChangeKind.Changed);
        _fs.UserCreateFolder($"{Top}/backup~");
        foreach (var name in new[] { "20261130", "DEADBEEF.tmp", "notes~", "lu12ab.tmp", "~WRD0000.tmp", "backup~/a.txt", "Thumbs.db", "~$a.docx" })
            Write($"{Top}/{name}", "x");
        await _processor.WhenIdleAsync(); // nothing evaluated yet

        Assert.Equal(
            new[] { "20261130", "DEADBEEF.tmp", "backup~/a.txt", "geändert.txt", "lu12ab.tmp", "notes~", "~WRD0000.tmp" }.Select(n => $"{Top}/{n}"),
            UnsyncedFiles.List(_fs, _state));
    }

    // ----- names that differ from the stored ones in case (NTFS does not tell them apart) -----

    [Fact]
    public void Policy_protects_items_whose_name_differs_in_case()
    {
        _view.Spaces.Add(Space("team", TeamRoot, "Übersicht", canWrite: false));
        Add(Folder("d1", TeamRoot, "Pläne") with { SpaceId = "team" });
        Add(File("f1", "d1", "a.txt") with { SpaceId = "team" });
        Add(File("f2", Root, "b.txt"));
        Start();
        Open(TeamRoot);
        Open("d1");
        var policy = new LocalPolicy(_state, _view);

        Assert.Equal(LocalProblemCodes.SpaceFolder, policy.CanDelete("übersicht").Reason);
        Assert.Equal(LocalProblemCodes.SpaceFolder, policy.CanRename("ÜBERSICHT", "Übersicht/x").Reason);
        Assert.Equal(LocalProblemCodes.ReadOnly, policy.CanDelete("übersicht/PLÄNE/A.txt").Reason);
        Assert.Equal(LocalProblemCodes.ReadOnly, policy.CanRename("Übersicht/pläne/a.txt", $"{Top}/a.txt").Reason);
        Assert.Equal(LocalProblemCodes.ReadOnly, policy.CanWrite("übersicht/neu.txt").Reason);
        Assert.True(policy.CanWrite($"{Top.ToUpperInvariant()}/neu.txt").Allowed);
        Assert.True(policy.CanDelete($"{Top.ToUpperInvariant()}/B.TXT").Allowed);
        Assert.True(policy.CanDelete("Übersicht/Pläne/c.txt").Allowed); // not tracked
    }

    [Fact]
    public void Entry_with_exactly_the_path_wins_over_one_that_differs_in_case()
    {
        var a = new StateEntry("Docs/a.txt", "f1", "a.txt", "a.txt", false, 1, 1, 1, false);
        _state.Upsert(a);
        _state.Upsert(a with { Path = "Docs/A.txt", ItemId = "f2", LocalName = "A.txt" });

        Assert.Equal("f1", _state.Find("Docs/a.txt")!.ItemId);
        Assert.Equal("f2", _state.Find("Docs/A.txt")!.ItemId);
        Assert.Null(_state.Get("docs/a.txt")); // stored paths stay case-sensitive
        Assert.NotNull(_state.Find("docs/a.txt"));
        Assert.Null(_state.Find("docs/b.txt"));
        Assert.Null(_state.Find("docs"));
    }

    [Fact]
    public void Synced_file_whose_name_differs_in_case_is_not_unsynced()
    {
        Add(File("f1", Root, "Straße.txt"));
        Start();
        _fs.ReadText($"{Top}/Straße.txt"); // downloaded
        _fs.UserRename($"{Top}/Straße.txt", $"{Top}/STRAßE.txt");
        var node = _fs.Find($"{Top}/STRAßE.txt")!;
        node.InSync = true;

        Assert.Empty(UnsyncedFiles.List(_fs, _state));
        node.InSync = false;
        Assert.Equal([$"{Top}/STRAßE.txt"], UnsyncedFiles.List(_fs, _state));
    }

    // ----- conflicts -----

    [Fact]
    public async Task Conflict_result_reloads_original()
    {
        Add(File("f1", Root, "notiz.txt"));
        Start();
        Write($"{Top}/notiz.txt", "meine Fassung", LocalChangeKind.Changed);
        await Settle(2);
        var request = Assert.Single(_actions.Uploads);

        // Changed elsewhere meanwhile: the local content went to a conflict copy, the item is at v2.
        var server = File("f1", Root, "notiz.txt", size: 20) with { Version = 2, ModifiedAt = T0.AddHours(1) };
        var copy = File("c1", Root, "notiz (Konflikt PC 2026-11-01 13-00).txt", size: 13);
        _actions.Complete(request, server, copy);
        await _processor.WhenIdleAsync();

        var node = _fs.Find($"{Top}/notiz.txt")!;
        Assert.False(node.Hydrated);
        Assert.True(node.InSync);
        Assert.Equal(20, node.Size);
        Assert.Equal(2, _state.GetByItem("f1")!.SyncedVersion);
        Assert.Equal("f1 v2", _fs.ReadText($"{Top}/notiz.txt"));
        Assert.Equal("c1", _fs.Find($"{Top}/notiz (Konflikt PC 2026-11-01 13-00).txt")!.PlaceholderId);
        await Settle(20);
        Assert.Single(_actions.Calls);
    }

    [Fact]
    public async Task Conflict_reload_keeps_a_save_made_at_that_moment()
    {
        Add(File("f1", Root, "notiz.txt"));
        Start();
        Write($"{Top}/notiz.txt", "meine Fassung", LocalChangeKind.Changed);
        await Settle(2);
        var request = Assert.Single(_actions.Uploads);
        // The user saves again between the engine's stamp check and the dehydration.
        _ph.DuringReload = path => _fs.UserWrite(path, "noch neuer");

        var server = File("f1", Root, "notiz.txt", size: 20) with { Version = 2, ModifiedAt = T0.AddHours(1) };
        var copy = File("c1", Root, "notiz (Konflikt PC 2026-11-01 13-00).txt", size: 13);
        _actions.Complete(request, server, copy);
        await _processor.WhenIdleAsync();

        Assert.Contains($"Reload {Top}/notiz.txt refused", _ph.Calls);
        var node = _fs.Find($"{Top}/notiz.txt")!;
        Assert.True(node.Hydrated);
        Assert.Equal("noch neuer", _fs.ReadText($"{Top}/notiz.txt"));
        Assert.Equal(2, _state.GetByItem("f1")!.SyncedVersion); // dirty against v2: uploaded on top
    }

    [Theory]
    [InlineData(true)] // the queue knew the newer save when the first upload ended
    [InlineData(false)] // it was queued just after that, before the result was handled
    public async Task Conflict_of_an_older_save_keeps_the_newer_one_of_the_same_size(bool superseded)
    {
        Add(File("f1", Root, "notiz.txt"));
        Start();
        Write($"{Top}/notiz.txt", "Fassung 1", LocalChangeKind.Changed);
        await Settle(2);
        var firstMtime = _fs.Find($"{Top}/notiz.txt")!.Mtime;
        Write($"{Top}/notiz.txt", "Fassung 2", LocalChangeKind.Changed);
        await Settle(2);
        Assert.Equal(2, _actions.Uploads.Count);

        var server = File("f1", Root, "notiz.txt", size: 20) with { Version = 2, ModifiedAt = T0.AddHours(1) };
        var copy = File("c1", Root, "notiz (Konflikt PC 2026-11-01 13-00).txt", size: 9);
        _actions.Complete(_actions.Uploads[0], server, copy, superseded, firstMtime);
        await _processor.WhenIdleAsync();

        var node = _fs.Find($"{Top}/notiz.txt")!;
        Assert.DoesNotContain(_ph.Calls, c => c.StartsWith("Reload", StringComparison.Ordinal));
        Assert.Equal("Fassung 2", _fs.ReadText($"{Top}/notiz.txt"));
        Assert.False(node.InSync);
        await Settle(20);
        Assert.Equal(2, _actions.Uploads.Count); // the newer request is still tracked, not queued again

        // The newer save runs into its own conflict: now the server's version is loaded.
        var copy2 = File("c2", Root, "notiz (Konflikt PC 2026-11-01 13-01).txt", size: 9);
        _actions.Complete(_actions.Uploads[1], server, copy2, uploadedMtime: node.Mtime);
        await _processor.WhenIdleAsync();
        Assert.Equal("f1 v2", _fs.ReadText($"{Top}/notiz.txt"));
        Assert.True(node.InSync);
        await Settle(20);
        Assert.Equal(2, _actions.Uploads.Count);
    }

    [Fact]
    public async Task Superseded_conflict_without_a_newer_request_uploads_the_file_again_on_its_old_base()
    {
        Add(File("f1", Root, "notiz.txt"));
        Start();
        Write($"{Top}/notiz.txt", "Fassung 1", LocalChangeKind.Changed);
        await Settle(2);

        var server = File("f1", Root, "notiz.txt", size: 20) with { Version = 2, ModifiedAt = T0.AddHours(1) };
        var copy = File("c1", Root, "notiz (Konflikt PC 2026-11-01 13-00).txt", size: 9);
        _actions.Complete(_actions.Uploads[0], server, copy, superseded: true);
        await Settle(5);

        Assert.Equal("Fassung 1", _fs.ReadText($"{Top}/notiz.txt"));
        Assert.Equal([$"Upload {Top}/notiz.txt f1 v1", $"Upload {Top}/notiz.txt f1 v1"], _actions.Calls);
    }

    [Fact]
    public async Task Upload_of_an_older_save_does_not_mark_a_newer_one_of_the_same_size_as_uploaded()
    {
        Add(File("f1", Root, "notiz.txt"));
        Start();
        Write($"{Top}/notiz.txt", "Fassung 1", LocalChangeKind.Changed);
        await Settle(2);
        var firstMtime = _fs.Find($"{Top}/notiz.txt")!.Mtime;
        Write($"{Top}/notiz.txt", "Fassung 2", LocalChangeKind.Changed);
        await Settle(2);

        _actions.Complete(_actions.Uploads[0], File("f1", Root, "notiz.txt", size: 9) with { Version = 2 }, superseded: true,
            uploadedMtime: firstMtime);
        await _processor.WhenIdleAsync();

        var node = _fs.Find($"{Top}/notiz.txt")!;
        Assert.False(node.InSync);
        Assert.NotEqual(node.Mtime, _state.GetByItem("f1")!.LocalMtime);
        Assert.Equal("Fassung 2", _fs.ReadText($"{Top}/notiz.txt"));
    }

    // ----- startup scan -----

    [Fact]
    public async Task Startup_scan_finds_offline_edits()
    {
        Add(Folder("d1", Root, "Docs"));
        Add(Folder("d2", Root, "Archiv")); // never opened: not enumerated
        Add(File("f1", "d1", "edit.txt"));
        Add(File("f2", "d1", "weg.txt"));
        Add(File("f3", "d1", "gleich.txt"));
        Start();
        Open("d1");

        // While the app was not running:
        _fs.UserWrite($"{Top}/Docs/edit.txt", "offline geändert");
        _fs.UserDelete($"{Top}/Docs/weg.txt");
        _fs.UserWrite($"{Top}/Docs/neu.txt", "neu");
        _fs.UserCreateFolder($"{Top}/Docs/Neuer Ordner");

        await _processor.ScanAsync();
        Assert.Equal(
            ["CreateFolder d1 Neuer Ordner", $"Upload {Top}/Docs/edit.txt f1 v1", $"Upload {Top}/Docs/neu.txt"],
            _actions.Calls.Order(StringComparer.Ordinal));

        await Settle(10);
        Assert.Contains("Delete f2", _actions.Calls);
        Assert.Equal(4, _actions.Calls.Count);
    }

    [Fact]
    public async Task Unreadable_items_are_not_deleted_and_are_synced_once_readable()
    {
        _view.Items["d1"] = Folder("d1", Root, "Docs");
        _view.Items["f1"] = File("f1", "d1", "a.txt");
        _view.Items["f2"] = File("f2", Root, "b.txt");
        Start();
        Open("d1");
        _fs.UserWrite($"{Top}/Docs/a.txt", "edited");
        _fs.Denied.Add($"{Top}/Docs");
        _fs.Denied.Add($"{Top}/b.txt");

        await _processor.ScanAsync();
        _processor.Add(new LocalChange(LocalChangeKind.Deleted, $"{Top}/b.txt"));
        await Settle(70);

        Assert.Empty(_actions.Calls);
        Assert.NotNull(_state.GetByItem("f1"));
        Assert.Equal([new LocalProblem($"{Top}/Docs", LocalProblemCodes.Unreadable), new LocalProblem($"{Top}/b.txt", LocalProblemCodes.Unreadable)],
            _problems.OrderBy(p => p.Path, StringComparer.Ordinal));

        var resolved = new List<LocalProblem>();
        _processor.ProblemResolved += resolved.Add;
        _fs.Denied.Clear();
        await Settle(LocalChangeProcessor.RetryDelay.TotalSeconds + 1);

        Assert.Equal([$"Upload {Top}/Docs/a.txt f1 v1"], _actions.Calls);
        Assert.Equal(_problems.Order(Comparer<LocalProblem>.Create((a, b) => string.CompareOrdinal(a.Path, b.Path))),
            resolved.Order(Comparer<LocalProblem>.Create((a, b) => string.CompareOrdinal(a.Path, b.Path))));
    }

    [Fact]
    public async Task Rename_to_an_unreadable_place_waits_and_deletes_nothing()
    {
        _view.Items["f1"] = File("f1", Root, "a.txt");
        Start();
        _fs.Denied.Add($"{Top}/b.txt");
        Rename($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(70);
        Assert.Empty(_actions.Calls);

        _fs.Denied.Clear();
        await Settle(LocalChangeProcessor.RetryDelay.TotalSeconds + 1);
        Assert.Equal(["Move f1 - b.txt"], _actions.Calls);
    }

    [Fact]
    public async Task Scan_does_not_hold_the_engine_while_it_lists_folders()
    {
        Start();
        var free = new List<bool>();
        _fs.Listing = _ => free.Add(Task.Run(() => _engine.OnRemoteChanged([])).Wait(TimeSpan.FromSeconds(1)));

        var scan = _processor.ScanAsync();
        _fs.Listing = null;
        await scan;

        Assert.NotEmpty(free);
        Assert.DoesNotContain(false, free);
    }

    [Fact]
    public async Task Scan_finds_new_files_in_a_folder_that_is_renamed_meanwhile()
    {
        var folder = Add(Folder("d1", Root, "z"));
        Add(File("f1", "d1", "a.txt"));
        Start();
        Open("d1");
        _fs.UserWrite($"{Top}/z/new.txt", "new");
        _fs.Listing = path =>
        {
            if (path != $"{Top}/z") return;
            _fs.Listing = null;
            _engine.OnRemoteChanged([new ItemChange(folder, Add(folder with { Name = "b" }))]);
        };

        await _processor.ScanAsync();
        await Settle(5);

        Assert.Equal([$"Upload {Top}/b/new.txt"], _actions.Calls);
    }

    [Fact]
    public async Task Startup_scan_goes_on_after_a_folder_that_cannot_be_listed()
    {
        _view.Items["d1"] = Folder("d1", Root, "Docs");
        _view.Items["f1"] = File("f1", "d1", "a.txt");
        _view.Items["f2"] = File("f2", Root, "z.txt");
        Start();
        Open("d1");
        _fs.UserWrite($"{Top}/Docs/new.txt", "new");
        _fs.UserWrite($"{Top}/z.txt", "edited");
        _fs.Unlistable.Add($"{Top}/Docs");

        await _processor.ScanAsync();
        await Settle(5);

        Assert.Equal([$"Upload {Top}/z.txt f2 v1"], _actions.Calls);
        Assert.Equal([new LocalProblem($"{Top}/Docs", LocalProblemCodes.Unreadable)], _problems);

        _fs.Unlistable.Clear();
        await Settle(LocalChangeProcessor.RetryDelay.TotalSeconds + 1);
        Assert.Equal($"Upload {Top}/Docs/new.txt", _actions.Calls[^1]);
    }

    [Fact]
    public async Task Root_registered_again_restores_missing_items_and_deletes_nothing_on_the_server()
    {
        Add(Folder("d1", Root, "Docs"));
        Add(Folder("d2", Root, "Archiv")); // never opened
        Add(File("f1", "d1", "online.txt"));
        Add(File("f2", "d1", "lokal.txt"));
        Add(File("f3", "d1", "geändert.txt"));
        Start();
        Open("d1");
        _fs.ReadText($"{Top}/Docs/lokal.txt"); // downloaded
        // Uninstalled with the sign-in kept: online-only files and folders without content are gone, the rest is regular.
        _fs.UserDelete($"{Top}/Docs/online.txt");
        _fs.UserDelete($"{Top}/Archiv");
        _fs.Find($"{Top}/Docs")!.PlaceholderId = null;
        _fs.Find($"{Top}/Docs/lokal.txt")!.PlaceholderId = null;
        _fs.Find($"{Top}/Docs/geändert.txt")!.PlaceholderId = null;
        _fs.UserWrite($"{Top}/Docs/geändert.txt", "offline geändert");
        _state.RebuildPending = true;

        Restart();
        await _processor.ScanAsync();
        await Settle(10);

        Assert.Equal([$"Upload {Top}/Docs/geändert.txt f3 v1"], _actions.Calls);
        var online = _fs.Find($"{Top}/Docs/online.txt")!;
        Assert.Equal(("f1", false, true), (online.PlaceholderId, online.Hydrated, online.InSync));
        Assert.Equal("d2", _fs.Find($"{Top}/Archiv")!.PlaceholderId);
        Assert.False(_state.GetByItem("d2")!.Populated);
        Assert.Equal("d1", _fs.Find($"{Top}/Docs")!.PlaceholderId);
        Assert.Equal("f2", _fs.Find($"{Top}/Docs/lokal.txt")!.PlaceholderId);
        Assert.Null(_fs.Find($"{Top}/Docs/geändert.txt")!.PlaceholderId); // converted by its upload
        Assert.False(_state.RebuildPending);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Root_registered_again_restores_a_missing_space_folder()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        _fs.UserDelete(Top);
        _state.RebuildPending = true;

        Restart();
        await _processor.ScanAsync();
        await Settle(10);

        Assert.Empty(_actions.Calls);
        Assert.Equal(Root, _fs.Find(Top)!.PlaceholderId);
        Open(Root);
        Assert.Equal("f1", _fs.Find($"{Top}/a.txt")!.PlaceholderId);
        Assert.Empty(_problems);
    }

    [Theory]
    [InlineData(LocalChangeProcessor.MassDeleteLimit, false)]
    [InlineData(LocalChangeProcessor.MassDeleteLimit + 1, true)]
    public async Task Startup_scan_restores_instead_of_deleting_very_many_items(int missing, bool restored)
    {
        Add(Folder("d1", Root, "Docs"));
        for (var i = 1; i < missing; i++) Add(File($"f{i}", "d1", $"{i}.txt"));
        Add(File("other", Root, "bleibt.txt"));
        Start();
        Open("d1");
        _fs.UserDelete($"{Top}/Docs"); // the folder and its files

        await _processor.ScanAsync();
        await Settle(10);

        if (!restored)
        {
            Assert.Equal(["Delete d1"], _actions.Calls);
            Assert.Empty(_problems);
            return;
        }
        Assert.Empty(_actions.Calls);
        Assert.Equal("d1", _fs.Find($"{Top}/Docs")!.PlaceholderId);
        Assert.Equal([new LocalProblem(Top, LocalProblemCodes.MassDeleteStopped)], _problems);
    }

    [Fact]
    public async Task Scan_after_lost_events_sends_very_many_deletes()
    {
        Add(Folder("d1", Root, "Docs"));
        for (var i = 0; i <= LocalChangeProcessor.MassDeleteLimit; i++) Add(File($"f{i}", "d1", $"{i}.txt"));
        Start();
        Open("d1");
        _fs.UserDelete($"{Top}/Docs"); // by the user, while the app runs; the watcher lost the events

        await _processor.ScanAsync(afterStart: false);
        await Settle(10);

        Assert.Equal(["Delete d1"], _actions.Calls);
    }

    // ----- echoes -----

    [Fact]
    public async Task Engine_changes_are_not_taken_for_local_changes()
    {
        var file = Add(File("f1", Root, "a.txt"));
        Start();

        _engine.OnRemoteChanged([new ItemChange(file, Add(file with { Name = "b.txt" }))]);
        // Windows reports the engine's move back.
        _processor.Add(new LocalChange(LocalChangeKind.Renamed, $"{Top}/b.txt", $"{Top}/a.txt"));
        Assert.Equal(0, _processor.PendingPaths);

        // An expectation absorbs one event only …
        _processor.Add(new LocalChange(LocalChangeKind.Renamed, $"{Top}/b.txt", $"{Top}/a.txt"));
        Assert.Equal(2, _processor.PendingPaths);
        await Settle(3);
        _engine.OnRemoteChanged([new ItemChange(null, Add(File("f2", Root, "neu.txt")))]);
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/neu.txt"));
        Assert.Equal(0, _processor.PendingPaths);
        // … only of the expected kind …
        _processor.Add(new LocalChange(LocalChangeKind.Deleted, $"{Top}/b.txt"));
        Assert.Equal(1, _processor.PendingPaths);
        await Settle(3);

        // … never a Changed event (a new version dehydrates the file: that echo is just evaluated) …
        var b = _view.Items["f1"];
        _engine.OnRemoteChanged([new ItemChange(b, Add(b with { Version = 2, Size = 7 }))]);
        _processor.Add(new LocalChange(LocalChangeKind.Changed, $"{Top}/b.txt"));
        Assert.Equal(1, _processor.PendingPaths);
        await Settle(3);

        // … and lapses.
        b = _view.Items["f1"];
        _engine.OnRemoteChanged([new ItemChange(b, Add(b with { Name = "c.txt" }))]);
        _time.Advance(LocalEchoes.Ttl + TimeSpan.FromSeconds(1));
        _processor.Add(new LocalChange(LocalChangeKind.Renamed, $"{Top}/c.txt", $"{Top}/b.txt"));
        Assert.Equal(2, _processor.PendingPaths);

        await Settle(10);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public async Task Case_only_rename_patches_name()
    {
        Add(File("f1", Root, "bericht.txt"));
        Start();

        Rename($"{Top}/bericht.txt", $"{Top}/Bericht.txt");
        await Settle(10);

        Assert.Equal(["Move f1 - Bericht.txt"], _actions.Calls);
        Assert.Equal($"{Top}/Bericht.txt", _state.GetByItem("f1")!.Path);
        Assert.Equal("Bericht.txt", _view.Items["f1"].Name);
        Assert.Equal($"{Top}/Bericht.txt", _fs.Find($"{Top}/bericht.txt")!.Path);
    }

    [Fact]
    public async Task Move_to_other_space_keeps_local_subtree()
    {
        _view.Spaces.Add(Space("team", TeamRoot, Team));
        Add(Folder("p1", Root, "Projekt"));
        Add(File("f1", "p1", "plan.txt"));
        Start();
        Open("p1");
        Assert.Equal("f1 v1", _fs.ReadText($"{Top}/Projekt/plan.txt")); // hydrated
        _ph.Calls.Clear();

        Rename($"{Top}/Projekt", $"{Team}/Projekt");
        await Settle(10);

        // The server reported delete (old space) + upsert (new space) for the subtree; the engine took it as a move.
        Assert.Equal(["Move p1 r_team -"], _actions.Calls);
        Assert.DoesNotContain(_ph.Calls, c => c.StartsWith("Delete", StringComparison.Ordinal) || c.StartsWith("Create", StringComparison.Ordinal));
        var node = _fs.Find($"{Team}/Projekt/plan.txt")!;
        Assert.True(node.Hydrated);
        Assert.Equal("f1", node.PlaceholderId);
        Assert.Equal($"{Team}/Projekt/plan.txt", _state.GetByItem("f1")!.Path);
        Assert.True(_state.GetByItem("p1")!.Populated);
    }

    [Fact]
    public async Task Word_save_across_round_boundaries_is_one_replace()
    {
        Add(File("f1", Root, "Bericht.docx"));
        Start();
        var doc = $"{Top}/Bericht.docx";

        Write($"{Top}/~$Bericht.docx", "owner");
        Write($"{Top}/~WRD0000.tmp", "neue Fassung");
        await Settle(3); // a round in the middle of the save
        Rename(doc, $"{Top}/~WRL0001.tmp");
        await Settle(8); // and another one, longer than the delete grace, while the original is away
        Rename($"{Top}/~WRD0000.tmp", doc);
        Delete($"{Top}/~WRL0001.tmp");
        Delete($"{Top}/~$Bericht.docx");
        await Settle(40);

        Assert.Equal([$"Upload {doc} f1 v1"], _actions.Calls);
        Assert.Equal("f1", _state.Get(doc)!.ItemId);
    }

    [Fact]
    public async Task Excel_save_across_round_boundaries_is_one_replace()
    {
        Add(File("f1", Root, "Liste.xlsx"));
        Start();
        var book = $"{Top}/Liste.xlsx";

        Write($"{Top}/~$Liste.xlsx", "owner");
        Write($"{Top}/A1B2C3D4", "neue Fassung");
        await Settle(3);
        Rename(book, $"{Top}/0F9E8D7C.tmp");
        await Settle(3);
        Rename($"{Top}/A1B2C3D4", book);
        await Settle(3);
        Delete($"{Top}/0F9E8D7C.tmp");
        Delete($"{Top}/~$Liste.xlsx");
        await Settle(40);

        Assert.Equal([$"Upload {book} f1 v1"], _actions.Calls);
        Assert.Equal("f1", _state.Get(book)!.ItemId);
    }

    // ----- failed uploads -----

    [Fact]
    public async Task Forbidden_upload_releases_claim_reports_once_and_next_save_retries()
    {
        Start();
        var path = $"{Top}/neu.txt";
        Write(path, "hallo");
        await Settle(2);
        var request = Assert.Single(_actions.Uploads);
        // Another device creates the same name meanwhile: skipped while the local file claims the name.
        var other = Add(File("r9", Root, "neu.txt"));
        _engine.OnRemoteChanged([new ItemChange(null, other)]);
        Assert.DoesNotContain(_fs.All, n => n.PlaceholderId == "r9");

        _actions.FailUpload(request, new SyncApiException(HttpStatusCode.Forbidden, "forbidden", "no", null, null));
        await _processor.WhenIdleAsync();

        Assert.Equal([new LocalProblem(path, LocalProblemCodes.UploadForbidden)], _problems);
        Assert.Empty(_state.Uploads());
        Assert.Contains(_fs.All, n => n.PlaceholderId == "r9"); // the claim is released
        var node = _fs.Find(path)!;
        Assert.Null(node.PlaceholderId); // the local file is untouched
        Assert.Equal("hallo", System.Text.Encoding.UTF8.GetString(node.Content!));

        await Settle(60);
        Assert.Single(_actions.Calls); // no retry by itself
        Assert.Single(_problems);

        Write(path, "hallo, nochmal", LocalChangeKind.Changed);
        await Settle(3);
        Assert.Equal(2, _actions.Uploads.Count);
        Assert.Equal(request, _actions.Uploads[^1]); // the same request again: a new attempt
        Assert.Single(_state.Uploads());
    }

    [Fact]
    public async Task Failed_replace_keeps_the_file_and_the_next_save_retries()
    {
        Add(File("f1", Root, "notiz.txt") with { Version = 3, ContentEtag = "v3" });
        Start();
        var path = $"{Top}/notiz.txt";
        Write(path, "neuer Inhalt", LocalChangeKind.Changed);
        await Settle(2);
        var request = Assert.Single(_actions.Uploads);

        _actions.FailUpload(request, new SyncApiException(HttpStatusCode.ServiceUnavailable, null, "down", null, null));
        await _processor.WhenIdleAsync();

        Assert.Equal([new LocalProblem(path, LocalProblemCodes.UploadFailed)], _problems);
        Assert.Empty(_state.Uploads());
        Assert.Equal("neuer Inhalt", System.Text.Encoding.UTF8.GetString(_fs.Find(path)!.Content!));
        Assert.Equal("f1", _state.Get(path)!.ItemId);
        await Settle(60);
        Assert.Single(_actions.Calls);

        Write(path, "noch neuer", LocalChangeKind.Changed);
        await Settle(3);
        Assert.Equal([$"Upload {path} f1 v3", $"Upload {path} f1 v3"], _actions.Calls);
        Assert.Single(_problems);
    }

    [Fact]
    public async Task Failure_of_a_superseded_request_keeps_the_newer_one()
    {
        Start();
        var path = $"{Top}/neu.txt";
        Write(path, "hallo");
        await Settle(2);
        var first = Assert.Single(_actions.Uploads);
        // The next round saves the file again, after creating a new folder (sorted first) that takes a while.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _actions.HoldCreateFolder = hold;
        _fs.UserCreateFolder($"{Top}/Ordner");
        _processor.Add(new LocalChange(LocalChangeKind.Created, $"{Top}/Ordner"));
        Write(path, "hallo, länger", LocalChangeKind.Changed);
        _time.Advance(LocalChangeProcessor.Quiet);
        Assert.Equal("CreateFolder root Ordner", _actions.Calls[^1]); // the round waits for the server

        // Meanwhile the queue gives the first request up (it checked: nothing newer was queued yet).
        _actions.FailUpload(first, new SyncApiException(HttpStatusCode.Forbidden, null, "no", null, null));
        hold.SetResult();
        await _processor.WhenIdleAsync();

        var newer = _actions.Uploads[^1];
        Assert.Equal(2, _actions.Uploads.Count);
        Assert.Empty(_problems); // the newer request is still trying
        Assert.Equal(newer, Assert.Single(_state.Uploads()).Request);
        // Still claimed: the newer request's completion is adopted at the file.
        _actions.Complete(newer, File("u1", Root, "neu.txt", size: _fs.Find(path)!.Size));
        await _processor.WhenIdleAsync();
        Assert.Equal("u1", _fs.Find(path)!.PlaceholderId);
        Assert.Empty(_state.Uploads());
    }

    [Fact]
    public async Task Failure_after_move_into_read_only_space_is_not_reported_again()
    {
        _view.Spaces.Add(Space("team", TeamRoot, Team, canWrite: false));
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = _actions.Uploads.Single();
        Rename($"{Top}/neu.txt", $"{Team}/neu.txt");
        await Settle(20);
        Assert.Equal([new LocalProblem($"{Team}/neu.txt", LocalProblemCodes.ReadOnly)], _problems);

        _actions.FailUpload(first, new SyncApiException(HttpStatusCode.Forbidden, null, "no", null, null));
        await Settle(20);

        Assert.Single(_problems); // the move was reported; nothing reached the server
        Assert.Single(_actions.Uploads);
        Assert.Empty(_state.Uploads());
        Assert.NotNull(_fs.Find($"{Team}/neu.txt"));
    }

    [Fact]
    public async Task Failure_while_a_pending_move_waits_keeps_the_move_and_the_file()
    {
        Start();
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        var first = Assert.Single(_actions.Uploads);
        _actions.Fail = c => c.StartsWith("Move ", StringComparison.Ordinal)
            ? new SyncApiException(0, null, "offline", null, null) : null;
        var path = $"{Top}/anders.txt";
        Rename($"{Top}/neu.txt", path);
        await Settle(10);
        _actions.Complete(first, File("u1", Root, "neu.txt", size: 5));
        await Settle(3);
        Assert.Equal(path, _state.PendingMove("u1")); // offline: the move waits

        Write(path, "hallo, neu", LocalChangeKind.Changed);
        await Settle(3);
        var replace = _actions.Uploads[^1];
        Assert.Equal("u1", replace.ItemId);
        _actions.FailUpload(replace, new SyncApiException(HttpStatusCode.Forbidden, null, "no", null, null));
        await _processor.WhenIdleAsync();

        Assert.Equal([new LocalProblem(path, LocalProblemCodes.UploadForbidden)], _problems);
        Assert.Empty(_state.Uploads());
        Assert.Equal(path, _state.PendingMove("u1"));

        _actions.Fail = null;
        await Settle(LocalChangeProcessor.RetryDelay.TotalSeconds + 1);
        Assert.Equal("Move u1 - anders.txt", _actions.Calls[^1]);
        Assert.Null(_state.PendingMove("u1"));
        Assert.Equal("hallo, neu", System.Text.Encoding.UTF8.GetString(_fs.Find(path)!.Content!));
        Assert.Single(_problems);
    }

    // ----- restored from the server's trash, removed spaces -----

    [Fact]
    public async Task Item_restored_from_the_trash_is_taken_over_by_its_kept_file()
    {
        await PendingAdoptionAsync();
        var item = RemoteDelete("u1");
        await Settle(5);
        Assert.Single(_problems);

        RemoteUpsert(item);
        await Settle(5);

        AssertOneFile("u1", "neu.txt");
        Assert.Single(_actions.Calls);
        Assert.Empty(_state.PendingAdoptions());
        Assert.Equal([new LocalProblem($"{Top}/neu.txt", LocalProblemCodes.DeletedOnServerKeptLocal)], _resolved);
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Item_restored_from_the_trash_after_a_restart_is_taken_over_by_its_kept_file()
    {
        await PendingAdoptionAsync();
        var item = RemoteDelete("u1");
        await Settle(5);
        Restart();
        await _processor.ScanAsync();
        await Settle(5);

        RemoteUpsert(item);
        await Settle(5);

        AssertOneFile("u1", "neu.txt");
        Assert.Single(_actions.Calls);
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Item_restored_before_the_delete_was_handled_gets_no_second_file()
    {
        await PendingAdoptionAsync();
        var item = RemoteDelete("u1");
        RemoteUpsert(item);
        await Settle(5);

        AssertOneFile("u1", "neu.txt");
        Assert.Single(_actions.Calls);
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Content_changed_before_the_server_delete_is_uploaded_after_the_restore()
    {
        await PendingAdoptionAsync();
        _fs.UserWrite($"{Top}/neu.txt", "geändert vor dem Löschen"); // its event is not evaluated yet
        var item = RemoteDelete("u1");
        await _processor.WhenIdleAsync();

        RemoteUpsert(item);
        await Settle(5);

        AssertOneFile("u1", "neu.txt");
        Assert.Equal([$"Upload {Top}/neu.txt", $"Upload {Top}/neu.txt u1 v1"], _actions.Calls);
        Assert.Equal("geändert vor dem Löschen", _fs.ReadText($"{Top}/neu.txt"));
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Item_restored_after_its_kept_file_was_deleted_gets_its_placeholder()
    {
        await PendingAdoptionAsync();
        var item = RemoteDelete("u1");
        await Settle(5);
        Delete($"{Top}/neu.txt");
        await Settle(10);
        Assert.Empty(_state.PendingAdoptions());

        RemoteUpsert(item);
        await Settle(5);

        AssertOneFile("u1", "neu.txt");
        Assert.Single(_actions.Calls);
        TakeFailure("access denied");
    }

    [Fact]
    public async Task Pending_adoption_in_a_removed_space_ends_and_the_file_stays()
    {
        _view.Spaces.Add(Space("r_t", TeamRoot, Team));
        Start();
        Write($"{Team}/neu.txt", "hallo");
        await Settle(2);
        FailAlways($"Convert {Team}/neu.txt");
        _actions.Complete(_actions.Uploads.Single(), File("u1", TeamRoot, "neu.txt", size: 5, space: "r_t"));
        await _processor.WhenIdleAsync();
        Assert.Single(_state.PendingAdoptions());

        _view.Items.Remove("u1");
        _view.Spaces.RemoveAt(1);
        _engine.OnSpacesChanged(_view.Spaces);
        await Settle(3);

        Assert.Empty(_state.PendingAdoptions());
        Assert.Equal("hallo", _fs.ReadText($"{Team}/neu.txt"));
        Assert.Contains(new LocalProblem($"{Team}/neu.txt", LocalProblemCodes.SpaceRemovedLocalFiles), _engineProblems);
        Assert.Single(_actions.Calls);
        _ph.FailCall = null;
        _failures.Clear();
    }

    // ----- changed on the server meanwhile (412) -----

    [Fact]
    public async Task Rename_of_an_item_changed_on_the_server_is_sent_again()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        var refused = 0;
        _actions.Fail = call =>
        {
            if (!call.StartsWith("Move", StringComparison.Ordinal) || refused++ > 0) return null;
            RemoteEdit("f1"); // the runtime applies the server's state, then throws
            return Changed();
        };

        Rename($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(20);

        Assert.Equal(["Move f1 - b.txt", "Move f1 - b.txt"], _actions.Calls);
        Assert.Equal($"{Top}/b.txt", _state.GetByItem("f1")!.Path);
        Assert.NotNull(_fs.Find($"{Top}/b.txt"));
        Assert.Equal("b.txt", _view.Items["f1"].Name);
        Assert.Equal(2, _state.GetByItem("f1")!.SyncedVersion);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Rename_that_keeps_being_refused_as_changed_waits_and_is_not_undone()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        _actions.Fail = call => call.StartsWith("Move", StringComparison.Ordinal) ? Changed() : null;

        Rename($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(10);
        Assert.Equal(4, _actions.Calls.Count); // the rename, then 3 tries as a pending move; the next after 30 s
        Assert.NotNull(_fs.Find($"{Top}/b.txt"));
        Assert.Empty(_problems);

        _actions.Fail = null;
        await Settle(40);
        Assert.Equal("b.txt", _view.Items["f1"].Name);
        Assert.Equal($"{Top}/b.txt", _state.GetByItem("f1")!.Path);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("Delete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task File_deleted_locally_whose_newer_version_was_never_seen_here_is_restored()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        _fs.UserDelete($"{Top}/a.txt"); // while the app was not running
        RemoteEdit("f1");

        await _processor.ScanAsync();
        await Settle(10);

        Assert.Empty(_actions.Calls);
        Assert.Equal("f1", _fs.Find($"{Top}/a.txt")!.PlaceholderId);
        Assert.Equal(2, _state.GetByItem("f1")!.SyncedVersion);
        Assert.Equal([new LocalProblem($"{Top}/a.txt", LocalProblemCodes.DeleteChangedOnServer)], _problems);
    }

    [Fact]
    public async Task Delete_refused_as_changed_on_the_server_restores_the_file()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        _actions.Fail = call => call.StartsWith("Delete", StringComparison.Ordinal) ? Changed() : null;

        Delete($"{Top}/a.txt");
        await Settle(10);

        Assert.Equal("f1", _fs.Find($"{Top}/a.txt")!.PlaceholderId);
        Assert.Equal([new LocalProblem($"{Top}/a.txt", LocalProblemCodes.DeleteChangedOnServer)], _problems);
    }

    // ----- id tags in names -----

    [Fact]
    public async Task Change_of_a_file_with_an_id_tag_is_uploaded_before_it_gets_its_plain_name()
    {
        Add(File("id-aaaaaa", Root, "aux.txt")); // both are "aux_.txt" on Windows
        Add(File("id-bbbbbb", Root, "aux_.txt"));
        Start();
        var tagged = _state.GetByItem("id-bbbbbb")!.Path;
        Assert.Equal($"{Top}/aux_ (bbbbbb).txt", tagged);
        Write(tagged, "geändert", LocalChangeKind.Changed);

        RemoteDelete("id-aaaaaa");
        await Settle(3);
        var request = _actions.Uploads.Single();
        Assert.Equal($"C:/sync/{tagged}", request.LocalPath); // the file is still where its upload reads it
        Assert.NotNull(_fs.Find(tagged));

        var v2 = _view.Items["id-bbbbbb"] with { Version = 2, Size = _fs.Find(tagged)!.Size };
        _actions.Complete(request, v2);
        await _processor.WhenIdleAsync();
        _engine.OnRemoteChanged([new ItemChange(v2, Add(v2 with { Etag = "e2" }))]); // any later change

        AssertOneFile("id-bbbbbb", "aux_.txt");
        Assert.Equal("geändert", _fs.ReadText($"{Top}/aux_.txt"));
        Assert.Single(_actions.Calls);
    }

    // ----- names of 8 hex digits -----

    [Fact]
    public async Task New_file_with_8_hex_digits_is_uploaded_once_it_stays_unchanged_for_60s()
    {
        Start();
        Write($"{Top}/20261130", "Notiz");
        await Settle(50);
        Assert.Empty(_actions.Calls); // could be a save in progress
        Write($"{Top}/20261130", "Notiz, länger", LocalChangeKind.Changed);
        await Settle(50);
        Assert.Empty(_actions.Calls); // written meanwhile: waits anew

        await Settle(20);
        Assert.Equal([$"Upload {Top}/20261130"], _actions.Calls);
        _actions.Complete(_actions.Uploads.Single(), File("u1", Root, "20261130", size: _fs.Find($"{Top}/20261130")!.Size));
        await Settle(130);

        AssertOneFile("u1", "20261130");
        Assert.Single(_actions.Calls);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Excel_scratch_file_that_goes_away_is_never_uploaded()
    {
        Start();
        Write($"{Top}/A1B2C3D4", "halb");
        await Settle(10);
        Delete($"{Top}/A1B2C3D4");
        await Settle(120);

        Assert.Empty(_actions.Calls);
        Assert.Empty(_problems);
    }

    private static SyncApiException Changed() =>
        new(HttpStatusCode.PreconditionFailed, SyncErrorCodes.Conflict, "changed", null, null);

    private ItemRecord RemoteDelete(string id)
    {
        var old = _view.Items[id];
        _view.Items.Remove(id);
        _engine.OnRemoteChanged([new ItemChange(old, null)]);
        return old;
    }

    private void RemoteUpsert(ItemRecord item) => _engine.OnRemoteChanged([new ItemChange(null, Add(item))]);

    /// <summary>The personal space holds exactly one file, the in-sync placeholder or changed file of <paramref name="id"/>.</summary>
    private void AssertOneFile(string id, string name)
    {
        Assert.Equal([$"{Top}/{name}"], _fs.All.Select(n => n.Path).Where(p => p != Top));
        Assert.Equal($"{Top}/{name}", _state.GetByItem(id)!.Path);
    }

    /// <summary>Every provider call with this text throws (access denied).</summary>
    private void FailAlways(string call) => _ph.FailCall = c => c == call ? new UnauthorizedAccessException("access denied") : null;

    // ----- changes that meet unhandled local events -----

    [Fact]
    public async Task Delete_refused_with_the_server_state_applied_restores_one_file()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        _actions.Fail = call =>
        {
            if (!call.StartsWith("Delete", StringComparison.Ordinal)) return null;
            RemoteEdit("f1"); // the runtime applies the server's state, then throws
            return Changed();
        };

        Delete($"{Top}/a.txt");
        await Settle(10);

        AssertOneFile("f1", "a.txt");
        Assert.Empty(_actions.Uploads);
    }

    [Fact]
    public async Task Rename_refused_as_changed_and_then_offline_is_sent_later()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        var n = 0;
        _actions.Fail = call =>
        {
            if (!call.StartsWith("Move", StringComparison.Ordinal)) return null;
            if (++n == 1)
            {
                RemoteEdit("f1");
                return Changed();
            }
            return n == 2 ? new SyncApiException(HttpStatusCode.ServiceUnavailable, "x", "down", null, null) : null;
        };

        Rename($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(60);

        AssertOneFile("f1", "b.txt");
        Assert.Equal("b.txt", _view.Items["f1"].Name);
        Assert.Null(_state.PendingMove("f1"));
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Rename_refused_as_changed_and_then_for_good_is_undone()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        var n = 0;
        _actions.Fail = call =>
        {
            if (!call.StartsWith("Move", StringComparison.Ordinal)) return null;
            if (++n > 1) return new SyncApiException(HttpStatusCode.Conflict, SyncErrorCodes.NameConflict, "taken", null, null);
            RemoteEdit("f1");
            return Changed();
        };

        Rename($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(60);

        AssertOneFile("f1", "a.txt");
        Assert.Equal([new LocalProblem($"{Top}/b.txt", LocalProblemCodes.NameConflict)], _problems);
        Assert.Equal(2, _actions.Calls.Count);
    }

    [Theory]
    [InlineData("Plan.txt", "plan.txt", 0)]
    [InlineData("aux.txt", "aux_.txt", 3)]
    public async Task Deletes_of_two_files_with_one_name_are_both_sent(string first, string second, int secondsBetween)
    {
        Add(File("id-aaaaaa", Root, first));
        Add(File("id-bbbbbb", Root, second));
        Start();

        Delete(_state.GetByItem("id-aaaaaa")!.Path);
        await Settle(secondsBetween);
        Delete($"{Top}/{second[..^4]} (bbbbbb).txt");
        await Settle(20);

        Assert.Empty(_view.Items);
        Assert.Empty(_state.Children(Top));
    }

    [Fact]
    public async Task Rename_of_a_file_with_an_id_tag_is_sent_although_its_plain_name_gets_free()
    {
        Add(File("id-aaaaaa", Root, "aux.txt"));
        Add(File("id-bbbbbb", Root, "aux_.txt"));
        Start();

        Rename($"{Top}/aux_ (bbbbbb).txt", $"{Top}/neu.txt");
        RemoteDelete("id-aaaaaa");
        await Settle(20);

        Assert.Equal(["Move id-bbbbbb - neu.txt"], _actions.Calls);
        AssertOneFile("id-bbbbbb", "neu.txt");
    }

    [Fact]
    public async Task New_8_hex_file_in_a_renamed_folder_is_uploaded()
    {
        Add(Folder("d1", Root, "A"));
        Start();
        Open("d1");
        Write($"{Top}/A/20261130", "Notiz");
        await Settle(10);

        Rename($"{Top}/A", $"{Top}/B");
        await Settle(70);

        Assert.Equal($"C:/sync/{Top}/B/20261130", Assert.Single(_actions.Uploads).LocalPath);
    }

    [Fact]
    public async Task Pending_move_refused_because_the_item_was_moved_ends_at_the_users_place()
    {
        Add(Folder("x1", Root, "X"));
        Start();
        Open("x1");
        Write($"{Top}/neu.txt", "hallo");
        await Settle(2);
        Rename($"{Top}/neu.txt", $"{Top}/b.txt");
        await Settle(2);
        var once = 0;
        _actions.Fail = call =>
        {
            if (!call.StartsWith("Move", StringComparison.Ordinal) || once++ > 0) return null;
            var old = _view.Items["u1"];
            _engine.OnRemoteChanged([new ItemChange(old, Add(old with { ParentId = "x1", Etag = "e2" }))]);
            return Changed();
        };

        _actions.Complete(_actions.Uploads[0], File("u1", Root, "neu.txt", size: 5));
        await Settle(60);

        Assert.Equal((Root, "b.txt"), (_view.Items["u1"].ParentId, _view.Items["u1"].Name));
        Assert.Equal($"{Top}/b.txt", _state.GetByItem("u1")!.Path);
        Assert.Equal([new LocalProblem($"{Top}/b.txt", LocalProblemCodes.LocalMoveWins)], _problems);
    }

    [Fact]
    public async Task Deleted_folder_with_a_version_never_seen_here_is_restored()
    {
        Add(Folder("d1", Root, "A"));
        Add(File("f1", "d1", "a.txt"));
        Start();
        Open("d1");
        _fs.UserDelete($"{Top}/A");
        RemoteEdit("f1");

        await _processor.ScanAsync();
        await Settle(10);

        Assert.Empty(_actions.Calls);
        Assert.Equal("d1", _fs.Find($"{Top}/A")!.PlaceholderId);
        Assert.Equal([new LocalProblem($"{Top}/A", LocalProblemCodes.DeleteChangedOnServer)], _problems);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task New_changed_and_deleted_files_in_a_folder_renamed_by_the_server_are_sent(bool byTag)
    {
        var other = Add(Folder("id-aaaaaa", Root, "aux"));
        var docs = Add(Folder("id-bbbbbb", Root, "aux_"));
        Add(File("f1", docs.Id, "alt.txt"));
        Add(File("f2", docs.Id, "weg.txt"));
        Start();
        Open(docs.Id);
        var folder = _state.GetByItem(docs.Id)!.Path;
        Write($"{folder}/neu.txt", "x");
        if (!byTag)
        {
            Write($"{folder}/alt.txt", "geändert", LocalChangeKind.Changed);
            Delete($"{folder}/weg.txt");
        }

        if (byTag) RemoteDelete(other.Id);
        else _engine.OnRemoteChanged([new ItemChange(docs, Add(docs with { Name = "Docs" }))]);
        await Settle(20);

        var now = _state.GetByItem(docs.Id)!.Path;
        Assert.Equal($"{Top}/{(byTag ? "aux_" : "Docs")}", now);
        Assert.Contains(_actions.Uploads, u => u.ItemId is null && u.LocalPath == $"C:/sync/{now}/neu.txt");
        if (byTag) return;
        Assert.Contains(_actions.Uploads, u => u.ItemId == "f1" && u.LocalPath == $"C:/sync/{now}/alt.txt");
        Assert.Contains("Delete f2", _actions.Calls);
    }

    [Theory]
    [InlineData("X/plan (bbbbbb).txt", "x1", "plan.txt", false)] // moved only: the id tag is no name
    [InlineData("X/plan (bbbbbb).txt", "x1", "plan.txt", true)]
    [InlineData("neu (bbbbbb).txt", Root, "neu (bbbbbb).txt", true)] // renamed by the user
    public async Task Id_tag_never_becomes_the_server_name(string to, string parent, string name, bool changedOnServer)
    {
        Add(File("id-aaaaaa", Root, "Plan.txt"));
        Add(File("id-bbbbbb", Root, "plan.txt"));
        Add(Folder("x1", Root, "X"));
        Start();
        Open("x1");
        var n = 0;
        _actions.Fail = call =>
        {
            if (!changedOnServer || !call.StartsWith("Move", StringComparison.Ordinal) || n++ > 0) return null;
            RemoteEdit("id-bbbbbb");
            return Changed();
        };

        Rename($"{Top}/plan (bbbbbb).txt", $"{Top}/{to}");
        await Settle(60);

        Assert.Equal((parent, name), (_view.Items["id-bbbbbb"].ParentId, _view.Items["id-bbbbbb"].Name));
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Restored_item_keeps_no_pending_move()
    {
        Add(File("f1", Root, "a.txt"));
        Start();
        var n = 0;
        _actions.Fail = call =>
        {
            if (!call.StartsWith("Move", StringComparison.Ordinal)) return null;
            if (n++ > 0) return new SyncApiException(HttpStatusCode.ServiceUnavailable, "x", "down", null, null);
            RemoteEdit("f1");
            return Changed();
        };
        Rename($"{Top}/a.txt", $"{Top}/b.txt");
        await Settle(5);
        Delete($"{Top}/b.txt");
        RemoteEdit("f1"); // never seen here: the delete restores the file
        await Settle(10);
        _actions.Fail = null;

        var old = _view.Items["f1"];
        _engine.OnRemoteChanged([new ItemChange(old, Add(old with { Name = "c.txt" }))]);
        await Settle(60);

        AssertOneFile("f1", "c.txt");
        Assert.Null(_state.PendingMove("f1"));
    }

    // ----- the rules above together with moves found by the server id -----

    [Fact]
    public async Task File_renamed_in_a_folder_the_server_renames_at_the_same_time_is_moved()
    {
        var docs = Add(Folder("d1", Root, "A"));
        Add(File("f1", "d1", "a.txt"));
        Start();
        Open("d1");

        Rename($"{Top}/A/a.txt", $"{Top}/A/b.txt");
        _engine.OnRemoteChanged([new ItemChange(docs, Add(docs with { Name = "B" }))]);
        await Settle(20);

        Assert.Equal(["Move f1 - b.txt"], _actions.Calls);
        Assert.Equal($"{Top}/B/b.txt", _state.GetByItem("f1")!.Path);
        Assert.Empty(_problems);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the server refuses the delete, its state is applied first
    public async Task File_with_a_newer_version_is_not_deleted_when_an_online_only_file_replaces_it(bool refused)
    {
        Add(File("f1", Root, "a.txt"));
        Add(File("f2", Root, "b.txt"));
        Start();
        if (refused)
            _actions.Fail = call =>
            {
                if (!call.StartsWith("Delete", StringComparison.Ordinal)) return null;
                RemoteEdit("f2");
                return Changed();
            };

        _fs.UserReplace($"{Top}/a.txt", $"{Top}/b.txt");
        if (!refused) _view.Items["f2"] = _view.Items["f2"] with { Version = 2, Etag = "e2" }; // not applied here yet
        _processor.Add(new LocalChange(LocalChangeKind.Renamed, $"{Top}/b.txt", $"{Top}/a.txt"));
        await Settle(20);

        Assert.Equal(refused ? ["Delete f2"] : [], _actions.Calls);
        Assert.Equal([$"{Top}/a.txt", $"{Top}/b.txt"], _fs.All.Select(n => n.Path).Where(p => p != Top));
        Assert.Equal("f1", _fs.Find($"{Top}/a.txt")!.PlaceholderId);
        Assert.Equal("f2", _fs.Find($"{Top}/b.txt")!.PlaceholderId);
        Assert.Equal(2, _state.GetByItem("f2")!.SyncedVersion);
        Assert.Equal(LocalProblemCodes.DeleteChangedOnServer, Assert.Single(_problems).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Moved_file_whose_name_is_mapped_here_keeps_its_server_name(bool changedOnServer)
    {
        Add(File("f1", Root, "aux_.txt")); // "aux_.txt" here too, which reads back as "aux.txt"
        Add(Folder("x1", Root, "X"));
        Start();
        Open("x1");
        var n = 0;
        _actions.Fail = call =>
        {
            if (!changedOnServer || !call.StartsWith("Move", StringComparison.Ordinal) || n++ > 0) return null;
            RemoteEdit("f1");
            return Changed();
        };

        Rename($"{Top}/aux_.txt", $"{Top}/X/aux_.txt");
        await Settle(60);

        Assert.Equal(("x1", "aux_.txt"), (_view.Items["f1"].ParentId, _view.Items["f1"].Name));
        Assert.Equal($"{Top}/X/aux_.txt", _state.GetByItem("f1")!.Path);
        Assert.Empty(_problems);
    }

    [Fact]
    public async Task Moved_file_with_an_id_tag_keeps_the_name_the_server_gave_it_meanwhile()
    {
        Add(File("id-aaaaaa", Root, "Plan.txt"));
        Add(File("id-bbbbbb", Root, "plan.txt"));
        Add(Folder("x1", Root, "X"));
        Start();
        Open("x1");
        var n = 0;
        _actions.Fail = call =>
        {
            if (!call.StartsWith("Move", StringComparison.Ordinal) || ++n > 2) return null;
            var old = _view.Items["id-bbbbbb"];
            var now = n == 1 ? old with { Version = 2, Etag = "e2" } : old with { Name = "neu.txt", Etag = "e3" };
            _engine.OnRemoteChanged([new ItemChange(old, Add(now))]);
            return Changed();
        };

        Rename($"{Top}/plan (bbbbbb).txt", $"{Top}/X/plan (bbbbbb).txt");
        await Settle(60);

        Assert.Equal(("x1", "neu.txt"), (_view.Items["id-bbbbbb"].ParentId, _view.Items["id-bbbbbb"].Name));
    }

    [Fact]
    public async Task Edit_of_a_file_whose_move_is_undone_is_uploaded_although_the_server_renames_a_folder()
    {
        Add(File("f1", Root, "a.txt"));
        var docs = Add(Folder("d1", Root, "A"));
        Start();
        Open("d1");
        _actions.Fail = call => call.StartsWith("Move", StringComparison.Ordinal)
            ? new SyncApiException(HttpStatusCode.Conflict, SyncErrorCodes.NameConflict, "taken", null, null) : null;

        Write($"{Top}/a.txt", "geändert", LocalChangeKind.Changed);
        Rename($"{Top}/a.txt", $"{Top}/b.txt");
        _engine.OnRemoteChanged([new ItemChange(docs, Add(docs with { Name = "B" }))]);
        await Settle(3);

        Assert.Equal(("f1", $"C:/sync/{Top}/a.txt"), (_actions.Uploads.Single().ItemId, _actions.Uploads.Single().LocalPath));
    }

    [Fact]
    public async Task Unreadable_file_in_a_folder_renamed_by_the_server_waits()
    {
        var docs = Add(Folder("d1", Root, "A"));
        Add(File("f1", "d1", "a.txt"));
        Start();
        Open("d1");
        _fs.Denied.Add($"{Top}/B/a.txt");

        _engine.OnRemoteChanged([new ItemChange(docs, Add(docs with { Name = "B" }))]);
        await Settle(40);
        Assert.Empty(_actions.Calls);
        Assert.Equal([new LocalProblem($"{Top}/B/a.txt", LocalProblemCodes.Unreadable)], _problems);

        _fs.Denied.Clear();
        await Settle(40);
        Assert.Empty(_actions.Calls);
        Assert.Equal([new LocalProblem($"{Top}/B/a.txt", LocalProblemCodes.Unreadable)], _resolved);
        Assert.Equal($"{Top}/B/a.txt", _state.GetByItem("f1")!.Path);
    }

    // ----- harness -----

    /// <summary>A new engine and processor on the same disk and state (an app start).</summary>
    private (PlaceholderEngine, LocalChangeProcessor) Create()
    {
        var engine = new PlaceholderEngine(_fs, _ph, _state, _view, _time);
        _actions.Host = engine;
        engine.ApplyFailed += (id, ex) => _failures.Add($"apply {id}: {ex}");
        var processor = new LocalChangeProcessor(_fs, engine, _state, _view, _actions, p => "C:/sync/" + p, _actions.IsQueued, _time);
        engine.Problem += _engineProblems.Add;
        processor.Problem += _problems.Add;
        processor.ProblemResolved += _resolved.Add;
        processor.Error += ex => _failures.Add($"processor: {ex}");
        return (engine, processor);
    }

    private void Restart()
    {
        _processor.Dispose();
        _engine.Dispose();
        (_engine, _processor) = Create();
        _engine.RefreshSpaces();
    }

    /// <summary>Applies the spaces and opens every space root (as Explorer would).</summary>
    private void Start()
    {
        _engine.RefreshSpaces();
        foreach (var v in _view.Spaces) Open(v.Space.RootId);
    }

    /// <summary>Populates a folder, creates the returned placeholders and confirms them (TRANSFER_PLACEHOLDERS).</summary>
    private void Open(string folderId)
    {
        var infos = _engine.Populate(folderId, TestContext.Current.CancellationToken);
        var path = _state.GetByItem(folderId)!.Path;
        foreach (var info in infos) _ph.Create(path, info);
        _engine.ConfirmCreated(infos.Select(i => i.Id));
    }

    /// <summary>Advances the clock second by second (timers fire in order) and waits for the rounds.</summary>
    private async Task Settle(double seconds)
    {
        var end = _time.GetUtcNow() + TimeSpan.FromSeconds(seconds);
        while (_time.GetUtcNow() < end)
        {
            var step = end - _time.GetUtcNow();
            _time.Advance(step < TimeSpan.FromSeconds(0.5) ? step : TimeSpan.FromSeconds(0.5));
            await _processor.WhenIdleAsync();
        }
    }

    private void Write(string path, string text, LocalChangeKind kind = LocalChangeKind.Created)
    {
        _fs.UserWrite(path, text);
        _processor.Add(new LocalChange(kind, path));
    }

    private void Rename(string from, string to)
    {
        _fs.UserRename(from, to);
        _processor.Add(new LocalChange(LocalChangeKind.Renamed, to, from));
    }

    /// <summary>Moves a file onto an existing one (Explorer: "Replace the file in the destination").</summary>
    private void ReplaceBy(string from, string to, bool report = true)
    {
        _fs.UserReplace(from, to);
        if (!report) return;
        _processor.Add(new LocalChange(LocalChangeKind.Deleted, to));
        if (RelPath.Parent(from) == RelPath.Parent(to)) _processor.Add(new LocalChange(LocalChangeKind.Renamed, to, from));
        else
        {
            _processor.Add(new LocalChange(LocalChangeKind.Deleted, from));
            _processor.Add(new LocalChange(LocalChangeKind.Created, to));
        }
    }

    private void Delete(string path)
    {
        _fs.UserDelete(path);
        _processor.Add(new LocalChange(LocalChangeKind.Deleted, path));
    }

    /// <summary>Another device uploads a new version of <paramref name="id"/> (name and place unchanged).</summary>
    private void RemoteEdit(string id)
    {
        var old = _view.Items[id];
        var edited = old with { Version = old.Version + 1, Size = 9, ContentEtag = $"v{old.Version + 1}" };
        _view.Items[id] = edited;
        _engine.OnRemoteChanged([new ItemChange(old, edited)]);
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
}
