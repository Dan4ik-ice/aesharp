using MotionStudio.Application.Commands;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;
using MotionStudio.Domain.Media;

namespace MotionStudio.Application.Services;

public sealed class ProjectSessionService : IProjectSessionService, IDisposable
{
    private readonly IUndoRedoService _undoRedo;
    private readonly IProjectSerializer _serializer;
    private readonly IEffectRegistry _effectRegistry;
    private readonly IMediaImportService? _mediaImport;
    private readonly IMediaFrameDecoder? _frameDecoder;
    private readonly IAudioPlaybackEngine? _audioEngine;
    private readonly IMediaDiagnosticsLogger? _logger;
    private readonly SemaphoreSlim _importGate = new(1, 1);
    private readonly List<(AnimatedPropertyType PropertyType, Keyframe Keyframe)> _keyframeClipboard = [];

    private Project _currentProject;
    private Guid? _selectedLayerId;
    private bool _isDirty;

    public Project CurrentProject => _currentProject;
    public Composition? ActiveComposition => _currentProject.GetActiveComposition();
    public Layer? SelectedLayer => _selectedLayerId.HasValue
        ? ActiveComposition?.FindLayer(_selectedLayerId.Value)
        : null;
    public IEffectRegistry EffectRegistry => _effectRegistry;
    public bool IsDirty => _isDirty;

    public event EventHandler? ProjectStateChanged;
    public event EventHandler? ActiveCompositionChanged;
    public event EventHandler? LayersChanged;
    public event EventHandler? SelectedLayerChanged;
    public event EventHandler? DirtyStateChanged;
    public event EventHandler? AnimationChanged;
    public event EventHandler? EffectsChanged;

    public ProjectSessionService(
        IUndoRedoService undoRedo,
        IProjectSerializer serializer,
        IMediaImportService? mediaImport = null,
        IMediaFrameDecoder? frameDecoder = null,
        IAudioPlaybackEngine? audioEngine = null,
        IMediaDiagnosticsLogger? logger = null,
        IEffectRegistry? effectRegistry = null)
    {
        _undoRedo = undoRedo;
        _serializer = serializer;
        _effectRegistry = effectRegistry ?? new EffectRegistry();
        _mediaImport = mediaImport;
        _frameDecoder = frameDecoder;
        _audioEngine = audioEngine;
        _logger = logger;

        _currentProject = Project.CreateDefault();
        _selectedLayerId = ActiveComposition?.Layers.FirstOrDefault()?.LayerId;
        SyncAudioEngine();
    }

    public void CreateNewProject(string name = "Untitled Project")
    {
        _undoRedo.Clear();
        _frameDecoder?.ClearCache();
        _currentProject = Project.CreateDefault(name);
        _selectedLayerId = ActiveComposition?.Layers.FirstOrDefault()?.LayerId;
        SetDirty(false);
        RaiseAllStateChanged();
    }

    public async Task<OperationResult> OpenProjectAsync(string filePath, CancellationToken cancellationToken = default)
    {
        // Do NOT use ConfigureAwait(false): mutating _currentProject and raising UI-bound events must stay on the caller's UI context.
        var result = await _serializer.LoadFromFileAsync(filePath, cancellationToken);
        if (!result.IsSuccess || result.Project is null)
        {
            return OperationResult.Fail(result.ErrorMessage ?? "Failed to open project.");
        }

        _undoRedo.Clear();
        _frameDecoder?.ClearCache();
        _currentProject = result.Project;
        _selectedLayerId = ActiveComposition?.Layers.FirstOrDefault()?.LayerId;
        SetDirty(false);
        RaiseAllStateChanged();
        return OperationResult.Ok();
    }

