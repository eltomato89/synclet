using System.Collections.Concurrent;
using System.Globalization;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.Naming;
using Synclet.Sync.Core.State;
using Synclet.Sync.Placeholders;

namespace Synclet.Sync.Windows;

/// <summary>
/// One signed-in account on Windows: its sync root (registered with the shell, connected through
/// <see cref="CloudFilesProvider"/>), the account runtime, the placeholder engine (remote → local), the local change
/// processor (local → remote) fed by <see cref="LocalWatcher"/>, the pin bridge and the background downloads.
/// </summary>
/// <remarks>
/// <para>Wiring: the runtime reports remote changes to <see cref="PlaceholderEngine"/>, which changes placeholders
/// through <see cref="CloudFilesPlaceholders"/>. Windows asks for folder contents (FETCH_PLACEHOLDERS) and file data
/// (FETCH_DATA) through <see cref="CloudFilesProvider"/>, answered from <see cref="PlaceholderEngine.PopulateAsync"/>
/// and <see cref="SyncAccountRuntime.DownloadAsync"/>; once Windows created a listing's placeholders they are confirmed
/// (<see cref="PlaceholderEngine.ConfirmCreated"/>), a failed listing is rolled back. Downloads of pinned files are
/// queued and never run inside a callback; files announced while a listing is answered wait until Windows created
/// them. NOTIFY_DELETE/NOTIFY_RENAME refuse what <see cref="LocalPolicy"/> forbids before it happens.</para>
/// <para>State: <c>&lt;DataDirectory&gt;\&lt;Key16&gt;\sync.db</c> (runtime) and <c>placeholders.db</c> (engine).
/// A restart reconnects the registered root; folders populated before stay populated (Windows keeps them).</para>
/// <para>Contract for the app: never call <see cref="StopAsync"/>, <see cref="DisposeAsync"/> or
/// <see cref="SignOutAsync"/> synchronously from a runtime event handler (<see cref="SyncAccountRuntime.StatusChanged"/>
/// and the others): stopping waits for the runtime's dispatcher, which waits for the handler. Pins from the app go
/// through <see cref="Pins"/> (not <c>Runtime.PinAsync</c>), so Explorer shows them.</para>
/// </remarks>
public sealed class WindowsAccountHost : IAsyncDisposable
{
    /// <summary>Fallback device name for conflict copies.</summary>
    public const string FallbackDevice = "Windows";

    /// <summary>The engine's state (<see cref="LocalState"/>) in the account's state directory.</summary>
    public const string StateFile = "placeholders.db";

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(10);

    private readonly ITokenVault _vault;
    private readonly AppPaths _paths;
    private readonly ISyncLog _log;
    private readonly SyncStateDb _db;
    private readonly ISyncApi _api;
    private readonly RuntimeAdapter _adapter;
    private readonly HydrationQueue _hydrator;
    private readonly DownloadRetries _downloadRetries;
    private readonly LocalWatcher _watcher;
    private readonly SemaphoreSlim _stopGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _folderGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _background = new();
    private readonly object _backgroundLock = new();
    private readonly HostRelay _relay = new();
    /// <summary>Shown <see cref="HostProblemCodes.ApplyFailed"/> problems by item id, until the change is applied.</summary>
    private readonly ConcurrentDictionary<string, LocalProblem> _applyFailed = new(StringComparer.Ordinal);
    /// <summary>Shown <see cref="HostProblemCodes.DownloadFailed"/> problems by item id, until the file is here.</summary>
    private readonly ConcurrentDictionary<string, LocalProblem> _downloadFailed = new(StringComparer.Ordinal);
    private bool _closing; // under _backgroundLock: no new background work
    private readonly AsyncLocal<List<string>?> _capture = new();
    private readonly ConcurrentDictionary<string, List<string>> _deferred = new(StringComparer.Ordinal);
    private bool _stopped;

