using System.Text;

namespace Synclet.Sync.Placeholders.Tests;

/// <summary>
/// A sync root in memory with Windows semantics (names compare case-insensitively) and simulated Cloud Files
/// placeholders. Reading a dehydrated placeholder loads its content through <see cref="Hydrator"/> (like FETCH_DATA).
/// </summary>
public sealed class InMemoryFileSystem : ILocalFileSystem
{
    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    public sealed class Node
    {
        public string Path = "";
        public bool IsFolder;
        public byte[]? Content;
        public long Size;
        public long Mtime;
        public string? PlaceholderId;
        public bool InSync;
        public bool ReadOnly;
        public bool IsLink;

        /// <summary>Content present locally (folders and regular files always).</summary>
        public bool Hydrated => IsFolder || PlaceholderId is null || Content is not null;
    }

    /// <summary>Paths whose access is denied, with everything below them.</summary>
    public HashSet<string> Denied { get; } = new(Comparer);
    /// <summary>Folders that cannot be listed.</summary>
    public HashSet<string> Unlistable { get; } = new(Comparer);

    private void CheckAccess(string path)
    {
        if (Denied.Any(d => RelPath.IsSameOrDescendant(path, d, StringComparison.OrdinalIgnoreCase))) throw new UnauthorizedAccessException(path);
    }

    private readonly Dictionary<string, Node> _nodes = new(Comparer);
    private long _clock = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    public InMemoryFileSystem() => _nodes[""] = new Node { Path = "", IsFolder = true };

    /// <summary>Server content of a placeholder (server id → bytes).</summary>
    public Func<string, byte[]>? Hydrator { get; set; }

    public Node? Find(string path) => _nodes.TryGetValue(RelPath.Normalize(path), out var n) ? n : null;

    public IEnumerable<Node> All => _nodes.Values.Where(n => n.Path.Length > 0).OrderBy(n => n.Path, StringComparer.Ordinal);

    private long NextTick() => _clock += TimeSpan.TicksPerSecond;

    // ----- user actions -----

    public void UserWrite(string path, string text)
    {
        path = RelPath.Normalize(path);
        EnsureParent(path);
        if (!_nodes.TryGetValue(path, out var n)) _nodes[path] = n = new Node { Path = path };
        n.Content = Encoding.UTF8.GetBytes(text);
        n.Size = n.Content.Length;
        n.Mtime = NextTick();
        n.InSync = false;
    }

    /// <summary>Changes the content but neither size nor time (Windows still marks the placeholder as not in sync).</summary>
    public void UserWriteKeepingStamps(string path, string text)
    {
        var n = Find(path) ?? throw new FileNotFoundException(path);
        n.Content = Encoding.UTF8.GetBytes(text);
        if (n.Content.Length != n.Size) throw new ArgumentException("Another size.", nameof(text));
        n.InSync = false;
    }

    public void UserCreateFolder(string path)
    {
        path = RelPath.Normalize(path);
        EnsureParent(path);
        _nodes[path] = new Node { Path = path, IsFolder = true };
    }

    /// <summary>A junction to a folder outside the sync root that holds <paramref name="names"/>.</summary>
    public void UserLink(string path, params string[] names)
    {
        UserCreateFolder(path);
        foreach (var name in names) UserWrite(RelPath.Combine(path, name), "outside");
        Find(path)!.IsLink = true;
    }

    /// <summary>
    /// Renames on disk only (e.g. a case change not yet seen by the engine); times stay. Like on Windows, the renamed
    /// placeholder itself is no longer in sync.
    /// </summary>
    public void UserRename(string from, string to)
    {
        Move(from, to);
        Find(to)!.InSync = false;
    }

    /// <summary>Renames onto an existing file, replacing it (an atomic save: <c>rename(tmp, original)</c>).</summary>
    public void UserReplace(string from, string to)
    {
        if (Find(to) is { IsFolder: false } existing) _nodes.Remove(existing.Path);
        UserRename(from, to);
    }

