using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    public const string LeftTabMedia = "Media";
    public const string LeftTabEffects = "Effects";
    public const string LeftTabTools = "Tools";
    public const string LeftTabText = "Text";
    public const string LeftTabShapes = "Shapes";
    public const string LeftTabAi = "AI";
    public const double LeftDrawerMinWidthPx = 340.0;
    public const double LeftDrawerMaxWidthPx = 960.0;

    private readonly IProjectSessionService _session;
    private readonly IUndoRedoService _undoRedo;
    private readonly IStudioStatusService _statusService;
    private readonly IFileDialogService _fileDialog;
    private readonly ICompositionDialogService _compositionDialog;
    private readonly IRenderQueueService? _renderQueue;

    private bool _preFullScreenLeftDrawerOpen = true;
    private string _preFullScreenLeftTab = LeftTabMedia;
    private bool _preFullScreenPropertiesVisible = true;
    private bool _preFullScreenTimelineVisible = true;
    private bool _disposed;

    [ObservableProperty]
    private string _title = "MotCut — Untitled Project — Main Comp";

    [ObservableProperty]
    private string _projectNameDisplay = "Untitled Project";

    [ObservableProperty]
    private bool _isLeftDrawerOpen = true;

    [ObservableProperty]
    private double? _customLeftDrawerWidthPx;

    [ObservableProperty]
    private string _activeLeftTab = LeftTabMedia;

    [ObservableProperty]
    private bool _isPropertiesPanelVisible = true;

    [ObservableProperty]
    private bool _isTimelinePanelVisible = true;

    [ObservableProperty]
    private bool _isFullScreenPreview;

    [ObservableProperty]
    private bool _isSnappingEnabled = true;

    [ObservableProperty]
    private string _activeWorkspacePreset = "Default";

    [ObservableProperty]
    private EditorToolItem _activeTool;

    public ProjectPanelViewModel ProjectPanel { get; }
    public CompositionViewerViewModel CompositionViewer { get; }
    public TimelinePanelViewModel TimelinePanel { get; }
    public PropertiesPanelViewModel PropertiesPanel { get; }
    public EffectsPanelViewModel EffectsPanel { get; }
    public CropToolViewModel CropTool { get; }
    public TextPanelViewModel TextPanel { get; }
    public ExportDialogViewModel? ExportDialog { get; }

    public ObservableCollection<EditorToolItem> Tools { get; }
    public IReadOnlyList<string> WorkspacePresets { get; } = ["Default", "Animation", "Effects", "Preview"];

    // Left Tool Rail active states (Shapes & Tools share the Shapes/Crop panel for backward compatibility)
    public bool IsMediaTabActive => IsLeftDrawerOpen && ActiveLeftTab == LeftTabMedia;
    public bool IsEffectsTabActive => IsLeftDrawerOpen && ActiveLeftTab == LeftTabEffects;
    public bool IsToolsTabActive => IsLeftDrawerOpen && (ActiveLeftTab == LeftTabTools || ActiveLeftTab == LeftTabShapes);
    public bool IsShapesTabActive => IsToolsTabActive;
    public bool IsTextTabActive => IsLeftDrawerOpen && ActiveLeftTab == LeftTabText;
    public bool IsAiTabActive => IsLeftDrawerOpen && ActiveLeftTab == LeftTabAi;
    public bool IsToolRailVisible => !IsFullScreenPreview;

    // Compatibility properties for menus & tests
    public bool IsProjectPanelVisible
    {
        get => IsMediaTabActive;
        set
        {
            if (value)
            {
                ActiveLeftTab = LeftTabMedia;
                IsLeftDrawerOpen = true;
            }
            else if (ActiveLeftTab == LeftTabMedia)
            {
                IsLeftDrawerOpen = false;
            }
        }
    }

    public bool IsEffectsPanelVisible
    {
        get => IsEffectsTabActive;
        set
        {
            if (value)
            {
                ActiveLeftTab = LeftTabEffects;
                IsLeftDrawerOpen = true;
            }
            else if (ActiveLeftTab == LeftTabEffects)
            {
                IsLeftDrawerOpen = false;
            }
        }
    }

    public bool IsToolsPanelVisible
    {
        get => IsToolsTabActive;
        set
        {
            if (value)
            {
                ActiveLeftTab = LeftTabTools;
                IsLeftDrawerOpen = true;
            }
            else if (ActiveLeftTab == LeftTabTools)
            {
                IsLeftDrawerOpen = false;
            }
        }
    }

    public bool IsTextPanelVisible
    {
        get => IsTextTabActive;
        set
        {
            if (value)
            {
                ActiveLeftTab = LeftTabText;
                IsLeftDrawerOpen = true;
            }
            else if (ActiveLeftTab == LeftTabText)
            {
                IsLeftDrawerOpen = false;
            }
        }
    }

    public bool IsAiPanelVisible
    {
        get => IsAiTabActive;
        set
        {
            if (value)
            {
                ActiveLeftTab = LeftTabAi;
                IsLeftDrawerOpen = true;
            }
            else if (ActiveLeftTab == LeftTabAi)
            {
                IsLeftDrawerOpen = false;
            }
        }
    }

    public bool IsRightColumnVisible => IsPropertiesPanelVisible;
    public bool IsDefaultWorkspace => ActiveWorkspacePreset == "Default";
    public bool IsAnimationWorkspace => ActiveWorkspacePreset == "Animation";
    public bool IsEffectsWorkspace => ActiveWorkspacePreset == "Effects";
    public bool IsPreviewWorkspace => ActiveWorkspacePreset == "Preview";

    public string StatusMessage => _statusService.StatusMessage;
    public string ActiveCompositionSummary => _statusService.ActiveCompositionSummary;
    public string RenderBackendLabel => CompositionViewer.IsGpuRenderingActive ? "D3D11 GPU" : "CPU Fallback";
    public bool IsGpuActive => CompositionViewer.IsGpuRenderingActive;
    public bool CanUndo => _undoRedo.CanUndo;
    public bool CanRedo => _undoRedo.CanRedo;
    public string UndoTooltip => _undoRedo.CanUndo ? $"Undo {_undoRedo.NextUndoDescription} (Ctrl+Z)" : "Undo (Ctrl+Z)";
    public string RedoTooltip => _undoRedo.CanRedo ? $"Redo {_undoRedo.NextRedoDescription} (Ctrl+Y)" : "Redo (Ctrl+Y)";
    public bool IsExportRendering => _renderQueue?.IsProcessing ?? false;
    public string ExportHeaderButtonText
    {
        get
        {
            var active = _renderQueue?.ActiveJob;
            return active is not null && _renderQueue?.IsProcessing == true
                ? $"Export {active.Percentage:0}%"
                : "Export";
        }
    }

    public event EventHandler? WorkspaceLayoutChanged;
    public event EventHandler? WorkspaceLayoutResetRequested;
    public event EventHandler? KeyboardShortcutsRequested;
    public event EventHandler? AboutDialogRequested;
    public event EventHandler? ExportDialogRequested;

    public MainWindowViewModel(
        IProjectSessionService session,
        IUndoRedoService undoRedo,
        IStudioStatusService statusService,
        IFileDialogService fileDialog,
        ICompositionDialogService compositionDialog,
        ProjectPanelViewModel projectPanel,
        CompositionViewerViewModel compositionViewer,
        TimelinePanelViewModel timelinePanel,
        PropertiesPanelViewModel propertiesPanel,
        EffectsPanelViewModel effectsPanel,
        CropToolViewModel? cropTool = null,
        ExportDialogViewModel? exportDialog = null,
        IRenderQueueService? renderQueue = null,
        TextPanelViewModel? textPanel = null,
        IPlaybackService? playback = null,
        ISystemFontProvider? fontProvider = null)
    {
        _session = session;
        _undoRedo = undoRedo;
        _statusService = statusService;
        _fileDialog = fileDialog;
        _compositionDialog = compositionDialog;
        _renderQueue = renderQueue;

        ProjectPanel = projectPanel;
        CompositionViewer = compositionViewer;
        TimelinePanel = timelinePanel;
        PropertiesPanel = propertiesPanel;
        EffectsPanel = effectsPanel;
        CropTool = cropTool ?? new CropToolViewModel(session, statusService);
        TextPanel = textPanel ?? new TextPanelViewModel(
            session,
            playback ?? new MotionStudio.Application.Services.PlaybackService(),
            statusService,
            fontProvider);
        ExportDialog = exportDialog ?? (renderQueue is not null
            ? new ExportDialogViewModel(session, renderQueue, fileDialog, statusService)
            : null);

        CompositionViewer.AttachCropTool(CropTool);

        var selectTool = new EditorToolItem { Id = "select", Name = "Selection Tool", Shortcut = "V", IconKey = "IconSelectTool", Description = "Select, move & resize layers", IsSelected = true };
        var handTool = new EditorToolItem { Id = "hand", Name = "Hand Tool", Shortcut = "H", IconKey = "IconHandTool", Description = "Drag to pan canvas (or hold Space)" };
        var zoomTool = new EditorToolItem { Id = "zoom", Name = "Zoom Tool", Shortcut = "Z", IconKey = "IconZoomTool", Description = "Click to zoom in, Alt+Click or Right-Click to zoom out" };
        var cropToolItem = new EditorToolItem { Id = "crop", Name = "Crop Tool", Shortcut = "C", IconKey = "IconCrop", Description = "Crop selected Image or Video layer" };
        var rotateTool = new EditorToolItem { Id = "rotate", Name = "Rotation Tool", Shortcut = "W", IconKey = "IconRotateTool" };
        var anchorTool = new EditorToolItem { Id = "anchor", Name = "Pan Behind (Anchor)", Shortcut = "Y", IconKey = "IconAnchorTool" };
        var shapeTool = new EditorToolItem { Id = "shape", Name = "Shape Tool", Shortcut = "Q", IconKey = "IconShapeTool" };
        var typeTool = new EditorToolItem { Id = "type", Name = "Horizontal Type Tool", Shortcut = "T", IconKey = "IconTypeTool" };

        Tools =
        [
            selectTool,
            handTool,
            zoomTool,
            cropToolItem,
            rotateTool,
            anchorTool,
            shapeTool,
            typeTool
        ];
        _activeTool = selectTool;

        CompositionViewer.AttachPlayerTools(
            [selectTool, handTool, zoomTool, cropToolItem],
            SelectTool);
        CompositionViewer.ActiveCanvasToolId = selectTool.Id;

        _statusService.StatusChanged += OnStatusChanged;

        _session.ProjectStateChanged += OnSessionTitleChanged;
        _session.ActiveCompositionChanged += OnSessionTitleChanged;
        _session.DirtyStateChanged += OnSessionTitleChanged;

        _undoRedo.HistoryChanged += OnUndoRedoHistoryChanged;

        CompositionViewer.FullScreenToggleRequested += OnFullScreenToggleRequested;
        CompositionViewer.IsSnappingEnabled = IsSnappingEnabled;
        TimelinePanel.IsSnappingEnabled = IsSnappingEnabled;
        CompositionViewer.PropertyChanged += OnCompositionViewerPropertyChanged;
        TimelinePanel.PropertyChanged += OnTimelinePanelPropertyChanged;

        if (_renderQueue is not null)
        {
            _renderQueue.QueueChanged += OnRenderQueueChanged;
            _renderQueue.JobProgressChanged += OnRenderJobProgressChanged;
        }

        RefreshWindowTitle();
    }

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            UiThread.Run(() =>
            {
                if (_disposed)
                {
                    return;
                }

                OnPropertyChanged(nameof(StatusMessage));
                OnPropertyChanged(nameof(ActiveCompositionSummary));
            });
        }
    }

    private void OnSessionTitleChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            UiThread.Run(() =>
            {
                if (!_disposed)
                {
                    RefreshWindowTitle();
                }
            });
        }
    }

    private void OnUndoRedoHistoryChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            UiThread.Run(() =>
            {
                if (_disposed)
                {
                    return;
                }

                OnPropertyChanged(nameof(CanUndo));
                OnPropertyChanged(nameof(CanRedo));
                OnPropertyChanged(nameof(UndoTooltip));
                OnPropertyChanged(nameof(RedoTooltip));
                UndoCommand.NotifyCanExecuteChanged();
                RedoCommand.NotifyCanExecuteChanged();
            });
        }
    }

    private void OnFullScreenToggleRequested(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            ToggleFullScreenPreview();
        }
    }

    private void OnCompositionViewerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_disposed && e.PropertyName == nameof(CompositionViewerViewModel.IsGpuRenderingActive))
        {
            OnPropertyChanged(nameof(RenderBackendLabel));
            OnPropertyChanged(nameof(IsGpuActive));
        }
    }

    private void OnTimelinePanelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_disposed && e.PropertyName == nameof(TimelinePanelViewModel.IsSnappingEnabled))
        {
            if (IsSnappingEnabled != TimelinePanel.IsSnappingEnabled)
            {
                IsSnappingEnabled = TimelinePanel.IsSnappingEnabled;
            }
        }
    }

    private void OnRenderQueueChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            UiThread.Run(() =>
            {
                if (_disposed)
                {
                    return;
                }

                OnPropertyChanged(nameof(IsExportRendering));
                OnPropertyChanged(nameof(ExportHeaderButtonText));
            });
        }
    }

    private void OnRenderJobProgressChanged(object? sender, RenderJobProgress p)
    {
        if (!_disposed)
        {
            UiThread.Run(() =>
            {
                if (_disposed)
                {
                    return;
                }

                OnPropertyChanged(nameof(IsExportRendering));
                OnPropertyChanged(nameof(ExportHeaderButtonText));
                if (p.State == RenderJobState.Completed)
                {
                    _statusService.SetStatus("Export completed successfully");
                }
                else if (p.State == RenderJobState.Failed && !string.IsNullOrWhiteSpace(p.ErrorMessage))
                {
                    _statusService.SetStatus($"Export failed: {p.ErrorMessage}");
                }
            });
        }
    }

    partial void OnIsLeftDrawerOpenChanged(bool value)
    {
        NotifyLeftTabStates();
        CropTool.OnToolsTabActivated(IsToolsTabActive);
        WorkspaceLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnActiveLeftTabChanged(string value)
    {
        NotifyLeftTabStates();
        CropTool.OnToolsTabActivated(IsToolsTabActive);
        // Switching tabs while the drawer is already open must NOT re-apply default column widths.
    }

    public void SetCustomLeftDrawerWidth(double widthPx)
    {
        if (double.IsFinite(widthPx) && widthPx >= LeftDrawerMinWidthPx)
        {
            CustomLeftDrawerWidthPx = Math.Clamp(Math.Round(widthPx, 1), LeftDrawerMinWidthPx, LeftDrawerMaxWidthPx);
        }
    }

    partial void OnIsPropertiesPanelVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRightColumnVisible));
        WorkspaceLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsTimelinePanelVisibleChanged(bool value) => WorkspaceLayoutChanged?.Invoke(this, EventArgs.Empty);

    partial void OnActiveWorkspacePresetChanged(string value)
    {
        OnPropertyChanged(nameof(IsDefaultWorkspace));
        OnPropertyChanged(nameof(IsAnimationWorkspace));
        OnPropertyChanged(nameof(IsEffectsWorkspace));
        OnPropertyChanged(nameof(IsPreviewWorkspace));
    }

    partial void OnIsSnappingEnabledChanged(bool value)
    {
        CompositionViewer.IsSnappingEnabled = value;
        TimelinePanel.IsSnappingEnabled = value;
        _statusService.SetStatus(value ? "Viewport & timeline snapping enabled" : "Snapping disabled");
    }

    partial void OnIsFullScreenPreviewChanged(bool value)
    {
        CompositionViewer.IsFullScreenPreview = value;
        OnPropertyChanged(nameof(IsToolRailVisible));
    }

    private void NotifyLeftTabStates()
    {
        OnPropertyChanged(nameof(IsMediaTabActive));
        OnPropertyChanged(nameof(IsEffectsTabActive));
        OnPropertyChanged(nameof(IsToolsTabActive));
        OnPropertyChanged(nameof(IsShapesTabActive));
        OnPropertyChanged(nameof(IsTextTabActive));
        OnPropertyChanged(nameof(IsAiTabActive));
        OnPropertyChanged(nameof(IsProjectPanelVisible));
        OnPropertyChanged(nameof(IsEffectsPanelVisible));
        OnPropertyChanged(nameof(IsToolsPanelVisible));
        OnPropertyChanged(nameof(IsTextPanelVisible));
        OnPropertyChanged(nameof(IsAiPanelVisible));
    }

    [RelayCommand]
    private void ToggleLeftTab(string? tabName)
    {
        if (string.IsNullOrWhiteSpace(tabName))
        {
            return;
        }

        if (IsFullScreenPreview)
        {
            IsFullScreenPreview = false;
        }

        var isSameTab = string.Equals(ActiveLeftTab, tabName, StringComparison.OrdinalIgnoreCase)
            || ((string.Equals(ActiveLeftTab, LeftTabTools, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(ActiveLeftTab, LeftTabShapes, StringComparison.OrdinalIgnoreCase))
                && (string.Equals(tabName, LeftTabTools, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tabName, LeftTabShapes, StringComparison.OrdinalIgnoreCase)));

        if (IsLeftDrawerOpen && isSameTab)
        {
            // Clicking the already active icon collapses the left drawer to maximize Composition Viewer
            IsLeftDrawerOpen = false;
            _statusService.SetStatus($"Collapsed {tabName} panel");
            return;
        }

        ActiveLeftTab = tabName;
        IsLeftDrawerOpen = true;
        _statusService.SetStatus($"Opened {tabName} panel");
    }

    [RelayCommand]
    private void SelectTool(EditorToolItem? tool)
    {
        if (tool is null)
        {
            return;
        }

        foreach (var item in Tools)
        {
            item.IsSelected = ReferenceEquals(item, tool);
        }

        ActiveTool = tool;
        CompositionViewer.CancelActiveInteractions();
        CompositionViewer.ActiveCanvasToolId = tool.Id;

        if (tool.Id == "crop")
        {
            if (CropTool.CanEditCrop)
            {
                CropTool.IsCropModeActive = true;
                _statusService.SetStatus($"Active tool: {tool.Name} ({tool.Shortcut})");
            }
            else
            {
                CropTool.IsCropModeActive = false;
                _statusService.SetStatus("Crop Tool (C) — Select an Image or Video layer to crop");
            }
        }
        else
        {
            // Cleanly dismiss any temporary crop overlay handles when switching away without shifting layout
            if (CropTool.IsCropModeActive)
            {
                CropTool.CancelCropEditCommand.Execute(null);
            }

            _statusService.SetStatus($"Active tool: {tool.Name} ({tool.Shortcut})");
        }
    }

    public bool SelectToolByShortcut(string shortcut)
    {
        var tool = Tools.FirstOrDefault(t => string.Equals(t.Shortcut, shortcut, StringComparison.OrdinalIgnoreCase));
        if (tool is null)
        {
            return false;
        }

        SelectTool(tool);
        return true;
    }

    [RelayCommand]
    private void SelectWorkspacePreset(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset))
        {
            return;
        }

        IsFullScreenPreview = false;
        ActiveWorkspacePreset = preset;

        switch (preset)
        {
            case "Animation":
                IsLeftDrawerOpen = false;
                IsPropertiesPanelVisible = true;
                IsTimelinePanelVisible = true;
                TimelinePanel.IsGraphEditorVisible = false;
                _statusService.SetStatus("Workspace switched to Animation");
                break;

            case "Effects":
                ActiveLeftTab = LeftTabEffects;
                IsLeftDrawerOpen = true;
                IsPropertiesPanelVisible = true;
                IsTimelinePanelVisible = true;
                _statusService.SetStatus("Workspace switched to Effects");
                break;

            case "Preview":
                EnterFullScreenPreviewCore();
                return;

            default:
                ActiveWorkspacePreset = "Default";
                ActiveLeftTab = LeftTabMedia;
                IsLeftDrawerOpen = true;
                IsPropertiesPanelVisible = true;
                IsTimelinePanelVisible = true;
                _statusService.SetStatus("Workspace switched to Default");
                break;
        }

        WorkspaceLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ToggleFullScreenPreview()
    {
        if (IsFullScreenPreview)
        {
            ExitFullScreenPreview();
        }
        else
        {
            EnterFullScreenPreviewCore();
        }
    }

    private void EnterFullScreenPreviewCore()
    {
        if (!IsFullScreenPreview)
        {
            _preFullScreenLeftDrawerOpen = IsLeftDrawerOpen;
            _preFullScreenLeftTab = ActiveLeftTab;
            _preFullScreenPropertiesVisible = IsPropertiesPanelVisible;
            _preFullScreenTimelineVisible = IsTimelinePanelVisible;
        }

        IsFullScreenPreview = true;
        ActiveWorkspacePreset = "Preview";
        IsLeftDrawerOpen = false;
        IsPropertiesPanelVisible = false;
        IsTimelinePanelVisible = false;
        WorkspaceLayoutChanged?.Invoke(this, EventArgs.Empty);
        _statusService.SetStatus("Full-screen preview active (press F11 or Esc to exit)");
    }

    public void ExitFullScreenPreview()
    {
        if (!IsFullScreenPreview)
        {
            return;
        }

        IsFullScreenPreview = false;
        ActiveWorkspacePreset = "Default";
        ActiveLeftTab = _preFullScreenLeftTab;
        IsLeftDrawerOpen = _preFullScreenLeftDrawerOpen;
        IsPropertiesPanelVisible = _preFullScreenPropertiesVisible;
        IsTimelinePanelVisible = _preFullScreenTimelineVisible;
        WorkspaceLayoutChanged?.Invoke(this, EventArgs.Empty);
        _statusService.SetStatus("Exited full-screen preview");
    }

    [RelayCommand]
    private void OpenEffectsCategory(string? categoryName)
    {
        IsFullScreenPreview = false;
        ActiveLeftTab = LeftTabEffects;
        IsLeftDrawerOpen = true;
        EffectsPanel.SearchQuery = categoryName ?? string.Empty;
        _statusService.SetStatus(string.IsNullOrWhiteSpace(categoryName)
            ? "Opened Effects & Presets"
            : $"Filtered Effects & Presets: {categoryName}");
    }

    [RelayCommand]
    private void ShowKeyboardShortcuts()
    {
        KeyboardShortcutsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ShowAboutDialog()
    {
        AboutDialogRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void NewProject()
    {
        _session.CreateNewProject();
        _statusService.SetStatus("Created new MotCut project");
    }

    [RelayCommand]
    private async Task OpenProjectAsync()
    {
        var path = await _fileDialog.ShowOpenProjectDialogAsync();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var result = await _session.OpenProjectAsync(path);
        _statusService.SetStatus(result.IsSuccess
            ? $"Opened project: {Path.GetFileName(path)}"
            : $"Open failed: {result.ErrorMessage}");
    }

    [RelayCommand]
    private async Task SaveProjectAsync()
    {
        if (string.IsNullOrWhiteSpace(_session.CurrentProject.FilePath))
        {
            await SaveProjectAsAsync();
            return;
        }

        var result = await _session.SaveProjectAsync();
        _statusService.SetStatus(result.IsSuccess
            ? $"Saved project: {Path.GetFileName(_session.CurrentProject.FilePath)}"
            : $"Save failed: {result.ErrorMessage}");
    }

    [RelayCommand]
    private async Task SaveProjectAsAsync()
    {
        var suggestedName = _session.CurrentProject.Name;
        var path = await _fileDialog.ShowSaveProjectDialogAsync(suggestedName);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var result = await _session.SaveProjectAsAsync(path);
        _statusService.SetStatus(result.IsSuccess
            ? $"Saved project as: {Path.GetFileName(path)}"
            : $"Save As failed: {result.ErrorMessage}");
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        var desc = _undoRedo.NextUndoDescription;
        if (_undoRedo.Undo())
        {
            _statusService.SetStatus($"Undo: {desc}");
        }
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        var desc = _undoRedo.NextRedoDescription;
        if (_undoRedo.Redo())
        {
            _statusService.SetStatus($"Redo: {desc}");
        }
    }

    [RelayCommand]
    private Task NewCompositionAsync() => ProjectPanel.CreateCompositionCommand.ExecuteAsync(null);

    [RelayCommand]
    private Task ImportMediaAsync() => ProjectPanel.ImportMediaCommand.ExecuteAsync(null);

    [RelayCommand]
    private async Task EditCompositionSettingsAsync()
    {
        var comp = _session.ActiveComposition;
        if (comp is null)
        {
            return;
        }

        var initial = new CompositionSettingsInput(
            comp.Name,
            comp.Width,
            comp.Height,
            comp.FrameRate,
            comp.Duration.TotalSeconds);

        var updated = await _compositionDialog.ShowCompositionSettingsAsync("Composition Settings", initial);
        if (updated is null)
        {
            return;
        }

        _session.UpdateCompositionSettings(
            comp.CompositionId,
            updated.Name,
            updated.Width,
            updated.Height,
            updated.FrameRate,
            TimeSpan.FromSeconds(updated.DurationSeconds));

        _statusService.SetStatus($"Updated composition: {updated.Name} ({updated.Width}×{updated.Height})");
    }

    [RelayCommand]
    private void DeleteActiveComposition()
    {
        var comp = _session.ActiveComposition;
        if (comp is null)
        {
            return;
        }

        if (_session.DeleteComposition(comp.CompositionId))
        {
            _statusService.SetStatus($"Deleted composition: {comp.Name}");
        }
        else
        {
            _statusService.SetStatus("Cannot delete the last remaining composition");
        }
    }

    [RelayCommand]
    private void AddLayer(LayerType layerType)
        => TimelinePanel.AddLayerCommand.Execute(layerType);

    [RelayCommand]
    private void DuplicateLayer()
        => TimelinePanel.DuplicateSelectedLayerCommand.Execute(null);

    [RelayCommand]
    private void SplitLayerAtPlayhead()
        => TimelinePanel.SplitSelectedLayerCommand.Execute(null);

    [RelayCommand]
    private void DeleteLayer()
    {
        if (_session.SelectedLayer is null)
        {
            return;
        }

        TimelinePanel.RemoveSelectedLayerCommand.Execute(null);
    }

    [RelayCommand]
    private void TogglePlayback()
        => TimelinePanel.TogglePlayCommand.Execute(null);

    [RelayCommand]
    private void ToggleCheckerboard()
        => CompositionViewer.ShowCheckerboard = !CompositionViewer.ShowCheckerboard;

    [RelayCommand]
    private void ToggleSafeMargins()
        => CompositionViewer.ShowSafeMargins = !CompositionViewer.ShowSafeMargins;

    [RelayCommand]
    private void OpenExportDialog()
    {
        ExportDialog?.RefreshCompositionsFromSession();
        ExportDialogRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void AddToRenderQueue()
    {
        ExportDialog?.EnqueueActiveCompositionWithDefaults();
        ExportDialogRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ExecuteMenuAction(string actionName)
    {
        _statusService.SetStatus($"{actionName} — scheduled for an upcoming phase");
    }

    [RelayCommand]
    private void ResetWorkspaceLayout()
    {
        CustomLeftDrawerWidthPx = null;
        IsFullScreenPreview = false;
        ActiveWorkspacePreset = "Default";
        ActiveLeftTab = LeftTabMedia;
        IsLeftDrawerOpen = true;
        IsPropertiesPanelVisible = true;
        IsTimelinePanelVisible = true;
        TimelinePanel.IsGraphEditorVisible = false;
        WorkspaceLayoutResetRequested?.Invoke(this, EventArgs.Empty);
        WorkspaceLayoutChanged?.Invoke(this, EventArgs.Empty);
        _statusService.SetStatus("Workspace layout reset to Default");
    }

    private void RefreshWindowTitle()
    {
        var dirtyMarker = _session.IsDirty ? "*" : string.Empty;
        var compName = _session.ActiveComposition?.Name ?? "No Comp";
        ProjectNameDisplay = $"{_session.CurrentProject.Name}{dirtyMarker}";
        Title = $"MotCut — {_session.CurrentProject.Name}{dirtyMarker} — {compName}";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _statusService.StatusChanged -= OnStatusChanged;
        _session.ProjectStateChanged -= OnSessionTitleChanged;
        _session.ActiveCompositionChanged -= OnSessionTitleChanged;
        _session.DirtyStateChanged -= OnSessionTitleChanged;
        _undoRedo.HistoryChanged -= OnUndoRedoHistoryChanged;
        CompositionViewer.FullScreenToggleRequested -= OnFullScreenToggleRequested;
        CompositionViewer.PropertyChanged -= OnCompositionViewerPropertyChanged;
        TimelinePanel.PropertyChanged -= OnTimelinePanelPropertyChanged;

        if (_renderQueue is not null)
        {
            _renderQueue.QueueChanged -= OnRenderQueueChanged;
            _renderQueue.JobProgressChanged -= OnRenderJobProgressChanged;
        }
    }
}