    private WindowsAccountHost(Account account, ITokenVault vault, AppPaths paths, ISyncLog log, string rootPath,
        string syncRootId, SyncStateDb db, LocalState state, RuntimeFactory factory, string token,
        IReadOnlyList<TimeSpan>? applyRetryDelays)
    {
        Account = account;
        _vault = vault;
        _paths = paths;
        _log = log;
        RootPath = rootPath;
        SyncRootId = syncRootId;
        _db = db;
        State = state;
        FileSystem = new WindowsFileSystem(rootPath);
        Placeholders = new CloudFilesPlaceholders(FileSystem, log);

        (Runtime, _api) = factory(db, _relay, token);
        _adapter = new RuntimeAdapter(Runtime);
        Engine = new PlaceholderEngine(FileSystem, Placeholders, state, _adapter, retryDelays: applyRetryDelays);
        _relay.Target = Engine;
        Processor = new LocalChangeProcessor(FileSystem, Engine, state, _adapter, _adapter, FileSystem.ToFullPath,
            key => db.GetUploadByKey(key) is not null);
        _hydrator = new HydrationQueue(FileSystem, Placeholders, log);
        Pins = new PinStateBridge(_adapter, state, Placeholders, _hydrator, log);
        Provider = new CloudFilesProvider(rootPath, new ContentSource(this), log, new Guard(FileSystem, Processor.Policy));
        _watcher = new LocalWatcher(FileSystem, Processor.Add, Pins.OnAttributesChanged, OnEventsLost, log);

        Engine.ContentNeeded += OnEngineContentNeeded;
        Engine.ApplyDeferred += (itemId, error, delay) =>
            _log.Warn($"Applying a remote change of {itemId} failed; tried again in {delay.TotalSeconds:0} s.", error);
        Engine.ApplyFailed += OnApplyFailed;
        Engine.ApplyRecovered += itemId =>
        {
            if (_applyFailed.TryRemove(itemId, out var problem)) RaiseResolved(problem);
        };
        Engine.Problem += RaiseProblem;
        _downloadRetries = new DownloadRetries(id =>
        {
            if (!Runtime.IsPinned(id) || State.GetByItem(id) is not { } entry)
            {
                if (_downloadFailed.TryRemove(id, out var problem)) RaiseResolved(problem);
                return false;
            }
            _hydrator.Enqueue(entry.Path);
            return true;
        });
        _hydrator.Failed += (path, e) =>
        {
            _log.Warn($"Download of {path} failed; tried again later.", e);
            if (State.Get(path)?.ItemId is not { } id || !_downloadRetries.Failed(id)) return;
            var problem = new LocalProblem(path, HostProblemCodes.DownloadFailed);
            _downloadFailed[id] = problem;
            RaiseProblem(problem);
        };
        _hydrator.Succeeded += path =>
        {
            if (State.Get(path)?.ItemId is { } id && _downloadRetries.Succeeded(id) && _downloadFailed.TryRemove(id, out var problem))
                RaiseResolved(problem);
        };
        Engine.LocalMoveWins += path => RaiseProblem(new LocalProblem(path, LocalProblemCodes.LocalMoveWins));
        Processor.Problem += RaiseProblem;
        Processor.ProblemResolved += RaiseResolved;
        Processor.Error += e => _log.Error("Evaluating local changes failed.", e);
        Processor.PinChanged += Pins.OnAttributesChanged;
        Provider.ActionDenied += (full, reason) => RaiseProblem(new LocalProblem(FileSystem.ToRelPath(full) ?? full, reason));
        Runtime.ContentNeeded += OnRuntimeContentNeeded;
        Runtime.Connected += _downloadRetries.RetryNow;
    }

    /// <summary>
    /// The engine retried a failed apply (file open in a program, access denied, …; see
    /// <see cref="PlaceholderEngine.DefaultRetryDelays"/>) and gave up: the user is told.
    /// </summary>
    private void RaiseResolved(LocalProblem problem)
    {
        try
        {
            ProblemResolved?.Invoke(problem);
        }
        catch (Exception ex)
        {
            _log.Warn("Problem handler failed.", ex);
        }
    }

    private void OnApplyFailed(string itemId, Exception error)
    {
        _log.Warn($"Applying a remote change of {itemId} keeps failing; reported and still tried again.", error);
        var problem = new LocalProblem(State.GetByItem(itemId)?.Path ?? itemId, HostProblemCodes.ApplyFailed);
        _applyFailed[itemId] = problem;
        RaiseProblem(problem);
    }

    private void OnEventsLost()
    {
        Background(() => Processor.ScanAsync(afterStart: false));
        Pins.RescanAll(); // pin attribute changes were lost too
    }

    /// <summary>Builds the runtime and its API on the given state database and host (tests: a fake server).</summary>
    internal delegate (SyncAccountRuntime Runtime, ISyncApi Api) RuntimeFactory(SyncStateDb db, ISyncHost host, string token);

    public Account Account { get; }

    public SyncAccountRuntime Runtime { get; }

    /// <summary>The sync folder (<see cref="AppPaths.SyncRootPath"/>).</summary>
    public string RootPath { get; }

    /// <summary>The sync root id (<see cref="SyncRootRegistrar.SyncRootId"/>).</summary>
    public string SyncRootId { get; }

    /// <summary>Pins from the app and from Explorer.</summary>
    public PinStateBridge Pins { get; }

    /// <summary>
    /// A local change stays local or was undone or refused (read-only space, account level, space folder, …), or the
    /// info <see cref="LocalProblemCodes.LocalMoveWins"/>. Raised on a background thread.
    /// </summary>
    public event Action<LocalProblem>? Problem;

    /// <summary>A <see cref="Problem"/> raised earlier no longer applies (e.g. a pending adoption succeeded).</summary>
    public event Action<LocalProblem>? ProblemResolved;

    internal PlaceholderEngine Engine { get; }
    internal LocalChangeProcessor Processor { get; }
    internal CloudFilesProvider Provider { get; }
    internal CloudFilesPlaceholders Placeholders { get; }
    internal WindowsFileSystem FileSystem { get; }
    internal LocalState State { get; }
    internal HydrationQueue Hydrator => _hydrator;