    /// <summary>Deletes a file or a folder with everything below it.</summary>
    public void UserDelete(string path)
    {
        var n = Find(path) ?? throw new FileNotFoundException(path);
        foreach (var key in _nodes.Keys.Where(k => k.Length > 0 && RelPath.IsSameOrDescendant(k, n.Path, StringComparison.OrdinalIgnoreCase)).ToList())
            _nodes.Remove(key);
    }

    /// <summary>Opens the file (hydrates a placeholder) and returns its text.</summary>
    public string ReadText(string path)
    {
        var n = Find(path) ?? throw new FileNotFoundException(path);
        if (n.Content is null)
        {
            if (n.PlaceholderId is null || Hydrator is null) throw new IOException("No content");
            n.Content = Hydrator(n.PlaceholderId);
        }
        return Encoding.UTF8.GetString(n.Content);
    }

    // ----- ILocalFileSystem -----

    public FileEntry? GetEntry(string path)
    {
        CheckAccess(path);
        var n = Find(path);
        return n is null || n.Path.Length == 0 || IsLink(n.Path) ? null : new FileEntry(n.Path, n.IsFolder, n.IsFolder ? 0 : n.Size, n.IsFolder ? 0 : n.Mtime);
    }

    /// <summary>Runs before a folder is listed.</summary>
    public Action<string>? Listing { get; set; }

    public IReadOnlyList<FileEntry> GetChildren(string folderPath)
    {
        folderPath = RelPath.Normalize(folderPath);
        Listing?.Invoke(folderPath);
        CheckAccess(folderPath);
        if (Unlistable.Contains(folderPath)) throw new UnauthorizedAccessException(folderPath);
        return _nodes.Values
            .Where(n => n.Path.Length > 0 && Comparer.Equals(RelPath.Parent(n.Path), folderPath) && !IsLink(n.Path))
            .OrderBy(n => n.Path, StringComparer.Ordinal)
            .Select(n => new FileEntry(n.Path, n.IsFolder, n.IsFolder ? 0 : n.Size, n.IsFolder ? 0 : n.Mtime))
            .ToList();
    }

    public bool IsLink(string path)
    {
        for (var p = RelPath.Normalize(path); p.Length > 0; p = RelPath.Parent(p))
            if (Find(p) is { IsLink: true }) return true;
        return false;
    }

    public string? GetItemId(string path) => Find(path)?.PlaceholderId;

    public bool IsInSync(string path) => Find(path) is { PlaceholderId: not null, InSync: true };

    public bool IsOnlineOnly(string path) => Find(path) is { Hydrated: false };

    public bool HasLinks(string folderPath) =>
        _nodes.Values.Any(n => n.IsLink && Comparer.Equals(RelPath.Parent(n.Path), RelPath.Normalize(folderPath)));

    // ----- primitives for the fake provider -----

    internal void EnsureParent(string path)
    {
        if (!_nodes.TryGetValue(RelPath.Parent(path), out var p) || !p.IsFolder)
            throw new DirectoryNotFoundException(RelPath.Parent(path));
    }

    internal void Add(Node node)
    {
        if (Find(node.Path) is not null) throw new IOException($"Exists: {node.Path}");
        EnsureParent(node.Path);
        _nodes[node.Path] = node;
    }

    internal void Move(string from, string to)
    {
        var node = Find(from) ?? throw new FileNotFoundException(from);
        if (Find(to) is { } existing && !ReferenceEquals(existing, node)) throw new IOException($"Exists: {to}");
        EnsureParent(to);
        var oldPath = node.Path;
        var moved = _nodes.Where(kv => kv.Key.Length > 0 && RelPath.IsSameOrDescendant(kv.Key, oldPath, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var kv in moved) _nodes.Remove(kv.Key);
        foreach (var kv in moved)
        {
            kv.Value.Path = RelPath.Rebase(kv.Value.Path, oldPath, to);
            _nodes[kv.Value.Path] = kv.Value;
        }
    }

    internal void Remove(string path)
    {
        var n = Find(path) ?? throw new FileNotFoundException(path);
        if (n.IsFolder && _nodes.Values.Any(c => c.Path.Length > 0 && Comparer.Equals(RelPath.Parent(c.Path), n.Path))) throw new IOException($"Not empty: {path}");
        _nodes.Remove(n.Path);
    }
}
