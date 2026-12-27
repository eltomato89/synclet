using Microsoft.Data.Sqlite;
using Synclet.Sync.Core.Engine;

namespace Synclet.Sync.Placeholders;

/// <summary>
/// One local entry below the sync root. <see cref="ItemId"/> null = a local-only entry the server does not know
/// (kept after a remote delete); it must be uploaded as a new item. <see cref="LocalMtime"/>/<see cref="LocalSize"/>
/// are the file's state when it was last in sync (UTC ticks, bytes): a file whose current values differ is dirty.
/// <see cref="Populated"/>: the folder's children are known locally and kept current.
/// </summary>
public sealed record StateEntry(
    string Path,
    string? ItemId,
    string LocalName,
    string ServerName,
    bool IsFolder,
    long LocalMtime,
    long LocalSize,
    long? SyncedVersion,
    bool Populated);

/// <summary>
/// An upload the processor queued and whose completion it waits for. <see cref="Mtime"/>/<see cref="Size"/> are the
/// file's state when it was queued; <see cref="CurrentPath"/> is where the file is now (it differs from the request's
/// path after a folder above it was renamed).
/// </summary>
public sealed record QueuedUpload(long Seq, UploadRequest Request, long Mtime, long Size, string CurrentPath);

/// <summary>
/// A finished upload of a new local item whose adoption failed (<see cref="Path"/>: where the item is now, claimed):
/// the processor adopts it as <see cref="ItemId"/> again later, as it was uploaded (<see cref="SpaceId"/>,
/// <see cref="ParentId"/>, <see cref="Name"/>, <see cref="Version"/>, <see cref="Etag"/>, <see cref="ContentEtag"/>;
/// a newer server state is applied after that like a remote change). <see cref="Mtime"/>/<see cref="Size"/>: the
/// uploaded state of the file (<see cref="StampsKnown"/> false: unknown). <see cref="KeepLocalName"/>: the item follows
/// the local name and place (a pending local move). <see cref="DeletedOnServer"/>: the server deleted the item; the
/// file stays local and is uploaded again only when it changes (<see cref="Mtime"/>/<see cref="Size"/> are then its
/// state at the delete).
/// </summary>
public sealed record PendingAdoption(string Path, string ItemId, string SpaceId, string? ParentId, string Name, long? Version,
    string Etag, string? ContentEtag, long Mtime, long Size, bool StampsKnown, bool KeepLocalName, bool DeletedOnServer = false);

/// <summary>
/// The placeholder engine's own SQLite state: which local path belongs to which server item. Paths are
/// <see cref="RelPath"/> paths compared ordinally. Thread-safe: one connection guarded by a lock.
/// </summary>
public sealed class LocalState : IDisposable
{
    private const string Columns =
        "path, item_id, local_name, server_name, is_folder, local_mtime, local_size, synced_version, populated";

    /// <summary>Collation of this connection (not used in the schema): like NTFS, also for letters beyond ASCII.</summary>
    private const string IgnoreCase = "PATH_NOCASE";

    private readonly SqliteConnection _db;
    private readonly object _gate = new();
    private int _txDepth;
    private long _moves;

    /// <summary>Counts the calls of <see cref="Rebase"/>: has an item been moved since?</summary>
    internal long Moves => Interlocked.Read(ref _moves);

    private LocalState(SqliteConnection db) => _db = db;