    // ------------------------------------------------------------ lifecycle

    /// <summary>
    /// Registers the account's sync root (unless it is registered for this folder already), connects the provider,
    /// starts the runtime (its first round loads the account and spaces; offline only sets its state), the watcher
    /// and a scan of local changes made while the app was not running.
    /// </summary>
    public static Task<WindowsAccountHost> StartAsync(Account account, ITokenVault vault, AppPaths paths, ISyncLog? log = null,
        CancellationToken ct = default) =>
        StartAsync(account, vault, paths, (db, host, token) =>
        {
            // Composed like SyncAccountRuntime.Create (shared client, tus state in db), but by hand: sign-out needs the
            // API for UnregisterCurrentDeviceAsync, which the runtime does not expose.
            var http = SyncHttp.Shared;
            var api = SyncApiClient.Create(http, account.Origin, token, db);
            var events = new EventStream(http, account.Origin, token);
            var runtime = new SyncAccountRuntime(account, api, events, db, host, TimeProvider.System,
                CultureInfo.CurrentUICulture, account.DeviceName, FallbackDevice);
            return (runtime, api);
        }, log ?? NullSyncLog.Instance, ct);

    internal static async Task<WindowsAccountHost> StartAsync(Account account, ITokenVault vault, AppPaths paths,
        RuntimeFactory factory, ISyncLog log, CancellationToken ct = default, IReadOnlyList<TimeSpan>? applyRetryDelays = null)
    {
        var token = await vault.GetAsync(account.Key).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No device token stored for {account.Slug}@{account.Origin.Host}.");
        var root = paths.SyncRootPath(account);
        var id = SyncRootRegistrar.SyncRootId(AccountStore.Key16(account.Key));
        var dir = paths.AccountDirectory(account);
        SyncStateDb? db = null;
        LocalState? state = null;
        WindowsAccountHost? host = null;
        try
        {
            db = SyncStateDb.Open(Path.Combine(dir, "sync.db"));
            state = LocalState.Open(Path.Combine(dir, StateFile));
            if (!SyncRootRegistrar.IsRegistered(id, root))
            {
                // Stored first: a stop in between must not leave a registered root whose missing items look deleted.
                state.RebuildPending = true;
                await SyncRootRegistrar.RegisterAsync(new SyncRootSettings(id, root, AppPaths.SyncRootName(account), paths.IconPath,
                    paths.Version)).ConfigureAwait(false);
                log.Info($"Sync root registered: {root}");
            }
            host = new WindowsAccountHost(account, vault, paths, log, root, id, db, state, factory, token, applyRetryDelays);
            host.Provider.Connect();
            host._watcher.Start();
            host.Engine.RefreshSpaces(); // the spaces known from the last run; after a new registration also the items
            await host.Runtime.StartAsync(ct).ConfigureAwait(false);
            host.Background(() => host.Processor.ScanAsync());
            log.Info($"Account started: {account.Slug}@{account.Origin.Host}");
            return host;
        }
        catch
        {
            if (host is not null) await host.StopAsync().ConfigureAwait(false);
            else
            {
                state?.Dispose();
                db?.Dispose();
            }
            throw;
        }
    }

