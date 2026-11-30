using Microsoft.Data.Sqlite;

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
/// The placeholder engine's own SQLite state: which local path belongs to which server item. Paths are
/// <see cref="RelPath"/> paths compared ordinally. Thread-safe: one connection guarded by a lock.
/// </summary>
public sealed class LocalState : IDisposable
{
    private const string Columns =
        "path, item_id, local_name, server_name, is_folder, local_mtime, local_size, synced_version, populated";

    private readonly SqliteConnection _db;
    private readonly object _gate = new();
    private int _txDepth;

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
        var moved = Subtree(from);
        RemoveSubtree(from);
        foreach (var e in moved) Upsert(e with { Path = RelPath.Rebase(e.Path, from, to) });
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

    public void SetPopulated(string path, bool populated) =>
        Exec("UPDATE entries SET populated=$v WHERE path=$p", ("$v", populated ? 1 : 0), ("$p", path));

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