    public Task<OperationResult> SaveProjectAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_currentProject.FilePath))
        {
            return Task.FromResult(OperationResult.Fail("Project has no file path assigned. Use Save As."));
        }

        return SaveProjectAsAsync(_currentProject.FilePath, cancellationToken);
    }

    public async Task<OperationResult> SaveProjectAsAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return OperationResult.Fail("File path cannot be empty.");
        }

        try
        {
            // Keep UI SynchronizationContext so ProjectStateChanged fires on the UI thread.
            await _serializer.SaveToFileAsync(_currentProject, filePath, cancellationToken);
            _currentProject.FilePath = filePath;
            SetDirty(false);
            ProjectStateChanged?.Invoke(this, EventArgs.Empty);
            return OperationResult.Ok();
        }
        catch (Exception ex)
        {
            return OperationResult.Fail($"Failed to save project: {ex.Message}");
        }
    }

    public void RenameProject(string name)
    {
        _currentProject.Rename(name);
        SetDirty(true);
        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public Composition CreateComposition(
        string name,
        int width = 1920,
        int height = 1080,
        double frameRate = 29.97,
        TimeSpan? duration = null)
    {
        var comp = new Composition(Guid.NewGuid(), name, width, height, frameRate, duration);
        _currentProject.AddComposition(comp);
        _currentProject.ActiveCompositionId = comp.CompositionId;
        _selectedLayerId = null;

        SetDirty(true);
        SyncAudioEngine();
        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        ActiveCompositionChanged?.Invoke(this, EventArgs.Empty);
        LayersChanged?.Invoke(this, EventArgs.Empty);
        SelectedLayerChanged?.Invoke(this, EventArgs.Empty);
        return comp;
    }

    public void RenameComposition(Guid compositionId, string name)
    {
        var comp = _currentProject.Compositions.FirstOrDefault(c => c.CompositionId == compositionId)
            ?? throw new DomainValidationException("Composition not found.", nameof(compositionId));

        comp.Rename(name);
        _currentProject.SyncCompositionProjectItem(comp);
        SetDirty(true);
        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        if (ActiveComposition?.CompositionId == compositionId)
        {
            ActiveCompositionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool DeleteComposition(Guid compositionId)
    {
        if (_currentProject.Compositions.Count <= 1)
        {
            return false;
        }

        var wasActive = ActiveComposition?.CompositionId == compositionId;
        if (!_currentProject.RemoveComposition(compositionId))
        {
            return false;
        }

        _undoRedo.Clear();
        if (wasActive)
        {
            _selectedLayerId = ActiveComposition?.Layers.FirstOrDefault()?.LayerId;
        }

        SetDirty(true);
        RaiseAllStateChanged();
        return true;
    }

    public void UpdateCompositionSettings(
        Guid compositionId,
        string name,
        int width,
        int height,
        double frameRate,
        TimeSpan duration)
    {
        var comp = _currentProject.Compositions.FirstOrDefault(c => c.CompositionId == compositionId)
            ?? throw new DomainValidationException("Composition not found.", nameof(compositionId));

        comp.UpdateSettings(name, width, height, frameRate, duration);
        _currentProject.SyncCompositionProjectItem(comp);
        SetDirty(true);

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        if (ActiveComposition?.CompositionId == compositionId)
        {
            ActiveCompositionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SelectComposition(Guid compositionId)
    {
        var comp = _currentProject.Compositions.FirstOrDefault(c => c.CompositionId == compositionId);
        if (comp is null || _currentProject.ActiveCompositionId == compositionId)
        {
            return;
        }

        _currentProject.ActiveCompositionId = compositionId;
        _selectedLayerId = comp.Layers.FirstOrDefault()?.LayerId;
        SyncAudioEngine();
        ActiveCompositionChanged?.Invoke(this, EventArgs.Empty);
        LayersChanged?.Invoke(this, EventArgs.Empty);
        SelectedLayerChanged?.Invoke(this, EventArgs.Empty);
    }

    public Layer AddLayer(
        LayerType layerType,
        string? name = null,
        Transform? initialTransform = null,
        Guid? sourceItemId = null,
        string? labelColorHex = null,
        Guid? mediaAssetId = null,
        TimeSpan? duration = null)
    {
        var comp = RequireActiveComposition();
        var defaultName = string.IsNullOrWhiteSpace(name)
            ? GenerateDefaultLayerName(comp, layerType)
            : name;

        var layer = new Layer(
            Guid.NewGuid(),
            defaultName,
            layerType,
            initialTransform ?? Transform.CreateDefault(comp.Width, comp.Height),
            TimeSpan.Zero,
            duration ?? comp.Duration,
            sourceItemId: sourceItemId,
            labelColorHex: labelColorHex,
            mediaAssetId: mediaAssetId);

        var cmd = new AddLayerCommand(comp, layer, 0, OnLayerMutationApplied);
        _undoRedo.Execute(cmd);
        return layer;
    }

    public Layer AddTextLayer(
        string? text = null,
        TextStyle? style = null,
        TimeSpan? startTime = null,
        string? name = null)
    {
        var comp = RequireActiveComposition();
        var defaultName = string.IsNullOrWhiteSpace(name)
            ? GenerateDefaultLayerName(comp, LayerType.Text)
            : name.Trim();

        var clampedStartSec = startTime.HasValue && double.IsFinite(startTime.Value.TotalSeconds)
            ? Math.Clamp(startTime.Value.TotalSeconds, 0.0, Math.Max(0.0, comp.Duration.TotalSeconds - 0.1))
            : 0.0;
        var remainingSec = Math.Max(0.25, comp.Duration.TotalSeconds - clampedStartSec);

        var layer = new Layer(
            Guid.NewGuid(),
            defaultName,
            LayerType.Text,
            Transform.CreateDefault(comp.Width, comp.Height),
            TimeSpan.FromSeconds(clampedStartSec),
            TimeSpan.FromSeconds(remainingSec),
            textContent: string.IsNullOrEmpty(text) ? "Motion Studio" : text,
            textStyle: (style ?? TextStyle.Default).Validate());

        var cmd = new AddLayerCommand(comp, layer, 0, OnLayerMutationApplied);
        _undoRedo.Execute(cmd);
        return layer;
    }

    public Layer? AddEffectLayer(
        string effectTypeId,
        TimeSpan? startTime = null,
        TimeSpan? duration = null,
        string? name = null)
    {
        var comp = ActiveComposition;
        if (comp is null || string.IsNullOrWhiteSpace(effectTypeId))
        {
            return null;
        }

        var instance = _effectRegistry.CreateInstance(effectTypeId);
        if (instance is null)
        {
            return null;
        }

        var compDurationSec = Math.Max(0.25, comp.Duration.TotalSeconds);
        var clampedStartSec = startTime.HasValue && double.IsFinite(startTime.Value.TotalSeconds)
            ? Math.Clamp(startTime.Value.TotalSeconds, 0.0, Math.Max(0.0, compDurationSec - 0.1))
            : 0.0;
        var remainingSec = Math.Max(0.25, compDurationSec - clampedStartSec);
        var defaultDurationSec = duration.HasValue && double.IsFinite(duration.Value.TotalSeconds) && duration.Value.TotalSeconds > 0
            ? Math.Clamp(duration.Value.TotalSeconds, 0.1, remainingSec)
            : Math.Clamp(Math.Min(4.0, remainingSec), 0.25, remainingSec);

        var layerName = string.IsNullOrWhiteSpace(name)
            ? $"Fx: {instance.DisplayName}"
            : name.Trim();

        var layer = new Layer(
            Guid.NewGuid(),
            layerName,
            LayerType.Effect,
            Transform.CreateDefault(comp.Width, comp.Height),
            TimeSpan.FromSeconds(clampedStartSec),
            TimeSpan.FromSeconds(defaultDurationSec),
            effects: [instance]);

        var cmd = new AddLayerCommand(comp, layer, 0, OnLayerMutationApplied);
        _undoRedo.Execute(cmd);
        EffectsChanged?.Invoke(this, EventArgs.Empty);
        return layer;
    }

    public ProjectItem AddProjectAsset(string name, ProjectItemKind kind)
    {
        if (!CanDropProjectItem(kind))
        {
            throw new DomainValidationException($"Unsupported asset kind '{kind}' in current phase.", nameof(kind));
        }

        var details = kind switch
        {
            ProjectItemKind.Solid => $"{ActiveComposition?.Width ?? 1920}×{ActiveComposition?.Height ?? 1080} · Solid",
            ProjectItemKind.Text => "Text Layer",
            ProjectItemKind.Shape => "Shape Layer",
            _ => kind.ToString()
        };

        var item = _currentProject.AddAssetItem(name, kind, details);
        SetDirty(true);
        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        return item;
    }

    public bool CanDropProjectItem(ProjectItemKind kind)
        => kind is ProjectItemKind.Solid or ProjectItemKind.Text or ProjectItemKind.Shape or ProjectItemKind.Image or ProjectItemKind.Footage or ProjectItemKind.Audio;

    public ProjectItem? FindProjectItem(Guid projectItemId)
        => projectItemId == Guid.Empty ? null : FindProjectItem(_currentProject.ProjectItems, projectItemId);

    public Layer? AddLayerFromProjectItem(Guid projectItemId, double compX, double compY)
    {
        var comp = ActiveComposition;
        if (comp is null)
        {
            return null;
        }

        var item = FindProjectItem(_currentProject.ProjectItems, projectItemId);
        if (item is null)
        {
            return null;
        }

        if (item.MediaAssetId.HasValue)
        {
            return AddMediaLayer(item.MediaAssetId.Value, compX, compY);
        }

        if (item.Kind is not (ProjectItemKind.Solid or ProjectItemKind.Text or ProjectItemKind.Shape))
        {
            return null;
        }

        var layerType = item.Kind switch
        {
            ProjectItemKind.Solid => LayerType.Solid,
            ProjectItemKind.Text => LayerType.Text,
            ProjectItemKind.Shape => LayerType.Shape,
            _ => throw new InvalidOperationException($"Unsupported item kind {item.Kind}")
        };

        var clampedX = Math.Clamp(compX, 0.0, comp.Width);
        var clampedY = Math.Clamp(compY, 0.0, comp.Height);
        var transform = Transform.CreateDefault(comp.Width, comp.Height) with
        {
            PositionX = clampedX,
            PositionY = clampedY
        };

        return AddLayer(layerType, item.Name, transform, item.ItemId);
    }

    public Layer? AddMediaLayer(Guid mediaAssetId, double? compX = null, double? compY = null)
    {
        var comp = ActiveComposition;
        var asset = _currentProject.FindMediaAsset(mediaAssetId);
        if (comp is null || asset is null)
        {
            return null;
        }

        var layerType = asset.MediaType switch
        {
            MediaType.Image => LayerType.Image,
            MediaType.Video => LayerType.Video,
            MediaType.Audio => LayerType.Audio,
            _ => LayerType.Image
        };

        var posX = compX.HasValue ? Math.Clamp(compX.Value, 0.0, comp.Width) : comp.Width / 2.0;
        var posY = compY.HasValue ? Math.Clamp(compY.Value, 0.0, comp.Height) : comp.Height / 2.0;
        var transform = Transform.CreateDefault(comp.Width, comp.Height) with
        {
            PositionX = posX,
            PositionY = posY
        };

        var duration = asset.Duration.HasValue && asset.Duration.Value > TimeSpan.Zero
            ? asset.Duration.Value
            : comp.Duration;

        return AddLayer(layerType, asset.FileName, transform, mediaAssetId: asset.AssetId, duration: duration);
    }

    public async Task<IReadOnlyList<MediaImportOutcome>> ImportMediaAsync(
        IEnumerable<string> filePaths,
        IProgress<(int Completed, int Total, string CurrentFile)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_mediaImport is null)
        {
            return filePaths.Select(p => new MediaImportOutcome(false, false, null, "Media import service is not registered.")).ToList();
        }

        var pathList = filePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (pathList.Count == 0)
        {
            return [];
        }

        // Serialize concurrent import calls and DO NOT use ConfigureAwait(false) so _currentProject mutation
        // and ProjectStateChanged UI notifications always execute on the caller's SynchronizationContext (UI thread).
        await _importGate.WaitAsync(cancellationToken);
        try
        {
            var outcomes = await _mediaImport.ImportManyAsync(_currentProject, pathList, progress, cancellationToken);
            var finalOutcomes = new List<MediaImportOutcome>(outcomes.Count);
            var importedAny = false;

            foreach (var outcome in outcomes)
            {
                if (outcome.IsSuccess && outcome.Asset is not null)
                {
                    var alreadyExists = _currentProject.FindMediaAssetByPath(outcome.Asset.FilePath);
                    if (alreadyExists is not null)
                    {
                        finalOutcomes.Add(new MediaImportOutcome(
                            false,
                            true,
                            alreadyExists,
                            $"Duplicate import skipped: '{alreadyExists.FileName}' is already in the project."));
                        continue;
                    }

                    try
                    {
                        _currentProject.AddMediaAsset(outcome.Asset);
                        importedAny = true;
                        finalOutcomes.Add(outcome);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError("ProjectSession", $"Failed to register imported asset '{outcome.Asset.FilePath}'.", ex);
                        finalOutcomes.Add(new MediaImportOutcome(false, false, null, $"Could not add '{outcome.Asset.FileName}': {ex.Message}"));
                    }
                }
                else
                {
                    finalOutcomes.Add(outcome);
                }
            }

            if (importedAny)
            {
                SetDirty(true);
                ProjectStateChanged?.Invoke(this, EventArgs.Empty);
            }

            return finalOutcomes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError("ProjectSession", "Unexpected exception in ImportMediaAsync.", ex);
            return pathList
                .Select(p => new MediaImportOutcome(false, false, null, $"Import failed: {ex.Message}"))
                .ToList();
        }
        finally
        {
            _importGate.Release();
        }
    }

    public void RenameProjectItem(Guid itemId, string newName)
    {
        var item = FindProjectItem(_currentProject.ProjectItems, itemId);
        if (item is null || item.Kind == ProjectItemKind.Folder)
        {
            return;
        }

        var trimmed = DomainValidation.RequireNonEmptyName(newName, nameof(newName));
        if (item.CompositionId.HasValue)
        {
            RenameComposition(item.CompositionId.Value, trimmed);
            return;
        }

        if (item.MediaAssetId.HasValue)
        {
            var asset = _currentProject.FindMediaAsset(item.MediaAssetId.Value);
            if (asset is not null)
            {
                asset.Rename(trimmed);
                _currentProject.SyncMediaProjectItem(asset);
                SetDirty(true);
                ProjectStateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
        }

        item.Rename(trimmed);
        SetDirty(true);
        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool RemoveProjectItem(Guid itemId)
    {
        var item = FindProjectItem(_currentProject.ProjectItems, itemId);
        if (item is null || item.Kind == ProjectItemKind.Folder)
        {
            return false;
        }

        if (item.CompositionId.HasValue)
        {
            return DeleteComposition(item.CompositionId.Value);
        }

        var mediaId = item.MediaAssetId;
        if (!_currentProject.RemoveProjectItemById(itemId))
        {
            return false;
        }

        if (mediaId.HasValue)
        {
            _frameDecoder?.EvictAsset(mediaId.Value);
        }

        SetDirty(true);
        SyncAudioEngine();
        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void RefreshMediaStates()
    {
        _currentProject.RefreshMissingMediaStates();
        SyncAudioEngine();
        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        LayersChanged?.Invoke(this, EventArgs.Empty);
    }

    private static ProjectItem? FindProjectItem(IEnumerable<ProjectItem> items, Guid itemId)
    {
        foreach (var item in items)
        {
            if (item.ItemId == itemId)
            {
                return item;
            }

            var nested = FindProjectItem(item.Children, itemId);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    public bool RemoveLayer(Guid layerId)
    {
        var comp = RequireActiveComposition();
        var index = comp.IndexOfLayer(layerId);
        if (index < 0)
        {
            return false;
        }

        var layer = comp.Layers[index];
        if (layer.IsLocked)
        {
            return false;
        }

        var cmd = new RemoveLayerCommand(comp, layer, index, OnLayerMutationApplied);
        _undoRedo.Execute(cmd);
        return true;
    }

    public void RenameLayer(Guid layerId, string newName)
    {
        var comp = RequireActiveComposition();
        var layer = comp.FindLayer(layerId)
            ?? throw new DomainValidationException("Layer not found.", nameof(layerId));
        if (layer.IsLocked)
        {
            return;
        }

        var trimmed = DomainValidation.RequireNonEmptyName(newName, nameof(newName));
        if (string.Equals(layer.Name, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        var cmd = new RenameLayerCommand(layer, trimmed, OnVisualLayerMutationApplied);
        _undoRedo.Execute(cmd);
    }

    public Layer? DuplicateLayer(Guid layerId)
    {
        var comp = RequireActiveComposition();
        var index = comp.IndexOfLayer(layerId);
        if (index < 0)
        {
            return null;
        }

        var source = comp.Layers[index];
        var copy = source.Duplicate();
        var cmd = new AddLayerCommand(comp, copy, index, OnLayerMutationApplied);
        _undoRedo.Execute(cmd);
        return copy;
    }

    public Layer? SplitLayerAtTime(Guid layerId, TimeSpan splitTime)
    {
        var comp = ActiveComposition;
        if (comp is null)
        {
            return null;
        }

        var index = comp.IndexOfLayer(layerId);
        if (index < 0)
        {
            return null;
        }

        var source = comp.Layers[index];
        if (source.IsLocked)
        {
            return null;
        }

        var minSegment = TimeSpan.FromSeconds(0.05);
        var originalStart = source.StartTime;
        var originalDuration = source.Duration;
        var originalEnd = originalStart + originalDuration;

        if (splitTime <= originalStart + minSegment || splitTime >= originalEnd - minSegment)
        {
            return null;
        }

        var leftDuration = splitTime - originalStart;
        var rightDuration = originalEnd - splitTime;

        var rightSegment = source.Duplicate();
        rightSegment.Rename($"{source.Name} (Part 2)");
        rightSegment.SetTiming(splitTime, rightDuration);

        var cmd = new SplitLayerCommand(
            comp,
            source,
            rightSegment,
            index,
            originalStart,
            originalDuration,
            leftDuration,
            OnLayerMutationApplied);
        _undoRedo.Execute(cmd);
        return rightSegment;
    }

    public void SelectLayer(Guid? layerId)
    {
        var comp = ActiveComposition;
        Guid? resolved = layerId.HasValue && comp?.FindLayer(layerId.Value) is not null
            ? layerId
            : null;

        if (_selectedLayerId == resolved)
        {
            return;
        }

        _selectedLayerId = resolved;
        SelectedLayerChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool ReorderLayer(Guid layerId, int targetIndex)
    {
        var comp = RequireActiveComposition();
        var currentIndex = comp.IndexOfLayer(layerId);
        if (currentIndex < 0 || comp.Layers[currentIndex].IsLocked)
        {
            return false;
        }

        var clampedTarget = Math.Clamp(targetIndex, 0, comp.Layers.Count - 1);
        if (currentIndex == clampedTarget)
        {
            return false;
        }

        var cmd = new ReorderLayerCommand(comp, layerId, currentIndex, clampedTarget, OnLayerMutationApplied);
        _undoRedo.Execute(cmd);
        return true;
    }

    public void SetLayerVisibility(Guid layerId, bool isVisible)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsVisible == isVisible)
        {
            return;
        }

        _undoRedo.Execute(new SetLayerVisibilityCommand(layer, isVisible, OnLayerMutationApplied));
    }

    public void SetLayerLocked(Guid layerId, bool isLocked)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked == isLocked)
        {
            return;
        }

        _undoRedo.Execute(new SetLayerLockCommand(layer, isLocked, OnVisualLayerMutationApplied));
    }

    public void SetLayerOpacity(Guid layerId, double opacity)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return;
        }

        var clamped = DomainValidation.ValidateOpacity(opacity);
        if (Math.Abs(layer.Opacity - clamped) <= 0.0001)
        {
            return;
        }

        var affectsAudio = layer.LayerType is LayerType.Audio or LayerType.Video;
        _undoRedo.Execute(new SetLayerOpacityCommand(
            layer,
            clamped,
            affectsAudio ? OnLayerMutationApplied : OnVisualLayerMutationApplied));
    }

    public void UpdateLayerTransform(Guid layerId, Transform newTransform)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return;
        }

        var validated = newTransform.Validate();
        if (Equals(layer.Transform, validated))
        {
            return;
        }

        _undoRedo.Execute(new UpdateLayerTransformCommand(layer, validated, OnVisualLayerMutationApplied));
    }

    public void PreviewLayerTransform(Guid layerId, Transform previewTransform)
    {
        var comp = ActiveComposition;
        var layer = comp?.FindLayer(layerId);
        if (layer is null || layer.IsLocked)
        {
            return;
        }

        var validated = previewTransform.Validate();
        if (Equals(layer.Transform, validated))
        {
            return;
        }

        layer.SetTransform(validated);
        _currentProject.TouchModified();
        SetDirty(true);
        SelectedLayerChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CommitLayerTransform(Guid layerId, Transform initialTransform, Transform finalTransform)
    {
        var comp = ActiveComposition;
        var layer = comp?.FindLayer(layerId);
        if (layer is null || layer.IsLocked)
        {
            return;
        }

        var validInitial = initialTransform.Validate();
        var validFinal = finalTransform.Validate();
        if (Equals(validInitial, validFinal))
        {
            layer.SetTransform(validInitial);
            SelectedLayerChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        layer.SetTransform(validInitial);
        _undoRedo.Execute(new UpdateLayerTransformCommand(layer, validFinal, OnVisualLayerMutationApplied));
    }

    public void SetLayerText(Guid layerId, string text)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked || layer.LayerType != LayerType.Text)
        {
            return;
        }

        var normalized = text ?? string.Empty;
        if (string.Equals(layer.TextContent ?? string.Empty, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _undoRedo.Execute(new SetLayerTextCommand(layer, normalized, OnLayerContentMutationApplied));
    }

    public void UpdateLayerTextStyle(Guid layerId, TextStyle newStyle, string? description = null)
    {
        ArgumentNullException.ThrowIfNull(newStyle);
        var layer = RequireLayer(layerId);
        if (layer.IsLocked || layer.LayerType != LayerType.Text)
        {
            return;
        }

        var validated = newStyle.Validate();
        if (Equals(layer.TextStyle, validated))
        {
            return;
        }

        _undoRedo.Execute(new UpdateLayerTextStyleCommand(
            layer,
            validated,
            description ?? $"Update Text Style ({layer.Name})",
            OnLayerContentMutationApplied));
    }

    public void UpdateLayerTiming(Guid layerId, TimeSpan newStartTime, TimeSpan newDuration)
    {
        var comp = RequireActiveComposition();
        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return;
        }

        var (clampedStart, clampedDuration) = ClampTimingToComposition(comp, newStartTime, newDuration);
        if (Math.Abs((layer.StartTime - clampedStart).TotalSeconds) < 0.0005 &&
            Math.Abs((layer.Duration - clampedDuration).TotalSeconds) < 0.0005)
        {
            return;
        }

        _undoRedo.Execute(new UpdateLayerTimingCommand(layer, clampedStart, clampedDuration, OnLayerMutationApplied));
    }

    public void PreviewLayerTiming(Guid layerId, TimeSpan previewStartTime, TimeSpan previewDuration)
    {
        var comp = ActiveComposition;
        var layer = comp?.FindLayer(layerId);
        if (comp is null || layer is null || layer.IsLocked)
        {
            return;
        }

        var (clampedStart, clampedDuration) = ClampTimingToComposition(comp, previewStartTime, previewDuration);
        if (Math.Abs((layer.StartTime - clampedStart).TotalSeconds) < 0.0005 &&
            Math.Abs((layer.Duration - clampedDuration).TotalSeconds) < 0.0005)
        {
            return;
        }

        layer.SetTiming(clampedStart, clampedDuration);
        _currentProject.TouchModified();
        SetDirty(true);
        if (layer.LayerType == LayerType.Audio)
        {
            SyncAudioEngine();
        }
        LayersChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CommitLayerTiming(
        Guid layerId,
        TimeSpan initialStartTime,
        TimeSpan initialDuration,
        TimeSpan finalStartTime,
        TimeSpan finalDuration)
    {
        var comp = ActiveComposition;
        var layer = comp?.FindLayer(layerId);
        if (comp is null || layer is null || layer.IsLocked)
        {
            return;
        }

        var (validInitStart, validInitDur) = ClampTimingToComposition(comp, initialStartTime, initialDuration);
        var (validFinalStart, validFinalDur) = ClampTimingToComposition(comp, finalStartTime, finalDuration);

        if (Math.Abs((validInitStart - validFinalStart).TotalSeconds) < 0.0005 &&
            Math.Abs((validInitDur - validFinalDur).TotalSeconds) < 0.0005)
        {
            layer.SetTiming(validInitStart, validInitDur);
            LayersChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        layer.SetTiming(validInitStart, validInitDur);
        _undoRedo.Execute(new UpdateLayerTimingCommand(layer, validFinalStart, validFinalDur, OnLayerMutationApplied));
    }

    public void CommitLayerTimingAndReorder(
        Guid layerId,
        TimeSpan initialStartTime,
        TimeSpan initialDuration,
        TimeSpan finalStartTime,
        TimeSpan finalDuration,
        int targetIndex)
    {
        var comp = ActiveComposition;
        var currentIndex = comp?.IndexOfLayer(layerId) ?? -1;
        if (comp is null || currentIndex < 0)
        {
            return;
        }

        var layer = comp.Layers[currentIndex];
        if (layer.IsLocked)
        {
            return;
        }

        var (validInitStart, validInitDur) = ClampTimingToComposition(comp, initialStartTime, initialDuration);
        var (validFinalStart, validFinalDur) = ClampTimingToComposition(comp, finalStartTime, finalDuration);
        var clampedTarget = Math.Clamp(targetIndex, 0, comp.Layers.Count - 1);

        var timingChanged =
            Math.Abs((validInitStart - validFinalStart).TotalSeconds) >= 0.0005 ||
            Math.Abs((validInitDur - validFinalDur).TotalSeconds) >= 0.0005;
        var orderChanged = clampedTarget != currentIndex;

        if (!timingChanged && !orderChanged)
        {
            layer.SetTiming(validInitStart, validInitDur);
            LayersChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!orderChanged)
        {
            layer.SetTiming(validInitStart, validInitDur);
            _undoRedo.Execute(new UpdateLayerTimingCommand(layer, validFinalStart, validFinalDur, OnLayerMutationApplied));
            return;
        }

        if (!timingChanged)
        {
            layer.SetTiming(validInitStart, validInitDur);
            _undoRedo.Execute(new ReorderLayerCommand(comp, layerId, currentIndex, clampedTarget, OnLayerMutationApplied));
            return;
        }

        layer.SetTiming(validInitStart, validInitDur);
        _undoRedo.Execute(new MoveAndReorderLayerCommand(
            comp,
            layer,
            currentIndex,
            clampedTarget,
            validInitStart,
            validInitDur,
            validFinalStart,
            validFinalDur,
            OnLayerMutationApplied));
    }

    private static (TimeSpan Start, TimeSpan Duration) ClampTimingToComposition(
        Composition comp,
        TimeSpan rawStart,
        TimeSpan rawDuration)
    {
        var compSec = Math.Max(0.2, comp.Duration.TotalSeconds);
        const double minDurSec = 0.1;
        var startSec = double.IsFinite(rawStart.TotalSeconds)
            ? Math.Clamp(rawStart.TotalSeconds, 0.0, Math.Max(0.0, compSec - minDurSec))
            : 0.0;
        var maxDurSec = Math.Max(minDurSec, compSec - startSec);
        var durSec = double.IsFinite(rawDuration.TotalSeconds)
            ? Math.Clamp(rawDuration.TotalSeconds, minDurSec, maxDurSec)
            : minDurSec;
        return (TimeSpan.FromSeconds(startSec), TimeSpan.FromSeconds(durSec));
    }

    public void UpdateLayerCrop(Guid layerId, CropRect newCrop, CropAspectPreset? aspectPreset = null)
    {
        ArgumentNullException.ThrowIfNull(newCrop);
        var layer = RequireLayer(layerId);
        if (layer.IsLocked || layer.LayerType is not (LayerType.Image or LayerType.Video))
        {
            return;
        }

        var validated = newCrop.Validate();
        var targetPreset = aspectPreset ?? layer.CropAspectPreset;
        if (Equals(layer.Crop, validated) && layer.CropAspectPreset == targetPreset)
        {
            return;
        }

        _undoRedo.Execute(new UpdateLayerCropCommand(layer, validated, targetPreset, OnVisualLayerMutationApplied));
    }

    public void ResetLayerCrop(Guid layerId)
    {
        UpdateLayerCrop(layerId, CropRect.Full, CropAspectPreset.Original);
    }

    private void OnLayerContentMutationApplied(Guid? preferredSelectedLayerId)
    {
        _currentProject.TouchModified();
        SetDirty(true);
        if (preferredSelectedLayerId.HasValue && ActiveComposition?.FindLayer(preferredSelectedLayerId.Value) is not null)
        {
            _selectedLayerId = preferredSelectedLayerId;
        }
        LayersChanged?.Invoke(this, EventArgs.Empty);
        SelectedLayerChanged?.Invoke(this, EventArgs.Empty);
    }

    public Keyframe AddOrUpdateKeyframe(
        Guid layerId,
        AnimatedPropertyType propertyType,
        long frame,
        double value,
        KeyframeInterpolation interpolation = KeyframeInterpolation.Linear)
    {
        var layer = RequireLayer(layerId);
        var cmd = new AddOrUpdateKeyframeCommand(layer, propertyType, frame, value, interpolation, OnAnimationMutationApplied);
        _undoRedo.Execute(cmd);
        return layer.GetAnimatedProperty(propertyType)!.FindKeyframeAtFrame(frame)!;
    }

    public bool RemoveKeyframe(Guid layerId, AnimatedPropertyType propertyType, Guid keyframeId)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return false;
        }

        var prop = layer.GetAnimatedProperty(propertyType);
        var kf = prop?.FindKeyframe(keyframeId);
        if (kf is null)
        {
            return false;
        }

        _undoRedo.Execute(new RemoveKeyframeCommand(layer, propertyType, kf, OnAnimationMutationApplied));
        return true;
    }

    public bool MoveKeyframe(Guid layerId, AnimatedPropertyType propertyType, Guid keyframeId, long newFrame)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return false;
        }

        var prop = layer.GetAnimatedProperty(propertyType);
        var kf = prop?.FindKeyframe(keyframeId);
        if (kf is null || newFrame < 0 || kf.Frame == newFrame || prop!.HasDuplicateAtFrame(newFrame, keyframeId))
        {
            return false;
        }

        _undoRedo.Execute(new MoveKeyframeCommand(layer, propertyType, keyframeId, kf.Frame, newFrame, OnAnimationMutationApplied));
        return true;
    }

    public void UpdateKeyframeValue(Guid layerId, AnimatedPropertyType propertyType, Guid keyframeId, double newValue)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return;
        }

        var kf = layer.GetAnimatedProperty(propertyType)?.FindKeyframe(keyframeId);
        if (kf is null || Math.Abs(kf.Value - newValue) <= 0.0001)
        {
            return;
        }

        _undoRedo.Execute(new UpdateKeyframeValueCommand(layer, propertyType, keyframeId, kf.Value, newValue, OnAnimationMutationApplied));
    }

    public void UpdateKeyframeInterpolation(
        Guid layerId,
        AnimatedPropertyType propertyType,
        Guid keyframeId,
        KeyframeInterpolation interpolation,
        BezierHandle? inHandle = null,
        BezierHandle? outHandle = null,
        TangentMode? tangentMode = null)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return;
        }
        var kf = layer.GetAnimatedProperty(propertyType)?.FindKeyframe(keyframeId);
        if (kf is null)
        {
            return;
        }

        _undoRedo.Execute(new UpdateKeyframeInterpolationCommand(
            layer,
            propertyType,
            keyframeId,
            interpolation,
            inHandle,
            outHandle,
            tangentMode,
            OnAnimationMutationApplied));
    }

    public void PreviewKeyframeTangents(Guid layerId, IReadOnlyList<KeyframeTangentChange> changes)
    {
        if (changes is null || changes.Count == 0)
        {
            return;
        }

        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return;
        }

        var changed = false;
        foreach (var item in changes)
        {
            var kf = layer.GetAnimatedProperty(item.PropertyType)?.FindKeyframe(item.KeyframeId);
            if (kf is null)
            {
                continue;
            }

            kf.Interpolation = item.Interpolation;
            kf.SetHandles(item.InHandle, item.OutHandle, item.TangentMode);
            changed = true;
        }

        if (changed)
        {
            AnimationChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void CommitKeyframeTangents(
        Guid layerId,
        IReadOnlyList<KeyframeTangentChange> initialStates,
        IReadOnlyList<KeyframeTangentChange> finalStates,
        string description = "Edit Bezier Tangents")
    {
        if (initialStates is null || finalStates is null || finalStates.Count == 0)
        {
            return;
        }

        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return;
        }

        _undoRedo.Execute(new CommitKeyframeTangentsCommand(
            layer,
            [.. initialStates],
            [.. finalStates],
            string.IsNullOrWhiteSpace(description) ? "Edit Bezier Tangents" : description,
            OnAnimationMutationApplied));
    }

    public void BatchUpdateKeyframeInterpolation(
        Guid layerId,
        IReadOnlyList<(AnimatedPropertyType PropertyType, Guid KeyframeId)> targets,
        KeyframeInterpolation interpolation,
        BezierHandle? inHandle = null,
        BezierHandle? outHandle = null,
        TangentMode? tangentMode = null)
    {
        if (targets is null || targets.Count == 0)
        {
            return;
        }

        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return;
        }

        var (defaultIn, defaultOut) = BezierHandle.GetDefaultHandles(interpolation);
        var initialStates = new List<KeyframeTangentChange>(targets.Count);
        var finalStates = new List<KeyframeTangentChange>(targets.Count);

        foreach (var (propType, kfId) in targets.Distinct())
        {
            var kf = layer.GetAnimatedProperty(propType)?.FindKeyframe(kfId);
            if (kf is null)
            {
                continue;
            }

            initialStates.Add(new KeyframeTangentChange(
                propType,
                kfId,
                kf.Interpolation,
                kf.EffectiveInHandle with { },
                kf.EffectiveOutHandle with { },
                kf.TangentMode));

            finalStates.Add(new KeyframeTangentChange(
                propType,
                kfId,
                interpolation,
                (inHandle ?? defaultIn).Validate(),
                (outHandle ?? defaultOut).Validate(),
                tangentMode ?? kf.TangentMode));
        }

        if (finalStates.Count == 0)
        {
            return;
        }

        var desc = finalStates.Count == 1
            ? $"Easing ({interpolation})"
            : $"Easing ({interpolation}) × {finalStates.Count}";
        _undoRedo.Execute(new CommitKeyframeTangentsCommand(
            layer,
            initialStates,
            finalStates,
            desc,
            OnAnimationMutationApplied));
    }

    public void PreviewBatchMoveKeyframes(Guid layerId, IReadOnlyList<KeyframeTransformDelta> targets)
    {
        if (targets is null || targets.Count == 0)
        {
            return;
        }

        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return;
        }

        var touchedProps = new HashSet<AnimatedProperty>();
        foreach (var target in targets)
        {
            var prop = layer.GetAnimatedProperty(target.PropertyType);
            var kf = prop?.FindKeyframe(target.KeyframeId);
            if (prop is null || kf is null)
            {
                continue;
            }

            kf.SetFrame(Math.Max(0L, target.Frame));
            kf.SetValue(target.Value);
            touchedProps.Add(prop);
        }

        if (touchedProps.Count > 0)
        {
            foreach (var prop in touchedProps)
            {
                prop.SortKeyframes();
            }

            AnimationChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void CommitBatchMoveKeyframes(
        Guid layerId,
        IReadOnlyList<KeyframeTransformDelta> initialStates,
        IReadOnlyList<KeyframeTransformDelta> finalStates)
    {
        if (initialStates is null || finalStates is null || finalStates.Count == 0)
        {
            return;
        }

        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return;
        }

        _undoRedo.Execute(new CommitBatchMoveKeyframesCommand(
            layer,
            [.. initialStates],
            [.. finalStates],
            OnAnimationMutationApplied));
    }

    public int BatchRemoveKeyframes(Guid layerId, IReadOnlyList<(AnimatedPropertyType PropertyType, Guid KeyframeId)> targets)
    {
        if (targets is null || targets.Count == 0)
        {
            return 0;
        }

        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return 0;
        }

        var found = new List<(AnimatedPropertyType PropertyType, Keyframe Keyframe)>(targets.Count);
        foreach (var (propType, kfId) in targets.Distinct())
        {
            var kf = layer.GetAnimatedProperty(propType)?.FindKeyframe(kfId);
            if (kf is not null)
            {
                found.Add((propType, kf));
            }
        }

        if (found.Count == 0)
        {
            return 0;
        }

        _undoRedo.Execute(new BatchRemoveKeyframesCommand(layer, found, OnAnimationMutationApplied));
        return found.Count;
    }

    public void CopyKeyframes(IEnumerable<(AnimatedPropertyType PropertyType, Keyframe Keyframe)> keyframes)
    {
        _keyframeClipboard.Clear();
        foreach (var (propType, kf) in keyframes)
        {
            _keyframeClipboard.Add((propType, kf.Clone(kf.KeyframeId)));
        }
    }

    public IReadOnlyList<Keyframe> PasteKeyframes(Guid targetLayerId, long targetFrame)
    {
        if (_keyframeClipboard.Count == 0)
        {
            return [];
        }

        var layer = RequireLayer(targetLayerId);
        if (layer.IsLocked)
        {
            return [];
        }
        var minFrame = _keyframeClipboard.Min(k => k.Keyframe.Frame);
        var pasted = new List<(AnimatedPropertyType PropertyType, Keyframe Keyframe)>();

        foreach (var (propType, source) in _keyframeClipboard)
        {
            var offset = source.Frame - minFrame;
            var newFrame = Math.Max(0, targetFrame + offset);
            var clone = source.Clone();
            clone.SetFrame(newFrame);
            pasted.Add((propType, clone));
        }

        _undoRedo.Execute(new PasteKeyframesCommand(layer, pasted, OnAnimationMutationApplied));
        return pasted.Select(p => p.Keyframe).ToList();
    }

    public EffectInstance? AddEffect(Guid layerId, string effectTypeId)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked || layer.LayerType == LayerType.Audio)
        {
            return null;
        }

        var instance = _effectRegistry.CreateInstance(effectTypeId);
        if (instance is null)
        {
            return null;
        }

        _undoRedo.Execute(new AddEffectCommand(layer, instance, OnEffectMutationApplied));
        return instance;
    }

    public bool RemoveEffect(Guid layerId, Guid effectId)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked)
        {
            return false;
        }

        var idx = layer.IndexOfEffect(effectId);
        var effect = layer.FindEffect(effectId);
        if (idx < 0 || effect is null)
        {
            return false;
        }

        _undoRedo.Execute(new RemoveEffectCommand(layer, effect, idx, OnEffectMutationApplied));
        return true;
    }

    public bool ReorderEffect(Guid layerId, Guid effectId, int targetIndex)
    {
        var layer = RequireLayer(layerId);
        if (layer.IsLocked || layer.Effects.Count <= 1)
        {
            return false;
        }

        var oldIndex = layer.IndexOfEffect(effectId);
        var effect = layer.FindEffect(effectId);
        if (oldIndex < 0 || effect is null)
        {
            return false;
        }

        var clamped = Math.Clamp(targetIndex, 0, layer.Effects.Count - 1);
        if (oldIndex == clamped)
        {
            return false;
        }

        _undoRedo.Execute(new ReorderEffectCommand(layer, effectId, effect.DisplayName, oldIndex, clamped, OnEffectMutationApplied));
        return true;
    }

    public void SetEffectEnabled(Guid layerId, Guid effectId, bool isEnabled)
    {
        var layer = RequireLayer(layerId);
        var effect = layer.FindEffect(effectId);
        if (layer.IsLocked || effect is null || effect.IsEnabled == isEnabled)
        {
            return;
        }

        _undoRedo.Execute(new SetEffectEnabledCommand(layer, effect, effect.IsEnabled, isEnabled, OnEffectMutationApplied));
    }

    public void SetEffectParameterValue(Guid layerId, Guid effectId, string parameterKey, double value)
    {
        var layer = RequireLayer(layerId);
        var effect = layer.FindEffect(effectId);
        if (layer.IsLocked || effect is null || string.IsNullOrWhiteSpace(parameterKey) || !double.IsFinite(value))
        {
            return;
        }

        var clamped = ClampEffectParameter(effect.EffectTypeId, parameterKey, value);
        var param = effect.GetOrCreateParameter(parameterKey, clamped);
        if (Math.Abs(param.BaseValue - clamped) <= 0.0001)
        {
            return;
        }

        _undoRedo.Execute(new SetEffectParameterValueCommand(layer, effect, parameterKey, param.BaseValue, clamped, OnEffectMutationApplied));
    }

    public void SetEffectParameterColor(Guid layerId, Guid effectId, string parameterKey, string colorHex)
    {
        var layer = RequireLayer(layerId);
        var effect = layer.FindEffect(effectId);
        if (layer.IsLocked || effect is null || string.IsNullOrWhiteSpace(parameterKey))
        {
            return;
        }

        var normalized = EffectParameterState.NormalizeHexOrNull(colorHex) ?? "#FFFFFF";
        var param = effect.GetOrCreateParameter(parameterKey, 0.0, normalized);
        if (string.Equals(param.ColorHex, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _undoRedo.Execute(new SetEffectParameterColorCommand(layer, effect, parameterKey, param.ColorHex ?? "#FFFFFF", normalized, OnEffectMutationApplied));
    }

    public Keyframe? AddOrUpdateEffectKeyframe(
        Guid layerId,
        Guid effectId,
        string parameterKey,
        long frame,
        double value,
        KeyframeInterpolation interpolation = KeyframeInterpolation.Linear)
    {
        var layer = RequireLayer(layerId);
        var effect = layer.FindEffect(effectId);
        if (layer.IsLocked || effect is null || string.IsNullOrWhiteSpace(parameterKey) || frame < 0)
        {
            return null;
        }

        var clamped = ClampEffectParameter(effect.EffectTypeId, parameterKey, value);
        _undoRedo.Execute(new AddOrUpdateEffectKeyframeCommand(layer, effect, parameterKey, frame, clamped, interpolation, OnEffectAnimationMutationApplied));
        return effect.GetParameter(parameterKey)?.FindKeyframeAtFrame(frame);
    }

    public bool RemoveEffectKeyframe(Guid layerId, Guid effectId, string parameterKey, Guid keyframeId)
    {
        var layer = RequireLayer(layerId);
        var effect = layer.FindEffect(effectId);
        var kf = effect?.GetParameter(parameterKey)?.FindKeyframe(keyframeId);
        if (layer.IsLocked || effect is null || kf is null)
        {
            return false;
        }

        _undoRedo.Execute(new RemoveEffectKeyframeCommand(layer, effect, parameterKey, kf, OnEffectAnimationMutationApplied));
        return true;
    }

    public bool MoveEffectKeyframe(Guid layerId, Guid effectId, string parameterKey, Guid keyframeId, long newFrame)
    {
        var layer = RequireLayer(layerId);
        var effect = layer.FindEffect(effectId);
        var param = effect?.GetParameter(parameterKey);
        var kf = param?.FindKeyframe(keyframeId);
        if (layer.IsLocked || effect is null || param is null || kf is null || newFrame < 0 || kf.Frame == newFrame || param.HasDuplicateAtFrame(newFrame, keyframeId))
        {
            return false;
        }

        _undoRedo.Execute(new MoveEffectKeyframeCommand(layer, effect, parameterKey, keyframeId, kf.Frame, newFrame, OnEffectAnimationMutationApplied));
        return true;
    }

    public void UpdateEffectKeyframeValue(Guid layerId, Guid effectId, string parameterKey, Guid keyframeId, double newValue)
    {
        var layer = RequireLayer(layerId);
        var effect = layer.FindEffect(effectId);
        var kf = effect?.GetParameter(parameterKey)?.FindKeyframe(keyframeId);
        if (layer.IsLocked || effect is null || kf is null)
        {
            return;
        }

        var clamped = ClampEffectParameter(effect.EffectTypeId, parameterKey, newValue);
        if (Math.Abs(kf.Value - clamped) <= 0.0001)
        {
            return;
        }

        _undoRedo.Execute(new UpdateEffectKeyframeValueCommand(layer, effect, parameterKey, keyframeId, kf.Value, clamped, OnEffectAnimationMutationApplied));
    }

    private double ClampEffectParameter(string effectTypeId, string parameterKey, double value)
    {
        var def = _effectRegistry.FindByTypeId(effectTypeId)?.FindParameter(parameterKey);
        return def is null ? value : def.ClampValue(value);
    }

    private void OnEffectMutationApplied(Guid? layerId)
    {
        _currentProject.TouchModified();
        SetDirty(true);
        EffectsChanged?.Invoke(this, EventArgs.Empty);
        AnimationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEffectAnimationMutationApplied(Guid? layerId)
    {
        _currentProject.TouchModified();
        SetDirty(true);
        EffectsChanged?.Invoke(this, EventArgs.Empty);
        AnimationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnAnimationMutationApplied(Guid? layerId)
    {
        _currentProject.TouchModified();
        SetDirty(true);
        AnimationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnLayerMutationApplied(Guid? preferredSelectedLayerId)
    {
        _currentProject.TouchModified();
        SetDirty(true);

        var comp = ActiveComposition;
        if (preferredSelectedLayerId.HasValue && comp?.FindLayer(preferredSelectedLayerId.Value) is not null)
        {
            _selectedLayerId = preferredSelectedLayerId;
        }
        else if (_selectedLayerId.HasValue && comp?.FindLayer(_selectedLayerId.Value) is null)
        {
            _selectedLayerId = comp?.Layers.FirstOrDefault()?.LayerId;
        }

        SyncAudioEngine();
        LayersChanged?.Invoke(this, EventArgs.Empty);
        SelectedLayerChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnVisualLayerMutationApplied(Guid? preferredSelectedLayerId)
    {
        _currentProject.TouchModified();
        SetDirty(true);

        var comp = ActiveComposition;
        if (preferredSelectedLayerId.HasValue && comp?.FindLayer(preferredSelectedLayerId.Value) is not null)
        {
            _selectedLayerId = preferredSelectedLayerId;
        }
        else if (_selectedLayerId.HasValue && comp?.FindLayer(_selectedLayerId.Value) is null)
        {
            _selectedLayerId = comp?.Layers.FirstOrDefault()?.LayerId;
        }

        LayersChanged?.Invoke(this, EventArgs.Empty);
        SelectedLayerChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SyncAudioEngine()
        => _audioEngine?.ConfigureComposition(ActiveComposition, _currentProject);

    private Composition RequireActiveComposition()
        => ActiveComposition ?? throw new InvalidOperationException("No active composition is selected.");

    private Layer RequireLayer(Guid layerId)
    {
        var comp = RequireActiveComposition();
        return comp.FindLayer(layerId)
            ?? throw new DomainValidationException("Layer not found in active composition.", nameof(layerId));
    }

    private static string GenerateDefaultLayerName(Composition comp, LayerType layerType)
    {
        var baseName = layerType switch
        {
            LayerType.Text => "Text Layer",
            LayerType.Image => "Image Layer",
            LayerType.Video => "Video Layer",
            LayerType.Shape => "Shape Layer",
            LayerType.Solid => "Solid Layer",
            LayerType.Audio => "Audio Layer",
            LayerType.Effect => "Effect Layer",
            _ => "Layer"
        };

        var count = comp.Layers.Count(l => l.LayerType == layerType) + 1;
        return $"{baseName} {count}";
    }

    private void SetDirty(bool dirty)
    {
        if (_isDirty == dirty)
        {
            return;
        }

        _isDirty = dirty;
        DirtyStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseAllStateChanged()
    {
        SyncAudioEngine();
        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        ActiveCompositionChanged?.Invoke(this, EventArgs.Empty);
        LayersChanged?.Invoke(this, EventArgs.Empty);
        SelectedLayerChanged?.Invoke(this, EventArgs.Empty);
        EffectsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _keyframeClipboard.Clear();
        _importGate.Dispose();
    }
}
