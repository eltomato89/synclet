namespace Synclet.Sync.Placeholders;

/// <summary>What the file system watcher saw.</summary>
public enum LocalChangeKind
{
    Created,
    Changed,
    Deleted,
    /// <summary><see cref="LocalChange.Path"/> is the new path, <see cref="LocalChange.OldPath"/> the old one.</summary>
    Renamed,
    /// <summary>The pin state attribute of a file or folder changed (Explorer "Always keep on this device").</summary>
    PinChanged,
}

/// <summary>One local file system event below the sync root. Paths are <see cref="RelPath"/> paths.</summary>
public sealed record LocalChange(LocalChangeKind Kind, string Path, string? OldPath = null);

/// <summary>
/// A local change that is not (or not yet) synced and that the user should see (the runtime's <c>SyncProblem</c>).
/// <see cref="Code"/> is one of <see cref="LocalProblemCodes"/>; the UI turns it into a text.
/// </summary>
public sealed record LocalProblem(string Path, string Code);

/// <summary>Stable codes of <see cref="LocalProblem"/> and <see cref="LocalActionDecision.Reason"/>.</summary>
public static class LocalProblemCodes
{
    /// <summary>Files and folders cannot be created at the account level (next to the space folders).</summary>
    public const string AccountLevel = "account_level";
    /// <summary>A space folder cannot be renamed, moved or deleted.</summary>
    public const string SpaceFolder = "space_folder";
    /// <summary>The space is read-only: the change stays local.</summary>
    public const string ReadOnly = "read_only";
    /// <summary>The target name is taken on the server; the local rename/move was undone.</summary>
    public const string NameConflict = "name_conflict";
    /// <summary>The server refused a rename/move; it was undone locally.</summary>
    public const string MoveFailed = "move_failed";
    /// <summary>The server refused a delete; the item was restored.</summary>
    public const string DeleteFailed = "delete_failed";
    /// <summary>
    /// A locally deleted file, or one in a locally deleted folder, was changed on the server meanwhile (a version never
    /// seen here): the item was not deleted there and is restored with the new version.
    /// </summary>
    public const string DeleteChangedOnServer = "delete_changed_on_server";
    /// <summary>
    /// The file was uploaded at its old place before it was moved where it cannot sync (e.g. a read-only space): the
    /// server copy stays at the old place, the moved file stays local.
    /// </summary>
    public const string UploadedBeforeMove = "uploaded_before_move";
    /// <summary>A tracked file was renamed to a name the server never accepts (e.g. <c>Thumbs.db</c>); it stays local.</summary>
    public const string IgnoredName = "ignored_name";
    /// <summary>
    /// Info: the item was renamed or moved on the server while its local rename/move (made during its upload) was not
    /// sent yet; the local name and place win and are sent to the server.
    /// </summary>
    public const string LocalMoveWins = "local_move_wins";
    /// <summary>The server refused to create a folder; it stays local.</summary>
    public const string CreateFailed = "create_failed";
    /// <summary>
    /// A space was removed (or access to it ended) while it held locally changed or not yet uploaded files: they stay
    /// where they are, as local files (one problem per kept path, reported once).
    /// </summary>
    public const string SpaceRemovedLocalFiles = "space_removed_local_files";
    /// <summary>The server refused the upload (403): the file stays local; its next change tries again.</summary>
    public const string UploadForbidden = "upload_forbidden";
    /// <summary>The upload was given up (refused or retries exhausted): the file stays local; its next change tries again.</summary>
    public const string UploadFailed = "upload_failed";
    /// <summary>
    /// The server deleted an item whose file was uploaded from here but not yet taken over as its placeholder: the
    /// file stays on this device and is uploaded again (as a new item) only when it changes.
    /// </summary>
    public const string DeletedOnServerKeptLocal = "deleted_on_server_kept_local";
    /// <summary>
    /// An uploaded file could not be taken over as the server item's placeholder (it is tried again, every minute);
    /// it is on the server already and is not uploaded twice.
    /// </summary>
    public const string AdoptFailed = "adopt_failed";
    /// <summary>
    /// Very many items of a space were missing when the app started (<see cref="LocalChangeProcessor.MassDeleteLimit"/>):
    /// they were not deleted on the server but restored as online-only items. The path is the space folder.
    /// </summary>
    public const string MassDeleteStopped = "mass_delete_stopped";
    /// <summary>
    /// The item cannot be read here (access denied, disk error): its changes are not synced and it is not deleted on the
    /// server. It is tried again until it can be read.
    /// </summary>
    public const string Unreadable = "unreadable";
}
