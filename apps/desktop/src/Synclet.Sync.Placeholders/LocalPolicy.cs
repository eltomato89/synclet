using Synclet.Sync.Core.Hosting;

namespace Synclet.Sync.Placeholders;

/// <summary>Whether a local action may happen; <see cref="Reason"/> is a <see cref="LocalProblemCodes"/> code when not.</summary>
public sealed record LocalActionDecision(bool Allowed, string? Reason)
{
    public static readonly LocalActionDecision Allow = new(true, null);

    public static LocalActionDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// What may happen locally below the sync root. The sync root itself is the account level: it holds only the space
/// folders, which cannot be renamed, moved or deleted, and nothing can be created or moved there. Nothing in a
/// read-only space can be changed, and nothing can be moved into one. Untracked local items (e.g. a file that stays
/// local in a read-only space) may be moved out to a writable place.
/// </summary>
/// <remarks>
/// Pure and fast (Cloud Files NOTIFY_DELETE/NOTIFY_RENAME call it on their callback thread): it only reads
/// <see cref="LocalState"/> and the write access of the spaces, read once at construction and then kept current
/// through <see cref="SetSpaces"/> (<see cref="PlaceholderEngine.SpacesApplied"/>). Paths are <see cref="RelPath"/> paths
/// as Windows reports them: they may differ from the stored ones in case (<see cref="LocalState.Find"/>).
/// </remarks>
public sealed class LocalPolicy
{
    private readonly LocalState _state;
    /// <summary>Space root id → writable. Replaced as a whole (readers need no lock).</summary>
    private volatile IReadOnlyDictionary<string, bool> _writable;

    public LocalPolicy(LocalState state, IAccountView view)
    {
        _state = state;
        _writable = Index(view.GetSpaceViews());
    }

    /// <summary>The account's spaces changed.</summary>
    public void SetSpaces(IReadOnlyList<SpaceView> spaces) => _writable = Index(spaces);

    private static Dictionary<string, bool> Index(IReadOnlyList<SpaceView> spaces)
    {
        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var v in spaces) map[v.Space.RootId] = v.Space.CanWrite;
        return map;
    }

    /// <summary>May <paramref name="path"/> be deleted locally (NOTIFY_DELETE)?</summary>
    public LocalActionDecision CanDelete(string path)
    {
        path = RelPath.Normalize(path);
        if (path.Length == 0) return LocalActionDecision.Deny(LocalProblemCodes.SpaceFolder);
        if (_state.Find(path) is not { ItemId: not null }) return LocalActionDecision.Allow;
        if (RelPath.Parent(path).Length == 0) return LocalActionDecision.Deny(LocalProblemCodes.SpaceFolder);
        return IsWritable(path) == true ? LocalActionDecision.Allow : LocalActionDecision.Deny(LocalProblemCodes.ReadOnly);
    }

    /// <summary>
    /// May <paramref name="oldPath"/> be renamed or moved to <paramref name="newPath"/> (NOTIFY_RENAME)? Null =
    /// moved out of the sync root, which is a delete.
    /// </summary>
    public LocalActionDecision CanRename(string oldPath, string? newPath)
    {
        oldPath = RelPath.Normalize(oldPath);
        if (newPath is null) return CanDelete(oldPath);
        newPath = RelPath.Normalize(newPath);
        if (oldPath.Length == 0) return LocalActionDecision.Deny(LocalProblemCodes.SpaceFolder);
        var tracked = _state.Find(oldPath) is { ItemId: not null };
        if (tracked && RelPath.Parent(oldPath).Length == 0) return LocalActionDecision.Deny(LocalProblemCodes.SpaceFolder);
        if (RelPath.Parent(newPath).Length == 0) return LocalActionDecision.Deny(LocalProblemCodes.AccountLevel);
        if (tracked && IsWritable(oldPath) != true) return LocalActionDecision.Deny(LocalProblemCodes.ReadOnly);
        return CanWrite(newPath);
    }

    /// <summary>May a file or folder at <paramref name="path"/> be created or changed (and uploaded)?</summary>
    public LocalActionDecision CanWrite(string path)
    {
        path = RelPath.Normalize(path);
        return IsWritable(path) switch
        {
            null => LocalActionDecision.Deny(LocalProblemCodes.AccountLevel),
            false => LocalActionDecision.Deny(LocalProblemCodes.ReadOnly),
            true => LocalActionDecision.Allow,
        };
    }

    /// <summary>Is the space holding <paramref name="path"/> writable? Null = not below a space folder (account level).</summary>
    private bool? IsWritable(string path)
    {
        if (RelPath.Parent(path).Length == 0) return null;
        var top = path[..path.IndexOf('/')];
        if (_state.Find(top) is not { ItemId: { } rootId, IsFolder: true }) return null;
        return _writable.TryGetValue(rootId, out var writable) ? writable : null;
    }
}
