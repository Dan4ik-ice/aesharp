using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly IProjectSessionService _session;
    private readonly IUndoRedoService _undoRedo;
    private readonly IStudioStatusService _statusService;
    private readonly IFileDialogService _fileDialog;
    private readonly ICompositionDialogService _compositionDialog;

    [ObservableProperty]
    private string _title = "Motion Studio — Untitled Project — Main Comp";

    [ObservableProperty]
    private bool _isProjectPanelVisible = true;

    [ObservableProperty]
    private bool _isPropertiesPanelVisible = true;

    [ObservableProperty]
    private bool _isEffectsPanelVisible = true;

    [ObservableProperty]
    private bool _isTimelinePanelVisible = true;

    [ObservableProperty]
    private EditorToolItem _activeTool;

    public ProjectPanelViewModel ProjectPanel { get; }
    public CompositionViewerViewModel CompositionViewer { get; }
    public TimelinePanelViewModel TimelinePanel { get; }
    public PropertiesPanelViewModel PropertiesPanel { get; }
    public EffectsPanelViewModel EffectsPanel { get; }

    public ObservableCollection<EditorToolItem> Tools { get; }

    public string StatusMessage => _statusService.StatusMessage;
    public string ActiveCompositionSummary => _statusService.ActiveCompositionSummary;
    public bool CanUndo => _undoRedo.CanUndo;
    public bool CanRedo => _undoRedo.CanRedo;
    public string UndoTooltip => _undoRedo.CanUndo ? $"Undo {_undoRedo.NextUndoDescription} (Ctrl+Z)" : "Undo (Ctrl+Z)";
    public string RedoTooltip => _undoRedo.CanRedo ? $"Redo {_undoRedo.NextRedoDescription} (Ctrl+Y)" : "Redo (Ctrl+Y)";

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
        EffectsPanelViewModel effectsPanel)
    {
        _session = session;
        _undoRedo = undoRedo;
        _statusService = statusService;
        _fileDialog = fileDialog;
        _compositionDialog = compositionDialog;

        ProjectPanel = projectPanel;
        CompositionViewer = compositionViewer;
        TimelinePanel = timelinePanel;
        PropertiesPanel = propertiesPanel;
        EffectsPanel = effectsPanel;

        Tools =
        [
            new EditorToolItem { Id = "select", Name = "Selection Tool", Shortcut = "V", IconKey = "IconSelectTool", IsSelected = true },
            new EditorToolItem { Id = "hand", Name = "Hand Tool", Shortcut = "H", IconKey = "IconHandTool" },
            new EditorToolItem { Id = "zoom", Name = "Zoom Tool", Shortcut = "Z", IconKey = "IconZoomTool" },
            new EditorToolItem { Id = "rotate", Name = "Rotation Tool", Shortcut = "W", IconKey = "IconRotateTool" },
            new EditorToolItem { Id = "anchor", Name = "Pan Behind (Anchor)", Shortcut = "Y", IconKey = "IconAnchorTool" },
            new EditorToolItem { Id = "pen", Name = "Pen / Mask Tool", Shortcut = "G", IconKey = "IconPenTool" },
            new EditorToolItem { Id = "shape", Name = "Shape Tool", Shortcut = "Q", IconKey = "IconShapeTool" },
            new EditorToolItem { Id = "type", Name = "Horizontal Type Tool", Shortcut = "T", IconKey = "IconTypeTool" }
        ];
        _activeTool = Tools[0];

        _statusService.StatusChanged += (_, _) => UiThread.Run(() =>
        {
            OnPropertyChanged(nameof(StatusMessage));
            OnPropertyChanged(nameof(ActiveCompositionSummary));
        });

        _session.ProjectStateChanged += (_, _) => UiThread.Run(RefreshWindowTitle);
        _session.ActiveCompositionChanged += (_, _) => UiThread.Run(RefreshWindowTitle);
        _session.DirtyStateChanged += (_, _) => UiThread.Run(RefreshWindowTitle);

        _undoRedo.HistoryChanged += (_, _) => UiThread.Run(() =>
        {
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(CanRedo));
            OnPropertyChanged(nameof(UndoTooltip));
            OnPropertyChanged(nameof(RedoTooltip));
            UndoCommand.NotifyCanExecuteChanged();
            RedoCommand.NotifyCanExecuteChanged();
        });

        RefreshWindowTitle();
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
        _statusService.SetStatus($"Active tool: {tool.Name} ({tool.Shortcut})");
    }

    [RelayCommand]
    private void NewProject()
    {
        _session.CreateNewProject();
        _statusService.SetStatus("Created new Motion Studio project");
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
    private void ExecuteMenuAction(string actionName)
    {
        _statusService.SetStatus($"{actionName} — UI placeholder (planned for later phase)");
    }

    [RelayCommand]
    private void ResetWorkspaceLayout()
    {
        IsProjectPanelVisible = true;
        IsPropertiesPanelVisible = true;
        IsEffectsPanelVisible = true;
        IsTimelinePanelVisible = true;
        _statusService.SetStatus("Workspace layout reset to Default");
    }

    private void RefreshWindowTitle()
    {
        var dirtyMarker = _session.IsDirty ? "*" : string.Empty;
        var compName = _session.ActiveComposition?.Name ?? "No Comp";
        Title = $"Motion Studio — {_session.CurrentProject.Name}{dirtyMarker} — {compName}";
    }
}
