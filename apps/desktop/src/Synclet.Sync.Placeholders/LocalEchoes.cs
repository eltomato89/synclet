namespace Synclet.Sync.Placeholders;

/// <summary>
/// Paths the sync itself is about to create, delete or move locally. Windows reports those changes back as local
/// events; <see cref="LocalChangeProcessor"/> drops an event whose path and kind were expected. <c>Changed</c> events
/// are never expected: the processor compares mtime and size, so an echoed one costs nothing, and a user's edit
/// right after a sync operation must never be lost.
/// Each expectation absorbs one event and lapses after <see cref="Ttl"/>, so a later user change on the same path is
/// seen. Thread-safe.
/// </summary>
public sealed class LocalEchoes(TimeProvider time)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(5);

    private readonly record struct Expectation(LocalChangeKind[] Kinds, DateTimeOffset Until);

    private readonly Dictionary<string, List<Expectation>> _expected = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Expects one event of one of <paramref name="kinds"/> for <paramref name="path"/> within <see cref="Ttl"/>.</summary>
    public void Expect(string path, params LocalChangeKind[] kinds)
    {
        path = RelPath.Normalize(path);
        lock (_expected)
        {
            if (!_expected.TryGetValue(path, out var list)) _expected[path] = list = [];
            list.Add(new Expectation(kinds, time.GetUtcNow() + Ttl));
        }
    }

    /// <summary>True (and the expectation is used up) when an event of <paramref name="kind"/> for <paramref name="path"/> was expected.</summary>
    public bool TryConsume(LocalChangeKind kind, string path)
    {
        path = RelPath.Normalize(path);
        var now = time.GetUtcNow();
        lock (_expected)
        {
            if (!_expected.TryGetValue(path, out var list)) return false;
            list.RemoveAll(e => e.Until <= now);
            var hit = list.FindIndex(e => e.Kinds.Contains(kind));
            if (hit >= 0) list.RemoveAt(hit);
            if (list.Count == 0) _expected.Remove(path);
            if (_expected.Count > 256) Prune(now);
            return hit >= 0;
        }
    }

    /// <summary>Takes back one expectation of <paramref name="kind"/> for <paramref name="path"/> (the operation did not happen).</summary>
    public void Withdraw(string path, LocalChangeKind kind)
    {
        path = RelPath.Normalize(path);
        lock (_expected)
        {
            if (!_expected.TryGetValue(path, out var list)) return;
            var hit = list.FindLastIndex(e => e.Kinds.Contains(kind));
            if (hit >= 0) list.RemoveAt(hit);
            if (list.Count == 0) _expected.Remove(path);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (path, list) in _expected.ToList())
        {
            list.RemoveAll(e => e.Until <= now);
            if (list.Count == 0) _expected.Remove(path);
        }
    }
}

/// <summary>Marks the paths an <see cref="IPlaceholderProvider"/> create, delete or move touches as expected echoes, then forwards it.</summary>
internal sealed class EchoMarkingPlaceholders(IPlaceholderProvider inner, LocalEchoes echoes) : IPlaceholderProvider
{
    public void Create(string parentPath, PlaceholderInfo info)
    {
        echoes.Expect(RelPath.Combine(parentPath, info.Name), LocalChangeKind.Created);
        inner.Create(parentPath, info);
    }

    public void Update(string path, PlaceholderInfo info, bool dehydrate)
    {
        inner.Update(path, info, dehydrate);
    }

    public void Move(string fromPath, string toPath)
    {
        echoes.Expect(fromPath, LocalChangeKind.Renamed, LocalChangeKind.Deleted);
        echoes.Expect(toPath, LocalChangeKind.Renamed, LocalChangeKind.Created);
        inner.Move(fromPath, toPath);
    }

    public void Delete(string path)
    {
        echoes.Expect(path, LocalChangeKind.Deleted);
        inner.Delete(path);
    }

    public bool DeleteIfUnchanged(string path, long mtime, long size)
    {
        echoes.Expect(path, LocalChangeKind.Deleted);
        var deleted = false;
        try
        {
            deleted = inner.DeleteIfUnchanged(path, mtime, size);
            return deleted;
        }
        finally
        {
            // Kept (changed or open): a delete the user makes next must not be taken for this one's echo.
            if (!deleted) echoes.Withdraw(path, LocalChangeKind.Deleted);
        }
    }

    public void Revert(string path)
    {
        inner.Revert(path);
    }

    public void ConvertToPlaceholder(string path, PlaceholderInfo info)
    {
        inner.ConvertToPlaceholder(path, info);
    }

    public bool ReloadServerVersion(string path, PlaceholderInfo info, long mtime, long size) =>
        inner.ReloadServerVersion(path, info, mtime, size);

    public void MarkNotPopulated(string path) => inner.MarkNotPopulated(path);

    public void SetReadOnly(string path, bool readOnly)
    {
        inner.SetReadOnly(path, readOnly);
    }

    public void SetInSync(string path, bool inSync)
    {
        inner.SetInSync(path, inSync);
    }
}