    /// <summary>
    /// Stops watching, downloading and syncing and disconnects the sync root (it stays registered, the files stay).
    /// Queued uploads stay queued. Safe to call more than once.
    /// </summary>
    public async Task StopAsync()
    {
        await _stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stopped) return;
            _stopped = true;
            var quiet = await ShutdownAsync(beforeDisconnect: null).ConfigureAwait(false);
            DisposeState(quiet);
        }
        finally
        {
            _stopGate.Release();
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>
    /// Stops everything in an order where nothing touches what is already gone:
    /// runtime events off → watcher → pins → no new downloads → (provider) → runtime → downloads drained → local changes
    /// → background work → runtime disposed. <paramref name="beforeDisconnect"/> (sign-out) runs once the runtime and
    /// the local change processor stopped, while the provider is still connected (the folders that were never opened
    /// can still be read by this process) and the state is still open; the provider is disconnected after it.
    /// Returns false when some work did not finish in time: then the state must not be disposed.
    /// </summary>
    private async Task<bool> ShutdownAsync(Func<bool, Task>? beforeDisconnect)
    {
        Runtime.ContentNeeded -= OnRuntimeContentNeeded;
        Runtime.Connected -= _downloadRetries.RetryNow;
        _downloadRetries.Dispose();
        lock (_backgroundLock) _closing = true;
        Engine.Dispose(); // pending retries of failed applies (remembered for the next start)
        _watcher.Dispose();
        await Pins.DisposeAsync().ConfigureAwait(false);
        _hydrator.Complete();
        if (beforeDisconnect is null) Provider.Disconnect(); // fails running listings and downloads
        await Runtime.StopAsync().ConfigureAwait(false); // its last host callbacks are done after this
        _relay.Target = null;
        var quiet = true;
        if (beforeDisconnect is not null)
        {
            quiet &= await StopLocalWorkAsync().ConfigureAwait(false);
            try
            {
                await beforeDisconnect(quiet).ConfigureAwait(false);
            }
            finally
            {
                Provider.Disconnect();
            }
        }
        await _hydrator.DisposeAsync().ConfigureAwait(false);
        quiet &= await StopLocalWorkAsync().ConfigureAwait(false);
        await Runtime.DisposeAsync().ConfigureAwait(false);
        return quiet;
    }

    private async Task<bool> StopLocalWorkAsync()
    {
        Processor.Dispose();
        var idle = await WaitAsync(Processor.WhenIdleAsync(), "local changes").ConfigureAwait(false);
        return await WaitAsync(Task.WhenAll(_background.Keys), "background work").ConfigureAwait(false) && idle;
    }

    private void DisposeState(bool quiet)
    {
        if (!quiet)
        {
            // Work still running may write to the state: leaving it open is safer than a disposed connection.
            _log.Warn("Stopping: the state databases stay open because work is still running.");
            return;
        }
        State.Dispose();
        _db.Dispose();
        _log.Info($"Account stopped: {Account.Slug}@{Account.Origin.Host}");
    }

    /// <summary>
    /// Signs the account out of this device. First everything stops (watcher, runtime, local changes), then the
    /// unsynced files are listed (<see cref="UnsyncedLocalPaths"/>) and copied to <paramref name="rescueFolder"/> (same
    /// relative structure, each copy checked by its size, never overwriting a file there). The sync folder is deleted
    /// only when the stop was quiet, the listing worked, nothing unsynced is left behind (none, or all copied and
    /// checked) and a second listing right before the folder goes finds nothing new or changed; otherwise its files are
    /// kept as regular files (empty placeholders removed) and <see cref="SignOutOutcome.Reason"/> says why. In both cases the device is
    /// unregistered at the server (best effort: it may be revoked or offline), the sync root unregistered, and the
    /// token and the account's state deleted.
    /// </summary>
    public async Task<SignOutOutcome> SignOutAsync(string? rescueFolder)
    {
        await _stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // The order matters for data: list → rescue → unregister the device (network) → list again → stamp the whole
            // tree → disconnect → … → stamp the tree once more → delete only if nothing changed.
            if (_stopped) throw new InvalidOperationException("The account was stopped; start it again to sign out.");
            _stopped = true;
            IReadOnlyList<string> unsynced = [];
            string? reason = null;
            Dictionary<string, (long, long)>? tree = null;
            var quiet = await ShutdownAsync(async quietSoFar =>
            {
                Dictionary<string, (long, long)> listed = [];
                try
                {
                    if (!quietSoFar) reason = SignOutReasons.Busy;
                    else
                    {
                        unsynced = ListUnsynced();
                        listed = Stamps(unsynced);
                    }
                }
                catch (Exception ex)
                {
                    _log.Error("Listing the unsynced files failed; the sync folder is kept.", ex);
                    reason = SignOutReasons.ListingFailed;
                }
                if (reason is null && unsynced.Count > 0)
                {
                    if (rescueFolder is null) reason = SignOutReasons.NoRescueFolder;
                    else if (!Rescue(unsynced, rescueFolder)) reason = SignOutReasons.CopyFailed;
                }
                AfterRescue?.Invoke();
                // The network call before the second listing, so it does not widen the window after it.
                await UnregisterDeviceAsync().ConfigureAwait(false);
                if (reason is null && ChangedSince(listed, out var now))
                {
                    reason = SignOutReasons.ChangedDuringSignOut;
                    unsynced = [.. unsynced.Union(now, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                }
                // The whole tree as it is now: checked again right before it is deleted.
                if (reason is null) tree = TryStampTree();
                if (reason is null && tree is null) reason = SignOutReasons.ListingFailed;
                // Still connected: this process can read and change every placeholder.
                if (reason is not null) KeepAsRegularFiles();
            }).ConfigureAwait(false);
            if (!quiet && reason is null)
            {
                reason = SignOutReasons.Busy;
                KeepAsRegularFiles(); // best effort, disconnected now
            }
            await UnregisterDeviceAsync().ConfigureAwait(false); // no-op when done above

            DisposeState(quiet);
            var deleteRoot = reason is null && quiet;
            if (deleteRoot)
            {
                BeforeDelete?.Invoke();
                // Last check, right before the recursive delete: anything saved since the second listing keeps it.
                var current = TryStampTree();
                if (current is null || !SameTree(tree!, current))
                {
                    _log.Warn("The sync folder changed during sign-out; it is kept.");
                    reason = SignOutReasons.ChangedDuringSignOut;
                    deleteRoot = false;
                    unsynced = Changed(tree!, current);
                    KeepAsRegularFiles(); // best effort, disconnected now
                }
            }
            SyncRootRegistrar.Unregister(SyncRootId, RootPath, deleteFolder: deleteRoot, _log);
            await _vault.DeleteAsync(Account.Key).ConfigureAwait(false);
            new AccountStore(_paths.DataDirectory).Remove(Account.Key);
            _log.Info(deleteRoot
                ? $"Signed out: {Account.Slug}@{Account.Origin.Host}"
                : $"Signed out: {Account.Slug}@{Account.Origin.Host}; sync folder kept ({reason}), {unsynced.Count} unsynced file(s).");
            // Kept without knowing which files are unsynced (busy, listing failed): the folder itself is named.
            IReadOnlyList<string> kept = deleteRoot ? [] : unsynced.Count > 0 ? unsynced : [RootPath];
            return new SignOutOutcome(deleteRoot, kept, reason);
        }
        finally
        {
            _stopGate.Release();
        }
    }

    /// <summary>Runs after the rescue copies, before the second listing (tests: a write at that moment).</summary>
    internal Action? AfterRescue { get; set; }

    /// <summary>Runs right before the last check of the tree and the delete (tests: a write at that moment).</summary>
    internal Action? BeforeDelete { get; set; }

    private bool _deviceUnregistered;

    private async Task UnregisterDeviceAsync()
    {
        if (_deviceUnregistered) return;
        _deviceUnregistered = true;
        try
        {
            await _api.UnregisterCurrentDeviceAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("Unregistering the device at the server failed; signing out locally.", ex);
        }
    }

    /// <summary>Every file (size, mtime) and folder (0, 0) below the sync root; null when a folder cannot be read.</summary>
    private Dictionary<string, (long, long)>? TryStampTree()
    {
        var result = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        try
        {
            var folders = new Stack<string>([""]);
            while (folders.TryPop(out var folder))
                foreach (var e in FileSystem.GetChildren(folder))
                {
                    result[e.Path] = e.IsFolder ? (0, 0) : (e.Size, e.ModifiedTicksUtc);
                    if (e.IsFolder) folders.Push(e.Path);
                }
            return result;
        }
        catch (Exception ex)
        {
            _log.Warn("Reading the sync folder failed.", ex);
            return null;
        }
    }

    private static bool SameTree(Dictionary<string, (long, long)> before, Dictionary<string, (long, long)> now) =>
        before.Count == now.Count && now.All(kv => before.TryGetValue(kv.Key, out var b) && b == kv.Value);

    private static IReadOnlyList<string> Changed(Dictionary<string, (long, long)> before, Dictionary<string, (long, long)>? now) =>
        now is null ? [] : [.. now.Where(kv => !before.TryGetValue(kv.Key, out var b) || b != kv.Value).Select(kv => kv.Key).Order(StringComparer.Ordinal)];

    /// <summary>Size and mtime of each listed file.</summary>
    private Dictionary<string, (long, long)> Stamps(IReadOnlyList<string> paths)
    {
        var result = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        foreach (var path in paths)
            result[path] = FileSystem.GetEntry(path) is { } e ? (e.Size, e.ModifiedTicksUtc) : (-1, -1);
        return result;
    }

    /// <summary>
    /// Lists again as late as possible before the folder is deleted (the watcher and the runtime are stopped, the
    /// provider is disconnected right after): anything new, or changed since the first listing (e.g. saved while the
    /// copies ran), keeps the folder. A failing listing counts as a change.
    /// </summary>
    private bool ChangedSince(Dictionary<string, (long, long)> listed, out IReadOnlyList<string> now)
    {
        now = [];
        try
        {
            now = ListUnsynced();
            var changed = Stamps(now).Where(kv => !listed.TryGetValue(kv.Key, out var before) || before != kv.Value)
                .Select(kv => kv.Key).ToList();
            if (changed.Count == 0) return false;
            _log.Warn($"Changed during sign-out, the sync folder is kept: {string.Join(", ", changed)}");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error("Listing the unsynced files again failed; the sync folder is kept.", ex);
            return true;
        }
    }

    /// <summary>The unsynced files at sign-out (tests replace it).</summary>
    internal Func<IReadOnlyList<string>>? ListUnsyncedOverride { get; set; }

    private IReadOnlyList<string> ListUnsynced() => ListUnsyncedOverride?.Invoke() ?? UnsyncedLocalPaths();

    /// <summary>Copies the files and checks each copy's size; false when any of them failed.</summary>
    private bool Rescue(IReadOnlyList<string> paths, string rescueFolder)
    {
        var ok = true;
        foreach (var rel in paths)
        {
            var source = FileSystem.ToFullPath(rel);
            var target = Path.Combine(rescueFolder, rel.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                target = FreeName(target); // an earlier rescue may be there: never overwritten
                File.Copy(source, target, overwrite: false);
                var copied = new FileInfo(target).Length;
                var original = new FileInfo(source).Length;
                if (copied != original) throw new IOException($"The copy has {copied} bytes, the original {original}.");
            }
            catch (Exception ex)
            {
                _log.Warn($"Saving {rel} to {rescueFolder} failed.", ex);
                ok = false;
            }
        }
        _log.Info(ok ? $"{paths.Count} unsynced file(s) saved to {rescueFolder}." : $"Saving unsynced files to {rescueFolder} failed.");
        return ok;
    }

    /// <summary><paramref name="path"/>, or with " (2)", " (3)", … before the extension when that is taken.</summary>
    private static string FreeName(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    /// <summary>
    /// The sync folder stays after sign-out: placeholders become regular files and folders (content stays); files
    /// without local content are removed (their data is on the server). Best effort, deepest items first.
    /// </summary>
    private void KeepAsRegularFiles()
    {
        void Visit(string folder)
        {
            IReadOnlyList<FileEntry> children;
            try
            {
                children = FileSystem.GetChildren(folder);
            }
            catch (Exception ex)
            {
                _log.Warn($"Listing {folder} failed while keeping the sync folder.", ex);
                return;
            }
            foreach (var child in children)
            {
                try
                {
                    if (child.IsFolder) Visit(child.Path);
                    if (!Placeholders.IsPlaceholder(child.Path)) continue;
                    if (!child.IsFolder && Placeholders.IsDehydrated(child.Path)) Placeholders.Delete(child.Path);
                    else Placeholders.Revert(child.Path);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Keeping {child.Path} as a regular item failed.", ex);
                }
            }
        }
        Visit("");
    }

    // ------------------------------------------------------------ unsynced files

    /// <summary>
    /// Local files whose content is not on the server yet (<see cref="UnsyncedFiles"/>). Throws when a folder cannot be
    /// read (the caller must then assume unsynced files exist).
    /// </summary>
    public IReadOnlyList<string> UnsyncedLocalPaths() => UnsyncedFiles.List(FileSystem, State);

    // ------------------------------------------------------------ downloads

    private void OnEngineContentNeeded(string path)
    {
        // Raised inside a listing (PopulateAsync): the placeholder does not exist yet; it waits for the listing.
        if (_capture.Value is { } captured)
        {
            lock (captured) captured.Add(path);
            return;
        }
        _hydrator.Enqueue(path);
    }

    private void OnRuntimeContentNeeded(IReadOnlyList<string> ids)
    {
        Background(async () =>
        {
            foreach (var id in ids)
            {
                try
                {
                    if (await EnsureLocalAsync(id).ConfigureAwait(false) is { } path) _hydrator.Enqueue(path);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Preparing the download of {id} failed.", ex);
                }
            }
        });
    }

    /// <summary>
    /// The local path of a pinned file; when its folder (or one above) was never opened, those folders are populated
    /// here first, so the file gets its placeholder. Null when the item cannot be placed (gone, outside every space).
    /// </summary>
    private async Task<string?> EnsureLocalAsync(string itemId)
    {
        if (State.GetByItem(itemId) is { } known) return known.Path;
        var chain = new List<ItemRecord>();
        for (var item = Runtime.GetItem(itemId); item?.ParentId is { } parentId; item = Runtime.GetItem(parentId))
        {
            if (State.GetByItem(parentId) is { } parent)
            {
                if (!parent.Populated) await PopulateLocallyAsync(parentId).ConfigureAwait(false);
                for (var i = chain.Count - 1; i >= 0; i--)
                    if (chain[i].IsFolder && State.GetByItem(chain[i].Id) is { Populated: false })
                        await PopulateLocallyAsync(chain[i].Id).ConfigureAwait(false);
                return State.GetByItem(itemId)?.Path;
            }
            var parentItem = Runtime.GetItem(parentId);
            if (parentItem is null) return null;
            chain.Add(parentItem);
        }
        return null;
    }

    /// <summary>Populates a folder from this process (Windows would only do it when someone opens it).</summary>
    private async Task PopulateLocallyAsync(string folderId)
    {
        using var _ = await LockFolderAsync(folderId, CancellationToken.None).ConfigureAwait(false);
        if (State.GetByItem(folderId) is not { IsFolder: true, Populated: false } folder) return;
        var (infos, needed) = await PopulateCapturedAsync(folderId, CancellationToken.None).ConfigureAwait(false);
        IReadOnlyList<Vanara.PInvoke.HRESULT> results;
        try
        {
            results = Placeholders.CreateMany(folder.Path, infos);
        }
        catch
        {
            Engine.AbandonCreated(folderId, infos.Select(i => i.Id));
            throw;
        }
        var created = infos.Where((_, i) => results[i].Succeeded).ToList();
        var failed = infos.Where((_, i) => results[i].Failed).ToList();
        Engine.ConfirmCreated(created.Select(c => c.Id));
        if (failed.Count > 0)
        {
            _log.Warn($"{failed.Count} placeholder(s) could not be created in {folder.Path}.");
            Engine.AbandonCreated(folderId, failed.Select(f => f.Id));
        }
        else
        {
            Placeholders.MarkPopulated(folder.Path);
        }
        foreach (var path in needed) _hydrator.Enqueue(path);
    }

    /// <summary>
    /// Serializes the populating of one folder (a listing Windows asked for and one this process does for a pin): the
    /// second one finds the folder populated and adds nothing twice.
    /// </summary>
    private async Task<IDisposable> LockFolderAsync(string folderId, CancellationToken ct)
    {
        var gate = _folderGates.GetOrAdd(folderId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release();
        }
    }

    /// <summary>PopulateAsync with the ContentNeeded paths it raises held back (the placeholders do not exist yet).</summary>
    private async Task<(IReadOnlyList<PlaceholderInfo> Infos, List<string> Needed)> PopulateCapturedAsync(string folderId,
        CancellationToken ct)
    {
        var needed = new List<string>();
        _capture.Value = needed;
        try
        {
            var infos = await Engine.PopulateAsync(folderId, ct).ConfigureAwait(false);
            return (infos, needed);
        }
        finally
        {
            _capture.Value = null;
        }
    }

    // ------------------------------------------------------------ helpers

    private void RaiseProblem(LocalProblem problem)
    {
        _log.Info($"Local change not synced ({problem.Code}): {problem.Path}");
        try
        {
            Problem?.Invoke(problem);
        }
        catch (Exception ex)
        {
            _log.Warn("Problem handler failed.", ex);
        }
    }

    /// <summary>Runs work in the background; it is waited for (briefly) on stop and never throws.</summary>
    private void Background(Func<Task> work)
    {
        lock (_backgroundLock)
        {
            if (_closing) return;
            Start(work);
        }
    }

    private void Start(Func<Task> work)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warn("Background work failed.", ex);
            }
        });
        _background.TryAdd(task, 0);
        task.ContinueWith(t => _background.TryRemove(t, out _), TaskScheduler.Default);
    }

    /// <summary>Waits up to <see cref="IdleTimeout"/>; false (logged) when the work is still running.</summary>
    private async Task<bool> WaitAsync(Task task, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(IdleTimeout)).ConfigureAwait(false) == task) return true;
        _log.Warn($"Stopping: {what} still running after {IdleTimeout.TotalSeconds:0} s.");
        return false;
    }

    /// <summary>Answers the provider from the engine and the runtime.</summary>
    private sealed class ContentSource(WindowsAccountHost host) : IContentSource
    {
        public async Task<IReadOnlyList<PlaceholderInfo>> ChildrenAsync(string folderId, CancellationToken ct)
        {
            // The sync root holds only the space folders, which the engine creates itself.
            if (folderId == CloudFilesProvider.RootId) return [];
            using var _ = await host.LockFolderAsync(folderId, ct).ConfigureAwait(false);
            var (infos, needed) = await host.PopulateCapturedAsync(folderId, ct).ConfigureAwait(false);
            if (needed.Count > 0) host._deferred.AddOrUpdate(folderId, needed, (_, old) => [.. old, .. needed]);
            return infos;
        }

        public void ListingCompleted(string folderId, IReadOnlyList<PlaceholderInfo> created,
            IReadOnlyList<PlaceholderInfo> failed, bool populated)
        {
            if (folderId == CloudFilesProvider.RootId) return;
            host.Engine.ConfirmCreated(created.Select(c => c.Id));
            if (failed.Count > 0)
            {
                host.Engine.AbandonCreated(folderId, failed.Select(f => f.Id));
                // Windows took the folder for complete: make it ask again, so the missing ones are listed again.
                if (populated && host.State.GetByItem(folderId) is { } folder)
                {
                    try
                    {
                        host.Placeholders.MarkNotPopulated(folder.Path);
                    }
                    catch (Exception ex)
                    {
                        host._log.Warn($"Re-enabling the listing of {folder.Path} failed.", ex);
                    }
                }
            }
            if (host._deferred.TryRemove(folderId, out var needed))
                foreach (var path in needed)
                    host._hydrator.Enqueue(path);
            // A pin may have been set while the listing was answered: its ContentNeeded found no placeholder then.
            foreach (var file in created.Where(c => !c.IsFolder && host.Runtime.IsPinned(c.Id)))
                if (host.State.GetByItem(file.Id) is { } entry)
                    host._hydrator.Enqueue(entry.Path);
        }

        public Task<long> ReadAsync(string id, Stream dest, long offset, long length, CancellationToken ct) =>
            host.Runtime.DownloadAsync(id, dest, offset, length, ct);
    }

    /// <summary>NOTIFY_DELETE/NOTIFY_RENAME through <see cref="LocalPolicy"/>.</summary>
    private sealed class Guard(WindowsFileSystem fs, LocalPolicy policy) : ILocalGuard
    {
        public LocalActionDecision CanDelete(string fullPath) =>
            fs.ToRelPath(fullPath) is { } rel ? policy.CanDelete(rel) : LocalActionDecision.Allow;

        public LocalActionDecision CanRename(string fullPath, string? targetFullPath)
        {
            if (fs.ToRelPath(fullPath) is not { } rel) return LocalActionDecision.Allow;
            var target = targetFullPath is null ? null : fs.ToRelPath(targetFullPath);
            return policy.CanRename(rel, target);
        }
    }

    /// <summary>Forwards the runtime's host callbacks to the engine (created after the runtime, which it needs).</summary>
    private sealed class HostRelay : ISyncHost
    {
        public ISyncHost? Target { get; set; }

        public void OnSpacesChanged(IReadOnlyList<SpaceView> spaces) => Target?.OnSpacesChanged(spaces);

        /// <summary>Without a target (shutting down) it throws: the changes were not applied and must come again at the next start.</summary>
        public void OnRemoteChanged(IReadOnlyList<ItemChange> changes) =>
            (Target ?? throw new InvalidOperationException("The host is stopping.")).OnRemoteChanged(changes);
    }
}

