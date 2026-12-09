using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Media;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed partial class ProjectPanelViewModel : ObservableObject
{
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
    private bool _isImporting;

    [ObservableProperty]
    private double _importProgressPercent;

    [ObservableProperty]
    private string _importStatusText = string.Empty;

    public ObservableCollection<ProjectItemNode> Items { get; } = [];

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

        _session.ProjectStateChanged += (_, _) => UiThread.Run(RefreshFromSession);
        _session.ActiveCompositionChanged += (_, _) => UiThread.Run(SyncActiveCompositionSummary);

        RefreshFromSession();
    }

    partial void OnSearchQueryChanged(string value) => RebuildVisibleItems();

    partial void OnSelectedItemChanged(ProjectItemNode? value)
    {
        if (value is null)
        {
            return;
        }

        _statusService.SetStatus(value.IsMissing
            ? $"Missing media file: {value.SourcePath ?? value.Name}"
            : $"Project item selected: {value.Name} ({value.ItemType})");

        if (value.CompositionId.HasValue)
        {
            _session.SelectComposition(value.CompositionId.Value);
        }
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
            _logger?.LogError("ProjectPanel", "Unhandled exception in ImportMediaAsync dialog/import flow.", ex);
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

            if (errors.Count > 0)
            {
                _statusService.SetStatus(imported > 0
                    ? $"Imported {imported} file(s); {errors.Count} failed ({errors[0].ErrorMessage})"
                    : $"Import failed: {errors[0].ErrorMessage}");
            }
            else if (duplicates > 0)
            {
                _statusService.SetStatus($"Imported {imported} file(s); skipped {duplicates} duplicate(s)");
            }
            else
            {
                _statusService.SetStatus($"Imported {imported} media file(s)");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError("ProjectPanel", "Unhandled exception in ImportFilesAsync.", ex);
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
        SetRenamingRecursive(Items, target);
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
        _statusService.SetStatus($"Renamed project item to {candidate}");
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
        var target = node ?? SelectedItem;
        if (target is null || !target.CanRenameOrRemove)
        {
            return;
        }

        var name = target.Name;
        if (_session.RemoveProjectItem(target.ItemId))
        {
            _statusService.SetStatus($"Removed '{name}' from project");
        }
        else if (target.CompositionId.HasValue)
        {
            _statusService.SetStatus("Cannot delete the last remaining composition");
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
        _statusService.SetStatus($"Added {kind} object '{item.Name}' — drag onto Composition Viewer to add");
    }

    private static void SetRenamingRecursive(IEnumerable<ProjectItemNode> nodes, ProjectItemNode target)
    {
        foreach (var node in nodes)
        {
            node.IsRenaming = ReferenceEquals(node, target);
            if (node.IsRenaming)
            {
                node.EditableName = node.Name;
            }
            SetRenamingRecursive(node.Children, target);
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
        SyncActiveCompositionSummary();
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

        var asset = item.MediaAssetId.HasValue
            ? _session.CurrentProject.FindMediaAsset(item.MediaAssetId.Value)
            : null;
        var isMissing = asset?.Status == MediaImportStatus.Missing;
        var thumb = LoadThumbnailSafe(asset?.ThumbnailPath);

        var node = new ProjectItemNode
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
            IsExpanded = isExpanded,
            EditableName = item.Name
        };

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
        ProjectItemKind.Image => "IconFootage",
        ProjectItemKind.Audio => "IconAudio",
        ProjectItemKind.Solid => "IconSolid",
        ProjectItemKind.Text => "IconTypeTool",
        ProjectItemKind.Shape => "IconShapeTool",
        _ => "IconFolder"
    };
}
