namespace Synclet.Sync.Placeholders;

/// <summary>
/// Metadata of a placeholder. <see cref="Id"/> is the server id (the placeholder identity), <see cref="Name"/> the
/// local (Windows) name.
/// </summary>
public sealed record PlaceholderInfo(
    string Id,
    string Name,
    bool IsFolder,
    long Size,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    bool ReadOnly);

/// <summary>
/// Placeholder operations (files on demand). Windows: Cloud Files API; tests: an in-memory simulation. Paths are
/// <see cref="RelPath"/> paths. The engine's own operations must not be reported back as local changes.
/// </summary>
/// <remarks>
/// Contract: every call is made while the engine holds its lock. A FETCH_PLACEHOLDERS caused by an engine operation
/// must not call into the engine synchronously (it would wait for that lock); it may queue the work for later.
/// </remarks>
public interface IPlaceholderProvider
{
    /// <summary>Creates a dehydrated, in-sync placeholder named <c>info.Name</c> in <paramref name="parentPath"/>.</summary>
    void Create(string parentPath, PlaceholderInfo info);

    /// <summary>
    /// Updates size, times and read-only state, marks it in sync; <paramref name="dehydrate"/> also drops the local
    /// content. It sets the file's times from <paramref name="info"/>: callers re-read the stamps afterwards.
    /// </summary>
    void Update(string path, PlaceholderInfo info, bool dehydrate);

    /// <summary>Moves or renames a file or folder (content and placeholder state stay, also in sync); the target does not exist.</summary>
    void Move(string fromPath, string toPath);

    /// <summary>Deletes a file or an empty folder.</summary>
    void Delete(string path);

    /// <summary>
    /// After a remote delete: deletes the file at <paramref name="path"/>, but only if it still has the stamps
    /// <paramref name="mtime"/> and <paramref name="size"/> (what was last synced) and nothing wrote to it since. Returns false and changes nothing
    /// when the file changed. A real file system checks the stamps and deletes through one exclusive handle (no write
    /// may slip in between); the default suits simulations whose caller checked the stamps itself.
    /// </summary>
    bool DeleteIfUnchanged(string path, long mtime, long size)
    {
        Delete(path);
        return true;
    }

    /// <summary>Turns a placeholder back into a regular file or folder (content stays, no longer synced).</summary>
    void Revert(string path);

    /// <summary>
    /// Turns a regular file or folder into an in-sync placeholder with the given identity (after an upload; content
    /// stays). On a path that already is a placeholder it sets that identity and marks it in sync (a file replaced
    /// by a save pattern is a regular file, an edited one still a placeholder: the caller cannot tell). It must not
    /// change the file's times or size: callers keep the stamps they recorded before.
    /// </summary>
    void ConvertToPlaceholder(string path, PlaceholderInfo info);

    /// <summary>
    /// After an upload conflict: turns the file at <paramref name="path"/> into the in-sync, dehydrated placeholder of
    /// the server's version <paramref name="info"/>, but only if it still has the stamps <paramref name="mtime"/> and
    /// <paramref name="size"/> (what was uploaded). Returns false and changes nothing when the file changed. A real
    /// file system checks the stamps and dehydrates atomically (no write may slip in between); the default suits
    /// simulations whose caller checked the stamps itself.
    /// </summary>
    bool ReloadServerVersion(string path, PlaceholderInfo info, long mtime, long size)
    {
        ConvertToPlaceholder(path, info);
        Update(path, info, dehydrate: true);
        return true;
    }

    /// <summary>
    /// The folder's children are asked for (again) when it is opened next. The default suits simulations, which do not
    /// track that themselves.
    /// </summary>
    void MarkNotPopulated(string path) { }

    /// <summary>Sets or clears the read-only state of a file or folder.</summary>
    void SetReadOnly(string path, bool readOnly);

    /// <summary>Sets only the in-sync state (Explorer status icon).</summary>
    void SetInSync(string path, bool inSync);
}
