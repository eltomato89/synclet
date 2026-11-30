using Synclet.Desktop.UI.Services;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;
using Synclet.Sync.Placeholders;
using Synclet.Sync.Windows;
using Synclet.Windows.App.Localization;

namespace Synclet.Windows.App;

/// <summary>
/// What the UI sees of one account on Windows. The account's <see cref="WindowsAccountHost"/> starts in the background
/// and is attached once it runs (until then the status is <see cref="SyncState.Starting"/>; a failed start shows its
/// state and problem). Pins go through <see cref="WindowsAccountHost.Pins"/> so Explorer shows them; the host's
/// <see cref="WindowsAccountHost.Problem"/>s (local changes that stay local) are merged into
/// <see cref="SyncStatus.Problems"/>, newest first.
/// </summary>
internal sealed class AccountRuntimeView : IAccountRuntimeView
{
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Lock _raiseLock = new();
    private readonly List<SyncProblem> _extra = [];
    private readonly TaskCompletionSource<WindowsAccountHost> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WindowsAccountHost? _host;
    private SyncState _ownState = SyncState.Starting;

    public AccountRuntimeView(string rootPath, TimeProvider time)
    {
        RootPath = rootPath;
        _time = time;
        // A failed start is reported through the status; nobody may be waiting for it.
        _started.Task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    public string RootPath { get; }

    public WindowsAccountHost? Host
    {
        get
        {
            lock (_lock) return _host;
        }
    }

    public event Action<SyncStatus>? StatusChanged;

    public SyncStatus Status
    {
        get
        {
            WindowsAccountHost? host;
            SyncState own;
            List<SyncProblem> extra;
            lock (_lock)
            {
                host = _host;
                own = _ownState;
                extra = [.. _extra];
            }
            var basis = host?.Runtime.Status ?? new SyncStatus(own, 0, [], [], null);
            if (extra.Count == 0) return basis;
            var merged = basis.Problems.Concat(extra).OrderByDescending(p => p.At).Take(SyncStatus.MaxProblems).ToList();
            return basis with { Problems = merged };
        }
    }

    /// <summary>The host runs: the view follows it from now on.</summary>
    public void Attach(WindowsAccountHost host)
    {
        lock (_lock) _host = host;
        host.Runtime.StatusChanged += _ => Raise();
        host.Problem += AddLocalProblem;
        host.ProblemResolved += RemoveLocalProblem;
        host.Runtime.UploadCompleted += result => UploadSucceeded(result.Request.LocalPath);
        _started.TrySetResult(host);
        Raise();
    }

    /// <summary>The host did not start: <paramref name="state"/> (e.g. AuthRequired without a token) and an optional problem.</summary>
    public void Fail(SyncState state, SyncProblem? problem, Exception error)
    {
        lock (_lock)
        {
            _ownState = state;
            if (problem is not null) _extra.Insert(0, problem);
        }
        _started.TrySetException(error);
        Raise();
    }

    /// <summary>A problem of the platform (e.g. the device was signed out).</summary>
    public void AddProblem(SyncProblem problem)
    {
        lock (_lock)
        {
            _extra.RemoveAll(p => p.Code == problem.Code && p.Path == problem.Path);
            _extra.Insert(0, problem);
            if (_extra.Count > SyncStatus.MaxProblems) _extra.RemoveRange(SyncStatus.MaxProblems, _extra.Count - SyncStatus.MaxProblems);
        }
        Raise();
    }

    /// <summary>
    /// A host problem as the UI shows it: the full path, a translated text. <see cref="LocalProblemCodes.LocalMoveWins"/>
    /// is an info ("Info: …"), never an error: host problems do not change the account's state.
    /// </summary>
    public void AddLocalProblem(LocalProblem problem) => AddProblem(ToSyncProblem(problem, RootPath, _time.GetUtcNow()));

    /// <summary>
    /// A file at <paramref name="localPath"/> (a full path) was uploaded: an earlier failed upload of it
    /// (<see cref="LocalProblemCodes.UploadFailed"/>, <see cref="LocalProblemCodes.UploadForbidden"/>) is no longer shown.
    /// </summary>
    internal void UploadSucceeded(string localPath)
    {
        int removed;
        lock (_lock)
            removed = _extra.RemoveAll(p => p.Code is LocalProblemCodes.UploadFailed or LocalProblemCodes.UploadForbidden
                && string.Equals(p.Path, localPath, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) Raise();
    }

    /// <summary>A host problem no longer applies: it is no longer shown.</summary>
    public void RemoveLocalProblem(LocalProblem problem)
    {
        var path = problem.Path.Length == 0 ? RootPath : FullPath(RootPath, problem.Path);
        int removed;
        lock (_lock)
            removed = _extra.RemoveAll(p => p.Code == problem.Code && string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) Raise();
    }

    internal static SyncProblem ToSyncProblem(LocalProblem problem, string rootPath, DateTimeOffset at)
    {
        var path = problem.Path.Length == 0 ? rootPath : FullPath(rootPath, problem.Path);
        var message = AppStrings.Find("LocalProblem_" + problem.Code) ?? AppStrings.Format("LocalProblem_Other", problem.Code);
        return new SyncProblem(at, path, problem.Code, message);
    }

    /// <summary>A sync-root relative path (<c>/</c>-separated) as a Windows path below <paramref name="rootPath"/>.</summary>
    public static string FullPath(string rootPath, string relPath) =>
        Path.Combine(rootPath, relPath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>The not yet uploaded files as full paths (for the sign-out list).</summary>
    public IReadOnlyList<string> UnsyncedLocalPaths()
    {
        var host = Host ?? throw new InvalidOperationException(AppStrings.Get("Start_NotReady"));
        return host.UnsyncedLocalPaths().Select(p => FullPath(RootPath, p)).ToList();
    }

    private void Raise()
    {
        // One at a time, the snapshot taken inside: the last one raised is always the current status.
        lock (_raiseLock)
        {
            try
            {
                StatusChanged?.Invoke(Status);
            }
            catch
            {
                // A faulty handler must not break the host's events.
            }
        }
    }

    private Task<WindowsAccountHost> HostAsync(CancellationToken ct) => _started.Task.WaitAsync(ct);

    public async Task<IReadOnlyList<ItemRecord>> ListChildrenAsync(string folderId, CancellationToken ct = default)
    {
        var host = await HostAsync(ct).ConfigureAwait(false);
        return await host.Runtime.ListChildrenAsync(folderId, ct).ConfigureAwait(false);
    }

    public IReadOnlyList<ItemRecord> GetChildren(string folderId) => Host?.Runtime.GetChildren(folderId) ?? [];

    public async Task PinAsync(string itemId, CancellationToken ct = default)
    {
        var host = await HostAsync(ct).ConfigureAwait(false);
        await host.Pins.PinAsync(itemId, ct).ConfigureAwait(false);
    }

    /// <summary>Before the host runs nothing can be pinned, so there is nothing to unpin.</summary>
    public void Unpin(string itemId) => Host?.Pins.Unpin(itemId);

    public bool IsPinned(string id) => Host?.Runtime.IsPinned(id) ?? false;

    public IReadOnlyList<SpaceView> GetSpaceViews() => Host?.Runtime.GetSpaceViews() ?? [];
}
