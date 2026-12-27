using System.Net;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.Naming;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Placeholders;

/// <summary>
/// Local to remote: turns file system events below the sync root into server changes. Events are debounced
/// (<see cref="Quiet"/>, at most <see cref="MaxDelay"/>) and then evaluated on the <b>end state</b> of disk and
/// <see cref="LocalState"/>, so a save pattern (original renamed away or deleted, temp file renamed to the original
/// name) is one content upload to the original's server id:
/// <list type="number">
/// <item>Renames of tracked items whose source is gone (followed through later renames) → <c>MoveAsync</c>: only the
/// parent changed = the server name stays; a new name is sent as <see cref="WindowsNames.ToServer"/>. A new target
/// folder is created first. A move to another folder arrives as a delete and a create, one made while the app was not
/// running as no event at all: both are recognized by the server id in the placeholder. An online-only file moved over
/// a synced one replaces it: that one is deleted on the server, then the move is sent (a downloaded one is uploaded as a
/// new version of the file it replaced).</item>
/// <item>Tracked items missing on disk → <c>DeleteAsync</c>, once the path has been missing for
/// <see cref="DeleteGrace"/>. A placeholder that never existed on disk (stored by <c>Populate</c>, not created yet,
/// see <see cref="LocalState.IsUnconfirmed"/>) is not a delete, unless a delete event was seen for it.</item>
/// <item>New files → <c>EnqueueUpload</c> (key = path, kept while the request waits, also when the file moves);
/// after completion the file becomes an in-sync placeholder. Queued uploads are remembered in
/// <see cref="LocalState"/>, so completions after a restart are matched.
/// New folders → <c>CreateFolderAsync</c>, then their content (recursively).</item>
/// <item>Tracked files that changed (<see cref="PlaceholderEngine.IsUnchanged"/>) → upload with <c>BaseEtag = "v&lt;synced version&gt;"</c>.</item>
/// </list>
/// <see cref="IgnoreRules"/> names are never uploaded, except scratch names a user may give
/// (<see cref="IgnoreRules.IsScratchName"/>) once the item stayed unchanged for <see cref="ScratchLimit"/>. What <see cref="Policy"/> forbids is undone (renames moved
/// back, deleted items restored) or stays local; both are reported through <see cref="Problem"/>. Events for paths
/// the sync itself changed (<see cref="PlaceholderEngine.Echoes"/>) are dropped. An upload that ended in a conflict
/// (its content became a conflict copy, which arrives as a remote change) reloads the server version into the file.
/// An upload the queue gave up (<see cref="IAccountActions.UploadFailed"/>) is forgotten, its claim released and
/// reported (<see cref="LocalProblemCodes.UploadForbidden"/> for 403, else <see cref="LocalProblemCodes.UploadFailed"/>);
/// the file stays as it is, and its next local change (or the startup scan) tries again.
/// An item that cannot be read (access denied, a disk error) is not taken for a missing one: it is left alone, reported
/// (<see cref="LocalProblemCodes.Unreadable"/>) and tried again after <see cref="RetryDelay"/>.
/// </summary>
/// <remarks>
/// <b>Contract with the runtime:</b> <see cref="IAccountActions.UploadCompleted"/> is raised synchronously inside the
/// upload queue's <c>completed</c> callback, before the queue row is removed (so a key without a row and without a
/// completion one round later was dropped), and after the runtime applied the uploaded item to its mirror (so
/// <see cref="IAccountView.GetItem"/> already returns it).
/// <para>
/// A file renamed or moved while its new-file upload ran keeps the user's name and place: its item is adopted there and
/// a <b>pending local move</b> to that place is stored (<see cref="LocalState.PendingMove"/>, persisted). The engine
/// does not move or rename the item meanwhile; the processor sends the move to the stored target (following later
/// local renames), creating a missing parent folder first, and then removes it.
/// </para>
/// <see cref="Add"/> may be called from any thread. All evaluation runs one round at a time (rounds and upload
/// completions are chained); disk and state are read and changed under the engine lock, server calls run outside
/// it. Transient server failures are retried after <see cref="RetryDelay"/>; a rename that cannot be sent yet is
/// kept, so its source is never taken for a delete.
/// </remarks>
public sealed class LocalChangeProcessor : IDisposable
{
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(15);
    /// <summary>A tracked path must be missing this long before it is deleted on the server.</summary>
    public static readonly TimeSpan DeleteGrace = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    /// <summary>
    /// More tracked items of one space than this missing at startup are not taken for the user's deletes (a restored
    /// profile or backup without the online-only files looks the same): they are restored and reported.
    /// </summary>
    public const int MassDeleteLimit = 50;
    /// <summary>
    /// How long a tracked file renamed to a scratch name counts as a save in progress. Then a name the server accepts
    /// is a real rename; one it refuses is reported (the file is not deleted on the server).
    /// </summary>
    public static readonly TimeSpan PendingReplaceLimit = TimeSpan.FromSeconds(60);
    /// <summary>
    /// How soon a moved file whose request is still queued is checked again (its completion moves the item). The
    /// interval doubles while the request stays queued (blocked or backed off), up to <see cref="QueuedPollMax"/>.
    /// </summary>
    public static readonly TimeSpan QueuedPoll = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan QueuedPollMax = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a new item with a scratch name (<see cref="IgnoreRules.IsScratchName"/>) must stay unchanged before it
    /// counts as the user's and is uploaded.
    /// </summary>
    public static readonly TimeSpan ScratchLimit = TimeSpan.FromSeconds(60);
    /// <summary>How often a pending move the server refuses as "changed meanwhile" (412) is sent before it waits.</summary>
    private const int MoveAttempts = 3;

    private const int Key = 0; // one debounce key: a round evaluates every pending path together

    private readonly ILocalFileSystem _fs;
    private readonly PlaceholderEngine _engine;
    private readonly LocalState _state;
    private readonly IAccountView _view;
    private readonly IAccountActions _actions;
    private readonly Func<string, string> _fullPath;
    private readonly Func<string, bool> _isQueued;
    private readonly TimeProvider _time;
    private readonly Debouncer<int> _debouncer;
    private readonly ITimer _wake;

    // Guarded by _gate (written by Add on any thread).
    private readonly object _gate = new();
    private HashSet<string> _touched = new(StringComparer.Ordinal);
    private List<(string From, string To)> _renames = [];
    /// <summary>Items a remote change renamed or moved (<see cref="PlaceholderEngine.Moved"/>).</summary>
    private List<(string From, string To)> _engineMoves = [];
    /// <summary>Paths a delete (or rename-away) event was seen for → time of the first such event.</summary>
    private readonly Dictionary<string, DateTimeOffset> _witnessed = new(StringComparer.Ordinal);
    private bool _disposed;

    // Owned by the round chain.
    private readonly object _runGate = new();
    private Task _tail = Task.CompletedTask;
    private readonly HashSet<string> _recheck = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _missingSince = new(StringComparer.Ordinal);
    private readonly List<(string From, string To)> _heldRenames = [];
    /// <summary>Tracked paths renamed to a scratch name → when that was first seen (bounded by <see cref="PendingReplaceLimit"/>).</summary>
    private readonly Dictionary<string, DateTimeOffset> _pendingReplace = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reportedHolds = new(StringComparer.Ordinal);
    /// <summary>New items with a scratch name → their last state and since when they have it (<see cref="ScratchLimit"/>).</summary>
    private readonly Dictionary<string, (long Mtime, long Size, DateTimeOffset Since, bool Settled)> _scratch = new(StringComparer.Ordinal);
    /// <summary>Keys of new-file requests no longer in the queue whose completion may still be on its way (one round).</summary>
    private readonly HashSet<string> _suspect = new(StringComparer.Ordinal);
    /// <summary>Keys of requests forgotten because their file moved where it may not sync → where it went.</summary>
    private readonly Dictionary<string, string> _orphaned = new(StringComparer.Ordinal);
    /// <summary>Orphaned keys no longer in the queue whose completion may still be on its way (one round).</summary>
    private readonly HashSet<string> _orphanSuspect = new(StringComparer.Ordinal);
    /// <summary>Keys polled with <see cref="_isQueued"/> → current interval and when the next check is due.</summary>
    private readonly Dictionary<string, (TimeSpan Delay, DateTimeOffset Due)> _polls = new(StringComparer.Ordinal);
    /// <summary>Queued uploads waiting for their completion (persisted in <see cref="LocalState"/>), oldest first.</summary>
    private readonly List<QueuedUpload> _uploads;
    /// <summary>
    /// Uploaded new items whose adoption failed, by path (persisted in <see cref="LocalState"/>; the file is claimed):
    /// adopted again on later rounds; meanwhile the file is never uploaded as a new item.
    /// </summary>
    private readonly Dictionary<string, PendingAdoption> _adoptions = new(StringComparer.Ordinal);
    /// <summary>
    /// Item id of a pending adoption → failed attempts, when the next one is due, and the path
    /// <see cref="LocalProblemCodes.AdoptFailed"/> was reported for (null: not reported).
    /// </summary>
    private readonly Dictionary<string, (int Attempts, DateTimeOffset Due, string? Reported)> _adoptDue = new(StringComparer.Ordinal);

    /// <summary>Failed attempts after which a pending adoption is reported (<see cref="LocalProblemCodes.AdoptFailed"/>).</summary>
    internal const int AdoptReportAfter = 5;
    /// <summary>Items that could not be read (<see cref="LocalProblemCodes.Unreadable"/>), reported and tried again.</summary>
    private readonly HashSet<string> _unreadable = new(StringComparer.Ordinal);
    /// <summary>The newest sequence number in <see cref="_uploads"/> so far (written on the chain, read by <see cref="OnUploadFailed"/>).</summary>
    private long _lastSeq = long.MinValue;

