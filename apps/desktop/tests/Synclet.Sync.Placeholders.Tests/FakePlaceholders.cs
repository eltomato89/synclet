using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.Naming;
using Synclet.Sync.Core.State;

namespace Synclet.Sync.Placeholders.Tests;

/// <summary>Cloud Files simulation on an <see cref="InMemoryFileSystem"/>; records every call as "Op path".</summary>
public sealed class FakePlaceholders(InMemoryFileSystem fs) : IPlaceholderProvider
{
    public List<string> Calls { get; } = [];

    public void Create(string parentPath, PlaceholderInfo info)
    {
        var path = RelPath.Combine(parentPath, info.Name);
        Calls.Add($"Create {path}");
        fs.Add(new InMemoryFileSystem.Node
        {
            Path = path,
            IsFolder = info.IsFolder,
            Size = info.Size,
            Mtime = info.IsFolder ? 0 : info.ModifiedAt.UtcTicks,
            PlaceholderId = info.Id,
            InSync = true,
            ReadOnly = info.ReadOnly,
        });
    }

    public void Update(string path, PlaceholderInfo info, bool dehydrate)
    {
        Check($"Update {path}");
        Calls.Add($"Update {path}{(dehydrate ? " dehydrate" : "")}");
        var n = Get(path);
        if (dehydrate && !n.InSync) throw new IOException($"Not in sync: {path}"); // CF_UPDATE_FLAG_VERIFY_IN_SYNC
        n.PlaceholderId = info.Id;
        n.ReadOnly = info.ReadOnly;
        n.InSync = true;
        if (n.IsFolder) return;
        n.Size = info.Size;
        n.Mtime = info.ModifiedAt.UtcTicks;
        if (dehydrate) n.Content = null;
    }

    /// <summary>When it returns an exception for a call ("Convert path", "Move from -> to"), the call throws it.</summary>
    public Func<string, Exception?>? FailCall { get; set; }

    private void Check(string call)
    {
        if (FailCall?.Invoke(call) is { } error) throw error;
    }

    public void Move(string fromPath, string toPath)
    {
        Check($"Move {fromPath} -> {toPath}");
        Calls.Add($"Move {fromPath} -> {toPath}");
        fs.Move(fromPath, toPath);
    }

    /// <summary>When it returns an exception, <see cref="Delete"/> and <see cref="DeleteIfUnchanged"/> throw it (e.g. the file is open).</summary>
    public Func<string, Exception?>? FailDelete { get; set; }

    /// <summary>Runs inside <see cref="DeleteIfUnchanged"/> before its stamp check (e.g. a save at that moment).</summary>
    public Action<string>? DuringDelete { get; set; }

    public void Delete(string path)
    {
        if (FailDelete?.Invoke(path) is { } error) throw error;
        Calls.Add($"Delete {path}");
        fs.Remove(path);
    }

    /// <summary>Checks the stamps and deletes in one step, like Cloud Files under an exclusive handle.</summary>
    public bool DeleteIfUnchanged(string path, long mtime, long size)
    {
        if (FailDelete?.Invoke(path) is { } error) throw error;
        DuringDelete?.Invoke(path);
        var n = Get(path);
        if (n.Mtime != mtime || n.Size != size || (!n.InSync && n.Hydrated))
        {
            Calls.Add($"Delete {path} refused");
            return false;
        }
        Calls.Add($"Delete {path}");
        fs.Remove(path);
        return true;
    }

    public void Revert(string path)
    {
        Calls.Add($"Revert {path}");
        var n = Get(path);
        if (!n.IsFolder && n.Content is null && n.PlaceholderId is not null && fs.Hydrator is not null)
            n.Content = fs.Hydrator(n.PlaceholderId);
        n.PlaceholderId = null;
        n.InSync = false;
    }

    /// <summary>Runs inside <see cref="ReloadServerVersion"/> before its stamp check (e.g. a save at that moment).</summary>
    public Action<string>? DuringReload { get; set; }

    /// <summary>Checks the stamps and dehydrates in one step, like Cloud Files under an exclusive handle.</summary>
    public bool ReloadServerVersion(string path, PlaceholderInfo info, long mtime, long size)
    {
        DuringReload?.Invoke(path);
        var n = Get(path);
        if (n.Mtime != mtime || n.Size != size)
        {
            Calls.Add($"Reload {path} refused");
            return false;
        }
        ConvertToPlaceholder(path, info);
        Update(path, info, dehydrate: true);
        return true;
    }

    public void ConvertToPlaceholder(string path, PlaceholderInfo info)
    {
        Check($"Convert {path}");
        Calls.Add($"Convert {path}");
        var n = Get(path);
        n.PlaceholderId = info.Id;
        n.InSync = true;
        n.ReadOnly = info.ReadOnly;
    }

    public void SetReadOnly(string path, bool readOnly)
    {
        Calls.Add($"SetReadOnly {path} {readOnly}");
        Get(path).ReadOnly = readOnly;
    }

    public void SetInSync(string path, bool inSync)
    {
        Calls.Add($"SetInSync {path} {inSync}");
        Get(path).InSync = inSync;
    }

    private InMemoryFileSystem.Node Get(string path) => fs.Find(path) ?? throw new FileNotFoundException(path);
}

/// <summary>An account's mirror in memory: items, pins and spaces set by the test.</summary>
public sealed class FakeAccountView : IAccountView
{
    public Dictionary<string, ItemRecord> Items { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Pins { get; } = new(StringComparer.Ordinal);
    public List<SpaceView> Spaces { get; } = [];
    public List<string> Listed { get; } = [];
    /// <summary>When set, listings wait for it (a slow first listing on the server).</summary>
    public Task? ListGate { get; set; }

    public async Task<IReadOnlyList<ItemRecord>> ListChildrenAsync(string folderId, CancellationToken ct = default)
    {
        lock (Listed) Listed.Add(folderId);
        if (ListGate is { } gate) await gate.WaitAsync(ct);
        return GetChildren(folderId);
    }

    /// <summary>Ordered like the state database: by name key, then id.</summary>
    public IReadOnlyList<ItemRecord> GetChildren(string folderId) =>
        Items.Values.Where(i => i.ParentId == folderId)
            .OrderBy(i => NameKey.Of(i.Name), StringComparer.Ordinal).ThenBy(i => i.Id, StringComparer.Ordinal)
            .ToList();

    public ItemRecord? GetItem(string id) => Items.GetValueOrDefault(id);

    public bool IsPinned(string id)
    {
        for (string? current = id; current is not null; current = GetItem(current)?.ParentId)
            if (Pins.Contains(current)) return true;
        return false;
    }

    public IReadOnlyList<SpaceView> GetSpaceViews() => Spaces.ToList();
}