/// <summary>The account runtime as the placeholder engine, the processor and the pin bridge see it.</summary>
internal sealed class RuntimeAdapter(SyncAccountRuntime runtime) : IAccountView, IAccountActions, IPinTarget
{
    public Task<IReadOnlyList<ItemRecord>> ListChildrenAsync(string folderId, CancellationToken ct = default) =>
        runtime.ListChildrenAsync(folderId, ct);

    public IReadOnlyList<ItemRecord> GetChildren(string folderId) => runtime.GetChildren(folderId);

    public ItemRecord? GetItem(string id) => runtime.GetItem(id);

    public bool IsPinned(string id) => runtime.IsPinned(id);

    public IReadOnlyList<SpaceView> GetSpaceViews() => runtime.GetSpaceViews();

    public void EnqueueUpload(UploadRequest request) => runtime.EnqueueUpload(request);

    public void CancelUpload(string key) => runtime.CancelUpload(key);

    public Task<ItemRecord> CreateFolderAsync(string parentId, string name, CancellationToken ct = default) =>
        runtime.CreateFolderAsync(parentId, name, ct);

    public Task<ItemRecord> MoveAsync(string id, string? newParentId, string? newName, CancellationToken ct = default) =>
        runtime.MoveAsync(id, newParentId, newName, ct);

