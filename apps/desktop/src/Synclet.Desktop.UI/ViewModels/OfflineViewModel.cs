using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Synclet.Desktop.UI.Localization;
using Synclet.Desktop.UI.Services;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Hosting;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>
/// "Offline verfügbar": the spaces and their folders as a tree, loaded lazily (<c>ListChildrenAsync</c>) when a
/// node is expanded. A check mark pins the folder (<c>PinAsync</c>), removing it unpins (<c>Unpin</c>); folders
/// below a pinned folder are pinned with it (checked, not changeable).
/// </summary>
public sealed partial class OfflineViewModel : ObservableObject
{
    public OfflineViewModel(IAccountRuntimeView runtime, IUiDispatcher dispatcher)
    {
        Runtime = runtime;
        Dispatcher = dispatcher;
    }

    internal IAccountRuntimeView Runtime { get; }

    internal IUiDispatcher Dispatcher { get; }

    /// <summary>The spaces ("Meine Dateien", "Bereiche").</summary>
    public ObservableCollection<OfflineNodeViewModel> Roots { get; } = [];

    [ObservableProperty]
    private string? _errorText;

    /// <summary>The spaces were read at least once.</summary>
    public bool IsLoaded => _signature is not null;

    private string? _signature;

    /// <summary>"Aktualisieren": reads the spaces and the check marks again (keeps the expanded folders).</summary>
    [RelayCommand]
    public void Reload()
    {
        RefreshSpaces(force: true);
        foreach (var root in Roots) root.Refresh();
    }

    /// <summary>
    /// Brings the roots up to date with the runtime's spaces when they changed (cheap signature compare): changed
    /// spaces are updated in place, so expanded folders stay expanded; new spaces are added, removed ones dropped.
    /// </summary>
    public void RefreshSpaces(bool force = false)
    {
        IReadOnlyList<SpaceView> spaces;
        try
        {
            spaces = Runtime.GetSpaceViews();
        }
        catch (Exception e)
        {
            ReportError("Offline_LoadFailed", e);
            return;
        }
        var signature = string.Join("\n", spaces.Select(v =>
            $"{v.Space.Id}|{v.Space.RootId}|{v.DisplayName}|{v.Space.Kind}|{v.Space.CanWrite}|{v.Space.Status}"));
        if (!force && signature == _signature) return;
        _signature = signature;
        ErrorText = null;

        // Two spaces with the same root (a broken server answer) show once; a duplicate node goes.
        var existing = new Dictionary<string, OfflineNodeViewModel>(StringComparer.Ordinal);
        var duplicates = new List<OfflineNodeViewModel>();
        foreach (var root in Roots)
            if (!existing.TryAdd(root.ItemId, root)) duplicates.Add(root);
        foreach (var duplicate in duplicates) Roots.Remove(duplicate);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        spaces = spaces.Where(v => seen.Add(v.Space.RootId)).ToList();
        for (var i = 0; i < spaces.Count; i++)
        {
            var view = spaces[i];
            if (existing.Remove(view.Space.RootId, out var node))
            {
                node.UpdateSpace(view);
                var at = Roots.IndexOf(node);
                if (at != i) Roots.Move(at, i);
            }
            else
            {
                Roots.Insert(i, OfflineNodeViewModel.ForSpace(this, view));
            }
        }
        foreach (var gone in existing.Values) Roots.Remove(gone);
    }

    internal void ReportError(string key, Exception e) => ErrorText = Strings.Format(key, e.Message);
}

/// <summary>A space or folder in the offline tree.</summary>
public sealed partial class OfflineNodeViewModel : ObservableObject
{
    private readonly OfflineViewModel _owner;
    private bool _isPinned;
    private bool _isExpanded;
    private Task? _loading;

    private OfflineNodeViewModel(OfflineViewModel owner, OfflineNodeViewModel? parent, string itemId, string name,
        string? detail, bool isAvailable)
    {
        _owner = owner;
        Parent = parent;
        ItemId = itemId;
        _name = name;
        _detail = detail;
        _isAvailable = isAvailable;
        _isPinned = owner.Runtime.IsPinned(itemId);
        // Placeholder so the tree shows an expander until the children are loaded.
        if (isAvailable) Children.Add(Loading(owner, this));
    }

    internal static OfflineNodeViewModel ForSpace(OfflineViewModel owner, SpaceView view) =>
        new(owner, null, view.Space.RootId, view.DisplayName, SpaceDetail(view.Space), view.Space.IsAvailable);

    private static OfflineNodeViewModel Loading(OfflineViewModel owner, OfflineNodeViewModel parent) =>
        new(owner, parent, Strings.Get("Offline_Loading"));