    public static LocalState Open(string path)
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        return Create(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false, // release the file handle on Dispose (Windows)
        }.ToString());
    }

    public static LocalState InMemory() => Create("Data Source=:memory:");

    private static LocalState Create(string connectionString)
    {
        var conn = new SqliteConnection(connectionString);
        try
        {
            conn.Open();
            conn.CreateCollation(IgnoreCase, StringComparer.OrdinalIgnoreCase.Compare);
            var state = new LocalState(conn);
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
        Exec("""
            CREATE TABLE IF NOT EXISTS entries(
              path TEXT PRIMARY KEY, item_id TEXT NULL, local_name TEXT NOT NULL, server_name TEXT NOT NULL,
              is_folder INTEGER NOT NULL, local_mtime INTEGER NOT NULL, local_size INTEGER NOT NULL,
              synced_version INTEGER NULL, populated INTEGER NOT NULL DEFAULT 0);
            CREATE UNIQUE INDEX IF NOT EXISTS entries_item ON entries(item_id);
            CREATE TABLE IF NOT EXISTS unconfirmed(item_id TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS uploads(
              seq INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT NOT NULL, item_id TEXT NULL, parent_id TEXT NULL,
              name TEXT NULL, local_path TEXT NOT NULL, base_etag TEXT NULL, mtime INTEGER NOT NULL,
              size INTEGER NOT NULL, current_path TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS pending_moves(item_id TEXT PRIMARY KEY, path TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS apply_retries(item_id TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS pending_adoptions(
              path TEXT PRIMARY KEY, item_id TEXT NOT NULL, space_id TEXT NOT NULL, parent_id TEXT NULL, name TEXT NOT NULL,
              version INTEGER NULL, etag TEXT NOT NULL, content_etag TEXT NULL, mtime INTEGER NOT NULL, size INTEGER NOT NULL,
              stamps_known INTEGER NOT NULL, keep_local_name INTEGER NOT NULL, deleted INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS spaces_state(space_id TEXT PRIMARY KEY, read_only INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS flags(name TEXT PRIMARY KEY);
            """);
    }

    public void Dispose()
    {
        lock (_gate) _db.Dispose();
    }

    /// <summary>Runs <paramref name="work"/> atomically; nested calls join the outer transaction.</summary>
    public void RunInTransaction(Action work)
    {
        lock (_gate)
        {
            if (_txDepth > 0)
            {
                work();
                return;
            }
            using var tx = _db.BeginTransaction();
            _txDepth = 1;
            try
            {
                work();
                tx.Commit();
            }
            finally
            {
                _txDepth = 0;
            }
        }
    }

    // ----- reads -----

    public StateEntry? Get(string path) =>
        Query($"SELECT {Columns} FROM entries WHERE path=$p", ("$p", path)).FirstOrDefault();

    /// <summary>
    /// The entry of a path as Windows reports it, also when it differs from the stored one in case (NTFS does not tell
    /// them apart; an entry with exactly this path wins). Not for case-sensitive file systems. Without an exact match all
    /// paths are scanned.
    /// </summary>
    public StateEntry? Find(string path) =>
        Get(path) ?? Query($"SELECT {Columns} FROM entries WHERE length(path)=length($p) AND path=$p COLLATE {IgnoreCase} ORDER BY path",
            ("$p", path)).FirstOrDefault();

    public StateEntry? GetByItem(string itemId) =>
        Query($"SELECT {Columns} FROM entries WHERE item_id=$i", ("$i", itemId)).FirstOrDefault();

    /// <summary>The direct children of <paramref name="parentPath"/> (<c>""</c> = the space folders), ordered by path.</summary>
    public IReadOnlyList<StateEntry> Children(string parentPath)
    {
        var below = parentPath.Length == 0
            ? Query($"SELECT {Columns} FROM entries WHERE instr(path, '/')=0 ORDER BY path")
            : Query($"SELECT {Columns} FROM entries WHERE path > $lo AND path < $hi ORDER BY path",
                ("$lo", parentPath + "/"), ("$hi", parentPath + "0"));
        return below.Where(e => RelPath.Parent(e.Path) == parentPath).ToList();
    }

    /// <summary><paramref name="path"/> itself (if stored) and everything below it, ordered by path (parents first).</summary>
    public IReadOnlyList<StateEntry> Subtree(string path) =>
        Query($"SELECT {Columns} FROM entries WHERE path=$p OR (path > $lo AND path < $hi) ORDER BY path",
            ("$p", path), ("$lo", path + "/"), ("$hi", path + "0"));

    /// <summary>The entries whose local name starts with <paramref name="prefix"/>, ordered by path.</summary>
    public IReadOnlyList<StateEntry> EntriesNamedLike(string prefix) =>
        Query($"SELECT {Columns} FROM entries WHERE substr(local_name, 1, length($p))=$p ORDER BY path", ("$p", prefix));

    /// <summary>Paths of the local-only entries (no server item), ordered by path.</summary>
    public IReadOnlyList<string> UnsyncedPaths() =>
        Query($"SELECT {Columns} FROM entries WHERE item_id IS NULL ORDER BY path").Select(e => e.Path).ToList();

    // ----- writes -----

    public void Upsert(StateEntry e) =>
        Exec($"""
            INSERT INTO entries({Columns}) VALUES($p, $i, $ln, $sn, $f, $m, $s, $v, $pop)
            ON CONFLICT(path) DO UPDATE SET item_id=excluded.item_id, local_name=excluded.local_name,
              server_name=excluded.server_name, is_folder=excluded.is_folder, local_mtime=excluded.local_mtime,
              local_size=excluded.local_size, synced_version=excluded.synced_version, populated=excluded.populated
            """,
            ("$p", e.Path), ("$i", e.ItemId), ("$ln", e.LocalName), ("$sn", e.ServerName), ("$f", e.IsFolder ? 1 : 0),
            ("$m", e.LocalMtime), ("$s", e.LocalSize), ("$v", e.SyncedVersion), ("$pop", e.Populated ? 1 : 0));

    public void Remove(string path) => Exec("DELETE FROM entries WHERE path=$p", ("$p", path));

    /// <summary>Removes <paramref name="path"/> and everything below it.</summary>
    public void RemoveSubtree(string path) =>
        Exec("DELETE FROM entries WHERE path=$p OR (path > $lo AND path < $hi)",
            ("$p", path), ("$lo", path + "/"), ("$hi", path + "0"));

    /// <summary>Moves the entry at <paramref name="from"/> and everything below it to <paramref name="to"/>.</summary>
    public void Rebase(string from, string to) => RunInTransaction(() =>
    {
        Interlocked.Increment(ref _moves);
        var moved = Subtree(from);
        RemoveSubtree(from);
        foreach (var e in moved) Upsert(e with { Path = RelPath.Rebase(e.Path, from, to) });
        foreach (var (id, path) in PendingMoves())
            if (RelPath.IsSameOrDescendant(path, from)) SetPendingMove(id, RelPath.Rebase(path, from, to));
    });

    /// <summary>
    /// Remembers that the placeholder of <paramref name="itemId"/> is stored but not known to exist on disk yet
    /// (Windows creates it after FETCH_PLACEHOLDERS). Missing on disk, it is not a local delete.
    /// </summary>
    public void MarkUnconfirmed(string itemId) =>
        Exec("INSERT OR IGNORE INTO unconfirmed(item_id) VALUES($i)", ("$i", itemId));

    /// <summary>The placeholder of <paramref name="itemId"/> exists (or existed) on disk.</summary>
    public void Confirm(string itemId) => Exec("DELETE FROM unconfirmed WHERE item_id=$i", ("$i", itemId));

    public bool IsUnconfirmed(string itemId)
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT 1 FROM unconfirmed WHERE item_id=$i", [("$i", itemId)]);
            return cmd.ExecuteScalar() is not null;
        }
    }

    // ----- queued uploads -----

    /// <summary>Remembers a queued upload; returns it with its sequence number (later = larger).</summary>
    public QueuedUpload AddUpload(UploadRequest r, long mtime, long size, string currentPath)
    {
        lock (_gate)
        {
            using var cmd = Cmd("""
                INSERT INTO uploads(key, item_id, parent_id, name, local_path, base_etag, mtime, size, current_path)
                VALUES($k, $i, $p, $n, $l, $b, $m, $s, $c); SELECT last_insert_rowid()
                """,
                [("$k", r.Key), ("$i", r.ItemId), ("$p", r.ParentId), ("$n", r.Name), ("$l", r.LocalPath),
                 ("$b", r.BaseEtag), ("$m", mtime), ("$s", size), ("$c", currentPath)]);
            return new QueuedUpload((long)cmd.ExecuteScalar()!, r, mtime, size, currentPath);
        }
    }

    /// <summary>All remembered uploads, oldest first.</summary>
    public IReadOnlyList<QueuedUpload> Uploads()
    {
        lock (_gate)
        {
            using var cmd = Cmd(
                "SELECT seq, key, item_id, parent_id, name, local_path, base_etag, mtime, size, current_path FROM uploads ORDER BY seq", []);
            using var r = cmd.ExecuteReader();
            var list = new List<QueuedUpload>();
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            while (r.Read())
                list.Add(new QueuedUpload(r.GetInt64(0), new UploadRequest(r.GetString(1), S(2), S(3), S(4), r.GetString(5), S(6)),
                    r.GetInt64(7), r.GetInt64(8), r.GetString(9)));
            return list;
        }
    }

    public void RemoveUpload(long seq) => Exec("DELETE FROM uploads WHERE seq=$q", ("$q", seq));

    public void SetUploadPath(long seq, string currentPath) =>
        Exec("UPDATE uploads SET current_path=$c WHERE seq=$q", ("$c", currentPath), ("$q", seq));

    public void SetPopulated(string path, bool populated) =>
        Exec("UPDATE entries SET populated=$v WHERE path=$p", ("$v", populated ? 1 : 0), ("$p", path));

    // ----- pending local moves -----

    /// <summary>
    /// Remembers that the server item <paramref name="itemId"/> is to be moved to the local item at
    /// <paramref name="path"/> (its file was renamed or moved while it was uploaded). The target follows
    /// <see cref="Rebase"/> (a folder above it moved); the engine does not move or rename the item meanwhile.
    /// </summary>
    public void SetPendingMove(string itemId, string path) =>
        Exec("INSERT INTO pending_moves(item_id, path) VALUES($i, $p) ON CONFLICT(item_id) DO UPDATE SET path=excluded.path",
            ("$i", itemId), ("$p", path));

    /// <summary>The target of the pending local move of <paramref name="itemId"/>, or null.</summary>
    public string? PendingMove(string itemId)
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT path FROM pending_moves WHERE item_id=$i", [("$i", itemId)]);
            return cmd.ExecuteScalar() as string;
        }
    }

    /// <summary>All pending local moves, ordered by item id.</summary>
    public IReadOnlyList<(string ItemId, string Path)> PendingMoves()
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT item_id, path FROM pending_moves ORDER BY item_id", []);
            using var r = cmd.ExecuteReader();
            var list = new List<(string, string)>();
            while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
            return list;
        }
    }

    public void RemovePendingMove(string itemId) => Exec("DELETE FROM pending_moves WHERE item_id=$i", ("$i", itemId));

    // ----- failed applies -----

    /// <summary>
    /// Remembers that a remote change of <paramref name="itemId"/> could not be applied locally and is to be tried
    /// again (also after a restart).
    /// </summary>
    public void MarkRetry(string itemId) =>
        Exec("INSERT OR IGNORE INTO apply_retries(item_id) VALUES($i)", ("$i", itemId));

    /// <summary>The change of <paramref name="itemId"/> was applied.</summary>
    public void ClearRetry(string itemId) => Exec("DELETE FROM apply_retries WHERE item_id=$i", ("$i", itemId));

    /// <summary>The items marked by <see cref="MarkRetry"/>, ordered by id.</summary>
    public IReadOnlyList<string> Retries()
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT item_id FROM apply_retries ORDER BY item_id", []);
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }
    }

    // ----- failed adoptions -----

    private const string AdoptionColumns =
        "path, item_id, space_id, parent_id, name, version, etag, content_etag, mtime, size, stamps_known, keep_local_name, deleted";

    public void SetPendingAdoption(PendingAdoption a) =>
        Exec($"""
            INSERT OR REPLACE INTO pending_adoptions({AdoptionColumns})
            VALUES($p, $i, $sp, $pa, $n, $v, $e, $ce, $m, $s, $k, $l, $d)
            """,
            ("$p", a.Path), ("$i", a.ItemId), ("$sp", a.SpaceId), ("$pa", a.ParentId), ("$n", a.Name), ("$v", a.Version),
            ("$e", a.Etag), ("$ce", a.ContentEtag), ("$m", a.Mtime), ("$s", a.Size), ("$k", a.StampsKnown ? 1 : 0),
            ("$l", a.KeepLocalName ? 1 : 0), ("$d", a.DeletedOnServer ? 1 : 0));

    public void RemovePendingAdoption(string path) => Exec("DELETE FROM pending_adoptions WHERE path=$p", ("$p", path));

    /// <summary>All pending adoptions, ordered by path.</summary>
    public IReadOnlyList<PendingAdoption> PendingAdoptions()
    {
        lock (_gate)
        {
            using var cmd = Cmd($"SELECT {AdoptionColumns} FROM pending_adoptions ORDER BY path", []);
            using var r = cmd.ExecuteReader();
            var list = new List<PendingAdoption>();
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            while (r.Read())
                list.Add(new PendingAdoption(r.GetString(0), r.GetString(1), r.GetString(2), S(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetInt64(5), r.GetString(6), S(7), r.GetInt64(8), r.GetInt64(9), r.GetInt64(10) != 0,
                    r.GetInt64(11) != 0, r.GetInt64(12) != 0));
            return list;
        }
    }

    // ----- spaces -----

    /// <summary>The read-only state last applied to the tree of space <paramref name="spaceId"/>, or null (never).</summary>
    public bool? SpaceReadOnly(string spaceId)
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT read_only FROM spaces_state WHERE space_id=$s", [("$s", spaceId)]);
            return cmd.ExecuteScalar() is long v ? v != 0 : null;
        }
    }

    public void SetSpaceReadOnly(string spaceId, bool readOnly) =>
        Exec("INSERT INTO spaces_state(space_id, read_only) VALUES($s, $r) ON CONFLICT(space_id) DO UPDATE SET read_only=excluded.read_only",
            ("$s", spaceId), ("$r", readOnly ? 1 : 0));

    /// <summary>Forgets the state of every space not in <paramref name="spaceIds"/>.</summary>
    public void RetainSpaces(IReadOnlySet<string> spaceIds) => RunInTransaction(() =>
    {
        List<string> stored;
        lock (_gate)
        {
            using var cmd = Cmd("SELECT space_id FROM spaces_state", []);
            using var r = cmd.ExecuteReader();
            stored = [];
            while (r.Read()) stored.Add(r.GetString(0));
        }
        foreach (var id in stored.Where(id => !spaceIds.Contains(id)))
            Exec("DELETE FROM spaces_state WHERE space_id=$s", ("$s", id));
    });

    // ----- rebuild -----

    /// <summary>
    /// The sync root was (or is about to be) unregistered: its online-only files were removed and its placeholders may be
    /// regular items, so what is missing on disk was not deleted by the user. Set before the sync root is cleaned up or
    /// registered again; <see cref="PlaceholderEngine.RefreshSpaces"/> then brings the missing items back and clears it.
    /// </summary>
    public bool RebuildPending
    {
        get
        {
            lock (_gate)
            {
                using var cmd = Cmd("SELECT 1 FROM flags WHERE name='rebuild'", []);
                return cmd.ExecuteScalar() is not null;
            }
        }
        set => Exec(value ? "INSERT OR IGNORE INTO flags(name) VALUES('rebuild')" : "DELETE FROM flags WHERE name='rebuild'");
    }

    // ----- infrastructure -----

    private SqliteCommand Cmd(string sql, (string Name, object? Value)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private void Exec(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = Cmd(sql, args);
            cmd.ExecuteNonQuery();
        }
    }

    private List<StateEntry> Query(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = Cmd(sql, args);
            using var r = cmd.ExecuteReader();
            var list = new List<StateEntry>();
            while (r.Read())
                list.Add(new StateEntry(
                    r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetInt64(4) != 0, r.GetInt64(5), r.GetInt64(6), r.IsDBNull(7) ? null : r.GetInt64(7),
                    r.GetInt64(8) != 0));
            return list;
        }
    }
}