    /// <param name="fullPath">Maps a <see cref="RelPath"/> path to the file's OS path (<see cref="UploadRequest.LocalPath"/>).</param>
    /// <param name="isQueued">
    /// Whether the runtime's (persistent) upload queue still holds a request with this key (e.g.
    /// <c>key =&gt; syncStateDb.GetUploadByKey(key) is not null</c>). At startup, remembered uploads it no longer holds
    /// (their completion was lost) are forgotten and the files evaluated again; queuing them again is safe, the queue
    /// resolves an upload to identical content on the server. While running it tells a request that is still queued
    /// from one that finished (its completion follows) or was dropped. The runtime must raise
    /// <see cref="IAccountActions.UploadCompleted"/> synchronously inside the upload queue's <c>completed</c> callback,
    /// before the row is removed, and must have applied the result to its mirror before raising it (see
    /// <see cref="IAccountActions.UploadCompleted"/>). A key that is gone from the queue without a completion one round
    /// later counts as dropped.
    /// </param>
    public LocalChangeProcessor(ILocalFileSystem fs, PlaceholderEngine engine, LocalState state, IAccountView view,
        IAccountActions actions, Func<string, string> fullPath, Func<string, bool> isQueued, TimeProvider? time = null)
    {
        _fs = fs;
        _engine = engine;
        _state = state;
        _view = view;
        _actions = actions;
        _fullPath = fullPath;
        _isQueued = isQueued;
        _time = time ?? TimeProvider.System;
        Policy = new LocalPolicy(state, view);
        _debouncer = new Debouncer<int>(Quiet, MaxDelay, _time, _ => Kick(), RaiseError);
        _wake = _time.CreateTimer(_ => _debouncer.Touch(Key), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _uploads = [.. state.Uploads()];
        if (_uploads.Count > 0) _lastSeq = _uploads.Max(u => u.Seq);
        foreach (var lost in _uploads.Where(u => !isQueued(u.Request.Key)).ToList())
        {
            Forget(lost);
            _touched.Add(lost.CurrentPath);
        }
        foreach (var u in _uploads)
            if (u.Request.ItemId is null) _engine.Claim(u.CurrentPath); // queued before a restart
        foreach (var a in state.PendingAdoptions())
        {
            _adoptions[a.Path] = a;
            _touched.Add(a.Path);
            if (a.DeletedOnServer)
            {
                _engine.HoldDeleted(a.ItemId); // kept local, nothing to adopt unless the item comes back
                continue;
            }
            _adoptDue[a.ItemId] = (0, _time.GetUtcNow(), null);
            _engine.Claim(a.Path, a.ItemId);
        }
        _engine.SpacesApplied += Policy.SetSpaces;
        _engine.LocalMoveWins += OnLocalMoveWins;
        _engine.RemoteDeleted += OnRemoteDeleted;
        _engine.HeldRestored += OnHeldRestored;
        _engine.Moved += OnEngineMoved;
        _engine.SpacesApplied += OnSpacesApplied;
        _actions.UploadCompleted += OnUploadCompleted;
        _actions.UploadFailed += OnUploadFailed;
        if (_touched.Count > 0) _debouncer.Touch(Key);
    }

    public LocalPolicy Policy { get; }

    /// <summary>A local change stays local or was undone (on the round's thread).</summary>
    public event Action<LocalProblem>? Problem;

    /// <summary>A problem raised earlier no longer applies (e.g. a pending adoption succeeded); on the round's thread.</summary>
    public event Action<LocalProblem>? ProblemResolved;

    /// <summary>The pin state of a path changed (not debounced; the pin bridge handles it).</summary>
    public event Action<string>? PinChanged;

    /// <summary>An unexpected failure while evaluating a path (it is retried after <see cref="RetryDelay"/>).</summary>
    public event Action<Exception>? Error;

    /// <summary>Paths with events waiting for the next round.</summary>
    public int PendingPaths
    {
        get { lock (_gate) return _touched.Count; }
    }

    public void Add(LocalChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var path = RelPath.Normalize(change.Path);
        var old = change.OldPath is null ? null : RelPath.Normalize(change.OldPath);
        if (change.Kind == LocalChangeKind.PinChanged)
        {
            PinChanged?.Invoke(path);
            return;
        }
        // Non-short-circuit: a rename echo uses up both expectations.
        if (_engine.Echoes.TryConsume(change.Kind, path)
            & (old is null || _engine.Echoes.TryConsume(change.Kind, old))) return;

        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_disposed) return;
            _touched.Add(path);
            if (change.Kind == LocalChangeKind.Deleted) _witnessed.TryAdd(path, now);
            if (change.Kind == LocalChangeKind.Renamed && old is not null && old != path)
            {
                _touched.Add(old);
                _renames.Add((old, path));
                _witnessed.TryAdd(old, now);
            }
        }
        _debouncer.Touch(Key);
    }

    /// <summary>
    /// Compares disk and <see cref="LocalState"/> (at startup, after being offline): every stored entry and every
    /// local item (not inside folders that were never populated) is evaluated in one round, right away. Folders that
    /// cannot be listed are skipped, reported and listed again later (<see cref="LocalProblemCodes.Unreadable"/>).
    /// </summary>
    /// <param name="afterStart">
    /// The app was not running: more than <see cref="MassDeleteLimit"/> missing items of a space are restored, not deleted
    /// on the server. False when only events were lost while it ran: then what is missing was deleted by the user.
    /// </param>
    public Task ScanAsync(bool afterStart = true)
    {
        var unlistable = new List<string>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        Collect("", paths, unlistable);
        if (unlistable.Count > 0)
            Enqueue(() =>
            {
                foreach (var folder in unlistable) Unreadable(folder);
                return Task.CompletedTask;
            });
        if (afterStart) RestoreMassDeletes(paths);
        lock (_gate) _touched.UnionWith(paths);
        return Kick();
    }

    /// <summary>Takes the missing items of spaces that miss too many of them out of <paramref name="scan"/> and restores them.</summary>
    private void RestoreMassDeletes(HashSet<string> scan)
    {
        // The lock is taken per item: reading the disk for all of them would block the engine for long.
        var moved = scan.Select(p => _engine.Locked(() => Read(() => MovedFrom(p) ?? ReplacedBy(p), null))).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var lost = _state.Children("")
            .Select(top => (top.Path, Missing: _state.Subtree(top.Path).Where(e => _engine.Locked(() => IsLost(e))).ToList()))
            .Where(space => space.Missing.Count > MassDeleteLimit).ToList();
        foreach (var (space, missing) in lost)
        {
            var paths = missing.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
            scan.ExceptWith(paths);
            Enqueue(() =>
            {
                // A restored folder is listed again when it is opened: only the topmost missing items are needed.
                foreach (var e in missing.Where(e => !paths.Contains(RelPath.Parent(e.Path)))) _engine.RestoreDeleted(e.Path, e.ItemId!);
                Report(space, LocalProblemCodes.MassDeleteStopped);
                return Task.CompletedTask;
            });
        }

        bool IsLost(StateEntry e)
        {
            if (e.ItemId is null || _state.Get(e.Path)?.ItemId != e.ItemId) return false; // the engine moved or removed it meanwhile
            if (moved.Contains(e.Path) || !IsGone(e.Path) || _fs.IsLink(e.Path) || _state.IsUnconfirmed(e.ItemId)) return false;
            for (var p = e.Path; p.Length > 0; p = RelPath.Parent(p))
                if (Witnessed(p) is not null) return false; // deleted since the start, by the user
            return true;
        }
    }

    /// <summary>Completes when the rounds and completions queued so far are done.</summary>
    public Task WhenIdleAsync()
    {
        lock (_runGate) return _tail;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _actions.UploadCompleted -= OnUploadCompleted;
        _actions.UploadFailed -= OnUploadFailed;
        _engine.SpacesApplied -= Policy.SetSpaces;
        _engine.LocalMoveWins -= OnLocalMoveWins;
        _engine.RemoteDeleted -= OnRemoteDeleted;
        _engine.HeldRestored -= OnHeldRestored;
        _engine.Moved -= OnEngineMoved;
        _engine.SpacesApplied -= OnSpacesApplied;
        _debouncer.Dispose();
        _wake.Dispose();
    }

    // ----- chain -----

    private Task Kick() => Enqueue(FlushAsync);

    private Task Enqueue(Func<Task> work)
    {
        lock (_runGate) return _tail = RunAfterAsync(_tail, work);
    }

    private async Task RunAfterAsync(Task previous, Func<Task> work)
    {
        await previous.ConfigureAwait(false); // never faults
        lock (_gate)
            if (_disposed) return;
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            RaiseError(e);
        }
    }

    // ----- a round -----

    private sealed class Round(HashSet<string> touched, DateTimeOffset now)
    {
        public HashSet<string> Touched { get; } = touched;
        public DateTimeOffset Now { get; } = now;
        /// <summary>
        /// Paths of renames waiting or undone: their source is not deleted, their target (and what is below it) not
        /// uploaded as new in this round.
        /// </summary>
        public HashSet<string> Held { get; } = new(StringComparer.Ordinal);
        public Queue<string> Creates { get; } = new();
        public DateTimeOffset? WakeAt { get; private set; }

        public void Wake(DateTimeOffset at)
        {
            if (WakeAt is null || at < WakeAt) WakeAt = at;
        }
    }

    private async Task FlushAsync()
    {
        HashSet<string> touched;
        List<(string From, string To)> renames, engineMoves;
        lock (_gate)
        {
            engineMoves = _engineMoves;
            _engineMoves = [];
            touched = _touched;
            _touched = new HashSet<string>(StringComparer.Ordinal);
            renames = [.. _heldRenames, .. _renames];
            _renames = [];
        }
        _heldRenames.Clear();
        touched.UnionWith(_recheck);
        _recheck.Clear();
        foreach (var (from, to) in renames)
        {
            touched.Add(from);
            touched.Add(to);
        }
        var round = new Round(touched, _time.GetUtcNow());
        SkipUnreadable(round);

        // Before the renames: a replaced file no longer holds the name its replacement moves to.
        foreach (var path in round.Touched.ToList())
            await Guarded(path, round, () => ReplacedAsync(path, round)).ConfigureAwait(false);
        for (var i = 0; i < renames.Count; i++)
        {
            var at = i;
            await Guarded(renames[at].To, round, () => RenameAsync(renames, at, round)).ConfigureAwait(false);
        }
        foreach (var (from, to) in engineMoves)
            await Guarded(to, round, () =>
            {
                FollowEngineMove(from, to, round);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        if (engineMoves.Count > 0) SkipUnreadable(round); // the paths just added
        // Folders first: what is below a moved folder then has its new path already.
        foreach (var path in round.Touched.OrderBy(Depth).ThenBy(p => p, StringComparer.Ordinal).ToList())
        {
            await Guarded(path, round, async () =>
            {
                if (_engine.Locked(() => MovedFrom(path)) is not { } from || IsHeld(from, round)) return;
                renames.Add((from, path));
                await RenameAsync(renames, renames.Count - 1, round).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        await MissingAsync(round).ConfigureAwait(false);
        AdoptionsAgain(round);
        await CreatesAsync(round).ConfigureAwait(false);
        SweepOrphans(round);
        foreach (var (id, _) in _engine.Locked(() => _state.PendingMoves()))
            await Guarded(id, round, () => PendingMoveAsync(id, round)).ConfigureAwait(false);
        foreach (var path in round.Touched.Order(StringComparer.Ordinal).ToList())
            await Guarded(path, round, () => ModifiedAsync(path, round)).ConfigureAwait(false);

        if (round.WakeAt is { } wake) _wake.Change(Max(wake - _time.GetUtcNow(), TimeSpan.Zero), Timeout.InfiniteTimeSpan);
        else _wake.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    // ----- items that cannot be read -----

    /// <summary>
    /// "Cannot be read" is not "missing": such items (and what is below them) are left out of the round, neither deleted
    /// nor uploaded, reported once and tried again.
    /// </summary>
    private void SkipUnreadable(Round round)
    {
        foreach (var path in round.Touched.ToList())
        {
            try
            {
                _engine.Locked(() => _fs.GetEntry(path) is { IsFolder: true } && _unreadable.Contains(path) ? _fs.GetChildren(path) : []);
            }
            catch (Exception e) when (IsUnreadable(e))
            {
                Unreadable(path, round);
                continue;
            }
            if (!_unreadable.Remove(path)) continue;
            Resolve(new LocalProblem(path, LocalProblemCodes.Unreadable));
            // What is below was not evaluated while it could not be read.
            var unlistable = new List<string>();
            Collect(path, round.Touched, unlistable);
            foreach (var folder in unlistable) Unreadable(folder, round);
        }
        round.Touched.RemoveWhere(p => _unreadable.Any(u => RelPath.IsSameOrDescendant(p, u)));
    }

    private void Unreadable(string path, Round? round = null)
    {
        // Below a folder that was reported already: the folder's retry covers it.
        var covered = _unreadable.Any(u => u != path && RelPath.IsSameOrDescendant(path, u));
        if (!covered && _unreadable.Add(path)) Report(path, LocalProblemCodes.Unreadable);
        if (!covered) _recheck.Add(path);
        round?.Held.Add(path);
        if (round is not null) round.Wake(round.Now + RetryDelay);
        else _wake.Change(RetryDelay, Timeout.InfiniteTimeSpan);
    }

    private static bool IsUnreadable(Exception e) => e is IOException or UnauthorizedAccessException;

    private static T Read<T>(Func<T> read, T unreadable)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (IsUnreadable(e))
        {
            return unreadable;
        }
    }

    /// <summary>Is nothing at <paramref name="path"/>? False when it cannot be told.</summary>
    private bool IsGone(string path) => Read(() => _fs.GetEntry(path) is null, false);

    // ----- 1. renames -----

    /// <summary>The stored path of the item whose placeholder is now at the untracked <paramref name="path"/>; null when it did not move.</summary>
    private string? MovedFrom(string path) =>
        _state.Get(path) is not { ItemId: not null } && _fs.GetEntry(path) is not null
        && _fs.GetItemId(path) is { } id && _state.GetByItem(id) is { } entry
        && !string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase) && _fs.GetEntry(entry.Path) is null
            ? entry.Path : null;

    /// <summary>
    /// The stored path of the online-only file that was moved over the file stored at <paramref name="path"/>; null when
    /// there is none. Its content is only on the server, so it must not be deleted there and cannot be uploaded from here.
    /// </summary>
    private string? ReplacedBy(string path) =>
        _state.Get(path) is { IsFolder: false } replaced && _fs.GetEntry(path) is { IsFolder: false }
        && _fs.GetItemId(path) is { } id && id != replaced.ItemId && _state.GetByItem(id) is { IsFolder: false } entry
        && _fs.GetEntry(entry.Path) is null && _fs.IsOnlineOnly(path)
            ? entry.Path : null;

    /// <summary>
    /// An online-only file was moved over the synced file at <paramref name="path"/>: the replaced file is deleted on the
    /// server; the other one is then an ordinary move to a free name (in this round, or whenever it can be sent). A
    /// refusal undoes the move and brings the replaced file back.
    /// </summary>
    private async Task ReplacedAsync(string path, Round round)
    {
        var (from, replaced) = _engine.Locked(() => (ReplacedBy(path), _state.Get(path)));
        if (from is null || replaced is null) return;
        if (replaced.ItemId is { } id)
        {
            var decision = Policy.CanRename(from, path);
            if (!decision.Allowed)
            {
                Undo(path, from, decision.Reason!, round);
                _engine.RestoreDeleted(path, id);
                return;
            }
        }
        if (IsNewerOnServer(replaced))
        {
            UndoReplace(replaced.ItemId!, LocalProblemCodes.DeleteChangedOnServer);
            return;
        }

        void UndoReplace(string replacedId, string reason)
        {
            Undo(path, from, reason, round);
            _engine.RestoreDeleted(path, replacedId);
            _engine.RestorePlace(replacedId); // a 412 may have placed it next to the moved file, with an id tag
        }

        // Waiting uploads are of the replaced content, which is gone.
        foreach (var u in _uploads.Where(u => u.CurrentPath == path).ToList())
        {
            _actions.CancelUpload(u.Request.Key);
            Forget(u);
        }
        ReleaseClaim(path);
        _engine.Locked(() =>
        {
            _state.Remove(path); // first: the delete comes back as a remote change, which must not touch the new file
            return 0;
        });
        if (replaced.ItemId is null) return;
        try
        {
            await _actions.DeleteAsync(replaced.ItemId).ConfigureAwait(false);
        }
        catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound)
        {
            // already gone
        }
        catch (Exception e) when (IsPermanent(e))
        {
            UndoReplace(replaced.ItemId, IsChangedOnServer(e) ? LocalProblemCodes.DeleteChangedOnServer : LocalProblemCodes.DeleteFailed);
        }
        catch (Exception)
        {
            _engine.Locked(() =>
            {
                if (_state.Get(path) is null && _state.GetByItem(replaced.ItemId) is null) _state.Upsert(replaced);
                return 0;
            });
            round.Held.Add(from);
            round.Held.Add(path);
            Recheck(path, round, RetryDelay);
        }
    }

    private async Task RenameAsync(List<(string From, string To)> renames, int index, Round round)
    {
        var from = renames[index].From;
        var to = FinalTarget(renames, index);
        if (_unreadable.Any(u => RelPath.IsSameOrDescendant(from, u) || RelPath.IsSameOrDescendant(to, u)))
        {
            Hold(renames[index], from, to, round); // no delete of the source either
            return;
        }
        var caseOnly = from != to && string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
        var pendingReplace = false;
        var localOnlyMoved = false;
        var entry = _engine.Locked(() =>
        {
            var e = _state.Get(from);
            if (e is null)
            {
                // An untracked item (maybe waiting for its upload) moved.
                localOnlyMoved = _fs.GetEntry(from) is null && _fs.GetEntry(to) is { } moved && !IsExcluded(to, moved.IsFolder);
                return null;
            }
            if (!caseOnly && _fs.GetEntry(from) is not null) return null; // the original is back (save pattern)
            if (_fs.GetEntry(to) is not { } target || target.IsFolder != e.IsFolder) return null;
            if (!caseOnly && _state.Get(to) is not null) return null;
            if (IsExcluded(to, target.IsFolder))
            {
                // Renamed to a scratch name (a save pattern in progress): never sent; the original is waited for.
                pendingReplace = e.ItemId is not null;
                return pendingReplace ? e : null;
            }
            if (e.ItemId is null)
            {
                // A local-only item: its entry follows it; it is still uploaded as a new item.
                _state.Rebase(from, to);
                var name = RelPath.Name(to);
                _state.Upsert(_state.Get(to)! with { LocalName = name, ServerName = WindowsNames.ToServer(name) });
                localOnlyMoved = true;
                return null;
            }
            return e;
        });
        if (pendingReplace)
        {
            if (!_pendingReplace.TryGetValue(from, out var since)) _pendingReplace[from] = since = round.Now;
            var expired = round.Now - since >= PendingReplaceLimit;
            if (!expired || to.Split('/').Any(IgnoreRules.IsIgnored))
            {
                // Not a delete while the original sits under its scratch name; checked again with the next round.
                // A path the server never accepts (an ignored name in any segment, e.g. $RECYCLE.BIN/…) is reported
                // (once) when the save does not come back in time.
                if (expired && _reportedHolds.Add(from)) Report(to, LocalProblemCodes.IgnoredName);
                _heldRenames.Add(renames[index]);
                round.Held.Add(from);
                round.Wake(expired ? round.Now + RetryDelay : since + PendingReplaceLimit);
                return;
            }
            // Past the limit with a name the server accepts (8 hex digits, a "~" backup …): a real rename.
        }
        _pendingReplace.Remove(from);
        _reportedHolds.Remove(from);
        if (localOnlyMoved) Requeue(from, to, round);
        if (entry is null) return;
        round.Touched.Add(to);

        var decision = Policy.CanRename(from, to);
        if (!decision.Allowed)
        {
            Undo(to, from, decision.Reason!, round);
            return;
        }

        if (_engine.Locked(() => _state.PendingMove(entry.ItemId!)) is not null)
        {
            // Its move to the file is not sent yet: the target follows the file (Rebase), one move goes out below.
            _engine.Locked(() =>
            {
                _state.Rebase(from, to);
                _state.Upsert(_state.Get(to)! with { LocalName = RelPath.Name(to) });
                MarkMoved(to);
                return 0;
            });
            Resolved(from);
            Requeue(from, to, round);
            return;
        }

        var parentPath = RelPath.Parent(to);
        var (parentId, retry) = await EnsureFolderAsync(parentPath, round).ConfigureAwait(false);
        if (parentId is null)
        {
            if (retry) Hold(renames[index], from, to, round);
            else Undo(to, from, LocalProblemCodes.MoveFailed, round);
            return;
        }

        var nameChanged = RelPath.Name(to) != entry.LocalName;
        var parentChanged = parentPath != RelPath.Parent(from);
        var newName = nameChanged ? WindowsNames.ToServer(RelPath.Name(to)) : null;
        var id = entry.ItemId!;
        // Stored first: the runtime reports the move back to the engine, which must find the entry at its new path. The
        // pending move keeps the file there when the server answers 412 and its state is applied.
        _engine.Locked(() =>
        {
            _state.Rebase(from, to);
            _state.Upsert(_state.Get(to)! with { LocalName = RelPath.Name(to), ServerName = newName ?? entry.ServerName });
            _state.SetPendingMove(id, to);
            MarkMoved(to); // before the server answers: a new version that comes with the answer must find it clean
            return 0;
        });

        ItemRecord moved;
        try
        {
            moved = await _actions.MoveAsync(id, parentChanged ? parentId : null, newName).ConfigureAwait(false);
        }
        catch (SyncApiException e) when (IsChangedOnServer(e))
        {
            // Changed on the server meanwhile (e.g. new content), no reason to give the user's rename up: it is sent
            // again as a pending move on top of the server's state, in this round.
            Resolved(from);
            Requeue(from, to, round);
            return;
        }
        catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound)
        {
            // Gone on the server: the local item is uploaded as a new one.
            _engine.Locked(() =>
            {
                _state.RemovePendingMove(id);
                _state.RemoveSubtree(to);
                return 0;
            });
            return;
        }
        catch (Exception e)
        {
            _engine.Locked(() =>
            {
                _state.RemovePendingMove(id);
                if (_state.Get(to) is { } now && now.ItemId == id)
                {
                    _state.Rebase(to, from);
                    _state.Upsert(_state.Get(from)! with { LocalName = entry.LocalName, ServerName = entry.ServerName });
                }
                return 0;
            });
            if (IsPermanent(e))
                Undo(to, from, e is SyncApiException { Status: HttpStatusCode.Conflict }
                    ? LocalProblemCodes.NameConflict : LocalProblemCodes.MoveFailed, round);
            else Hold(renames[index], from, to, round);
            return;
        }

        DropPendingMove(id, moved.Name);
        Resolved(from);
        Requeue(from, to, round);
    }

    private void MarkMoved(string path)
    {
        try
        {
            _engine.MarkMoved(path);
        }
        catch (Exception e)
        {
            RaiseError(e); // the move itself goes on; the file is evaluated again after it
        }
    }

    /// <summary>
    /// Uploads queued for <paramref name="from"/> or below now find their file at <paramref name="to"/>. They are
    /// kept (a running one completes, and its result is adopted at the new path), and the newest request of each key
    /// is queued again under the <b>same key</b> with the new path: a pending request is replaced by it (the queue
    /// would drop it, its file being gone), a running one is followed by it, which the queue points at the uploaded
    /// item. Either way there is one server item.
    /// </summary>
    private void Requeue(string from, string to, Round round)
    {
        // So do new items waiting to prove they are no scratch items.
        foreach (var path in _scratch.Keys.Where(p => RelPath.IsSameOrDescendant(p, from)).ToList())
        {
            var now = RelPath.Rebase(path, from, to);
            _scratch.Remove(path, out var known);
            _scratch[now] = known;
            round.Touched.Add(now);
        }
        // Failed adoptions follow their file; a renamed or moved file itself keeps its new name and place.
        foreach (var a in _adoptions.Values.Where(a => RelPath.IsSameOrDescendant(a.Path, from)).ToList())
        {
            var now = RelPath.Rebase(a.Path, from, to);
            DropAdoption(a.Path);
            _engine.MoveClaim(a.Path, now);
            SetAdoption(a with { Path = now, KeepLocalName = a.KeepLocalName || a.Path == from });
            round.Touched.Add(now);
        }
        var moved = _uploads.Where(u => RelPath.IsSameOrDescendant(u.CurrentPath, from)).ToList();
        if (moved.Count == 0) return;
        foreach (var u in moved)
        {
            var now = RelPath.Rebase(u.CurrentPath, from, to);
            _uploads[_uploads.IndexOf(u)] = u with { CurrentPath = now };
            _state.SetUploadPath(u.Seq, now);
            if (u.Request.ItemId is null) _engine.MoveClaim(u.CurrentPath, now);
        }
        // A file renamed or moved itself gets a new request (new name and parent, policy checked for the new place)
        // when it is evaluated at its new path in this round; only files below a moved folder keep theirs.
        round.Touched.Add(to);
        foreach (var latest in moved.Where(u => u.CurrentPath != from)
                     .GroupBy(u => u.Request.Key).Select(g => g.MaxBy(u => u.Seq)!))
        {
            var now = RelPath.Rebase(latest.CurrentPath, from, to);
            var request = latest.Request with { LocalPath = _fullPath(now) };
            _actions.EnqueueUpload(request);
            Remember(_state.AddUpload(request, latest.Mtime, latest.Size, now));
            round.Touched.Add(now);
        }
    }

    /// <summary>Where <c>renames[index]</c>'s target ended up after the later renames.</summary>
    private static string FinalTarget(List<(string From, string To)> renames, int index)
    {
        var current = renames[index].To;
        for (var j = index + 1; j < renames.Count; j++)
        {
            var (from, to) = renames[j];
            if (current == from) current = to;
            else if (RelPath.IsSameOrDescendant(current, from)) current = RelPath.Rebase(current, from, to);
        }
        return current;
    }

    /// <summary>Moves the item back from <paramref name="to"/> to <paramref name="from"/> and reports why.</summary>
    private void Undo(string to, string from, string reason, Round round)
    {
        round.Held.Add(from);
        Resolved(from);
        try
        {
            _engine.RevertMove(to, from);
        }
        catch (Exception e)
        {
            RaiseError(e);
        }
        Report(from, reason);
    }

    /// <summary>The rename cannot be sent now: kept for the next round; its source is no delete, its target no new item.</summary>
    private void Hold((string From, string To) rename, string from, string to, Round round)
    {
        _heldRenames.Add(rename);
        round.Held.Add(from);
        round.Held.Add(to);
        round.Wake(round.Now + RetryDelay);
    }

    // ----- 2. missing tracked items -----

    private async Task MissingAsync(Round round)
    {
        // Queued uploads whose file went away (deleted, or a folder above it): forgotten, claims released.
        foreach (var u in _uploads.Where(u => !IsHeld(u.CurrentPath, round)
                     && round.Touched.Any(t => RelPath.IsSameOrDescendant(u.CurrentPath, t))
                     && IsGone(u.CurrentPath)).ToList())
        {
            Forget(u);
            if (u.Request.ItemId is null && _uploads.All(o => o.CurrentPath != u.CurrentPath)) ReleaseClaim(u.CurrentPath);
        }
        // Failed adoptions whose file went away: the claim is released, the server item gets its placeholder.
        foreach (var a in _adoptions.Values.Where(a => !IsHeld(a.Path, round)
                     && round.Touched.Any(t => RelPath.IsSameOrDescendant(a.Path, t))
                     && _engine.Locked(() => IsGone(a.Path))).ToList())
        {
            EndAdoption(a);
        }

        var candidates = _engine.Locked(() => round.Touched
            .Select(_state.Get).OfType<StateEntry>()
            .OrderBy(e => Depth(e.Path)).ThenBy(e => e.Path, StringComparer.Ordinal)
            .Select(e => e.Path).ToList());
        foreach (var path in candidates)
            await Guarded(path, round, () => MissingOneAsync(path, round)).ConfigureAwait(false);

        // Untracked paths (scratch files, renamed-away sources) need no delete bookkeeping.
        var tracked = candidates.ToHashSet(StringComparer.Ordinal);
        foreach (var path in round.Touched)
            if (!tracked.Contains(path) && !round.Held.Contains(path)) Resolved(path);
    }

    private async Task MissingOneAsync(string path, Round round)
    {
        if (round.Held.Contains(path)) return;
        var witnessed = Witnessed(path);
        var entry = _engine.Locked(() =>
        {
            var e = _state.Get(path);
            if (e is null) return null;
            if (_fs.GetEntry(path) is not null)
            {
                Resolved(path);
                if (e.ItemId is not null) _state.Confirm(e.ItemId);
                return null;
            }
            if (e.ItemId is null)
            {
                _state.RemoveSubtree(path); // a local-only item is gone: nothing on the server
                Resolved(path);
                return null;
            }
            if (_fs.IsLink(path))
            {
                // Replaced by a link (e.g. the folder was moved to another drive): no longer synced here, but that
                // is no reason to delete it on the server.
                _state.RemoveSubtree(path);
                Resolved(path);
                return null;
            }
            // A missing parent is handled on its own (its delete takes the subtree along).
            var parent = RelPath.Parent(path);
            if (parent.Length > 0 && _state.Get(parent) is not null && _fs.GetEntry(parent) is null) return null;
            if (witnessed is null && _state.IsUnconfirmed(e.ItemId)) return null; // never created on disk
            return e;
        });
        if (entry is null) return;

        var since = _missingSince.TryGetValue(path, out var s) ? s : witnessed ?? round.Now;
        _missingSince[path] = since;
        if (round.Now - since < DeleteGrace)
        {
            _recheck.Add(path);
            round.Wake(since + DeleteGrace);
            return;
        }

        var id = entry.ItemId!;
        var decision = Policy.CanDelete(path);
        if (!decision.Allowed)
        {
            Resolved(path);
            _engine.RestoreDeleted(path, id);
            Report(path, decision.Reason!);
            return;
        }

        // The mirror has a newer version (of the file, or of one in the folder) than the one that was here: the user did
        // not delete that one.
        if (_engine.Locked(() => _state.Subtree(path)).Any(IsNewerOnServer))
        {
            RestoreChanged();
            return;
        }

        void RestoreChanged()
        {
            Resolved(path);
            _engine.RestoreDeleted(path, id);
            Report(path, LocalProblemCodes.DeleteChangedOnServer);
        }

        var removed = _engine.Locked(() =>
        {
            var subtree = _state.Subtree(path);
            _state.RemoveSubtree(path);
            return subtree;
        });
        try
        {
            await _actions.DeleteAsync(id).ConfigureAwait(false);
        }
        catch (SyncApiException e) when (e.Status == HttpStatusCode.NotFound)
        {
            // already gone
        }
        catch (Exception e) when (IsChangedOnServer(e))
        {
            RestoreChanged();
            return;
        }
        catch (Exception e) when (IsPermanent(e))
        {
            Resolved(path);
            _engine.RestoreDeleted(path, id);
            Report(path, LocalProblemCodes.DeleteFailed);
            return;
        }
        catch (Exception)
        {
            _engine.Locked(() =>
            {
                foreach (var r in removed)
                    if (_state.Get(r.Path) is null && (r.ItemId is null || _state.GetByItem(r.ItemId) is null)) _state.Upsert(r);
                return 0;
            });
            _recheck.Add(path);
            round.Wake(round.Now + RetryDelay);
            return;
        }
        Resolved(path);
    }

    /// <summary>Has the server a version of this file that was never here?</summary>
    private bool IsNewerOnServer(StateEntry e) =>
        e is { IsFolder: false, ItemId: { } id, SyncedVersion: { } seen } && _view.GetItem(id)?.Version is { } current && current != seen;

    // ----- 3. new items -----

    private async Task CreatesAsync(Round round)
    {
        var initial = _engine.Locked(() => round.Touched
            .Where(p => p.Length > 0 && !IsHeld(p, round) && NewLocal(p, round) is not null)
            .OrderBy(Depth).ThenBy(p => p, StringComparer.Ordinal).ToList());
        foreach (var path in initial) round.Creates.Enqueue(path);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (round.Creates.TryDequeue(out var path))
            if (seen.Add(path))
                await Guarded(path, round, () => CreateAsync(path, round)).ConfigureAwait(false);
    }

    private async Task CreateAsync(string path, Round round)
    {
        if (IsHeld(path, round) || _adoptions.ContainsKey(path)) return; // uploaded already, its adoption is retried
        var local = _engine.Locked(() => NewLocal(path, round));
        if (local is null) return;
        var decision = Policy.CanWrite(path);
        if (!decision.Allowed)
        {
            // A queued file moved to where it may not go: its request is forgotten (it stays local). If it was
            // already running, its item appears at the old place; that is reported when it completes.
            foreach (var u in _uploads.Where(u => u.CurrentPath == path).ToList())
            {
                Forget(u);
                if (u.Request.ItemId is null) _orphaned[u.Request.Key] = path;
            }
            ReleaseClaim(path);
            Report(path, decision.Reason!);
            return;
        }
        if (local.IsFolder)
        {
            await EnsureFolderAsync(path, round).ConfigureAwait(false);
            return;
        }
        var (parentId, _) = await EnsureFolderAsync(RelPath.Parent(path), round).ConfigureAwait(false);
        if (parentId is null) return;
        Upload(path, local, null, parentId, null, round);
    }

    /// <summary>
    /// The server id of the folder at <paramref name="path"/>, creating it (and its new ancestors) when it is a new
    /// local folder; its local content is queued for this round. Retry = failed for now, try again later.
    /// </summary>
    private async Task<(string? Id, bool Retry)> EnsureFolderAsync(string path, Round round)
    {
        if (path.Length == 0) return (null, false);
        var (entry, local) = _engine.Locked(() => (_state.Get(path), _fs.GetEntry(path)));
        if (entry is { ItemId: { } id }) return entry.IsFolder ? (id, false) : (null, false);
        if (_adoptions.ContainsKey(path)) return (null, true); // created already; its content follows its adoption
        if (local is not { IsFolder: true } || (IsExcluded(path, isFolder: true) && !IsSettledScratch(path, local, round)))
            return (null, false);
        var decision = Policy.CanWrite(path);
        if (!decision.Allowed)
        {
            Report(path, decision.Reason!);
            return (null, false);
        }
        var (parentId, retry) = await EnsureFolderAsync(RelPath.Parent(path), round).ConfigureAwait(false);
        if (parentId is null) return (null, retry);

        // Listed before the conversion: enumerating a placeholder folder could ask for its placeholders.
        var children = _engine.Locked(() => _fs.GetChildren(path));
        _engine.Claim(path);
        ItemRecord created;
        try
        {
            created = await _actions.CreateFolderAsync(parentId, WindowsNames.ToServer(RelPath.Name(path))).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            ReleaseClaim(path);
            if (IsPermanent(e))
            {
                Report(path, LocalProblemCodes.CreateFailed);
                return (null, false);
            }
            _recheck.Add(path);
            round.Wake(round.Now + RetryDelay);
            return (null, true);
        }
        var final = Adopt(path, created, 0, 0, known: true, keepLocalName: false, round);
        if (final is null) return (null, _adoptions.Values.Any(a => a.ItemId == created.Id));
        foreach (var child in children) round.Creates.Enqueue(RelPath.Rebase(child.Path, path, final));
        return (created.Id, false);
    }

    /// <summary>The disk entry of <paramref name="path"/> when it is a new local item to upload (call under the engine lock).</summary>
    private FileEntry? NewLocal(string path, Round round)
    {
        if (_state.Get(path) is { ItemId: not null } || _fs.GetEntry(path) is not { } local)
        {
            _scratch.Remove(path);
            return null;
        }
        if (IsExcluded(path, local.IsFolder) && !IsSettledScratch(path, local, round)) return null;
        // The same item under a name that differs in case (the file system does not tell them apart).
        var name = RelPath.Name(path);
        if (_state.Get(path) is null && _state.Children(RelPath.Parent(path)).Any(e =>
                e.ItemId is not null && e.Path != path && string.Equals(e.LocalName, name, StringComparison.OrdinalIgnoreCase)))
            return null;
        return local;
    }

    /// <summary>
    /// A new item with a scratch name a user may give: a program's scratch file goes away within a save, what stays
    /// unchanged for <see cref="ScratchLimit"/> is the user's. Until then it is checked again later.
    /// </summary>
    private bool IsSettledScratch(string path, FileEntry local, Round round)
    {
        if (!IgnoreRules.IsScratchName(RelPath.Name(path), local.IsFolder) || path.Split('/').Any(IgnoreRules.IsIgnored)) return false;
        if (!_scratch.TryGetValue(path, out var known) || known.Mtime != local.ModifiedTicksUtc || known.Size != local.Size)
            known = (local.ModifiedTicksUtc, local.Size, round.Now, false);
        known.Settled = round.Now - known.Since >= ScratchLimit;
        _scratch[path] = known;
        if (known.Settled) return true;
        _recheck.Add(path);
        round.Wake(known.Since + ScratchLimit);
        return false;
    }

    // ----- 4. changed files -----

    private Task ModifiedAsync(string path, Round round)
    {
        var (entry, local) = _engine.Locked<(StateEntry?, FileEntry?)>(() =>
        {
            var e = Lookup(path);
            if (e is not { ItemId: { } id, IsFolder: false }) return (null, null);
            var l = _fs.GetEntry(e.Path);
            if (l is null || l.IsFolder || ReplacedBy(e.Path) is not null) return (null, null);
            _state.Confirm(id);
            return (e, l);
        });
        if (entry is null || local is null) return Task.CompletedTask;
        if (_engine.Locked(() =>
            {
                if (!_engine.IsUnchanged(entry, local)) return false;
                if (_fs.IsOnlineOnly(entry.Path)) MarkMoved(entry.Path);
                return true;
            })) return Task.CompletedTask;
        var decision = Policy.CanWrite(entry.Path);
        if (!decision.Allowed)
        {
            Report(entry.Path, decision.Reason!);
            return Task.CompletedTask;
        }
        var parentId = _engine.Locked(() => _state.Get(RelPath.Parent(entry.Path))?.ItemId);
        Upload(entry.Path, local, entry.ItemId, parentId, $"v{entry.SyncedVersion ?? 0}", round);
        return Task.CompletedTask;
    }

    /// <summary>The stored entry of <paramref name="path"/>, also when the disk name differs in case (call under the engine lock).</summary>
    private StateEntry? Lookup(string path)
    {
        if (_state.Get(path) is { } exact) return exact;
        var name = RelPath.Name(path);
        return _state.Children(RelPath.Parent(path))
            .FirstOrDefault(e => string.Equals(e.LocalName, name, StringComparison.OrdinalIgnoreCase));
    }

    // ----- uploads -----

    private void Upload(string path, FileEntry local, string? itemId, string? parentId, string? baseEtag, Round round)
    {
        if (itemId is null && IsExcluded(path, isFolder: false)
            && !(_scratch.TryGetValue(path, out var scratch) && scratch.Settled)) return; // scratch files never become items
        if (itemId is null && _adoptions.ContainsKey(path)) return; // uploaded already, its adoption is retried
        var latest = _uploads.LastOrDefault(u => u.CurrentPath == path);
        var key = latest?.Request.Key ?? path; // a file keeps its key while it waits (see Requeue)
        UploadRequest Build(string k) => itemId is null
            ? new UploadRequest(k, null, parentId, WindowsNames.ToServer(RelPath.Name(path)), _fullPath(path), null)
            : new UploadRequest(k, itemId, parentId, _state.Get(path)?.ServerName, _fullPath(path), baseEtag);
        var request = Build(key);
        if (latest is not null && latest.Mtime == local.ModifiedTicksUtc && latest.Size == local.Size)
        {
            if (latest.Request with { BaseEtag = null } == request with { BaseEtag = null })
                return; // this state is queued already, for this name and place
            if (itemId is null && latest.Request.ItemId is null)
            {
                // Same content, only the name or place changed. A new request could create a second item (the
                // earlier one may have finished already, its completion not yet here). Its completion moves the
                // item to the file instead (CompleteAsync); a new request is queued only once the earlier one is
                // known to be dropped: gone from the queue and still no completion one round later.
                if (StillQueued(key, round))
                {
                    _suspect.Remove(key);
                    _recheck.Add(path);
                    return;
                }
                if (_suspect.Add(key))
                {
                    Recheck(path, round, Quiet);
                    return;
                }
                _suspect.Remove(key);
                foreach (var u in _uploads.Where(u => u.Request.Key == key).ToList()) Forget(u);
                latest = null;
                request = Build(path);
            }
        }
        if (itemId is null) _engine.Claim(path);
        try
        {
            _actions.EnqueueUpload(request);
        }
        catch
        {
            if (itemId is null && latest is null) ReleaseClaim(path);
            throw;
        }
        Remember(_state.AddUpload(request, local.ModifiedTicksUtc, local.Size, path));
    }

    /// <summary>
    /// Whether the queue still holds <paramref name="key"/>, asked at most every poll interval (doubling while it
    /// stays queued, see <see cref="QueuedPollMax"/>; before the next check is due it counts as still queued). The
    /// round wakes for the next check.
    /// </summary>
    private bool StillQueued(string key, Round round)
    {
        var known = _polls.TryGetValue(key, out var poll);
        if (known && round.Now < poll.Due)
        {
            round.Wake(poll.Due);
            return true;
        }
        if (!_isQueued(key))
        {
            _polls.Remove(key);
            return false;
        }
        var delay = known ? Min(poll.Delay * 2, QueuedPollMax) : QueuedPoll;
        _polls[key] = (delay, round.Now + delay);
        round.Wake(round.Now + delay);
        return true;
    }

    /// <summary>
    /// Orphaned keys (<see cref="_orphaned"/>) whose request the queue dropped (gone, and no completion one round
    /// later) are forgotten, so a later completion of the same key is not reported.
    /// </summary>
    private void SweepOrphans(Round round)
    {
        foreach (var key in _orphaned.Keys.ToList())
        {
            if (StillQueued(key, round))
            {
                _orphanSuspect.Remove(key);
                continue;
            }
            if (_orphanSuspect.Add(key))
            {
                round.Wake(round.Now + Quiet);
                continue;
            }
            _orphanSuspect.Remove(key);
            _orphaned.Remove(key);
        }
    }

    private void Recheck(string path, Round round, TimeSpan after)
    {
        _recheck.Add(path);
        round.Wake(round.Now + after);
    }

    // ----- adoptions -----

    /// <summary>
    /// Adopts an uploaded new item (<see cref="PlaceholderEngine.Adopt"/>) as <paramref name="uploaded"/> (the record of
    /// the upload; a newer server state is applied by the engine afterwards). A failure is logged (<see cref="Error"/>)
    /// and remembered: the file stays claimed and is adopted again later (<see cref="AdoptionsAgain"/>), never uploaded
    /// as a second item; after <see cref="AdoptReportAfter"/> failures it is reported once. Returns the final path, or null.
    /// </summary>
    private string? Adopt(string path, ItemRecord uploaded, long mtime, long size, bool known, bool keepLocalName, Round? round)
    {
        var outcome = _engine.Adopt(path, uploaded, mtime, size, known, keepLocalName);
        DropAdoption(path);
        _adoptDue.TryGetValue(uploaded.Id, out var due);
        if (outcome.Error is null)
        {
            _adoptDue.Remove(uploaded.Id);
            if (due.Reported is { } reported) Resolve(new LocalProblem(reported, LocalProblemCodes.AdoptFailed));
            return outcome.Path;
        }
        RaiseError(outcome.Error);
        var attempts = due.Attempts + 1;
        var delays = PlaceholderEngine.DefaultRetryDelays;
        var next = _time.GetUtcNow() + delays[Math.Min(attempts, delays.Count) - 1];
        var reportedAt = due.Reported;
        if (reportedAt is null && attempts >= AdoptReportAfter)
        {
            reportedAt = outcome.ClaimPath;
            Report(reportedAt, LocalProblemCodes.AdoptFailed);
        }
        _adoptDue[uploaded.Id] = (attempts, next, reportedAt);
        SetAdoption(new PendingAdoption(outcome.ClaimPath, uploaded.Id, uploaded.SpaceId, uploaded.ParentId, uploaded.Name,
            uploaded.Version, uploaded.Etag, uploaded.ContentEtag, mtime, size, known, keepLocalName));
        if (round is not null) round.Wake(next);
        else _wake.Change(Max(next - _time.GetUtcNow(), TimeSpan.Zero), Timeout.InfiniteTimeSpan);
        return null;
    }

    /// <summary>
    /// Failed adoptions that are due are tried again, as uploaded; a changed file is evaluated in this round (uploaded
    /// as a new version of the adopted item, on the uploaded base). An item missing from the mirror is waited for (only
    /// a server delete, <see cref="OnRemoteDeleted"/>, ends the adoption). A file kept after a server delete is a new
    /// item again once it changes.
    /// </summary>
    private void AdoptionsAgain(Round round)
    {
        foreach (var pending in _adoptions.Values.ToList())
        {
            var a = pending;
            if (IsHeld(a.Path, round)) continue;
            var (gone, local) = _engine.Locked(() => (IsGone(a.Path), Read(() => _fs.GetEntry(a.Path), null)));
            if (local is null && !gone)
            {
                round.Wake(round.Now + RetryDelay); // cannot be read
                continue;
            }
            if (local is null)
            {
                EndAdoption(a);
                continue;
            }
            if (a.DeletedOnServer && _view.GetItem(a.ItemId) is not null)
            {
                // Restored from the trash: the kept file is the item's file again, adopted right away.
                a = a with { DeletedOnServer = false };
                SetAdoption(a);
                _adoptDue[a.ItemId] = (0, round.Now, null);
                _engine.ClaimRestored(a.Path, a.ItemId);
                Resolve(new LocalProblem(a.Path, LocalProblemCodes.DeletedOnServerKeptLocal));
            }
            if (a.DeletedOnServer)
            {
                if (local.ModifiedTicksUtc == a.Mtime && local.Size == a.Size) continue; // stays local, not uploaded
                DropAdoption(a.Path);
                _engine.ReleaseDeleted(a.ItemId);
                round.Touched.Add(a.Path); // changed by the user: a new item
                continue;
            }
            _adoptDue.TryGetValue(a.ItemId, out var due);
            if (due.Due > round.Now)
            {
                round.Wake(due.Due);
                continue;
            }
            if (_view.GetItem(a.ItemId) is not { } current)
            {
                // Not in the mirror right now (e.g. its folder is being listed): tried again later.
                _adoptDue[a.ItemId] = due with { Due = round.Now + RetryDelay };
                round.Wake(round.Now + RetryDelay);
                continue;
            }
            var uploaded = current with
            {
                SpaceId = a.SpaceId, ParentId = a.ParentId, Name = a.Name, Version = a.Version, Etag = a.Etag,
                ContentEtag = a.ContentEtag,
            };
            // Listed before the conversion: enumerating a placeholder folder could ask for its placeholders.
            var children = local.IsFolder ? _engine.Locked(() => _fs.GetChildren(a.Path)) : [];
            var final = Adopt(a.Path, uploaded, a.Mtime, a.Size, a.StampsKnown, a.KeepLocalName, round);
            if (final is null)
            {
                if (!_adoptions.ContainsKey(a.Path) && _adoptions.Values.All(o => o.ItemId != a.ItemId)) round.Touched.Add(a.Path);
                continue;
            }
            round.Touched.Add(final);
            foreach (var child in children) round.Creates.Enqueue(RelPath.Rebase(child.Path, a.Path, final));
        }
    }

    /// <summary>
    /// The server deleted an item: a pending adoption of it ends. Its file stays local (not uploaded again unless it
    /// changes) and is reported once (<see cref="LocalProblemCodes.DeletedOnServerKeptLocal"/>).
    /// </summary>
    private void OnRemoteDeleted(string itemId) => Enqueue(() =>
    {
        if (_view.GetItem(itemId) is not null) return Task.CompletedTask; // back already: the adoption goes on
        foreach (var a in _adoptions.Values.Where(a => a.ItemId == itemId && !a.DeletedOnServer).ToList())
        {
            var local = _engine.Locked(() => IsGone(a.Path) ? null
                : Read(() => _fs.GetEntry(a.Path), new FileEntry(a.Path, false, a.Size, a.Mtime)));
            _adoptDue.Remove(itemId, out var due);
            if (due.Reported is { } reported) Resolve(new LocalProblem(reported, LocalProblemCodes.AdoptFailed));
            if (local is null)
            {
                DropAdoption(a.Path);
                _engine.ReleaseClaim(a.Path);
                continue;
            }
            // Changed since the upload: should the item come back, the file is not taken for the uploaded content.
            var known = a.StampsKnown && local.ModifiedTicksUtc == a.Mtime && local.Size == a.Size;
            SetAdoption(a with { DeletedOnServer = true, Mtime = local.ModifiedTicksUtc, Size = local.Size, StampsKnown = known });
            _engine.HoldDeleted(itemId);
            _engine.ReleaseClaim(a.Path); // no server item to keep from a second copy any more
            Report(a.Path, LocalProblemCodes.DeletedOnServerKeptLocal);
        }
        return Task.CompletedTask;
    });

    private void OnEngineMoved(string from, string to)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _engineMoves.Add((from, to));
        }
        _debouncer.Touch(Key);
    }

    /// <summary>
    /// The user's changes at or below an item that a remote change moved may have been seen under its old path only (or
    /// wait to be uploaded from there): uploads follow, and everything at the new path is evaluated.
    /// </summary>
    private void FollowEngineMove(string from, string to, Round round)
    {
        Requeue(from, to, round);
        round.Touched.Add(to);
        if (!_engine.Locked(() => _state.Get(to) is { IsFolder: true, Populated: true })) return;
        var unlistable = new List<string>();
        Collect(to, round.Touched, unlistable);
        foreach (var folder in unlistable) Unreadable(folder, round);
    }

    /// <summary>An item deleted on the server is back: the next round takes its kept file over.</summary>
    private void OnHeldRestored(string itemId) => _debouncer.Touch(Key);

    /// <summary>
    /// Pending adoptions in a space that was removed (or whose access ended) end: the item does not come back into the
    /// mirror. The file stays local; the engine reported it with the space (<see cref="LocalProblemCodes.SpaceRemovedLocalFiles"/>).
    /// </summary>
    private void OnSpacesApplied(IReadOnlyList<SpaceView> spaces) => Enqueue(() =>
    {
        var present = spaces.Select(v => v.Space.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var a in _adoptions.Values.Where(a => !present.Contains(a.SpaceId) && _view.GetItem(a.ItemId) is null).ToList())
            EndAdoption(a);
        return Task.CompletedTask;
    });

    /// <summary>
    /// Ends a pending adoption whose file or space is gone: forgets it (memory and state), its retry schedule and a
    /// reported <see cref="LocalProblemCodes.AdoptFailed"/> (resolved), then releases its claim or its held item.
    /// </summary>
    private void EndAdoption(PendingAdoption adoption)
    {
        DropAdoption(adoption.Path);
        if (_adoptDue.Remove(adoption.ItemId, out var due) && due.Reported is { } reported)
            Resolve(new LocalProblem(reported, LocalProblemCodes.AdoptFailed));
        if (adoption.DeletedOnServer) _engine.ReleaseDeleted(adoption.ItemId);
        else ReleaseClaim(adoption.Path);
    }

    /// <summary>Releases the claim of <paramref name="path"/>, unless a pending adoption holds it.</summary>
    private void ReleaseClaim(string path)
    {
        if (!_adoptions.ContainsKey(path)) _engine.ReleaseClaim(path);
    }

    private void Resolve(LocalProblem problem)
    {
        try
        {
            ProblemResolved?.Invoke(problem);
        }
        catch (Exception e)
        {
            RaiseError(e);
        }
    }

    private void SetAdoption(PendingAdoption a)
    {
        _adoptions[a.Path] = a;
        _state.SetPendingAdoption(a);
    }

    private void DropAdoption(string path)
    {
        if (_adoptions.Remove(path)) _state.RemovePendingAdoption(path);
    }

    private void Remember(QueuedUpload upload)
    {
        _uploads.Add(upload);
        Volatile.Write(ref _lastSeq, Math.Max(_lastSeq, upload.Seq));
    }

    private void Forget(QueuedUpload upload)
    {
        _uploads.Remove(upload);
        _state.RemoveUpload(upload.Seq);
    }

    private void OnUploadCompleted(UploadResult result) => Enqueue(() => CompleteAsync(result));

    /// <summary>
    /// The queue gave <paramref name="request"/> up. Only the newest sequence number handed out so far is taken here
    /// (on the queue's thread; a plain read that cannot fail): requests remembered later were queued after the queue
    /// gave up and are kept. Everything else is done on the round chain.
    /// </summary>
    private void OnUploadFailed(UploadRequest request, SyncApiException error)
    {
        var bound = Volatile.Read(ref _lastSeq);
        Enqueue(() =>
        {
            Failed(request, bound, error);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// The failed request is the newest remembered one of its key (up to <paramref name="bound"/>) that matches it (same
    /// file path, same item; the queue may have pointed a new file's request at its uploaded item). It and the older
    /// ones of the key are forgotten and the claims of their files released; the file itself is never touched.
    /// Reported once, unless a newer request of the key still runs (it reports its own failure). A request this
    /// processor no longer waits for (its file went away or moved where it may not sync) is not reported again.
    /// </summary>
    private void Failed(UploadRequest request, long bound, SyncApiException error)
    {
        var key = request.Key;
        var match = _uploads.LastOrDefault(u => u.Request.Key == key && u.Seq <= bound
            && u.Request.LocalPath == request.LocalPath && (u.Request.ItemId is null || u.Request.ItemId == request.ItemId));
        if (match is null) return;
        _suspect.Remove(key);
        _polls.Remove(key);
        if (_orphaned.Remove(key)) _orphanSuspect.Remove(key);
        var failed = _uploads.Where(u => u.Request.Key == key && u.Seq <= match.Seq).ToList();
        foreach (var u in failed) Forget(u);
        foreach (var path in failed.Where(u => u.Request.ItemId is null).Select(u => u.CurrentPath).Distinct(StringComparer.Ordinal))
            if (_uploads.All(o => o.CurrentPath != path)) ReleaseClaim(path);
        if (_uploads.Any(u => u.Request.Key == key)) return;
        // An earlier request of the file was uploaded (its adoption is pending): the file is on the server; its newer
        // content follows as a new version once it is adopted.
        if (_adoptions.ContainsKey(match.CurrentPath)) return;
        Report(match.CurrentPath, error.Status == HttpStatusCode.Forbidden
            ? LocalProblemCodes.UploadForbidden : LocalProblemCodes.UploadFailed);
    }

    /// <summary>A remote rename/move was overridden by a pending local move: reported on the round chain.</summary>
    private void OnLocalMoveWins(string path) => Enqueue(() =>
    {
        Report(path, LocalProblemCodes.LocalMoveWins);
        return Task.CompletedTask;
    });

    private async Task CompleteAsync(UploadResult result)
    {
        var key = result.Request.Key;
        _suspect.Remove(key);
        _polls.Remove(key);
        var mine = _uploads.Where(u => u.Request.Key == key).ToList();
        // The completed request: same key and file path, same item (a new file's request may have been pointed at
        // the uploaded item by the queue), the uploaded size. Older ones of the key are done or were replaced.
        var uploadedSize = (result.ConflictCopy ?? result.Item).Size;
        // A newer save of the same size may be queued already: the uploaded file's time tells them apart.
        var uploadedMtime = result.LocalModifiedAt?.UtcTicks;
        var fitting = mine.Where(u => u.Request.LocalPath == result.Request.LocalPath
            && (u.Request.ItemId is null || u.Request.ItemId == result.Request.ItemId) && u.Size == uploadedSize).ToList();
        var match = fitting.LastOrDefault(u => uploadedMtime is null || u.Mtime == uploadedMtime) ?? fitting.LastOrDefault();
        if (result is { ConflictCopy: not null, ServerVersionOf: null })
        {
            // A conflict, but a newer request of the file replaced this one meanwhile: the file keeps its content and
            // its old base, and the newer request (still tracked) runs into its own conflict. Neither is the server's
            // version loaded, nor the file marked as that version. Without a newer request it is evaluated again.
            foreach (var u in mine.SkipLast(1)) Forget(u);
            if (mine.Count > 1 || (mine.Count == 1 && mine[0] != match)) return;
            if (match is not null) Forget(match);
            Add(new LocalChange(LocalChangeKind.Changed, match?.CurrentPath ?? key));
            return;
        }
        if (match is not null)
            foreach (var u in mine.Where(u => u.Seq <= match.Seq)) Forget(u);
        else if (result.Request.ItemId is null)
        {
            // Not a request this processor waits for. Its file moved where it may not sync (reported), or the item
            // already has its placeholder from the remote change: nothing to adopt.
            if (_orphaned.Remove(key, out var movedTo))
            {
                _orphanSuspect.Remove(key);
                Report(movedTo, LocalProblemCodes.UploadedBeforeMove);
                return;
            }
            if (_state.GetByItem(result.Item.Id) is not null) return;
        }
        var path = match?.CurrentPath ?? mine.LastOrDefault()?.CurrentPath ?? key;
        var local = Read(() => _fs.GetEntry(path), null);
        var known = match is not null && local is not null
            && local.ModifiedTicksUtc == match.Mtime && local.Size == match.Size
            && (uploadedMtime is null || uploadedMtime == match.Mtime);
        var (mtime, size) = known ? (match!.Mtime, match.Size) : (-1L, -1L);
        var item = _view.GetItem(result.Item.Id) ?? ToRecord(result.Item);

        if (result.ConflictCopy is not null) _engine.ReloadFromServer(path, item, mtime, size, known);
        else if (result.Request.ItemId is null || result.Request.ItemId != result.Item.Id)
        {
            // An edit of an item that was gone on the server: created again, the file is the new item's now.
            var recreated = result.Request.ItemId is not null;
            if (recreated)
                _engine.Locked(() =>
                {
                    if (_state.Get(path)?.ItemId == result.Request.ItemId) _state.Remove(path);
                    return 0;
                });
            // Queued before the file itself was renamed or moved: the item follows the file, not the other way round.
            // A parent that is not on the server yet (its creation failed) is stale too: the move waits for it.
            var parentId = _state.Get(RelPath.Parent(path))?.ItemId;
            var name = WindowsNames.ToServer(RelPath.Name(path));
            var stale = match is not null && local is not null
                && (parentId is null || (recreated ? match.Request.LocalPath != _fullPath(path)
                    : match.Request.ParentId != parentId || match.Request.Name != name));
            // Stale: Adopt stores the pending move in the same lock, so no remote change moves the file back first.
            // Adopted as uploaded (the server may have a newer state by now: the engine applies it afterwards).
            var uploaded = item with
            {
                ParentId = result.Item.ParentId, Name = result.Item.Name, Version = result.Item.Version,
                Etag = result.Item.Etag, ContentEtag = result.Item.ContentEtag, Size = result.Item.Size,
            };
            var final = Adopt(path, uploaded, mtime, size, known, keepLocalName: stale, round: null);
            if (stale && final is not null) Add(new LocalChange(LocalChangeKind.Changed, final)); // a round soon moves it
        }
        else _engine.CompleteReplace(path, item, mtime, size, known);

        // Changed since, and nothing newer queued: evaluated again.
        if (!known && local is not null && _uploads.All(u => u.Request.Key != key))
            Add(new LocalChange(LocalChangeKind.Changed, path));
    }

    /// <summary>
    /// Moves an adopted item to the stored target of its pending local move (where its file was renamed or moved
    /// while uploading; never the path the engine may have changed since). A new parent folder is created first. Kept
    /// for the next round while that fails for now.
    /// </summary>
    private async Task PendingMoveAsync(string id, Round round)
    {
        var (target, entry, local) = _engine.Locked(() =>
        {
            var t = _state.PendingMove(id);
            return (t, _state.GetByItem(id), t is null ? null : _fs.GetEntry(t));
        });
        if (target is null) return;
        if (entry is null || _view.GetItem(id) is not { } item)
        {
            DropPendingMove(id); // gone: the delete (or remote change) takes over
            return;
        }
        if (local is null)
        {
            // Missing for now (a held rename, or a delete within its grace that may be undone): kept. A real delete
            // removes the entry after DeleteGrace, and the branch above drops the move then.
            return;
        }
        var decision = Policy.CanWrite(target);
        if (!decision.Allowed)
        {
            DropPendingMove(id);
            Report(target, decision.Reason!);
            return;
        }
        var (parentId, retry) = await EnsureFolderAsync(RelPath.Parent(target), round).ConfigureAwait(false);
        if (parentId is null)
        {
            if (retry) return; // EnsureFolderAsync scheduled the retry
            DropPendingMove(id);
            Report(target, LocalProblemCodes.MoveFailed);
            return;
        }
        var localName = RelPath.Name(target);
        var given = WindowsNames.ToServer(localName);
        // Moved only: the local name (an id tag, a character Windows does not allow) is not sent as a new name. A name the
        // user gave is stored as the entry's server name.
        var movedOnly = entry.ServerName != given && PlaceholderEngine.IsLocalNameOf(localName, entry.ServerName, id);
        for (var attempt = 1; ; attempt++)
        {
            // The server may have renamed the item since.
            var name = movedOnly || PlaceholderEngine.IsLocalNameOf(localName, item.Name, id) ? item.Name : given;
            if (item.ParentId == parentId && item.Name == name)
            {
                DropPendingMove(id, item.Name);
                return;
            }
            try
            {
                var moved = await _actions.MoveAsync(id, item.ParentId != parentId ? parentId : null,
                    item.Name != name ? name : null).ConfigureAwait(false);
                DropPendingMove(id, moved.Name);
                return;
            }
            catch (Exception e) when (IsChangedOnServer(e))
            {
                // The runtime applied the server's state: what is left to change is worked out again from it.
                if (attempt < MoveAttempts && _view.GetItem(id) is { } now)
                {
                    item = now;
                    continue;
                }
                round.Wake(round.Now + RetryDelay);
                return;
            }
            catch (Exception e) when (IsPermanent(e))
            {
                DropPendingMove(id);
                _engine.RestorePlace(id);
                Report(target, e is SyncApiException { Status: HttpStatusCode.Conflict } ? LocalProblemCodes.NameConflict : LocalProblemCodes.MoveFailed);
                return;
            }
            catch (Exception)
            {
                round.Wake(round.Now + RetryDelay); // offline: the next round tries again
                return;
            }
        }
    }

    /// <summary>The pending move of <paramref name="id"/> is done or given up; <paramref name="serverName"/>: its name now.</summary>
    private void DropPendingMove(string id, string? serverName = null) => _engine.Locked(() =>
    {
        _state.RemovePendingMove(id);
        if (serverName is not null && _state.GetByItem(id) is { } e && e.ServerName != serverName)
            _state.Upsert(e with { ServerName = serverName });
        return 0;
    });

    private static ItemRecord ToRecord(SyncItem i) =>
        new(i.Id, i.SpaceId ?? SyncIds.PersonalSpace, i.ParentId, i.Name, i.IsFolder, i.Size, i.Version, i.Etag,
            i.ContentEtag, i.Sha256, i.CreatedAt, i.ModifiedAt, i.Capabilities, false);

    // ----- scan -----

    /// <summary>
    /// Adds every stored entry and every local item below <paramref name="folder"/>. The engine is not held meanwhile (a
    /// large tree would block Explorer and remote changes): the paths only say where to look, each is compared later under
    /// the lock. New files of a folder that was moved during the walk could be missed: then it is walked again.
    /// </summary>
    private void Collect(string folder, HashSet<string> into, List<string> unlistable)
    {
        long moves;
        do
        {
            moves = _engine.Locked(() => _state.Moves);
            unlistable.Clear();
            CollectStored(folder, into);
            if (_state.Get(folder) is not { ItemId: not null, Populated: false }) CollectDisk(folder, into, unlistable);
        }
        while (_engine.Locked(() => _state.Moves) != moves);
    }

    private void CollectStored(string folder, HashSet<string> into)
    {
        foreach (var e in _state.Children(folder))
        {
            into.Add(e.Path);
            if (e.IsFolder) CollectStored(e.Path, into);
        }
    }

    /// <param name="unlistable">Receives the folders that cannot be listed (skipped).</param>
    private void CollectDisk(string folder, HashSet<string> into, List<string> unlistable)
    {
        IReadOnlyList<FileEntry> children;
        try
        {
            children = _fs.GetChildren(folder);
        }
        catch (Exception e) when (IsUnreadable(e))
        {
            unlistable.Add(folder);
            return;
        }
        foreach (var d in children)
        {
            if (IgnoreRules.IsIgnored(RelPath.Name(d.Path))) continue;
            into.Add(d.Path);
            // A folder that was never populated holds nothing local; enumerating it would ask for its placeholders.
            if (d.IsFolder && _state.Get(d.Path) is not { ItemId: not null, Populated: false }) CollectDisk(d.Path, into, unlistable);
        }
    }

    // ----- helpers -----

    /// <summary>Never uploaded: an ignored name anywhere in the path, or a temporary name (8-hex rules: files only).</summary>
    private static bool IsExcluded(string path, bool isFolder)
    {
        if (IgnoreRules.IsTemporary(RelPath.Name(path), isFolder)) return true;
        foreach (var part in path.Split('/'))
            if (IgnoreRules.IsIgnored(part)) return true;
        return false;
    }

    private static bool IsHeld(string path, Round round) =>
        round.Held.Any(held => RelPath.IsSameOrDescendant(path, held));

    private static int Depth(string path) => path.Count(c => c == '/');

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>The server refused for good (a 4xx other than auth, timeout, lock and rate limit).</summary>
    private static bool IsPermanent(Exception e) =>
        e is SyncApiException { Status: var s } && (int)s >= 400 && (int)s < 500
        && s is not (HttpStatusCode.Unauthorized or HttpStatusCode.RequestTimeout or HttpStatusCode.Locked
            or HttpStatusCode.TooManyRequests);

    /// <summary><c>412</c>: the item changed on the server since the state the request was based on.</summary>
    private static bool IsChangedOnServer(Exception e) => e is SyncApiException { Status: HttpStatusCode.PreconditionFailed };

    private DateTimeOffset? Witnessed(string path)
    {
        lock (_gate) return _witnessed.TryGetValue(path, out var at) ? at : null;
    }

    /// <summary>The path's absence is explained or handled: forget its delete bookkeeping.</summary>
    private void Resolved(string path)
    {
        _missingSince.Remove(path);
        lock (_gate) _witnessed.Remove(path);
    }

    private async Task Guarded(string path, Round round, Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _recheck.Add(path);
            round.Wake(round.Now + RetryDelay);
            RaiseError(e);
        }
    }

    private void Report(string path, string code)
    {
        // What a removed space left behind was reported as such already.
        if (code == LocalProblemCodes.AccountLevel && _engine.IsInRemovedSpaceFolder(path)) return;
        try
        {
            Problem?.Invoke(new LocalProblem(path, code));
        }
        catch (Exception e)
        {
            RaiseError(e);
        }
    }

    private void RaiseError(Exception e)
    {
        try
        {
            Error?.Invoke(e);
        }
        catch
        {
            // nothing left to report to
        }
    }
}
