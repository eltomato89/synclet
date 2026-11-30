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

    /// <summary>Rebuilds the roots from the runtime's spaces (keeps nothing of a previous tree).</summary>
    [RelayCommand]
    public void Reload()
    {
        ErrorText = null;
        Roots.Clear();
        IReadOnlyList<SpaceView> spaces;
        try
        {
            spaces = Runtime.GetSpaceViews();
        }
        catch (Exception e)
        {
            ErrorText = Strings.Format("Offline_LoadFailed", e.Message);
            return;
        }
        foreach (var view in spaces) Roots.Add(OfflineNodeViewModel.ForSpace(this, view));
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
        Name = name;
        Detail = detail;
        IsAvailable = isAvailable;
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
        Name = text;
        IsPlaceholder = true;
    }

    public OfflineNodeViewModel? Parent { get; }

    public string ItemId { get; }

    public string Name { get; }

    /// <summary>"Geteilter Bereich", "Nur lesen", "Nicht verfügbar" for spaces; null for folders.</summary>
    public string? Detail { get; }

    public bool IsAvailable { get; }

    /// <summary>"Wird geladen …" before the children are loaded.</summary>
    public bool IsPlaceholder { get; }

    public bool IsSpace => Parent is null;

    public ObservableCollection<OfflineNodeViewModel> Children { get; } = [];

    /// <summary>Pinned through an ancestor: shown checked, not changeable.</summary>
    public bool IsInherited => Parent is { IsPinned: true };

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
    }

    private static string? SpaceDetail(SyncSpace space)
    {
        if (!space.IsAvailable) return Strings.Get("Space_Unavailable");
        var kind = space.Kind == SyncIds.PersonalSpace ? null : Strings.Get("Space_Shared");
        var access = space.CanWrite ? null : Strings.Get("Space_ReadOnly");
        return kind is null ? access : access is null ? kind : kind + " · " + access;
    }
}