    private OfflineNodeViewModel(OfflineViewModel owner, OfflineNodeViewModel parent, string text)
    {
        _owner = owner;
        Parent = parent;
        ItemId = "";
        _name = text;
        IsPlaceholder = true;
    }

    public OfflineNodeViewModel? Parent { get; }

    public string ItemId { get; }

    [ObservableProperty]
    private string _name;

    /// <summary>"Geteilter Bereich", "Nur lesen", "Bereich nicht verfügbar" for spaces; null for folders.</summary>
    [ObservableProperty]
    private string? _detail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggle))]
    private bool _isAvailable;

    /// <summary>"Wird geladen …" before the children are loaded.</summary>
    public bool IsPlaceholder { get; }

    public bool IsSpace => Parent is null;

    public ObservableCollection<OfflineNodeViewModel> Children { get; } = [];

    /// <summary>
    /// Pinned through an ancestor: shown checked, not changeable. An item excluded from its pinned parent ("free up
    /// space" in Explorer) is not pinned, so it shows unchecked and can be checked again (<c>PinAsync</c> lifts the
    /// exclusion).
    /// </summary>
    public bool IsInherited => Parent is { IsPinned: true } && IsPinned;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggle))]
    private bool _isBusy;

    public bool CanToggle => !IsPlaceholder && IsAvailable && !IsInherited && !IsBusy;

    /// <summary>The check mark; changing it pins or unpins (see <see cref="SetPinnedAsync"/>).</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (value == _isPinned) return;
            _ = SetPinnedAsync(value);
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetProperty(ref _isExpanded, value) || !value) return;
            _ = LoadChildrenAsync();
        }
    }

    /// <summary>A space's name, kind or availability changed; a space that became (un)available reloads its folders.</summary>
    internal void UpdateSpace(SpaceView view)
    {
        Name = view.DisplayName;
        Detail = SpaceDetail(view.Space);
        if (IsAvailable == view.Space.IsAvailable) return;
        IsAvailable = view.Space.IsAvailable;
        _loading = null;
        Children.Clear();
        if (IsAvailable)
        {
            Children.Add(Loading(_owner, this));
            if (_isExpanded) _ = LoadChildrenAsync();
        }
    }

    /// <summary>Pins or unpins the item; on failure the check mark goes back and the error is shown.</summary>
    public async Task SetPinnedAsync(bool pinned)
    {
        if (!CanToggle || pinned == _isPinned)
        {
            // A refused change (e.g. through a two-way binding) shows the real state again.
            OnPropertyChanged(nameof(IsPinned));
            return;
        }
        _owner.ErrorText = null;
        SetPinnedState(pinned);
        IsBusy = true;
        try
        {
            if (pinned) await _owner.Runtime.PinAsync(ItemId);
            else _owner.Runtime.Unpin(ItemId);
        }
        catch (Exception e)
        {
            _owner.ReportError("Offline_PinFailed", e);
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    /// <summary>Loads the folders below this node once (later calls wait for the same load).</summary>
    public Task LoadChildrenAsync() => _loading ??= LoadAsync();

    private async Task LoadAsync()
    {
        if (IsPlaceholder || !IsAvailable)
        {
            Children.Clear();
            return;
        }
        try
        {
            var items = await _owner.Runtime.ListChildrenAsync(ItemId);
            Children.Clear();
            foreach (var item in items.Where(i => i.IsFolder).OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
                Children.Add(new OfflineNodeViewModel(_owner, this, item.Id, item.Name, null, true));
        }
        catch (Exception e)
        {
            _loading = null;
            _isExpanded = false;
            OnPropertyChanged(nameof(IsExpanded));
            _owner.ReportError("Offline_LoadFailed", e);
        }
    }

    /// <summary>Reads the pin state of this node and its loaded subtree again.</summary>
    public void Refresh()
    {
        if (IsPlaceholder) return;
        SetPinnedState(_owner.Runtime.IsPinned(ItemId));
        OnPropertyChanged(nameof(IsInherited));
        OnPropertyChanged(nameof(CanToggle));
        foreach (var child in Children) child.Refresh();
    }

    private void SetPinnedState(bool pinned)
    {
        if (_isPinned == pinned) return;
        _isPinned = pinned;
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(IsInherited));
        OnPropertyChanged(nameof(CanToggle));
    }

    private static string? SpaceDetail(SyncSpace space)
    {
        if (!space.IsAvailable) return Strings.Get("Space_Unavailable");
        var kind = space.Kind == SyncIds.PersonalSpace ? null : Strings.Get("Space_Shared");
        var access = space.CanWrite ? null : Strings.Get("Space_ReadOnly");
        return kind is null ? access : access is null ? kind : kind + " · " + access;
    }
}
