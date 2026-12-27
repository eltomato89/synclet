using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Naming;

namespace Synclet.Sync.Core.State;

/// <summary>
/// SQLite state of one account: space list and cursors, the lazily mirrored item tree, pins and pin exclusions, the upload queue and
/// resumable tus locations. All timestamps are stored as unix milliseconds (UTC) integers; capabilities as a bit mask
/// (read=1, write=2, rename=4, move=8, delete=16, addChildren=32). Thread-safe: one connection guarded by a lock.
/// </summary>
public sealed class SyncStateDb : IDisposable, ITusStateStore
{
    /// <summary>1: initial layout. 2: <c>pin_exclusions</c>. 3: <c>pending_changes</c>.</summary>
    public const int SchemaVersion = 4;
    public static readonly TimeSpan TusRetention = TimeSpan.FromHours(24);

    private const string ItemColumns =
        "id, space_id, parent_id, name, is_folder, size, version, etag, content_etag, sha256, created_at, modified_at, caps, listed";

    private readonly SqliteConnection _db;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private int _txDepth;

    private SyncStateDb(SqliteConnection db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public static SyncStateDb Open(string path, TimeProvider? time = null)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        return Create(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false, // release the file handle on Dispose (Windows)
        }.ToString(), time);
    }

    public static SyncStateDb InMemory(TimeProvider? time = null) => Create("Data Source=:memory:", time);

    private static SyncStateDb Create(string connectionString, TimeProvider? time)
    {
        var conn = new SqliteConnection(connectionString);
        try
        {
            conn.Open();
            var state = new SyncStateDb(conn, time ?? TimeProvider.System);
            state.Initialize();
            return state;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private void Initialize()
    {
        Exec("PRAGMA journal_mode=WAL");
        Exec("PRAGMA synchronous=NORMAL");
        Exec("PRAGMA foreign_keys=OFF");
        // Tables, schema check and migration in one transaction: a crash midway leaves the old schema intact.
        RunInTransaction(Migrate);
        PurgeTus();
    }

    private void Migrate()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS spaces(
              id TEXT PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL, root_id TEXT NOT NULL,
              can_write INTEGER NOT NULL, status TEXT NULL, cursor TEXT NULL);
            CREATE TABLE IF NOT EXISTS items(
              id TEXT PRIMARY KEY, space_id TEXT NOT NULL, parent_id TEXT NULL, name TEXT NOT NULL, name_key TEXT NOT NULL,
              is_folder INTEGER NOT NULL, size INTEGER NOT NULL, version INTEGER NULL, etag TEXT NOT NULL,
              content_etag TEXT NULL, sha256 TEXT NULL, created_at INTEGER NOT NULL, modified_at INTEGER NOT NULL,
              caps INTEGER NOT NULL, listed INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS items_parent_name ON items(parent_id, name_key);
            CREATE INDEX IF NOT EXISTS items_space ON items(space_id);
            CREATE TABLE IF NOT EXISTS pins(item_id TEXT PRIMARY KEY, space_id TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS pin_exclusions(item_id TEXT PRIMARY KEY, space_id TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS uploads(
              id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT NOT NULL UNIQUE, kind TEXT NOT NULL, item_id TEXT NULL,
              parent_id TEXT NULL, name TEXT NULL, local_path TEXT NOT NULL, base_etag TEXT NULL,
              attempts INTEGER NOT NULL DEFAULT 0, next_attempt_at INTEGER NOT NULL, last_error TEXT NULL,
              space_id TEXT NULL);
            CREATE TABLE IF NOT EXISTS tus(
              key TEXT PRIMARY KEY, location TEXT NOT NULL, length INTEGER NOT NULL,
              modified_at INTEGER NOT NULL, created_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS pending_changes(
              seq INTEGER PRIMARY KEY AUTOINCREMENT, item_id TEXT NOT NULL, old TEXT NULL);
            """);

        var existing = Scalar("SELECT value FROM meta WHERE key='schema'");
        var version = existing is null ? 0 : int.Parse(existing, System.Globalization.CultureInfo.InvariantCulture);
        if (version > SchemaVersion)
            throw new InvalidOperationException($"State database schema {existing} is newer than supported {SchemaVersion}.");
        // New tables were added by the CREATE ... IF NOT EXISTS above already: 1 → 2 pin_exclusions and 2 → 3
        // pending_changes (both start empty). 3 → 4 added uploads.space_id. Then the version is recorded.
        if (version is > 0 and < 4) Exec("ALTER TABLE uploads ADD COLUMN space_id TEXT NULL");
        if (version < SchemaVersion)
            Exec("INSERT INTO meta(key, value) VALUES('schema', $v) ON CONFLICT(key) DO UPDATE SET value=$v",
                ("$v", SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    // ----- infrastructure -----

    public void Dispose()
    {
        lock (_gate) _db.Dispose();
    }

    /// <summary>Runs <paramref name="work"/> atomically; nested calls join the outer transaction.</summary>
    public void RunInTransaction(Action work) => RunInTransaction<object?>(() => { work(); return null; });

    private T RunInTransaction<T>(Func<T> work)
    {
        lock (_gate)
        {
            if (_txDepth > 0) return work();
            using var tx = _db.BeginTransaction();
            _txDepth = 1;
            try
            {
                var result = work();
                tx.Commit();
                return result;
            }
            finally
            {
                _txDepth = 0;
            }
        }
    }

    private SqliteCommand Cmd(string sql, params (string Name, object? Value)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private int Exec(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = Cmd(sql, args);
            return cmd.ExecuteNonQuery();
        }
    }

    private string? Scalar(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = Cmd(sql, args);
            var v = cmd.ExecuteScalar();
            return v is null or DBNull ? null : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = Cmd(sql, args);
            using var r = cmd.ExecuteReader();
            var list = new List<T>();
            while (r.Read()) list.Add(map(r));
            return list;
        }
    }

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();
    private static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
    private static string? NullableString(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    // ----- spaces -----

    /// <summary>
    /// Makes the stored space list equal to <paramref name="spaces"/>: new ones are added, known ones updated (keeping
    /// their cursor), spaces no longer listed are deleted with all their data.
    /// </summary>
    public void ReplaceSpaces(IReadOnlyList<SyncSpace> spaces) => RunInTransaction<object?>(() =>
    {
        var keep = spaces.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in Query("SELECT id FROM spaces", r => r.GetString(0)).Where(id => !keep.Contains(id)))
            DeleteSpace(gone);
        foreach (var s in spaces)
            Exec("""
                INSERT INTO spaces(id, kind, name, root_id, can_write, status) VALUES($id, $kind, $name, $root, $w, $status)
                ON CONFLICT(id) DO UPDATE SET kind=$kind, name=$name, root_id=$root, can_write=$w, status=$status
                """,
                ("$id", s.Id), ("$kind", s.Kind), ("$name", s.Name), ("$root", s.RootId), ("$w", s.CanWrite ? 1 : 0), ("$status", s.Status));
        return null;
    });

    public IReadOnlyList<SyncSpace> GetSpaces() =>
        Query("SELECT id, kind, name, root_id, can_write, status FROM spaces ORDER BY rowid",
            r => new SyncSpace(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4) != 0, NullableString(r, 5)));

    public string? GetCursor(string spaceId) => Scalar("SELECT cursor FROM spaces WHERE id=$id", ("$id", spaceId));

    public void SetCursor(string spaceId, string? cursor) =>
        Exec("UPDATE spaces SET cursor=$c WHERE id=$id", ("$c", cursor), ("$id", spaceId));

    /// <summary>Removes the space with its items, pins, exclusions and cursor. Queued uploads are kept (they are not space-bound).</summary>
    public void DeleteSpace(string spaceId) => RunInTransaction<object?>(() =>
    {
        Exec("DELETE FROM pins WHERE space_id=$id", ("$id", spaceId));
        Exec("DELETE FROM pin_exclusions WHERE space_id=$id", ("$id", spaceId));
        Exec("DELETE FROM items WHERE space_id=$id", ("$id", spaceId));
        Exec("DELETE FROM spaces WHERE id=$id", ("$id", spaceId));
        return null;
    });

    // ----- items -----

    private static ItemRecord ReadItem(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), NullableString(r, 2), r.GetString(3), r.GetInt32(4) != 0, r.GetInt64(5),
        r.IsDBNull(6) ? null : r.GetInt64(6), r.GetString(7), NullableString(r, 8), NullableString(r, 9),
        FromMs(r.GetInt64(10)), FromMs(r.GetInt64(11)), CapsFromMask(r.GetInt32(12)), r.GetInt32(13) != 0);

    private static int CapsToMask(SyncCapabilities c) =>
        (c.Read ? 1 : 0) | (c.Write ? 2 : 0) | (c.Rename ? 4 : 0) | (c.Move ? 8 : 0) | (c.Delete ? 16 : 0) | (c.AddChildren ? 32 : 0);

    private static SyncCapabilities CapsFromMask(int m) => new()
    {
        Read = (m & 1) != 0, Write = (m & 2) != 0, Rename = (m & 4) != 0,
        Move = (m & 8) != 0, Delete = (m & 16) != 0, AddChildren = (m & 32) != 0,
    };

    public ItemRecord? GetItem(string id) =>
        Query($"SELECT {ItemColumns} FROM items WHERE id=$id", ReadItem, ("$id", id)).FirstOrDefault();

    public IReadOnlyList<ItemRecord> GetChildren(string parentId) =>
        Query($"SELECT {ItemColumns} FROM items WHERE parent_id=$p ORDER BY name_key, id", ReadItem, ("$p", parentId));

    /// <summary>
    /// Finds a child by name, case- and Unicode-normalization-insensitively (the server's collision key). The match is
    /// lossy: if siblings differing only in case coexist, the one with the exact name wins, else the lowest id.
    /// </summary>
    public ItemRecord? Lookup(string parentId, string name) =>
        Query($"SELECT {ItemColumns} FROM items WHERE parent_id=$p AND name_key=$k ORDER BY (name = $n) DESC, id LIMIT 1", ReadItem,
            ("$p", parentId), ("$k", NameKey.Of(name)), ("$n", name)).FirstOrDefault();

    /// <summary>Inserts or updates items by id. The <c>listed</c> flag of existing rows is preserved.</summary>
    public void UpsertItems(IEnumerable<SyncItem> items) => RunInTransaction<object?>(() =>
    {
        foreach (var i in items)
            Exec("""
                INSERT INTO items(id, space_id, parent_id, name, name_key, is_folder, size, version, etag, content_etag,
                                  sha256, created_at, modified_at, caps, listed)
                VALUES($id, $space, $parent, $name, $key, $folder, $size, $version, $etag, $cetag, $sha, $created, $modified, $caps, 0)
                ON CONFLICT(id) DO UPDATE SET space_id=$space, parent_id=$parent, name=$name, name_key=$key, is_folder=$folder,
                  size=$size, version=$version, etag=$etag, content_etag=$cetag, sha256=$sha, created_at=$created,
                  modified_at=$modified, caps=$caps
                """,
                ("$id", i.Id), ("$space", i.SpaceOrPersonal), ("$parent", i.ParentId), ("$name", i.Name),
                ("$key", NameKey.Of(i.Name)), ("$folder", i.IsFolder ? 1 : 0), ("$size", i.Size), ("$version", i.Version),
                ("$etag", i.Etag), ("$cetag", i.ContentEtag), ("$sha", i.Sha256), ("$created", Ms(i.CreatedAt)),
                ("$modified", Ms(i.ModifiedAt)), ("$caps", CapsToMask(i.Capabilities)));
        return null;
    });

    public void MarkListed(string folderId, bool listed) =>
        Exec("UPDATE items SET listed=$l WHERE id=$id", ("$l", listed ? 1 : 0), ("$id", folderId));

    /// <summary>Deletes the item and all its descendants (and their pins and exclusions). Returns every deleted id, the item first.</summary>
    public IReadOnlyList<string> DeleteSubtree(string id) => RunInTransaction<IReadOnlyList<string>>(() =>
    {
        // An item has one parent, so a cycle of (wrong) parents below $id always leads back to $id itself: it ends there.
        var ids = Query("""
            WITH RECURSIVE sub(id, depth) AS (
              SELECT id, 0 FROM items WHERE id=$id
              UNION ALL
              SELECT i.id, sub.depth + 1 FROM items i JOIN sub ON i.parent_id = sub.id WHERE i.id <> $id)
            SELECT id FROM sub ORDER BY depth
            """, r => r.GetString(0), ("$id", id));
        foreach (var d in ids)
        {
            Exec("DELETE FROM items WHERE id=$id", ("$id", d));
            Exec("DELETE FROM pins WHERE item_id=$id", ("$id", d));
            Exec("DELETE FROM pin_exclusions WHERE item_id=$id", ("$id", d));
        }
        return ids;
    });

    /// <summary>The ancestors of the item, space root first, excluding the item itself. Empty for roots and unknown ids.</summary>
    public IReadOnlyList<ItemRecord> GetAncestors(string id)
    {
        var chain = Query($"""
            WITH RECURSIVE up(id, parent_id, depth) AS (
              SELECT id, parent_id, 0 FROM items WHERE id=$id
              UNION ALL
              SELECT i.id, i.parent_id, up.depth + 1 FROM items i JOIN up ON i.id = up.parent_id WHERE up.depth < 4096)
            SELECT {string.Join(", ", ItemColumns.Split(", ").Select(c => "i." + c))}
            FROM up JOIN items i ON i.id = up.id WHERE up.depth > 0 ORDER BY up.depth DESC
            """, ReadItem, ("$id", id));
        return chain;
    }

    // ----- changes the host has not taken yet -----

    /// <summary>
    /// Remembers that the platform still has to be told of these items' changes (called in the transaction that
    /// commits them). Only the id and the state before are kept: a replay reports the then current state.
    /// Returns the last sequence number, 0 when nothing was added.
    /// </summary>
    internal long AddPendingChanges(IEnumerable<(string ItemId, ItemRecord? Old)> changes) => RunInTransaction(() =>
    {
        long last = 0;
        foreach (var (id, old) in changes)
            last = long.Parse(Scalar("INSERT INTO pending_changes(item_id, old) VALUES($i, $o) RETURNING seq", ("$i", id),
                ("$o", old is null ? null : JsonSerializer.Serialize(old, StateJsonContext.Default.ItemRecord)))!,
                System.Globalization.CultureInfo.InvariantCulture);
        return last;
    });

    /// <summary>The changes not removed yet, oldest first.</summary>
    internal IReadOnlyList<(long Seq, string ItemId, ItemRecord? Old)> GetPendingChanges() =>
        Query("SELECT seq, item_id, old FROM pending_changes ORDER BY seq", r => (r.GetInt64(0), r.GetString(1),
            r.IsDBNull(2) ? null : JsonSerializer.Deserialize(r.GetString(2), StateJsonContext.Default.ItemRecord)));

    /// <summary>The platform took the changes <paramref name="first"/> to <paramref name="last"/>.</summary>
    internal void RemovePendingChanges(long first, long last) =>
        Exec("DELETE FROM pending_changes WHERE seq BETWEEN $f AND $l", ("$f", first), ("$l", last));

    // ----- pins -----

    public void Pin(string itemId, string spaceId) =>
        Exec("INSERT INTO pins(item_id, space_id) VALUES($i, $s) ON CONFLICT(item_id) DO UPDATE SET space_id=$s",
            ("$i", itemId), ("$s", spaceId));

    public void Unpin(string itemId) => Exec("DELETE FROM pins WHERE item_id=$i", ("$i", itemId));

    /// <summary>Pinned item ids, of one space or (null) of all.</summary>
    public IReadOnlyList<string> GetPins(string? spaceId = null) =>
        spaceId is null
            ? Query("SELECT item_id FROM pins ORDER BY item_id", r => r.GetString(0))
            : Query("SELECT item_id FROM pins WHERE space_id=$s ORDER BY item_id", r => r.GetString(0), ("$s", spaceId));

    /// <summary>
    /// Records that the item (with its subtree) is not kept on the device although a pinned ancestor covers it. The
    /// rules (nearest pin or exclusion wins) live in <c>PinManager</c>; this is only the row.
    /// </summary>
    public void Exclude(string itemId, string spaceId) =>
        Exec("INSERT INTO pin_exclusions(item_id, space_id) VALUES($i, $s) ON CONFLICT(item_id) DO UPDATE SET space_id=$s",
            ("$i", itemId), ("$s", spaceId));

    public void Include(string itemId) => Exec("DELETE FROM pin_exclusions WHERE item_id=$i", ("$i", itemId));

    /// <summary>Excluded item ids, of one space or (null) of all.</summary>
    public IReadOnlyList<string> GetExclusions(string? spaceId = null) =>
        spaceId is null
            ? Query("SELECT item_id FROM pin_exclusions ORDER BY item_id", r => r.GetString(0))
            : Query("SELECT item_id FROM pin_exclusions WHERE space_id=$s ORDER BY item_id", r => r.GetString(0), ("$s", spaceId));

    // ----- uploads -----

    /// <summary>
    /// Queues an upload; an existing row with the same <paramref name="key"/> is replaced by a row with a NEW id
    /// (attempts and error reset, due immediately), so completing or failing the superseded id does nothing.
    /// The space of the item (or folder) is stored too, as the mirror may have dropped both when the upload runs.
    /// Returns the row id.
    /// </summary>
    public long EnqueueUpload(string key, string kind, string? itemId, string? parentId, string? name, string localPath,
        string? baseEtag) => RunInTransaction(() =>
    {
        var space = Scalar("""
            SELECT COALESCE((SELECT space_id FROM items WHERE id=$item), (SELECT space_id FROM items WHERE id=$parent),
              (SELECT space_id FROM uploads WHERE key=$key))
            """, ("$item", itemId), ("$parent", parentId), ("$key", key));
        // Delete + insert (not upsert): the replacement gets a new id, so Complete/FailUpload of the superseded
        // id are no-ops and cannot drop the newer edit.
        Exec("DELETE FROM uploads WHERE key=$key", ("$key", key));
        Exec("""
            INSERT INTO uploads(key, kind, item_id, parent_id, name, local_path, base_etag, attempts, next_attempt_at, last_error, space_id)
            VALUES($key, $kind, $item, $parent, $name, $path, $etag, 0, $now, NULL, $space)
            """,
            ("$key", key), ("$kind", kind), ("$item", itemId), ("$parent", parentId), ("$name", name), ("$path", localPath),
            ("$etag", baseEtag), ("$now", Ms(_time.GetUtcNow())), ("$space", space));
        return long.Parse(Scalar("SELECT id FROM uploads WHERE key=$key", ("$key", key))!);
    });

    /// <summary>
    /// Uploads whose next attempt is due at <paramref name="now"/>, oldest first. There is no lease: callers must
    /// serialize dispatch (one dispatcher tracking in-flight ids) so a row is not handed to two workers.
    /// </summary>
    public IReadOnlyList<UploadRow> NextDueUploads(DateTimeOffset now, int max) =>
        Query("""
            SELECT id, key, kind, item_id, parent_id, name, local_path, base_etag, attempts, next_attempt_at, last_error, space_id
            FROM uploads WHERE next_attempt_at <= $now ORDER BY next_attempt_at, id LIMIT $max
            """,
            r => new UploadRow(r.GetInt64(0), r.GetString(1), r.GetString(2), NullableString(r, 3), NullableString(r, 4),
                NullableString(r, 5), r.GetString(6), NullableString(r, 7), r.GetInt32(8), FromMs(r.GetInt64(9)),
                NullableString(r, 10), NullableString(r, 11)),
            ("$now", Ms(now)), ("$max", max));

    /// <summary>The queued upload of <paramref name="key"/>, or null (uses the unique index on <c>key</c>).</summary>
    public UploadRow? GetUploadByKey(string key) =>
        Query("""
            SELECT id, key, kind, item_id, parent_id, name, local_path, base_etag, attempts, next_attempt_at, last_error, space_id
            FROM uploads WHERE key=$key
            """,
            r => new UploadRow(r.GetInt64(0), r.GetString(1), r.GetString(2), NullableString(r, 3), NullableString(r, 4),
                NullableString(r, 5), r.GetString(6), NullableString(r, 7), r.GetInt32(8), FromMs(r.GetInt64(9)),
                NullableString(r, 10), NullableString(r, 11)),
            ("$key", key)).FirstOrDefault();

    /// <summary>Postpones an upload without counting an attempt (the target is unavailable, not the upload broken).</summary>
    public void DeferUpload(long id, string error, DateTimeOffset nextAttemptAt) =>
        Exec("UPDATE uploads SET last_error=$e, next_attempt_at=$t WHERE id=$id",
            ("$e", error), ("$t", Ms(nextAttemptAt)), ("$id", id));

    public void CompleteUpload(long id) => Exec("DELETE FROM uploads WHERE id=$id", ("$id", id));

    /// <summary>Records a failed attempt: attempts+1, the error, and the time of the next try.</summary>
    public void FailUpload(long id, string error, DateTimeOffset nextAttemptAt) =>
        Exec("UPDATE uploads SET attempts=attempts+1, last_error=$e, next_attempt_at=$t WHERE id=$id",
            ("$e", error), ("$t", Ms(nextAttemptAt)), ("$id", id));

    /// <summary>Uploads that failed and wait for their next try are due at once; deferred ones keep their time.</summary>
    public void RetryUploadsNow() =>
        Exec("UPDATE uploads SET next_attempt_at=$now WHERE attempts>0 AND next_attempt_at>$now", ("$now", Ms(_time.GetUtcNow())));

    public int PendingUploadCount() => int.Parse(Scalar("SELECT COUNT(*) FROM uploads")!);

    // ----- tus (ITusStateStore) -----

    public string? Get(string key) => Scalar("SELECT location FROM tus WHERE key=$k", ("$k", key));

    public void Set(string key, string location, long length, DateTimeOffset modifiedAt) =>
        Exec("""
            INSERT INTO tus(key, location, length, modified_at, created_at) VALUES($k, $l, $len, $m, $c)
            ON CONFLICT(key) DO UPDATE SET location=$l, length=$len, modified_at=$m, created_at=$c
            """,
            ("$k", key), ("$l", location), ("$len", length), ("$m", Ms(modifiedAt)), ("$c", Ms(_time.GetUtcNow())));

    public void Remove(string key) => Exec("DELETE FROM tus WHERE key=$k", ("$k", key));

    private void PurgeTus() =>
        Exec("DELETE FROM tus WHERE created_at < $cutoff", ("$cutoff", Ms(_time.GetUtcNow() - TusRetention)));
}

/// <summary>Source-generated JSON metadata of what the state database stores as JSON.</summary>
[JsonSerializable(typeof(ItemRecord))]
internal sealed partial class StateJsonContext : JsonSerializerContext;
