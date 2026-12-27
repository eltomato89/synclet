using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Naming;

namespace Synclet.Sync.Core.Tests.Fakes;

/// <summary>
/// In-memory Sync API v1 (SYNC_API.md) with several spaces, each with its own journal and cursor: keyset-paged
/// <c>children</c>, coalesced <c>changes</c>, <c>410 cursor_expired</c>, <c>503 space_unavailable</c> for missing
/// spaces, <c>404</c> for removed ones, If-Match/412, <c>onConflict</c> fail/rename, <c>400 invalid_name</c> by the
/// server's name rules, moves between spaces, <c>413</c> above the upload limit and <c>507</c> without free storage. <see cref="FakeServerHttp"/> serves it over HTTP.
/// Thread-safe: every action and call runs atomically under one lock (a test may change the server while the
/// runtime reads it), so a <c>changes</c> page and its cursor always match. <see cref="BeforeCall"/> and
/// <see cref="BeforeCallAsync"/> run before the call takes the lock.
/// </summary>
public sealed class FakeSyncServer : ISyncApi
{
    private sealed class Node(SyncItem item)
    {
        public SyncItem Item = item;
        public byte[] Content = [];
    }

    private sealed class Space(SyncSpace info)
    {
        public SyncSpace Info = info;
        public long ExpiredBefore;
        public bool Removed;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);
    private readonly List<Space> _spaces = [];
    private readonly List<(long Seq, string Space, string Id)> _journal = [];
    private long _seq = 100;
    private long _freeBytes = long.MaxValue;
    private int _nextId = 1;
    private DateTimeOffset _now = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);

    public FakeSyncServer()
    {
        _spaces.Add(new Space(new SyncSpace(SyncIds.PersonalSpace, SyncIds.PersonalSpace, "Meine Dateien", SyncIds.PersonalRoot, true, "available")));
        AddRoot(SyncIds.PersonalSpace, SyncIds.PersonalRoot, "anna");
    }

    /// <summary>Page size of <c>children</c> and <c>changes</c> (the real server: 500).</summary>
    public int PageSize { get; set; } = 500;

    /// <summary>The server's upload limit (<c>maxUploadBytes</c>): longer content answers 413 <c>too_large</c>.</summary>
    public long MaxUploadBytes { get; set; } = 1L << 40;

    /// <summary>Free storage: uploads use it up, content that does not fit answers 507 <c>insufficient_storage</c>.</summary>
    public long FreeBytes { get => Locked(() => _freeBytes); set => Locked(() => _freeBytes = value); }

    /// <summary>The connection breaks after this many bytes of a download; null: never.</summary>
    public long? BreakDownloadsAfter { get; set; }

    /// <summary>Every call in order, e.g. <c>children d_0001 &lt;token&gt;</c>, <c>changes personal 104</c>, <c>put f_0002 If-Match v1</c>.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Runs at the start of every call with its <see cref="Calls"/> entry: mutate the server or throw to inject a failure.</summary>
    public Action<string>? BeforeCall { get; set; }

    /// <summary>Awaited after <see cref="BeforeCall"/>: lets a test hold a call open.</summary>
    public Func<string, Task>? BeforeCallAsync { get; set; }

    public bool Unregistered { get; private set; }

    /// <summary>A new journal entry (space, its cursor); raised under the lock, so a handler must not wait.</summary>
    public event Action<string, string>? Journaled;

    public SyncItem this[string id] => Locked(() => _nodes[id].Item);
    public bool Exists(string id) => Locked(() => _nodes.ContainsKey(id));
    public byte[] Content(string id) => Locked(() => _nodes[id].Content);
    public string ContentText(string id) => Encoding.UTF8.GetString(Content(id));
    public string RootOf(string spaceId) => Locked(() => SpaceById(spaceId).Info.RootId);

    // ---------------- server-side actions (tests) ----------------

    /// <summary>Adds a team folder (or external storage) the user can read; returns its space id.</summary>
    public string AddSpace(string name, string kind = "shared", bool canWrite = true)
    {
        lock (_lock)
        {
            var id = $"5{_nextId++:D7}-0000-4000-8000-000000000000";
            _spaces.Add(new Space(new SyncSpace(id, kind, name, "r_" + id, canWrite, "available")));
            AddRoot(id, "r_" + id, name);
            return id;
        }
    }

    public void RenameSpace(string spaceId, string name)
    {
        lock (_lock)
        {
            var s = SpaceById(spaceId);
            s.Info = s.Info with { Name = name };
            var root = _nodes[s.Info.RootId];
            root.Item = root.Item with { Name = name };
        }
    }

    /// <summary>Storage not mounted: <c>status: "missing"</c>, every content route of the space → 503.</summary>
    public void SetMissing(string spaceId, bool missing = true)
    {
        lock (_lock)
        {
            var s = SpaceById(spaceId);
            s.Info = s.Info with { Status = missing ? "missing" : "available" };
        }
    }

    /// <summary>Access revoked: the space leaves <c>/account</c> and its ids answer 404.</summary>
    public void RemoveSpace(string spaceId) => Locked(() => SpaceById(spaceId).Removed = true);

    /// <summary>Every cursor of the space issued so far answers 410 <c>cursor_expired</c>.</summary>
    public void ExpireCursors(string spaceId) => Locked(() => SpaceById(spaceId).ExpiredBefore = ++_seq);

    public SyncItem AddFolder(string parentId, string name)
    {
        lock (_lock)
        {
            var parent = _nodes[parentId].Item;
            var space = SpaceById(parent.SpaceOrPersonal);
            var item = new SyncItem
            {
                Id = $"d_{_nextId++:D4}", ParentId = parentId, Type = SyncIds.Folder, Kind = SyncIds.Folder, Name = name,
                Etag = NextFolderEtag(), CreatedAt = NextTime(), ModifiedAt = _now, SpaceId = space.Info.Id,
                Capabilities = Caps(space, folder: true),
            };
            _nodes[item.Id] = new Node(item);
            Journal(item);
            return item;
        }
    }

    public SyncItem AddFile(string parentId, string name, string text = "") => AddFile(parentId, name, Encoding.UTF8.GetBytes(text));

    public SyncItem AddFile(string parentId, string name, byte[] content, DateTimeOffset? modifiedAt = null)
    {
        lock (_lock)
        {
            var parent = _nodes[parentId].Item;
            var space = SpaceById(parent.SpaceOrPersonal);
            var item = new SyncItem
            {
                Id = $"f_{_nextId++:D4}", ParentId = parentId, Type = SyncIds.File, Kind = SyncIds.File, Name = name,
                Size = content.Length, Mime = "application/octet-stream", Version = 1, Sha256 = Sha(content), Etag = "v1",
                ContentEtag = "v1", CreatedAt = NextTime(), ModifiedAt = modifiedAt ?? _now, SpaceId = space.Info.Id,
                Capabilities = Caps(space, folder: false),
            };
            _nodes[item.Id] = new Node(item) { Content = content };
            Journal(item);
            return item;
        }
    }

    /// <summary>Rename (files keep their etag, folders get a new one, §4.4).</summary>
    public SyncItem Rename(string id, string name) => Locked(() =>
        Update(id, i => i with { Name = name, Etag = i.IsFolder ? NextFolderEtag() : i.Etag }));

    public SyncItem Write(string id, string text) => Write(id, Encoding.UTF8.GetBytes(text), null);

    /// <summary>Move within the space or, when <paramref name="parentId"/> is in another space, to that space.</summary>
    public SyncItem Move(string id, string parentId)
    {
        lock (_lock)
        {
            var item = _nodes[id].Item;
            var target = _nodes[parentId].Item;
            if (target.SpaceOrPersonal == item.SpaceOrPersonal)
                return Update(id, i => i with { ParentId = parentId, Etag = i.IsFolder ? NextFolderEtag() : i.Etag });
            return MoveToSpace(id, parentId);
        }
    }

    /// <summary>
    /// Moves the item with its subtree into the space of <paramref name="parentId"/>: ids stay, the old space reports
    /// a delete and the new one an upsert for each of them (§5).
    /// </summary>
    public SyncItem MoveToSpace(string id, string parentId)
    {
        lock (_lock)
        {
            var target = _nodes[parentId].Item;
            var newSpace = SpaceById(target.SpaceOrPersonal);
            var subtree = Subtree(id).ToList();
            foreach (var d in subtree) Journal(_nodes[d].Item.SpaceOrPersonal, d);
            foreach (var d in subtree)
            {
                var n = _nodes[d];
                n.Item = n.Item with
                {
                    SpaceId = newSpace.Info.Id,
                    ParentId = d == id ? parentId : n.Item.ParentId,
                    Etag = n.Item.IsFolder ? NextFolderEtag() : n.Item.Etag,
                    Capabilities = Caps(newSpace, n.Item.IsFolder),
                };
                Journal(n.Item);
            }
            return _nodes[id].Item;
        }
    }

    /// <summary>Delete to the trash: a delete for the item and every descendant.</summary>
    public void Delete(string id)
    {
        lock (_lock)
        {
            foreach (var d in Subtree(id).ToList())
            {
                var space = _nodes[d].Item.SpaceOrPersonal;
                _nodes.Remove(d);
                Journal(space, d);
            }
        }
    }

    // ---------------- ISyncApi ----------------

    public async Task<SyncAccount> GetAccountAsync(CancellationToken ct = default)
    {
        await CallAsync("account");
        lock (_lock)
        {
            var visible = _spaces.Where(s => !s.Removed)
                .Select(s => s.Info with { CanWrite = s.Info.CanWrite && s.Info.IsAvailable }).ToList();
            return new SyncAccount
            {
                UserId = "u1", Email = "anna@example.com", DisplayName = "Anna", OrganizationId = "srv1:u1", Slug = "anna",
                Spaces = visible, MaxUploadBytes = MaxUploadBytes, Cursor = _seq.ToString(CultureInfo.InvariantCulture),
            };
        }
    }

    public async Task<SyncItem> GetItemAsync(string id, CancellationToken ct = default)
    {
        await CallAsync($"item {id}");
        lock (_lock)
        {
            return Readable(id).Item;
        }
    }

    public async Task<ChildrenPage> ListChildrenAsync(string id, string? pageToken, CancellationToken ct = default)
    {
        await CallAsync(pageToken is null ? $"children {id}" : $"children {id} {pageToken}");
        lock (_lock)
        {
            var folder = Readable(id);
            if (!folder.Item.IsFolder) throw Error(HttpStatusCode.BadRequest, SyncErrorCodes.InvalidRequest);
            var cursor = _seq.ToString(CultureInfo.InvariantCulture);
            var all = _nodes.Values.Select(n => n.Item).Where(i => i.ParentId == id)
                .Select(i => (Key: (i.IsFolder ? "0:" : "1:") + i.Id, Item: i))
                .OrderBy(x => x.Key, StringComparer.Ordinal).ToList();
            var rest = pageToken is null ? all : all.Where(x => string.CompareOrdinal(x.Key, pageToken) > 0).ToList();
            var page = rest.Take(PageSize).ToList();
            var next = rest.Count > PageSize ? page[^1].Key : null;
            return new ChildrenPage(page.Select(x => x.Item).ToList(), next, cursor);
        }
    }

    public async Task<string> GetCursorAsync(string spaceId, CancellationToken ct = default)
    {
        await CallAsync($"cursor {spaceId}");
        lock (_lock)
        {
            AvailableSpace(spaceId);
            return _seq.ToString(CultureInfo.InvariantCulture);
        }
    }

    public async Task<ChangesPage> GetChangesAsync(string spaceId, string cursor, CancellationToken ct = default)
    {
        await CallAsync($"changes {spaceId} {cursor}");
        lock (_lock)
        {
            var space = AvailableSpace(spaceId);
            if (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var c))
                throw Error(HttpStatusCode.BadRequest, SyncErrorCodes.InvalidRequest);
            if (c < space.ExpiredBefore || c > _seq) throw Error(HttpStatusCode.Gone, SyncErrorCodes.CursorExpired);
            var latest = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (seq, s, id) in _journal)
                if (seq > c && s == spaceId) latest[id] = seq;
            var ordered = latest.OrderBy(kv => kv.Value).ToList();
            var page = ordered.Take(PageSize).ToList();
            var hasMore = ordered.Count > PageSize;
            var changes = page.Select(kv => _nodes.TryGetValue(kv.Key, out var n) && n.Item.SpaceOrPersonal == spaceId
                ? new SyncChange(SyncIds.Upsert, n.Item, null)
                : new SyncChange(SyncIds.Delete, null, kv.Key)).ToList();
            var next = hasMore ? page[^1].Value : _seq;
            return new ChangesPage(changes, next.ToString(CultureInfo.InvariantCulture), hasMore);
        }
    }

    public async Task<long> DownloadAsync(string id, Stream destination, long offset, long? length, string? ifRange,
        IProgress<long>? progress, CancellationToken ct = default)
    {
        await CallAsync($"download {id} {offset}" + (length is { } l ? $"+{l}" : ""));
        byte[] content;
        bool whole;
        lock (_lock)
        {
            var n = Readable(id);
            if (n.Item.IsFolder) throw Error(HttpStatusCode.NotFound, SyncErrorCodes.NotFound);
            whole = ifRange is not null && ifRange != n.Item.ContentEtag;
            content = n.Content;
        }
        if (whole && length is not null)
            throw new SyncApiException(HttpStatusCode.OK, SyncErrorCodes.RangeIgnored, "range ignored", null, null);
        if (whole) offset = 0;
        if (offset > content.Length) throw Error(HttpStatusCode.RequestedRangeNotSatisfiable, SyncErrorCodes.RangeNotSatisfiable);
        if (whole && destination.CanSeek) destination.SetLength(0);
        var count = (int)Math.Min(length ?? long.MaxValue, content.Length - offset);
        if (BreakDownloadsAfter is { } limit && limit < count)
        {
            await destination.WriteAsync(content.AsMemory((int)offset, (int)limit), ct);
            throw SyncApiException.Transport(new IOException("connection reset"));
        }
        await destination.WriteAsync(content.AsMemory((int)offset, count), ct);
        progress?.Report(count);
        return count;
    }

    public async Task<SyncItem> ReplaceContentAsync(string id, string ifMatch, Stream content, long length,
        DateTimeOffset? modifiedAt, IProgress<long>? progress, CancellationToken ct = default)
    {
        await CallAsync($"put {id} If-Match {ifMatch}");
        void Check()
        {
            var n = Writable(id);
            if (n.Item.IsFolder) throw Error(HttpStatusCode.BadRequest, SyncErrorCodes.InvalidRequest);
            var etag = ifMatch.Trim().Replace("W/", "", StringComparison.Ordinal).Trim('"');
            if (etag != "*" && etag != n.Item.ContentEtag)
                throw Error(HttpStatusCode.PreconditionFailed, SyncErrorCodes.Conflict, n.Item);
        }
        CheckLength(length);
        lock (_lock) Check(); // fails before the body is read
        var bytes = await ReadExactly(content, length, ct);
        progress?.Report(bytes.Length);
        lock (_lock)
        {
            Check();
            TakeSpace(bytes.Length);
            return Write(id, bytes, modifiedAt);
        }
    }

    public async Task<SyncItem> UploadNewAsync(string parentId, string name, Stream content, long length,
        DateTimeOffset? modifiedAt, string onConflict, IProgress<long>? progress, CancellationToken ct = default)
    {
        await CallAsync($"upload {parentId}/{name} {onConflict}");
        CheckLength(length);
        lock (_lock)
        {
            CheckName(name);
            WritableFolder(parentId);
            ResolveName(parentId, name, onConflict, folder: false); // fails before the body is read
        }
        var bytes = await ReadExactly(content, length, ct);
        progress?.Report(bytes.Length);
        lock (_lock)
        {
            WritableFolder(parentId); // may have changed while the body was read
            var free = ResolveName(parentId, name, onConflict, folder: false);
            TakeSpace(bytes.Length);
            return AddFile(parentId, free, bytes, modifiedAt);
        }
    }

    public async Task<SyncItem> CreateFolderAsync(string parentId, string name, string onConflict, CancellationToken ct = default)
    {
        await CallAsync($"mkdir {parentId}/{name} {onConflict}");
        lock (_lock)
        {
            CheckName(name);
            WritableFolder(parentId);
            return AddFolder(parentId, ResolveName(parentId, name, onConflict, folder: true));
        }
    }

    public async Task<SyncItem> PatchItemAsync(string id, string? name, string? parentId, string? ifMatch, CancellationToken ct = default)
    {
        await CallAsync($"patch {id} name={name ?? "-"} parent={parentId ?? "-"}");
        lock (_lock)
        {
            if (name is not null) CheckName(name);
            var n = Writable(id);
            if (n.Item.ParentId is null) throw Error(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden);
            CheckIfMatch(n, ifMatch);
            var targetParent = parentId ?? n.Item.ParentId;
            var target = Readable(targetParent);
            if (!target.Item.IsFolder) throw Error(HttpStatusCode.BadRequest, SyncErrorCodes.InvalidRequest);
            if (target.Item.SpaceOrPersonal != n.Item.SpaceOrPersonal) WritableFolder(targetParent);
            if (Subtree(id).Contains(targetParent)) throw Error(HttpStatusCode.BadRequest, SyncErrorCodes.InvalidMove);
            var targetName = name ?? n.Item.Name;
            var clash = Sibling(targetParent, targetName, except: id);
            if (clash is not null) throw Error(HttpStatusCode.Conflict, SyncErrorCodes.NameConflict, clash);
            if (targetName != n.Item.Name) Rename(id, targetName);
            if (targetParent != n.Item.ParentId) Move(id, targetParent);
            return _nodes[id].Item;
        }
    }

    public async Task DeleteItemAsync(string id, string? ifMatch, CancellationToken ct = default)
    {
        await CallAsync($"delete {id}");
        lock (_lock)
        {
            var n = Writable(id);
            if (n.Item.ParentId is null) throw Error(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden);
            CheckIfMatch(n, ifMatch);
            Delete(id);
        }
    }

    public async Task UnregisterCurrentDeviceAsync(CancellationToken ct = default)
    {
        await CallAsync("unregister");
        lock (_lock)
        {
            Unregistered = true;
        }
    }

    // ---------------- internals ----------------

    private async Task CallAsync(string entry)
    {
        lock (Calls) Calls.Add(entry);
        BeforeCall?.Invoke(entry);
        if (BeforeCallAsync is { } hook) await hook(entry);
    }

    private void CheckLength(long length)
    {
        if (length > MaxUploadBytes) throw Error(HttpStatusCode.RequestEntityTooLarge, SyncErrorCodes.TooLarge);
    }

    /// <summary>Call under the lock.</summary>
    private void TakeSpace(long length)
    {
        if (length > _freeBytes) throw Error(HttpStatusCode.InsufficientStorage, SyncErrorCodes.InsufficientStorage);
        _freeBytes -= length;
    }

    private void AddRoot(string spaceId, string rootId, string name)
    {
        var space = SpaceById(spaceId);
        _nodes[rootId] = new Node(new SyncItem
        {
            Id = rootId, ParentId = null, Type = SyncIds.Folder, Kind = "root", Name = name,
            Etag = spaceId == SyncIds.PersonalSpace ? "t0" : NextFolderEtag(), SpaceId = spaceId,
            Capabilities = new SyncCapabilities { Write = spaceId == SyncIds.PersonalSpace, AddChildren = space.Info.CanWrite },
        });
    }

    private SyncItem Write(string id, byte[] bytes, DateTimeOffset? modifiedAt) => Locked(() =>
    {
        _nodes[id].Content = bytes;
        return Update(id, i =>
        {
            var v = (i.Version ?? 0) + 1;
            return i with
            {
                Version = v, Etag = $"v{v}", ContentEtag = $"v{v}", Size = bytes.Length, Sha256 = Sha(bytes),
                ModifiedAt = modifiedAt ?? NextTime(),
            };
        });
    });

    private T Locked<T>(Func<T> f)
    {
        lock (_lock) return f();
    }

    private void Locked(Action f)
    {
        lock (_lock) f();
    }

    private SyncItem Update(string id, Func<SyncItem, SyncItem> change)
    {
        var n = _nodes[id];
        n.Item = change(n.Item);
        Journal(n.Item);
        return n.Item;
    }

    private void Journal(SyncItem item) => Journal(item.SpaceOrPersonal, item.Id);

    private void Journal(string space, string id)
    {
        _journal.Add((++_seq, space, id));
        Journaled?.Invoke(space, _seq.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>The server's rules for names in write requests (<c>validateName</c> in apps/server/src/common/names.ts).</summary>
    private static void CheckName(string name)
    {
        if (name is "" or "." or ".." || Regex.IsMatch(name, @"[<>:""/\\|?*\u0000-\u001f]|[ .]$")
            || Regex.IsMatch(name, @"^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\..*)?$", RegexOptions.IgnoreCase)
            || Regex.IsMatch(name, @"^(\.DS_Store|\.Spotlight-V100|\.Trashes|\.fseventsd|\.TemporaryItems|\.localized|Thumbs\.db|desktop\.ini"
                + @"|\$RECYCLE\.BIN|@eaDir|#recycle|lost\+found|\._.*|~\$.*|\.~lock\..*#|\.synclet-tmp-[A-Za-z0-9]+|\.synclet-trash-[A-Za-z0-9-]+)$")
            || Regex.IsMatch(name, @"^~WRL.*\.tmp$", RegexOptions.IgnoreCase)
            || Encoding.UTF8.GetByteCount(name.Normalize(NormalizationForm.FormC)) > 255)
            throw Error(HttpStatusCode.BadRequest, SyncErrorCodes.InvalidName);
    }

    private Space SpaceById(string spaceId) => _spaces.Single(s => s.Info.Id == spaceId);

    private Space AvailableSpace(string spaceId)
    {
        var s = _spaces.FirstOrDefault(x => x.Info.Id == spaceId && !x.Removed)
                ?? throw Error(HttpStatusCode.NotFound, SyncErrorCodes.NotFound);
        if (!s.Info.IsAvailable) throw Error(HttpStatusCode.ServiceUnavailable, SyncErrorCodes.SpaceUnavailable);
        return s;
    }

    private Node Readable(string id)
    {
        if (!_nodes.TryGetValue(id, out var n)) throw Error(HttpStatusCode.NotFound, SyncErrorCodes.NotFound);
        AvailableSpace(n.Item.SpaceOrPersonal);
        return n;
    }

    private Node Writable(string id)
    {
        var n = Readable(id);
        if (!SpaceById(n.Item.SpaceOrPersonal).Info.CanWrite) throw Error(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden);
        return n;
    }

    private Node WritableFolder(string id)
    {
        var n = Writable(id);
        if (!n.Item.IsFolder) throw Error(HttpStatusCode.BadRequest, SyncErrorCodes.InvalidRequest);
        if (!n.Item.Capabilities.AddChildren) throw Error(HttpStatusCode.Forbidden, SyncErrorCodes.Forbidden);
        return n;
    }

    private static void CheckIfMatch(Node n, string? ifMatch)
    {
        if (ifMatch is null) return;
        var etag = ifMatch.Trim().Replace("W/", "", StringComparison.Ordinal).Trim('"');
        if (etag != "*" && etag != n.Item.Etag) throw Error(HttpStatusCode.PreconditionFailed, SyncErrorCodes.Conflict, n.Item);
    }

    private SyncItem? Sibling(string parentId, string name, string? except = null) =>
        _nodes.Values.Select(n => n.Item)
            .FirstOrDefault(i => i.ParentId == parentId && i.Id != except && NameKey.Of(i.Name) == NameKey.Of(name));

    private string ResolveName(string parentId, string name, string onConflict, bool folder)
    {
        var clash = Sibling(parentId, name);
        if (clash is null) return name;
        if (onConflict != OnConflict.Rename) throw Error(HttpStatusCode.Conflict, SyncErrorCodes.NameConflict, clash);
        var dot = name.LastIndexOf('.');
        var (stem, ext) = !folder && dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        for (var i = 2; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (Sibling(parentId, candidate) is null) return candidate;
        }
    }

    private static SyncCapabilities Caps(Space space, bool folder) => space.Info.CanWrite
        ? new SyncCapabilities { Write = true, Rename = true, Move = true, Delete = true, AddChildren = folder }
        : new SyncCapabilities();

    private IEnumerable<string> Subtree(string id)
    {
        yield return id;
        foreach (var child in _nodes.Values.Where(n => n.Item.ParentId == id).Select(n => n.Item.Id).ToList())
            foreach (var d in Subtree(child))
                yield return d;
    }

    private string NextFolderEtag() => "t" + (++_seq).ToString("x16", CultureInfo.InvariantCulture);

    private DateTimeOffset NextTime() => _now = _now.AddMinutes(1);

    private static async Task<byte[]> ReadExactly(Stream s, long length, CancellationToken ct)
    {
        var buffer = new byte[length];
        await s.ReadExactlyAsync(buffer, ct);
        return buffer;
    }

    private static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    private static SyncApiException Error(HttpStatusCode status, string code, SyncItem? item = null) =>
        new(status, code, $"{(int)status} {code}", item, null);
}