    public Task DeleteAsync(string id, CancellationToken ct = default) => runtime.DeleteAsync(id, ct);

    public event Action<UploadResult>? UploadCompleted
    {
        add => runtime.UploadCompleted += value;
        remove => runtime.UploadCompleted -= value;
    }

    public event Action<UploadRequest, SyncApiException>? UploadFailed
    {
        add => runtime.UploadFailed += value;
        remove => runtime.UploadFailed -= value;
    }

    public Task PinAsync(string itemId, CancellationToken ct = default) => runtime.PinAsync(itemId, ct);

    public void Unpin(string itemId) => runtime.Unpin(itemId);

    public void Exclude(string itemId) => runtime.Exclude(itemId);
}

/// <summary>Result of <see cref="WindowsAccountHost.SignOutAsync"/>.</summary>
/// <param name="RootDeleted">The sync folder was deleted (nothing unsynced was left in it).</param>
/// <param name="KeptPaths">Unsynced files left in the kept sync folder (<see cref="RelPath"/> paths); empty when deleted.</param>
/// <param name="Reason">Why the folder was kept (<see cref="SignOutReasons"/>), or null.</param>
public sealed record SignOutOutcome(bool RootDeleted, IReadOnlyList<string> KeptPaths, string? Reason);

/// <summary>Codes of <see cref="SignOutOutcome.Reason"/>.</summary>
public static class SignOutReasons
{
    /// <summary>Work was still running when the account stopped: nothing is deleted under it.</summary>
    public const string Busy = "busy";
    /// <summary>Files were added or changed while signing out (after the first listing).</summary>
    public const string ChangedDuringSignOut = "changed_during_signout";
    /// <summary>The unsynced files could not be listed: the folder is kept as it is.</summary>
    public const string ListingFailed = "listing_failed";
    /// <summary>There are unsynced files and no rescue folder was given.</summary>
    public const string NoRescueFolder = "no_rescue_folder";
    /// <summary>Copying (or checking the copy of) an unsynced file failed.</summary>
    public const string CopyFailed = "copy_failed";
}

/// <summary>Problem codes the Windows host adds to <see cref="LocalProblemCodes"/>.</summary>
public static class HostProblemCodes
{
    /// <summary>
    /// A remote change could not be applied locally (file open, access denied, …), not even by the engine's retries; it
    /// is tried on the next change of the item.
    /// </summary>
    public const string ApplyFailed = "apply_failed";
    /// <summary>A pinned file could not be downloaded for now; it is tried again until it is here or no longer pinned.</summary>
    public const string DownloadFailed = "download_failed";
}

/// <summary>Discards everything (when the app passes no log).</summary>
internal sealed class NullSyncLog : ISyncLog
{
    public static readonly NullSyncLog Instance = new();

    public void Info(string message) { }
    public void Warn(string message, Exception? error = null) { }
    public void Error(string message, Exception? error = null) { }
}
