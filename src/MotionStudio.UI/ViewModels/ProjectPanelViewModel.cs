using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Media;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed partial class ProjectPanelViewModel : ObservableObject, IDisposable
{
    public const string CategoryAllMedia = "All Media";
    public const string CategoryVideos = "Videos";
    public const string CategoryImages = "Images";
    public const string CategoryAudio = "Audio";
    public const string CategoryCompositions = "Comps";

    private readonly IProjectSessionService _session;
    private readonly IStudioStatusService _statusService;
    private readonly ICompositionDialogService _compositionDialog;
    private readonly IFileDialogService _fileDialog;
    private readonly IMediaDiagnosticsLogger? _logger;
    private readonly Dictionary<Guid, bool> _expandedStateCache = [];
    private readonly Dictionary<string, Bitmap?> _thumbnailCache = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private ProjectItemNode? _selectedItem;

    [ObservableProperty]
    private string _projectFileLabel = "Untitled Project";

    [ObservableProperty]
    private int _totalItemCount;

    [ObservableProperty]
    private int _totalImportedMediaCount;

    [ObservableProperty]
    private int _selectedMediaCount;

    [ObservableProperty]
    private string _selectedCategory = CategoryAllMedia;

    [ObservableProperty]
    private bool _isGridView = true;

    [ObservableProperty]
    private bool _isImporting;

    [ObservableProperty]
    private double _importProgressPercent;

    [ObservableProperty]
    private string _importStatusText = string.Empty;

    /// <summary>
    /// Internal hierarchical project tree preserved for project structure, serialization, and compatibility.
    /// </summary>
    public ObservableCollection<ProjectItemNode> Items { get; } = [];

    /// <summary>
    /// Flat CapCut-inspired media collection filtered by SelectedCategory (All Media / Videos / Images / Audio) and SearchQuery.
    /// </summary>
    public ObservableCollection<ProjectItemNode> MediaItems { get; } = [];

    /// <summary>
    /// Selected media items for multi-select deletion and batch actions.
    /// </summary>
    public ObservableCollection<ProjectItemNode> SelectedMediaItems { get; } = [];

    /// <summary>
    /// Flat list of project compositions accessible in the dedicated Comps section.
    /// </summary>
    public ObservableCollection<ProjectItemNode> CompositionItems { get; } = [];

    /// <summary>
    /// Flat list of generated studio assets (Solids, Text presets, Shapes) kept cleanly accessible under Comps.
    /// </summary>
    public ObservableCollection<ProjectItemNode> GeneratedAssetItems { get; } = [];

    public bool IsListView => !IsGridView;
    public bool IsAllMediaSelected => SelectedCategory == CategoryAllMedia;
    public bool IsVideosSelected => SelectedCategory == CategoryVideos;
    public bool IsImagesSelected => SelectedCategory == CategoryImages;
    public bool IsAudioSelected => SelectedCategory == CategoryAudio;
    public bool IsCompsSelected => SelectedCategory == CategoryCompositions;
    public bool IsMediaCategorySelected => !IsCompsSelected;

    public bool HasAnyImportedMedia => TotalImportedMediaCount > 0;
    public bool HasVisibleMedia => MediaItems.Count > 0;
    public bool ShowEmptyMediaState => IsMediaCategorySelected && MediaItems.Count == 0;
    public bool ShowMediaGrid => IsMediaCategorySelected && MediaItems.Count > 0 && IsGridView;
    public bool ShowMediaList => IsMediaCategorySelected && MediaItems.Count > 0 && !IsGridView;
    public bool ShowCompactImportControls => IsCompsSelected || HasAnyImportedMedia || !string.IsNullOrWhiteSpace(SearchQuery);
    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);
    public bool HasSelection => SelectedMediaCount > 0 || (SelectedItem is { CanRenameOrRemove: true });

    public string HeaderCountLabel
    {
        get
        {
            var count = IsCompsSelected ? CompositionItems.Count : MediaItems.Count;
            return count == 1 ? "1 item" : $"{count} items";
        }
    }

    public string SelectionSummaryLabel => SelectedMediaCount > 1
        ? $"{SelectedMediaCount} selected"
        : (SelectedMediaCount == 1 ? "1 selected" : (IsCompsSelected ? $"{CompositionItems.Count} comp(s)" : $"{TotalImportedMediaCount} media"));

    public string EmptyStateHeading
    {
        get
        {
            if (HasSearchQuery)
            {
                return "No Matching Media";
            }

            return SelectedCategory switch
            {
                CategoryVideos => "No Videos Yet",
                CategoryImages => "No Images Yet",
                CategoryAudio => "No Audio Yet",
                _ => "Add Media"
            };
        }
    }

    public string EmptyStateInstruction => HasSearchQuery
        ? $"No files match \"{SearchQuery.Trim()}\""
        : "Drag and drop your media files here";

    public string EmptyStateFormats => SelectedCategory switch
    {
        CategoryVideos => "MP4, MOV, MKV, AVI, WebM",
        CategoryImages => "PNG, JPG, WebP, BMP, TIFF",
        CategoryAudio => "WAV, MP3, FLAC, AAC, OGG",
        _ => "Images, Videos and Audio"
    };

    public ProjectPanelViewModel(
        IProjectSessionService session,
        IStudioStatusService statusService,
        ICompositionDialogService compositionDialog,
        IFileDialogService fileDialog,
        IMediaDiagnosticsLogger? logger = null)
    {
        _session = session;
        _statusService = statusService;
        _compositionDialog = compositionDialog;
        _fileDialog = fileDialog;
        _logger = logger;

        SelectedMediaItems.CollectionChanged += (_, _) =>
        {
            SelectedMediaCount = SelectedMediaItems.Count;
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(SelectionSummaryLabel));
        };

        _session.ProjectStateChanged += (_, _) => UiThread.Run(RefreshFromSession);
        _session.ActiveCompositionChanged += (_, _) => UiThread.Run(() =>
        {
            SyncActiveCompositionSummary();
            SyncActiveCompositionMarkers();
        });

        RefreshFromSession();
    }

    partial void OnSearchQueryChanged(string value)
    {
        RebuildVisibleItems();
        NotifyLibraryStateChanged();
    }

    partial void OnSelectedCategoryChanged(string value)
    {
        SelectedMediaItems.Clear();
        RebuildFilteredMediaAndComps();
        NotifyLibraryStateChanged();
    }

    partial void OnIsGridViewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsListView));
        OnPropertyChanged(nameof(ShowMediaGrid));
        OnPropertyChanged(nameof(ShowMediaList));
    }

    partial void OnSelectedItemChanged(ProjectItemNode? value)
    {
        OnPropertyChanged(nameof(HasSelection));

        if (value is null)
        {
            return;
        }

        _statusService.SetStatus(value.IsMissing
            ? $"Missing media file: {value.SourcePath ?? value.Name}"
            : $"Selected: {value.Name} ({value.FriendlyTypeLabel})");

        if (value.CompositionId.HasValue)
        {
            _session.SelectComposition(value.CompositionId.Value);
        }
    }

    public void UpdateSelectedMediaItems(IEnumerable<ProjectItemNode> selectedNodes)
    {
        SelectedMediaItems.Clear();
        foreach (var node in selectedNodes)
        {
            SelectedMediaItems.Add(node);
        }

        if (SelectedMediaItems.Count > 0)
        {
            SelectedItem = SelectedMediaItems[^1];
        }
    }

    [RelayCommand]
    private void SelectCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return;
        }

        SelectedCategory = category;
    }

    [RelayCommand]
    private void SetGridView() => IsGridView = true;

    [RelayCommand]
    private void SetListView() => IsGridView = false;

    [RelayCommand]
    private void ToggleViewMode() => IsGridView = !IsGridView;

    [RelayCommand]
    private void ClearSearch()
    {
        SearchQuery = string.Empty;
    }

    [RelayCommand]
    private void ActivateItem(ProjectItemNode? node)
    {
        if (node is null)
        {
            return;
        }

        SelectedItem = node;
        if (node.IsFolder)
        {
            node.IsExpanded = !node.IsExpanded;
            _expandedStateCache[node.ItemId] = node.IsExpanded;
            _statusService.SetStatus($"{node.Name} {(node.IsExpanded ? "expanded" : "collapsed")}");
        }
    }

    [RelayCommand]
    private void AddItemToActiveComposition(ProjectItemNode? node)
    {
        var target = node ?? SelectedItem;
        var comp = _session.ActiveComposition;
        if (target is null || comp is null || !target.CanDropToTimeline)
        {
            return;
        }

        var layer = _session.AddLayerFromProjectItem(target.ItemId, comp.Width / 2.0, comp.Height / 2.0);
        if (layer is not null)
        {
            _statusService.SetStatus($"Added '{layer.Name}' to {comp.Name}");
        }
    }

    [RelayCommand]
    private async Task ImportMediaAsync()
    {
        try
        {
            var paths = await _fileDialog.ShowImportMediaDialogAsync();
            if (paths.Count == 0)
            {
                return;
            }

            await ImportFilesAsync(paths);
        }
        catch (Exception ex)
        {
            _logger?.LogError("MediaLibrary", "Unhandled exception in ImportMediaAsync dialog/import flow.", ex);
            _statusService.SetStatus($"Import error: {ex.Message}");
        }
    }

    public async Task ImportFilesAsync(IEnumerable<string> filePaths)
    {
        var list = filePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (list.Count == 0)
        {
            return;
        }

        IsImporting = true;
        ImportProgressPercent = 0;
        ImportStatusText = $"Importing {list.Count} file(s)...";

        try
        {
            var progress = new Progress<(int Completed, int Total, string CurrentFile)>(p =>
            {
                UiThread.Run(() =>
                {
                    ImportProgressPercent = p.Total > 0 ? (double)p.Completed / p.Total * 100.0 : 0;
                    ImportStatusText = $"Importing ({p.Completed}/{p.Total}): {p.CurrentFile}";
                });
            });

            var results = await _session.ImportMediaAsync(list, progress);
            var imported = results.Count(r => r.IsSuccess);
            var duplicates = results.Count(r => r.IsDuplicate);
            var errors = results.Where(r => !r.IsSuccess && !r.IsDuplicate).ToList();

            if (imported > 0 && IsCompsSelected)
            {
                UiThread.Run(() => SelectedCategory = CategoryAllMedia);
            }

            if (errors.Count > 0)
            {
                _statusService.SetStatus(imported > 0
                    ? $"Imported {imported} file(s); {errors.Count} unsupported/failed ({errors[0].ErrorMessage})"
                    : $"Import failed: {errors[0].ErrorMessage}");
            }
            else if (duplicates > 0)
            {
                _statusService.SetStatus(imported > 0
                    ? $"Imported {imported} file(s); skipped {duplicates} duplicate(s)"
                    : $"Skipped {duplicates} already-imported file(s)");
            }
            else
            {
                _statusService.SetStatus($"Imported {imported} media file(s) to Media Library");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError("MediaLibrary", "Unhandled exception in ImportFilesAsync.", ex);
            _statusService.SetStatus($"Import error: {ex.Message}");
        }
        finally
        {
            UiThread.Run(() =>
            {
                IsImporting = false;
                ImportProgressPercent = 0;
                ImportStatusText = string.Empty;
            });
        }
    }

    [RelayCommand]
    private void BeginRenameItem(ProjectItemNode? node)
    {
        var target = node ?? SelectedItem;
        if (target is null || !target.CanRenameOrRemove)
        {
            return;
        }

        SelectedItem = target;
        SetRenamingAll(target);
    }

    [RelayCommand]
    private void CommitRenameItem(ProjectItemNode? node)
    {
        if (node is null || !node.IsRenaming)
        {
            return;
        }

        node.IsRenaming = false;
        var candidate = node.EditableName.Trim();
        if (string.IsNullOrWhiteSpace(candidate) || string.Equals(candidate, node.Name, StringComparison.Ordinal))
        {
            node.EditableName = node.Name;
            return;
        }

        _session.RenameProjectItem(node.ItemId, candidate);
        _statusService.SetStatus($"Renamed item to {candidate}");
    }

    [RelayCommand]
    private void CancelRenameItem(ProjectItemNode? node)
    {
        if (node is null)
        {
            return;
        }

        node.EditableName = node.Name;
        node.IsRenaming = false;
    }

    [RelayCommand]
    private void RemoveProjectItem(ProjectItemNode? node)
    {
        // Support multi-select batch deletion when deleting from toolbar or context menu on a selected item
        if (SelectedMediaItems.Count > 1 && (node is null || SelectedMediaItems.Any(s => s.ItemId == node.ItemId)))
        {
            RemoveSelectedItems();
            return;
        }

        var target = node ?? SelectedItem;
        if (target is null || !target.CanRenameOrRemove)
        {
            return;
        }

        var name = target.Name;
        if (_session.RemoveProjectItem(target.ItemId))
        {
            SelectedMediaItems.Clear();
            _statusService.SetStatus($"Removed '{name}' from Media Library");
        }
        else if (target.CompositionId.HasValue)
        {
            _statusService.SetStatus("Cannot delete the last remaining composition");
        }
    }

    [RelayCommand]
    private void RemoveSelectedItems()
    {
        var targets = SelectedMediaItems.Where(i => i.CanRenameOrRemove).ToList();
        if (targets.Count == 0 && SelectedItem is { CanRenameOrRemove: true } single)
        {
            targets.Add(single);
        }

        if (targets.Count == 0)
        {
            return;
        }

        var removed = 0;
        foreach (var item in targets)
        {
            if (_session.RemoveProjectItem(item.ItemId))
            {
                removed++;
            }
        }

        SelectedMediaItems.Clear();
        if (removed > 0)
        {
            _statusService.SetStatus(removed == 1
                ? $"Removed '{targets[0].Name}' from Media Library"
                : $"Removed {removed} items from Media Library");
        }
    }

    [RelayCommand]
    private void RevealInExplorer(ProjectItemNode? node)
    {
        var target = node ?? SelectedItem;
        if (target is null || string.IsNullOrWhiteSpace(target.SourcePath))
        {
            return;
        }

        if (!File.Exists(target.SourcePath))
        {
            _session.RefreshMediaStates();
            _statusService.SetStatus($"Cannot reveal missing file: {target.SourcePath}");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{target.SourcePath}\"",
                UseShellExecute = true
            });
            _statusService.SetStatus($"Revealed in Explorer: {target.Name}");
        }
        catch (Exception ex)
        {
            _statusService.SetStatus($"Failed to open Explorer: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task CreateCompositionAsync()
    {
        var nextIndex = _session.CurrentProject.Compositions.Count + 1;
        var initial = new CompositionSettingsInput($"Comp {nextIndex}", 1920, 1080, 29.97, 10.0);
        var result = await _compositionDialog.ShowCompositionSettingsAsync("New Composition", initial);
        if (result is null)
        {
            return;
        }

        var comp = _session.CreateComposition(
            result.Name,
            result.Width,
            result.Height,
            result.FrameRate,
            TimeSpan.FromSeconds(result.DurationSeconds));

        _statusService.SetStatus($"Created composition: {comp.Name} ({comp.Width}×{comp.Height})");
    }

    [RelayCommand]
    private void AddProjectAsset(ProjectItemKind kind)
    {
        var existingCount = CountByKind(_session.CurrentProject.ProjectItems, kind) + 1;
        var name = kind switch
        {
            ProjectItemKind.Solid => $"Solid {existingCount}",
            ProjectItemKind.Text => $"Text Object {existingCount}",
            ProjectItemKind.Shape => $"Shape Object {existingCount}",
            _ => $"{kind} {existingCount}"
        };

        var item = _session.AddProjectAsset(name, kind);
        _statusService.SetStatus($"Added {kind} object '{item.Name}' — drag onto Composition Viewer or Timeline");
    }

    private void SetRenamingAll(ProjectItemNode target)
    {
        SetRenamingRecursive(Items, target.ItemId);
        foreach (var m in MediaItems)
        {
            m.IsRenaming = m.ItemId == target.ItemId;
            if (m.IsRenaming) m.EditableName = m.Name;
        }
        foreach (var c in CompositionItems)
        {
            c.IsRenaming = c.ItemId == target.ItemId;
            if (c.IsRenaming) c.EditableName = c.Name;
        }
        foreach (var a in GeneratedAssetItems)
        {
            a.IsRenaming = a.ItemId == target.ItemId;
            if (a.IsRenaming) a.EditableName = a.Name;
        }
    }

    private static void SetRenamingRecursive(IEnumerable<ProjectItemNode> nodes, Guid targetId)
    {
        foreach (var node in nodes)
        {
            node.IsRenaming = node.ItemId == targetId;
            if (node.IsRenaming)
            {
                node.EditableName = node.Name;
            }
            SetRenamingRecursive(node.Children, targetId);
        }
    }

    private static int CountByKind(IEnumerable<ProjectItem> items, ProjectItemKind kind)
    {
        var count = 0;
        foreach (var item in items)
        {
            if (item.Kind == kind)
            {
                count++;
            }
            count += CountByKind(item.Children, kind);
        }
        return count;
    }

    private void RefreshFromSession()
    {
        var fileName = string.IsNullOrWhiteSpace(_session.CurrentProject.FilePath)
            ? $"{_session.CurrentProject.Name}.motionstudio"
            : Path.GetFileName(_session.CurrentProject.FilePath);

        ProjectFileLabel = fileName;
        TotalItemCount = CountLeafItems(_session.CurrentProject.ProjectItems);
        RebuildVisibleItems();
        PruneUnusedThumbnailBitmaps();
        SyncActiveCompositionSummary();
        NotifyLibraryStateChanged();
    }

    private void PruneUnusedThumbnailBitmaps()
    {
        if (_thumbnailCache.Count == 0)
        {
            return;
        }

        var activeThumbPaths = _session.CurrentProject.MediaAssets
            .Select(a => a.ThumbnailPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var staleKeys = _thumbnailCache.Keys
            .Where(k => !activeThumbPaths.Contains(k!))
            .ToList();

        foreach (var key in staleKeys)
        {
            if (_thumbnailCache.Remove(key, out var bmp))
            {
                try { bmp?.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        Items.Clear();
        MediaItems.Clear();
        SelectedMediaItems.Clear();
        CompositionItems.Clear();
        GeneratedAssetItems.Clear();

        foreach (var bmp in _thumbnailCache.Values)
        {
            try { bmp?.Dispose(); } catch { }
        }
        _thumbnailCache.Clear();
    }

    private void SyncActiveCompositionSummary()
    {
        var comp = _session.ActiveComposition;
        if (comp is not null)
        {
            _statusService.SetActiveComposition(
                $"{comp.Name} · {comp.Width}×{comp.Height} · {comp.FrameRate:0.##} fps");
        }
    }

    private void SyncActiveCompositionMarkers()
    {
        var activeId = _session.ActiveComposition?.CompositionId;
        foreach (var compNode in CompositionItems)
        {
            compNode.IsActiveComposition = activeId.HasValue && compNode.CompositionId == activeId.Value;
        }
    }

    private void RebuildVisibleItems()
    {
        Items.Clear();
        var query = SearchQuery.Trim();

        foreach (var domainItem in _session.CurrentProject.ProjectItems)
        {
            var mapped = MapNode(domainItem, query);
            if (mapped is not null)
            {
                Items.Add(mapped);
            }
        }

        RebuildFilteredMediaAndComps();
    }

    private void RebuildFilteredMediaAndComps()
    {
        MediaItems.Clear();
        CompositionItems.Clear();
        GeneratedAssetItems.Clear();

        var query = SearchQuery.Trim();
        var activeCompId = _session.ActiveComposition?.CompositionId;
        var allLeaves = new List<ProjectItem>();
        CollectLeafDomainItems(_session.CurrentProject.ProjectItems, allLeaves);

        var totalMedia = 0;
        foreach (var leaf in allLeaves)
        {
            if (leaf.Kind is ProjectItemKind.Footage or ProjectItemKind.Image or ProjectItemKind.Audio)
            {
                totalMedia++;
            }

            var matchesQuery = string.IsNullOrEmpty(query) ||
                               leaf.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                               leaf.Kind.ToString().Contains(query, StringComparison.OrdinalIgnoreCase) ||
                               leaf.Details.Contains(query, StringComparison.OrdinalIgnoreCase);

            if (!matchesQuery)
            {
                continue;
            }

            if (leaf.Kind == ProjectItemKind.Composition)
            {
                var compNode = CreateLeafNode(leaf, activeCompId);
                CompositionItems.Add(compNode);
                continue;
            }

            if (leaf.Kind is ProjectItemKind.Solid or ProjectItemKind.Text or ProjectItemKind.Shape)
            {
                GeneratedAssetItems.Add(CreateLeafNode(leaf, activeCompId));
                continue;
            }

            var matchesCategory = SelectedCategory switch
            {
                CategoryVideos => leaf.Kind == ProjectItemKind.Footage,
                CategoryImages => leaf.Kind == ProjectItemKind.Image,
                CategoryAudio => leaf.Kind == ProjectItemKind.Audio,
                CategoryAllMedia => leaf.Kind is ProjectItemKind.Footage or ProjectItemKind.Image or ProjectItemKind.Audio,
                _ => false
            };

            if (matchesCategory)
            {
                MediaItems.Add(CreateLeafNode(leaf, activeCompId));
            }
        }

        TotalImportedMediaCount = totalMedia;

        // Prune stale multi-selection IDs
        var visibleIds = MediaItems.Select(m => m.ItemId).ToHashSet();
        for (var i = SelectedMediaItems.Count - 1; i >= 0; i--)
        {
            if (!visibleIds.Contains(SelectedMediaItems[i].ItemId))
            {
                SelectedMediaItems.RemoveAt(i);
            }
        }
    }

    private static void CollectLeafDomainItems(IEnumerable<ProjectItem> source, List<ProjectItem> results)
    {
        foreach (var item in source)
        {
            if (item.Kind != ProjectItemKind.Folder)
            {
                results.Add(item);
            }
            if (item.Children.Count > 0)
            {
                CollectLeafDomainItems(item.Children, results);
            }
        }
    }

    private ProjectItemNode CreateLeafNode(ProjectItem item, Guid? activeCompId)
    {
        var asset = item.MediaAssetId.HasValue
            ? _session.CurrentProject.FindMediaAsset(item.MediaAssetId.Value)
            : null;
        var isMissing = asset?.Status == MediaImportStatus.Missing;
        var thumb = LoadThumbnailSafe(asset?.ThumbnailPath);

        return new ProjectItemNode
        {
            ItemId = item.ItemId,
            CompositionId = item.CompositionId,
            MediaAssetId = item.MediaAssetId,
            SourcePath = asset?.FilePath ?? item.SourcePath,
            Kind = item.Kind,
            Name = item.Name,
            ItemType = item.Kind.ToString(),
            Details = item.Details,
            IconKey = GetIconKey(item.Kind),
            ThumbnailBitmap = thumb,
            IsMissing = isMissing,
            IsActiveComposition = activeCompId.HasValue && item.CompositionId == activeCompId.Value,
            EditableName = item.Name
        };
    }

    private void NotifyLibraryStateChanged()
    {
        OnPropertyChanged(nameof(IsAllMediaSelected));
        OnPropertyChanged(nameof(IsVideosSelected));
        OnPropertyChanged(nameof(IsImagesSelected));
        OnPropertyChanged(nameof(IsAudioSelected));
        OnPropertyChanged(nameof(IsCompsSelected));
        OnPropertyChanged(nameof(IsMediaCategorySelected));
        OnPropertyChanged(nameof(HasAnyImportedMedia));
        OnPropertyChanged(nameof(HasVisibleMedia));
        OnPropertyChanged(nameof(ShowEmptyMediaState));
        OnPropertyChanged(nameof(ShowMediaGrid));
        OnPropertyChanged(nameof(ShowMediaList));
        OnPropertyChanged(nameof(ShowCompactImportControls));
        OnPropertyChanged(nameof(HasSearchQuery));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HeaderCountLabel));
        OnPropertyChanged(nameof(SelectionSummaryLabel));
        OnPropertyChanged(nameof(EmptyStateHeading));
        OnPropertyChanged(nameof(EmptyStateInstruction));
        OnPropertyChanged(nameof(EmptyStateFormats));
    }

    private ProjectItemNode? MapNode(ProjectItem item, string query)
    {
        var children = new List<ProjectItemNode>();
        foreach (var child in item.Children)
        {
            var mappedChild = MapNode(child, query);
            if (mappedChild is not null)
            {
                children.Add(mappedChild);
            }
        }

        var selfMatches = string.IsNullOrEmpty(query) ||
                          item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                          item.Kind.ToString().Contains(query, StringComparison.OrdinalIgnoreCase);

        if (!selfMatches && children.Count == 0)
        {
            return null;
        }

        var isExpanded = string.IsNullOrEmpty(query)
            ? _expandedStateCache.GetValueOrDefault(item.ItemId, true)
            : true;

        var node = CreateLeafNode(item, _session.ActiveComposition?.CompositionId);
        node.IsExpanded = isExpanded;

        foreach (var child in children)
        {
            node.Children.Add(child);
        }

        return node;
    }

    private Bitmap? LoadThumbnailSafe(string? thumbnailPath)
    {
        if (string.IsNullOrWhiteSpace(thumbnailPath) || !File.Exists(thumbnailPath))
        {
            return null;
        }

        if (_thumbnailCache.TryGetValue(thumbnailPath, out var cached))
        {
            return cached;
        }

        if (Avalonia.Application.Current is null)
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(thumbnailPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bmp = new Bitmap(fs);
            _thumbnailCache[thumbnailPath] = bmp;
            return bmp;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Thumbnail", $"Could not load thumbnail bitmap '{thumbnailPath}': {ex.Message}");
            return null;
        }
    }

    private static int CountLeafItems(IEnumerable<ProjectItem> items)
    {
        var count = 0;
        foreach (var item in items)
        {
            if (item.Kind != ProjectItemKind.Folder)
            {
                count++;
            }

            count += CountLeafItems(item.Children);
        }

        return count;
    }

    private static string GetIconKey(ProjectItemKind kind) => kind switch
    {
        ProjectItemKind.Folder => "IconFolder",
        ProjectItemKind.Composition => "IconComposition",
        ProjectItemKind.Footage => "IconFootage",
        ProjectItemKind.Image => "IconImage",
        ProjectItemKind.Audio => "IconAudio",
        ProjectItemKind.Solid => "IconSolid",
        ProjectItemKind.Text => "IconTypeTool",
        ProjectItemKind.Shape => "IconShapeTool",
        _ => "IconFolder"
    };
}
