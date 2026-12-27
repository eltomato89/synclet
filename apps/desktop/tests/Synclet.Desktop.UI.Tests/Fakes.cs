using Synclet.Desktop.UI.Services;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;

namespace Synclet.Desktop.UI.Tests;

internal sealed class FakeRuntime : IAccountRuntimeView
{
    private readonly Dictionary<string, List<ItemRecord>> _children = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _parents = new(StringComparer.Ordinal);

    public SyncStatus Status { get; set; } = Snapshot(SyncState.Idle);

    public event Action<SyncStatus>? StatusChanged;

    public List<SpaceView> Spaces { get; } = [];

    public HashSet<string> Pins { get; } = new(StringComparer.Ordinal);

    /// <summary>Pin exclusions (the core's <c>PinManager.Exclude</c>): the nearest pin or exclusion going up wins.</summary>
    public HashSet<string> Excluded { get; } = new(StringComparer.Ordinal);

    public List<string> Listed { get; } = [];

    public Exception? PinError { get; set; }

    public static SyncStatus Snapshot(SyncState state, int pending = 0, IReadOnlyList<TransferInfo>? transfers = null,
        IReadOnlyList<SyncProblem>? problems = null) =>
        new(state, pending, transfers ?? [], problems ?? [], null);

    public void Raise(SyncStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(status);
    }

    public int StatusHandlers => StatusChanged?.GetInvocationList().Length ?? 0;

    public FakeRuntime AddSpace(string id, string kind, string name, string rootId, bool canWrite = true)
    {
        Spaces.Add(new SpaceView(new SyncSpace(id, kind, name, rootId, canWrite, null), name));
        _parents[rootId] = null;
        return this;
    }

    public FakeRuntime Add(string parentId, string id, string name, bool folder = true)
    {
        var now = DateTimeOffset.UnixEpoch;
        var record = new ItemRecord(id, "s", parentId, name, folder, 0, null, "e", null, null, now, now,
            new SyncCapabilities(), false);
        if (!_children.TryGetValue(parentId, out var list)) _children[parentId] = list = [];
        list.Add(record);
        _parents[id] = parentId;
        return this;
    }

    public Task<IReadOnlyList<ItemRecord>> ListChildrenAsync(string folderId, CancellationToken ct = default)
    {
        Listed.Add(folderId);
        return Task.FromResult(GetChildren(folderId));
    }

    public IReadOnlyList<ItemRecord> GetChildren(string folderId) =>
        _children.TryGetValue(folderId, out var list) ? list.ToList() : [];

    public Task PinAsync(string itemId, CancellationToken ct = default)
    {
        if (PinError is { } e) return Task.FromException(e);
        // Like the core: pinning an excluded item lifts the exclusion; covered by an ancestor pin, no own pin.
        if (!Excluded.Remove(itemId) || !IsPinned(itemId)) Pins.Add(itemId);
        return Task.CompletedTask;
    }

    public void Unpin(string itemId) => Pins.Remove(itemId);

    public bool IsPinned(string id)
    {
        for (string? cur = id; cur is not null; cur = _parents.GetValueOrDefault(cur))
        {
            if (Excluded.Contains(cur)) return false;
            if (Pins.Contains(cur)) return true;
        }
        return false;
    }

    public int SpaceReads { get; private set; }

    public IReadOnlyList<SpaceView> GetSpaceViews()
    {
        SpaceReads++;
        return Spaces.ToList();
    }
}

internal sealed class FakePlatform : IPlatformServices
{
    public List<Uri> Browsed { get; } = [];
    public List<string> OpenedFolders { get; } = [];
    public int LogsOpened { get; private set; }
    public int SyncNowCalls { get; private set; }
    public bool AutostartValue { get; set; }
    public Exception? AutostartError { get; set; }
    public List<AccountSession> SessionList { get; } = [];
    public List<(Uri Origin, string? Hint)> AddCalls { get; } = [];
    public Func<Uri, CancellationToken, Task<AccountSession>>? OnAdd { get; set; }
    public List<(AccountSession Session, string? Rescue)> SignOuts { get; } = [];

    public Task OpenBrowserAsync(Uri uri)
    {
        Browsed.Add(uri);
        return Task.CompletedTask;
    }

    public void OpenFolder(string path) => OpenedFolders.Add(path);

    public void OpenLogs() => LogsOpened++;

    public bool Autostart
    {
        get => AutostartValue;
        set
        {
            if (AutostartError is { } e) throw e;
            AutostartValue = value;
        }
    }

    public IReadOnlyList<AccountSession> Sessions => SessionList;

    /// <summary>What the server shows; null: a certificate the system trusts.</summary>
    public ServerCertificate? Certificate { get; set; }
    public Exception? CheckError { get; set; }
    public List<Uri> Checked { get; } = [];
    /// <summary>The certificate passed with each sign-in.</summary>
    public List<string?> SignInCertificates { get; } = [];
    public List<(AccountSession Session, string Sha256)> Accepted { get; } = [];

    public Task<ServerCertificate?> CheckCertificateAsync(Uri origin, CancellationToken ct)
    {
        Checked.Add(origin);
        return CheckError is { } e ? Task.FromException<ServerCertificate?>(e) : Task.FromResult(Certificate);
    }

    public Task<AccountSession> AcceptCertificateAsync(AccountSession session, string certificateSha256)
    {
        Accepted.Add((session, certificateSha256));
        return Task.FromResult(Session(session.Account.Origin, session.Account.Key, certificate: certificateSha256));
    }

    public Task<AccountSession> AddAccountAsync(Uri origin, Account? signInAgain, string? certificateSha256, CancellationToken ct)
    {
        AddCalls.Add((origin, signInAgain?.Slug));
        SignInCertificates.Add(certificateSha256);
        return OnAdd?.Invoke(origin, ct) ?? Task.FromResult(Session(origin));
    }

    public Task SignOutAsync(AccountSession session, string? rescueFolder)
    {
        SignOuts.Add((session, rescueFolder));
        SessionList.Remove(session);
        return Task.CompletedTask;
    }

    public void SyncNow() => SyncNowCalls++;

    public static AccountSession Session(Uri origin, string key = "srv:u1", FakeRuntime? runtime = null,
        IReadOnlyList<string>? unsynced = null, Func<IReadOnlyList<string>>? unsyncedProvider = null, string? certificate = null) =>
        new(new Account(key, "0123456789abcdef", origin, "u1", "anna", "Anna", "PC", DateTimeOffset.UnixEpoch, certificate),
            runtime ?? new FakeRuntime(), "/home/anna/Synclet", unsyncedProvider ?? (() => unsynced ?? []));
}
