using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed partial class PropertiesPanelViewModel : ObservableObject, IDisposable
{
    private readonly IProjectSessionService _session;
    private readonly IPlaybackService _playback;
    private readonly IStudioStatusService _statusService;
    private readonly Dictionary<(Guid LayerId, AnimatedPropertyType PropertyType, long Frame), double> _pendingEdits = [];
    private int _frameNotifyPending;
    private bool _disposed;

    [ObservableProperty]
    private bool _isUniformScaleLinked = true;

    public Layer? SelectedLayer => _session.SelectedLayer;
    public bool HasSelectedLayer => SelectedLayer is not null;
    public bool IsLayerLocked => SelectedLayer?.IsLocked ?? false;
    public bool CanEditSelectedLayer => HasSelectedLayer && !IsLayerLocked;
    public bool IsTextLayerSelected => SelectedLayer?.LayerType == LayerType.Text;
    public string ActiveCompName => _session.ActiveComposition?.Name ?? "None";
    public string ActiveCompResolution => _session.ActiveComposition is { } c ? $"{c.Width} × {c.Height}" : "—";
    public string ActiveCompFrameRate => _session.ActiveComposition is { } c ? $"{c.FrameRate:0.##} fps" : "—";
    public string ActiveCompDuration => _session.ActiveComposition is { } c ? $"{c.Duration.TotalSeconds:0.##} s" : "—";
    public string ActiveCompLayerCount => _session.ActiveComposition is { } c ? $"{c.Layers.Count}" : "0";
    public string SelectedLayerColorHex => SelectedLayer?.LabelColorHex ?? "#3B82F6";
    public ObservableCollection<AppliedEffectItem> AppliedEffects { get; } = [];
    public bool HasAppliedEffects => AppliedEffects.Count > 0;
    public bool ShowNoEffectsHint => HasSelectedLayer && AppliedEffects.Count == 0;
    public string EffectsSectionHeader => AppliedEffects.Count > 0
        ? $"EFFECTS ({AppliedEffects.Count})"
        : "EFFECTS";

    public string TextContent
    {
        get => SelectedLayer?.TextContent ?? string.Empty;
        set
        {
            if (SelectedLayer is null || SelectedLayer.LayerType != LayerType.Text || SelectedLayer.IsLocked)
            {
                return;
            }

            var next = value ?? string.Empty;
            if (!string.Equals(SelectedLayer.TextContent ?? string.Empty, next, StringComparison.Ordinal))
            {
                _session.SetLayerText(SelectedLayer.LayerId, next);
            }
        }
    }

    public string LayerHeader
    {
        get
        {
            var layer = SelectedLayer;
            if (layer is null)
            {
                return "No Layer Selected";
            }

            var index = (_session.ActiveComposition?.IndexOfLayer(layer.LayerId) ?? -1) + 1;
            return index > 0 ? $"#{index}  {layer.Name}" : layer.Name;
        }
    }

    public string LayerTypeBadge => SelectedLayer is null
        ? "None"
        : (SelectedLayer.IsLocked ? $"{SelectedLayer.LayerType} · Locked" : SelectedLayer.LayerType.ToString());

    public decimal? PositionX
    {
        get => (decimal)GetDisplayValue(AnimatedPropertyType.PositionX);
        set => SetAnimatablePropertyValue(AnimatedPropertyType.PositionX, value);
    }

    public decimal? PositionY
    {
        get => (decimal)GetDisplayValue(AnimatedPropertyType.PositionY);
        set => SetAnimatablePropertyValue(AnimatedPropertyType.PositionY, value);
    }

    public decimal? ScaleX
    {
        get => (decimal)GetDisplayValue(AnimatedPropertyType.ScaleX);
        set
        {
            SetAnimatablePropertyValue(AnimatedPropertyType.ScaleX, value);
            if (IsUniformScaleLinked && value is not null)
            {
                SetAnimatablePropertyValue(AnimatedPropertyType.ScaleY, value);
            }
        }
    }

    public decimal? ScaleY
    {
        get => (decimal)GetDisplayValue(AnimatedPropertyType.ScaleY);
        set
        {
            SetAnimatablePropertyValue(AnimatedPropertyType.ScaleY, value);
            if (IsUniformScaleLinked && value is not null)
            {
                SetAnimatablePropertyValue(AnimatedPropertyType.ScaleX, value);
            }
        }
    }

    public decimal? Rotation
    {
        get => (decimal)GetDisplayValue(AnimatedPropertyType.Rotation);
        set => SetAnimatablePropertyValue(AnimatedPropertyType.Rotation, value);
    }

    public decimal? AnchorPointX
    {
        get => SelectedLayer is null ? 0m : (decimal)SelectedLayer.Transform.AnchorPointX;
        set
        {
            if (SelectedLayer is null || value is null || SelectedLayer.IsLocked)
            {
                return;
            }

            var next = (double)value.Value;
            if (Math.Abs(SelectedLayer.Transform.AnchorPointX - next) > 0.001)
            {
                _session.UpdateLayerTransform(
                    SelectedLayer.LayerId,
                    SelectedLayer.Transform with { AnchorPointX = next });
            }
        }
    }

    public decimal? AnchorPointY
    {
        get => SelectedLayer is null ? 0m : (decimal)SelectedLayer.Transform.AnchorPointY;
        set
        {
            if (SelectedLayer is null || value is null || SelectedLayer.IsLocked)
            {
                return;
            }

            var next = (double)value.Value;
            if (Math.Abs(SelectedLayer.Transform.AnchorPointY - next) > 0.001)
            {
                _session.UpdateLayerTransform(
                    SelectedLayer.LayerId,
                    SelectedLayer.Transform with { AnchorPointY = next });
            }
        }
    }

    public double Opacity
    {
        get => GetDisplayValue(AnimatedPropertyType.Opacity);
        set => SetAnimatablePropertyValue(AnimatedPropertyType.Opacity, (decimal)Math.Clamp(value, 0.0, 100.0));
    }

    public decimal? OpacityNumeric
    {
        get => (decimal)GetDisplayValue(AnimatedPropertyType.Opacity);
        set => SetAnimatablePropertyValue(AnimatedPropertyType.Opacity, value is null ? null : Math.Clamp(value.Value, 0m, 100m));
    }

    public bool IsPositionXAnimated => IsPropertyAnimated(AnimatedPropertyType.PositionX);
    public bool IsPositionYAnimated => IsPropertyAnimated(AnimatedPropertyType.PositionY);
    public bool IsScaleXAnimated => IsPropertyAnimated(AnimatedPropertyType.ScaleX);
    public bool IsScaleYAnimated => IsPropertyAnimated(AnimatedPropertyType.ScaleY);
    public bool IsRotationAnimated => IsPropertyAnimated(AnimatedPropertyType.Rotation);
    public bool IsOpacityAnimated => IsPropertyAnimated(AnimatedPropertyType.Opacity);

    public bool HasPositionXKeyframe => HasKeyframeAtCurrentFrame(AnimatedPropertyType.PositionX);
    public bool HasPositionYKeyframe => HasKeyframeAtCurrentFrame(AnimatedPropertyType.PositionY);
    public bool HasScaleXKeyframe => HasKeyframeAtCurrentFrame(AnimatedPropertyType.ScaleX);
    public bool HasScaleYKeyframe => HasKeyframeAtCurrentFrame(AnimatedPropertyType.ScaleY);
    public bool HasRotationKeyframe => HasKeyframeAtCurrentFrame(AnimatedPropertyType.Rotation);
    public bool HasOpacityKeyframe => HasKeyframeAtCurrentFrame(AnimatedPropertyType.Opacity);

    public PropertiesPanelViewModel(
        IProjectSessionService session,
        IPlaybackService playback,
        IStudioStatusService statusService)
    {
        _session = session;
        _playback = playback;
        _statusService = statusService;

        _session.SelectedLayerChanged += OnSessionSelectionOrProjectChanged;
        _session.LayersChanged += OnSessionLayersOrEffectsChanged;
        _session.ActiveCompositionChanged += OnSessionSelectionOrProjectChanged;
        _session.ProjectStateChanged += OnSessionSelectionOrProjectChanged;
        _session.AnimationChanged += OnSessionLayersOrEffectsChanged;
        _session.EffectsChanged += OnSessionLayersOrEffectsChanged;

        SyncAppliedEffects();

        _playback.FrameChanged += OnPlaybackFrameChanged;
        _playback.PlaybackStateChanged += OnPlaybackStateChanged;
    }

    private void OnSessionSelectionOrProjectChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            UiThread.Run(() =>
            {
                if (_disposed)
                {
                    return;
                }

                _pendingEdits.Clear();
                NotifyAllProperties();
            });
        }
    }

    private void OnSessionLayersOrEffectsChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            UiThread.Run(() =>
            {
                if (!_disposed)
                {
                    NotifyAllProperties();
                }
            });
        }
    }

    private void OnPlaybackFrameChanged(object? sender, EventArgs e)
    {
        if (_disposed || (_playback.IsPlaying && !HasAnimatedSelectedLayer()))
        {
            return;
        }

        if (Interlocked.Exchange(ref _frameNotifyPending, 1) == 0)
        {
            UiThread.Run(() =>
            {
                Interlocked.Exchange(ref _frameNotifyPending, 0);
                if (_disposed)
                {
                    return;
                }

                _pendingEdits.Clear();
                NotifyAllProperties();
            });
        }
    }

    private void OnPlaybackStateChanged(object? sender, EventArgs e)
    {
        if (!_disposed && !_playback.IsPlaying)
        {
            UiThread.Run(() =>
            {
                if (_disposed)
                {
                    return;
                }

                _pendingEdits.Clear();
                NotifyAllProperties();
            });
        }
    }

    private bool HasAnimatedSelectedLayer()
    {
        var layer = SelectedLayer;
        if (layer is null)
        {
            return false;
        }

        foreach (var prop in layer.AnimatedProperties.Values)
        {
            if (prop.IsAnimated)
            {
                return true;
            }
        }

        foreach (var fx in layer.Effects)
        {
            if (fx.HasAnyAnimatedParameters)
            {
                return true;
            }
        }

        return false;
    }

    public bool ReorderAppliedEffect(Guid draggedEffectId, Guid targetEffectId)
    {
        var layer = SelectedLayer;
        if (layer is null || layer.IsLocked || draggedEffectId == targetEffectId)
        {
            return false;
        }

        var targetIndex = layer.IndexOfEffect(targetEffectId);
        if (targetIndex < 0)
        {
            return false;
        }

        var moved = _session.ReorderEffect(layer.LayerId, draggedEffectId, targetIndex);
        if (moved)
        {
            _statusService.SetStatus("Reordered layer effects");
        }
        return moved;
    }

    public bool ApplyEffectByTypeId(string? effectTypeId)
    {
        var layer = SelectedLayer;
        if (layer is null || layer.IsLocked || string.IsNullOrWhiteSpace(effectTypeId))
        {
            return false;
        }

        var added = _session.AddEffect(layer.LayerId, effectTypeId);
        if (added is not null)
        {
            _statusService.SetStatus($"Applied {added.DisplayName} to {layer.Name}");
            return true;
        }

        return false;
    }

    [RelayCommand]
    private void ToggleKeyframe(AnimatedPropertyType propertyType)
    {
        var layer = SelectedLayer;
        if (layer is null || layer.IsLocked)
        {
            return;
        }

        var frame = _playback.CurrentFrame;
        var key = (layer.LayerId, propertyType, frame);
        var existing = layer.GetAnimatedProperty(propertyType)?.FindKeyframeAtFrame(frame);

        if (existing is not null)
        {
            _pendingEdits.Remove(key);
            _session.RemoveKeyframe(layer.LayerId, propertyType, existing.KeyframeId);
            _statusService.SetStatus($"Removed {propertyType} keyframe @ {frame}f");
        }
        else
        {
            var value = GetDisplayValue(propertyType);
            _pendingEdits.Remove(key);
            _session.AddOrUpdateKeyframe(layer.LayerId, propertyType, frame, value);
            _statusService.SetStatus($"Added {propertyType} keyframe @ {frame}f ({value:0.##})");
        }
    }

    [RelayCommand]
    private void GoToPreviousKeyframe(AnimatedPropertyType propertyType)
    {
        var prevFrame = SelectedLayer?.GetAnimatedProperty(propertyType)?.GetPreviousKeyframeFrame(_playback.CurrentFrame);
        if (prevFrame.HasValue)
        {
            _playback.Pause();
            _playback.SeekToFrame(prevFrame.Value);
        }
    }

    [RelayCommand]
    private void GoToNextKeyframe(AnimatedPropertyType propertyType)
    {
        var nextFrame = SelectedLayer?.GetAnimatedProperty(propertyType)?.GetNextKeyframeFrame(_playback.CurrentFrame);
        if (nextFrame.HasValue)
        {
            _playback.Pause();
            _playback.SeekToFrame(nextFrame.Value);
        }
    }

    [RelayCommand]
    private void ResetTransform()
    {
        var layer = SelectedLayer;
        var comp = _session.ActiveComposition;
        if (layer is null || layer.IsLocked || comp is null)
        {
            return;
        }

        _pendingEdits.Clear();
        _session.UpdateLayerTransform(layer.LayerId, Transform.CreateDefault(comp.Width, comp.Height));
        _session.SetLayerOpacity(layer.LayerId, 100.0);
        _statusService.SetStatus($"Transform reset for {layer.Name}");
    }

    private double GetDisplayValue(AnimatedPropertyType propertyType)
    {
        var layer = SelectedLayer;
        if (layer is null)
        {
            return propertyType is AnimatedPropertyType.ScaleX or AnimatedPropertyType.ScaleY or AnimatedPropertyType.Opacity
                ? 100.0
                : 0.0;
        }

        var frame = _playback.CurrentFrame;
        if (_pendingEdits.TryGetValue((layer.LayerId, propertyType, frame), out var pending))
        {
            return pending;
        }

        var prop = layer.GetAnimatedProperty(propertyType);
        var baseVal = layer.GetBasePropertyValue(propertyType);
        return AnimationEvaluator.Evaluate(prop, frame, baseVal);
    }

    private void SetAnimatablePropertyValue(AnimatedPropertyType propertyType, decimal? value)
    {
        var layer = SelectedLayer;
        if (layer is null || value is null || layer.IsLocked)
        {
            return;
        }

        var next = (double)value.Value;
        var frame = _playback.CurrentFrame;
        var prop = layer.GetAnimatedProperty(propertyType);

        if (prop is not null && prop.IsAnimated)
        {
            var existingAtFrame = prop.FindKeyframeAtFrame(frame);
            if (existingAtFrame is not null)
            {
                _pendingEdits.Remove((layer.LayerId, propertyType, frame));
                _session.UpdateKeyframeValue(layer.LayerId, propertyType, existingAtFrame.KeyframeId, next);
            }
            else
            {
                // Keep pending value until the user clicks the keyframe button at this frame,
                // avoiding both silent auto-creation and accidental toggle-deletion.
                _pendingEdits[(layer.LayerId, propertyType, frame)] = next;
                NotifyPropertyValueChanged(propertyType);
            }
            return;
        }

        switch (propertyType)
        {
            case AnimatedPropertyType.PositionX:
                if (Math.Abs(layer.Transform.PositionX - next) > 0.001)
                {
                    _session.UpdateLayerTransform(layer.LayerId, layer.Transform with { PositionX = next });
                }
                break;
            case AnimatedPropertyType.PositionY:
                if (Math.Abs(layer.Transform.PositionY - next) > 0.001)
                {
                    _session.UpdateLayerTransform(layer.LayerId, layer.Transform with { PositionY = next });
                }
                break;
            case AnimatedPropertyType.ScaleX:
                if (Math.Abs(layer.Transform.ScaleX - next) > 0.001)
                {
                    _session.UpdateLayerTransform(layer.LayerId, layer.Transform with { ScaleX = next });
                }
                break;
            case AnimatedPropertyType.ScaleY:
                if (Math.Abs(layer.Transform.ScaleY - next) > 0.001)
                {
                    _session.UpdateLayerTransform(layer.LayerId, layer.Transform with { ScaleY = next });
                }
                break;
            case AnimatedPropertyType.Rotation:
                if (Math.Abs(layer.Transform.Rotation - next) > 0.001)
                {
                    _session.UpdateLayerTransform(layer.LayerId, layer.Transform with { Rotation = next });
                }
                break;
            case AnimatedPropertyType.Opacity:
                if (Math.Abs(layer.Opacity - next) > 0.001)
                {
                    _session.SetLayerOpacity(layer.LayerId, next);
                }
                break;
        }
    }

    private void NotifyPropertyValueChanged(AnimatedPropertyType propertyType)
    {
        switch (propertyType)
        {
            case AnimatedPropertyType.PositionX: OnPropertyChanged(nameof(PositionX)); break;
            case AnimatedPropertyType.PositionY: OnPropertyChanged(nameof(PositionY)); break;
            case AnimatedPropertyType.ScaleX: OnPropertyChanged(nameof(ScaleX)); break;
            case AnimatedPropertyType.ScaleY: OnPropertyChanged(nameof(ScaleY)); break;
            case AnimatedPropertyType.Rotation: OnPropertyChanged(nameof(Rotation)); break;
            case AnimatedPropertyType.Opacity:
                OnPropertyChanged(nameof(Opacity));
                OnPropertyChanged(nameof(OpacityNumeric));
                break;
        }
    }

    private bool IsPropertyAnimated(AnimatedPropertyType propertyType)
        => SelectedLayer?.GetAnimatedProperty(propertyType)?.IsAnimated ?? false;

    private bool HasKeyframeAtCurrentFrame(AnimatedPropertyType propertyType)
        => SelectedLayer?.GetAnimatedProperty(propertyType)?.FindKeyframeAtFrame(_playback.CurrentFrame) is not null;

    private void NotifyAllProperties()
    {
        OnPropertyChanged(nameof(SelectedLayer));
        OnPropertyChanged(nameof(HasSelectedLayer));
        OnPropertyChanged(nameof(IsLayerLocked));
        OnPropertyChanged(nameof(CanEditSelectedLayer));
        OnPropertyChanged(nameof(IsTextLayerSelected));
        OnPropertyChanged(nameof(TextContent));
        OnPropertyChanged(nameof(LayerHeader));
        OnPropertyChanged(nameof(LayerTypeBadge));
        OnPropertyChanged(nameof(SelectedLayerColorHex));
        OnPropertyChanged(nameof(ActiveCompName));
        OnPropertyChanged(nameof(ActiveCompResolution));
        OnPropertyChanged(nameof(ActiveCompFrameRate));
        OnPropertyChanged(nameof(ActiveCompDuration));
        OnPropertyChanged(nameof(ActiveCompLayerCount));
        OnPropertyChanged(nameof(PositionX));
        OnPropertyChanged(nameof(PositionY));
        OnPropertyChanged(nameof(ScaleX));
        OnPropertyChanged(nameof(ScaleY));
        OnPropertyChanged(nameof(Rotation));
        OnPropertyChanged(nameof(AnchorPointX));
        OnPropertyChanged(nameof(AnchorPointY));
        OnPropertyChanged(nameof(Opacity));
        OnPropertyChanged(nameof(OpacityNumeric));

        OnPropertyChanged(nameof(IsPositionXAnimated));
        OnPropertyChanged(nameof(IsPositionYAnimated));
        OnPropertyChanged(nameof(IsScaleXAnimated));
        OnPropertyChanged(nameof(IsScaleYAnimated));
        OnPropertyChanged(nameof(IsRotationAnimated));
        OnPropertyChanged(nameof(IsOpacityAnimated));

        OnPropertyChanged(nameof(HasPositionXKeyframe));
        OnPropertyChanged(nameof(HasPositionYKeyframe));
        OnPropertyChanged(nameof(HasScaleXKeyframe));
        OnPropertyChanged(nameof(HasScaleYKeyframe));
        OnPropertyChanged(nameof(HasRotationKeyframe));
        OnPropertyChanged(nameof(HasOpacityKeyframe));

        SyncAppliedEffects();
    }

    private void SyncAppliedEffects()
    {
        var layer = SelectedLayer;
        if (layer is null || layer.Effects.Count == 0)
        {
            if (AppliedEffects.Count > 0)
            {
                AppliedEffects.Clear();
            }
            OnPropertyChanged(nameof(HasAppliedEffects));
            OnPropertyChanged(nameof(ShowNoEffectsHint));
            OnPropertyChanged(nameof(EffectsSectionHeader));
            return;
        }

        var frame = _playback.CurrentFrame;
        var desiredIds = layer.Effects.Select(e => e.EffectId).ToHashSet();

        // Remove stale effect items or items belonging to a previously selected layer
        for (var i = AppliedEffects.Count - 1; i >= 0; i--)
        {
            if (AppliedEffects[i].LayerId != layer.LayerId || !desiredIds.Contains(AppliedEffects[i].EffectId))
            {
                AppliedEffects.RemoveAt(i);
            }
        }

        var existingById = AppliedEffects.ToDictionary(e => e.EffectId);

        for (var idx = 0; idx < layer.Effects.Count; idx++)
        {
            var fx = layer.Effects[idx];
            if (existingById.TryGetValue(fx.EffectId, out var existingItem))
            {
                var currentIdx = AppliedEffects.IndexOf(existingItem);
                if (currentIdx >= 0 && currentIdx != idx)
                {
                    AppliedEffects.Move(currentIdx, idx);
                }

                existingItem.SyncFromDomain(fx, idx, frame);
            }
            else
            {
                var def = _session.EffectRegistry.FindByTypeId(fx.EffectTypeId);
                var created = new AppliedEffectItem(layer.LayerId, fx, idx, def, _session, _playback, _statusService);
                if (idx <= AppliedEffects.Count)
                {
                    AppliedEffects.Insert(idx, created);
                }
                else
                {
                    AppliedEffects.Add(created);
                }
            }
        }

        OnPropertyChanged(nameof(HasAppliedEffects));
        OnPropertyChanged(nameof(ShowNoEffectsHint));
        OnPropertyChanged(nameof(EffectsSectionHeader));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.SelectedLayerChanged -= OnSessionSelectionOrProjectChanged;
        _session.LayersChanged -= OnSessionLayersOrEffectsChanged;
        _session.ActiveCompositionChanged -= OnSessionSelectionOrProjectChanged;
        _session.ProjectStateChanged -= OnSessionSelectionOrProjectChanged;
        _session.AnimationChanged -= OnSessionLayersOrEffectsChanged;
        _session.EffectsChanged -= OnSessionLayersOrEffectsChanged;
        _playback.FrameChanged -= OnPlaybackFrameChanged;
        _playback.PlaybackStateChanged -= OnPlaybackStateChanged;
        _pendingEdits.Clear();
    }
}
