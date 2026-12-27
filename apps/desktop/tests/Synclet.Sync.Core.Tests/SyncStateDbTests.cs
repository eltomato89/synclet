using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Core.Tests;

public sealed class SyncStateDbTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "synclet-state-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static SyncItem Item(string id, string? parent, string name, bool folder = false, string space = "personal") => new()
    {
        Id = id, ParentId = parent, Name = name, Type = folder ? SyncIds.Folder : SyncIds.File,
        Kind = parent is null ? SyncIds.PersonalRoot : folder ? SyncIds.Folder : SyncIds.File,
        Size = 123, Version = 4, Sha256 = "abc", Etag = "e-" + id, ContentEtag = folder ? null : "v4",
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_123),
        ModifiedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_500_456),
        Capabilities = new SyncCapabilities { Read = true, Write = true, Rename = false, Move = true, Delete = false, AddChildren = true },
        SpaceId = space,
    };

    [Fact]
    public void Item_roundtrips_all_fields()
    {
        using var db = SyncStateDb.InMemory();
        var src = Item("a", "root", "Bericht.pdf");
        db.UpsertItems([src, Item("root", null, "Meine Dateien", true)]);
        var r = db.GetItem("a")!;
        Assert.Equal("personal", r.SpaceId);
        Assert.Equal("root", r.ParentId);
        Assert.Equal("Bericht.pdf", r.Name);
        Assert.False(r.IsFolder);
        Assert.Equal(123, r.Size);
        Assert.Equal(4, r.Version);
        Assert.Equal("e-a", r.Etag);
        Assert.Equal("v4", r.ContentEtag);
        Assert.Equal("abc", r.Sha256);
        Assert.Equal(src.CreatedAt, r.CreatedAt);
        Assert.Equal(src.ModifiedAt, r.ModifiedAt);
        Assert.Equal(src.Capabilities, r.Capabilities);
        Assert.False(r.Listed);
        Assert.Null(db.GetItem("nope"));
        var root = db.GetItem("root")!;
        Assert.Null(root.ParentId);
        Assert.True(root.IsFolder);
        Assert.Null(root.ContentEtag);
    }

    [Fact]
    public void Upsert_updates_and_keeps_listed_flag()
    {
        using var db = SyncStateDb.InMemory();
        db.UpsertItems([Item("f", "root", "Ordner", true)]);
        db.MarkListed("f", true);
        db.UpsertItems([Item("f", "root", "Umbenannt", true) with { Size = 9 }]);
        var r = db.GetItem("f")!;
        Assert.Equal("Umbenannt", r.Name);
        Assert.Equal(9, r.Size);
        Assert.True(r.Listed);
        db.MarkListed("f", false);
        Assert.False(db.GetItem("f")!.Listed);
    }

    [Fact]
    public void Lookup_is_case_and_normalization_insensitive()
    {
        using var db = SyncStateDb.InMemory();
        db.UpsertItems([Item("a", "p", "Café.TXT"), Item("b", "q", "Café.TXT")]);
        Assert.Equal("a", db.Lookup("p", "café.txt")!.Id); // decomposed é, lower case
        Assert.Equal("a", db.Lookup("p", "CAFÉ.txt")!.Id);
        Assert.Null(db.Lookup("p", "other"));
        Assert.Single(db.GetChildren("p"));
    }

    [Fact]
    public void Delete_subtree_returns_all_descendant_ids()
    {
        using var db = SyncStateDb.InMemory();
        db.UpsertItems([
            Item("root", null, "r", true), Item("d1", "root", "d1", true), Item("d2", "d1", "d2", true),
            Item("f1", "d2", "f1"), Item("f2", "d1", "f2"), Item("keep", "root", "keep")]);
        db.Pin("d2", "personal");
        var ids = db.DeleteSubtree("d1");
        Assert.Equal(["d1", "d2", "f1", "f2"], ids.OrderBy(x => x));
        Assert.Equal("d1", ids[0]);
        Assert.Null(db.GetItem("f1"));
        Assert.NotNull(db.GetItem("keep"));
        Assert.Empty(db.GetPins());
        Assert.Empty(db.DeleteSubtree("d1"));
    }

    [Fact]
    public void Ancestors_are_root_first_and_exclude_the_item()
    {
        using var db = SyncStateDb.InMemory();
        db.UpsertItems([Item("root", null, "r", true), Item("d1", "root", "d1", true), Item("f", "d1", "f")]);
        Assert.Equal(["root", "d1"], db.GetAncestors("f").Select(i => i.Id));
        Assert.Empty(db.GetAncestors("root"));
        Assert.Empty(db.GetAncestors("unknown"));
    }

    [Fact]
    public void Tus_entries_older_than_24h_are_purged_on_open()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var path = Path.Combine(_dir, "state.db");
        using (var db = SyncStateDb.Open(path, time))
        {
            db.Set("old", "https://x/1", 100, time.GetUtcNow());
            time.Advance(TimeSpan.FromHours(23));
            db.Set("fresh", "https://x/2", 200, time.GetUtcNow());
            Assert.Equal("https://x/1", db.Get("old"));
        }
        time.Advance(TimeSpan.FromHours(2)); // old is 25 h, fresh 2 h
        using (var db = SyncStateDb.Open(path, time))
        {
            Assert.Null(db.Get("old"));
            Assert.Equal("https://x/2", db.Get("fresh"));
            db.Remove("fresh");
            Assert.Null(db.Get("fresh"));
        }
    }

    [Fact]
    public void Reopen_keeps_cursor_pins_and_uploads()
    {
        var path = Path.Combine(_dir, "nested", "state.db");
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        using (var db = SyncStateDb.Open(path, time))
        {
            db.ReplaceSpaces([new SyncSpace("personal", "personal", "Meine Dateien", "root", true, null)]);
            db.SetCursor("personal", "c-42");
            db.Pin("f", "personal");
            db.EnqueueUpload("k1", "create", null, "p", "n.txt", "/tmp/n.txt", null);
        }
        using (var db = SyncStateDb.Open(path, time))
        {
            Assert.Equal("c-42", db.GetCursor("personal"));
            Assert.Equal(["f"], db.GetPins("personal"));
            var up = Assert.Single(db.NextDueUploads(time.GetUtcNow(), 10));
            Assert.Equal("k1", up.Key);
            Assert.Equal("/tmp/n.txt", up.LocalPath);
        }
    }

    [Fact]
    public void Delete_space_removes_items_pins_and_cursor()
    {
        using var db = SyncStateDb.InMemory();
        db.ReplaceSpaces([
            new SyncSpace("personal", "personal", "Meine", "root", true, null),
            new SyncSpace("s1", "shared", "Team", "r1", false, "missing")]);
        db.SetCursor("s1", "c");
        db.UpsertItems([Item("r1", null, "Team", true, "s1"), Item("x", "r1", "x", false, "s1"), Item("p", "root", "p")]);
        db.Pin("x", "s1");
        db.Pin("p", "personal");
        db.DeleteSpace("s1");
        Assert.Null(db.GetItem("x"));
        Assert.NotNull(db.GetItem("p"));
        Assert.Null(db.GetCursor("s1"));
        Assert.Equal(["p"], db.GetPins());
        Assert.Equal(["personal"], db.GetSpaces().Select(s => s.Id));
    }

    [Fact]
    public void ReplaceSpaces_keeps_cursors_updates_and_drops_missing_spaces()
    {
        using var db = SyncStateDb.InMemory();
        db.ReplaceSpaces([new SyncSpace("a", "personal", "A", "ra", true, null), new SyncSpace("b", "shared", "B", "rb", true, null)]);
        db.SetCursor("a", "c1");
        db.UpsertItems([Item("y", "rb", "y", false, "b")]);
        db.ReplaceSpaces([new SyncSpace("a", "personal", "A2", "ra", false, "missing")]);
        var a = Assert.Single(db.GetSpaces());
        Assert.Equal(new SyncSpace("a", "personal", "A2", "ra", false, "missing"), a);
        Assert.Equal("c1", db.GetCursor("a"));
        Assert.Null(db.GetItem("y"));
    }

    [Fact]
    public void Uploads_enqueue_replace_fail_and_complete()
    {
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        using var db = SyncStateDb.InMemory(time);
        var id = db.EnqueueUpload("k", "update", "item", null, null, "/a", "e1");
        var id2 = db.EnqueueUpload("other", "create", null, "p", "n", "/b", null);
        var now = time.GetUtcNow();
        Assert.Equal(2, db.NextDueUploads(now, 10).Count);
        Assert.Single(db.NextDueUploads(now, 1));

        db.FailUpload(id, "boom", now.AddSeconds(4));
        var due = db.NextDueUploads(now, 10);
        Assert.Equal(id2, Assert.Single(due).Id);
        var failed = Assert.Single(db.NextDueUploads(now.AddSeconds(4), 10), u => u.Id == id);
        Assert.Equal(1, failed.Attempts);
        Assert.Equal("boom", failed.LastError);
        Assert.Equal(now.AddSeconds(4), failed.NextAttemptAt);

        var replaced = db.EnqueueUpload("k", "update", "item", null, null, "/a2", "e2");
        Assert.NotEqual(id, replaced);
        var again = Assert.Single(db.NextDueUploads(now, 10), u => u.Key == "k");
        Assert.Equal(0, again.Attempts);
        Assert.Null(again.LastError);
        Assert.Equal("/a2", again.LocalPath);
        Assert.Equal("e2", again.BaseEtag);
        Assert.Equal(2, db.PendingUploadCount());

        db.CompleteUpload(replaced);
        db.CompleteUpload(id2);
        Assert.Empty(db.NextDueUploads(now.AddDays(1), 10));
    }

    [Fact]
    public void Uploads_get_by_key_and_defer_without_attempt()
    {
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        using var db = SyncStateDb.InMemory(time);
        var now = time.GetUtcNow();
        Assert.Null(db.GetUploadByKey("k"));
        var id = db.EnqueueUpload("k", "update", "item", "p", "n", "/a", "e1");
        db.FailUpload(id, "boom", now);

        db.DeferUpload(id, "space_unavailable", now.AddMinutes(5));

        var row = db.GetUploadByKey("k")!;
        Assert.Equal(id, row.Id);
        Assert.Equal(1, row.Attempts);
        Assert.Equal("space_unavailable", row.LastError);
        Assert.Equal(now.AddMinutes(5), row.NextAttemptAt);
        Assert.Equal(("item", "p", "n", "/a", "e1"), (row.ItemId, row.ParentId, row.Name, row.LocalPath, row.BaseEtag));
        db.CompleteUpload(id);
        Assert.Null(db.GetUploadByKey("k"));
    }

    [Fact]
    public void Transaction_commits_together_and_rolls_back_on_exception()
    {
        using var db = SyncStateDb.InMemory();
        Assert.Throws<InvalidOperationException>(() => db.RunInTransaction(() =>
        {
            db.UpsertItems([Item("a", "p", "a")]);
            db.Pin("a", "personal");
            throw new InvalidOperationException();
        }));
        Assert.Null(db.GetItem("a"));
        Assert.Empty(db.GetPins());
        db.RunInTransaction(() => db.UpsertItems([Item("a", "p", "a")]));
        Assert.NotNull(db.GetItem("a"));
    }

    [Fact]
    public void Superseded_upload_id_cannot_complete_or_fail_the_replacement()
    {
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        using var db = SyncStateDb.InMemory(time);
        var id1 = db.EnqueueUpload("k", "update", "i", null, null, "/old", "e1");
        var id2 = db.EnqueueUpload("k", "update", "i", null, null, "/new", "e2");
        Assert.NotEqual(id1, id2);
        db.FailUpload(id1, "x", time.GetUtcNow().AddHours(1));
        db.CompleteUpload(id1);
        var row = Assert.Single(db.NextDueUploads(time.GetUtcNow(), 10));
        Assert.Equal(id2, row.Id);
        Assert.Equal("/new", row.LocalPath);
        Assert.Equal(0, row.Attempts);
    }

    [Fact]
    public void Lookup_prefers_exact_name_among_case_variants()
    {
        using var db = SyncStateDb.InMemory();
        db.UpsertItems([Item("1", "p", "A.txt"), Item("2", "p", "a.txt")]);
        Assert.Equal("2", db.Lookup("p", "a.txt")!.Id);
        Assert.Equal("1", db.Lookup("p", "A.txt")!.Id);
        Assert.Equal("1", db.Lookup("p", "A.TXT")!.Id); // no exact match: lowest id
    }

    [Fact]
    public void Ancestors_terminate_on_parent_cycles()
    {
        using var db = SyncStateDb.InMemory();
        db.UpsertItems([Item("a", "b", "a", true), Item("b", "a", "b", true)]);
        Assert.NotNull(db.GetAncestors("a"));
    }

    [Fact]
    public void Deleting_a_subtree_terminates_on_parent_cycles()
    {
        using var db = SyncStateDb.InMemory();
        db.UpsertItems([Item("a", "b", "a", true), Item("b", "a", "b", true), Item("f", "b", "f"), Item("s", "s", "s", true), Item("x", "p", "x")]);
        Assert.Equal(["a", "b", "f"], db.DeleteSubtree("a"));
        Assert.Equal(["s"], db.DeleteSubtree("s"));
        Assert.NotNull(db.GetItem("x"));
    }

    [Fact]
    public void Exclusions_roundtrip_and_go_with_their_items()
    {
        using var db = SyncStateDb.InMemory();
        db.UpsertItems([Item("root", null, "r", true), Item("d1", "root", "d1", true), Item("f1", "d1", "f1"), Item("f2", "root", "f2")]);
        db.Exclude("f1", "personal");
        db.Exclude("f2", "personal");
        db.Exclude("f2", "s1"); // re-excluding updates the space
        Assert.Equal(["f1", "f2"], db.GetExclusions());
        Assert.Equal(["f1"], db.GetExclusions("personal"));
        Assert.Equal(["f2"], db.GetExclusions("s1"));

        db.Include("f2");
        db.Include("unknown");
        Assert.Equal(["f1"], db.GetExclusions());

        db.DeleteSubtree("d1");
        Assert.Empty(db.GetExclusions());
    }

    [Fact]
    public void Delete_space_removes_its_exclusions()
    {
        using var db = SyncStateDb.InMemory();
        db.Exclude("x", "s1");
        db.Exclude("p", "personal");
        db.DeleteSpace("s1");
        Assert.Equal(["p"], db.GetExclusions());
    }

    [Fact]
    public void Reopen_keeps_exclusions()
    {
        var path = Path.Combine(_dir, "state.db");
        using (var db = SyncStateDb.Open(path)) db.Exclude("f", "personal");
        using (var db = SyncStateDb.Open(path)) Assert.Equal(["f"], db.GetExclusions("personal"));
    }

    [Fact]
    public void Schema_1_database_is_migrated_and_keeps_its_data()
    {
        var path = Path.Combine(_dir, "v1.db");
        Directory.CreateDirectory(_dir);
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using (var conn = new SqliteConnection(cs))
        {
            // The schema 1 layout as the first released clients wrote it.
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE spaces(
                  id TEXT PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL, root_id TEXT NOT NULL,
                  can_write INTEGER NOT NULL, status TEXT NULL, cursor TEXT NULL);
                CREATE TABLE items(
                  id TEXT PRIMARY KEY, space_id TEXT NOT NULL, parent_id TEXT NULL, name TEXT NOT NULL, name_key TEXT NOT NULL,
                  is_folder INTEGER NOT NULL, size INTEGER NOT NULL, version INTEGER NULL, etag TEXT NOT NULL,
                  content_etag TEXT NULL, sha256 TEXT NULL, created_at INTEGER NOT NULL, modified_at INTEGER NOT NULL,
                  caps INTEGER NOT NULL, listed INTEGER NOT NULL DEFAULT 0);
                CREATE INDEX items_parent_name ON items(parent_id, name_key);
                CREATE INDEX items_space ON items(space_id);
                CREATE TABLE pins(item_id TEXT PRIMARY KEY, space_id TEXT NOT NULL);
                CREATE TABLE uploads(
                  id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT NOT NULL UNIQUE, kind TEXT NOT NULL, item_id TEXT NULL,
                  parent_id TEXT NULL, name TEXT NULL, local_path TEXT NOT NULL, base_etag TEXT NULL,
                  attempts INTEGER NOT NULL DEFAULT 0, next_attempt_at INTEGER NOT NULL, last_error TEXT NULL);
                CREATE TABLE tus(
                  key TEXT PRIMARY KEY, location TEXT NOT NULL, length INTEGER NOT NULL,
                  modified_at INTEGER NOT NULL, created_at INTEGER NOT NULL);
                INSERT INTO meta(key, value) VALUES('schema', '1');
                INSERT INTO spaces(id, kind, name, root_id, can_write, cursor) VALUES('personal', 'personal', 'Meine', 'root', 1, 'c-7');
                INSERT INTO items(id, space_id, parent_id, name, name_key, is_folder, size, etag, created_at, modified_at, caps, listed)
                  VALUES('root', 'personal', NULL, 'r', 'r', 1, 0, 'e', 0, 0, 63, 1),
                        ('d', 'personal', 'root', 'd', 'd', 1, 0, 'e', 0, 0, 63, 1);
                INSERT INTO pins(item_id, space_id) VALUES('d', 'personal');
                INSERT INTO uploads(key, kind, item_id, local_path, base_etag, next_attempt_at) VALUES('k', 'replace', 'f', '/f', 'v1', 0);
                """;
            cmd.ExecuteNonQuery();
        }

        using (var db = SyncStateDb.Open(path))
        {
            Assert.Equal("c-7", db.GetCursor("personal"));
            Assert.Equal(["d"], db.GetPins());
            Assert.True(db.GetItem("d")!.Listed);
            Assert.Empty(db.GetExclusions());
            Assert.Equal(("f", null), (db.GetUploadByKey("k")!.ItemId, db.GetUploadByKey("k")!.SpaceId));
            db.Exclude("d", "personal");
            Assert.Equal(["d"], db.GetExclusions());
        }

        using (var conn = new SqliteConnection(cs))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM meta WHERE key='schema'";
            Assert.Equal(SyncStateDb.SchemaVersion.ToString(CultureInfo.InvariantCulture), cmd.ExecuteScalar());
        }
        Assert.Equal(4, SyncStateDb.SchemaVersion);
        using (var db = SyncStateDb.Open(path)) Assert.Equal(["d"], db.GetExclusions()); // reopening the migrated file
    }

    [Fact]
    public void Newer_schema_is_refused()
    {
        var path = Path.Combine(_dir, "v99.db");
        using (SyncStateDb.Open(path)) { }
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using (var conn = new SqliteConnection(cs))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE meta SET value='99' WHERE key='schema'";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<InvalidOperationException>(() => SyncStateDb.Open(path));
    }
}
