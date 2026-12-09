using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain.Effects;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.Models;

/// <summary>
/// ViewModel representing one editable & animatable parameter inside an applied effect card.
/// Updates in-place during playback and slider interaction without recreating UI controls.
/// </summary>
public sealed partial class AppliedEffectParameterItem : ObservableObject
{
    private readonly IProjectSessionService _session;
    private readonly IPlaybackService _playback;
    private readonly IStudioStatusService _statusService;
    private bool _isSyncing;

    public Guid LayerId { get; }
    public Guid EffectId { get; }
    public string EffectDisplayName { get; }
    public EffectParameterDefinition Definition { get; }

    public string Key => Definition.Key;
    public string DisplayName => string.IsNullOrEmpty(Definition.Unit)
        ? Definition.DisplayName
        : $"{Definition.DisplayName} ({Definition.Unit})";

    public bool IsFloat => Definition.Kind == EffectParameterKind.Float;
    public bool IsEnum => Definition.Kind == EffectParameterKind.Enum;
    public bool IsColor => Definition.Kind == EffectParameterKind.Color;
    public bool ShowSlider => IsFloat && Definition.UseSlider;
    public bool IsAnimatable => Definition.IsAnimatable && IsFloat;

    public double MinDouble => Definition.MinValue;
    public double MaxDouble => Definition.MaxValue;
    public decimal MinDecimal => (decimal)Definition.MinValue;
    public decimal MaxDecimal => (decimal)Definition.MaxValue;
    public decimal IncrementDecimal => (decimal)Math.Max(0.01, Definition.Step);
    public string FormatString => Definition.Step < 0.1 ? "0.00" : (Definition.Step < 1.0 ? "0.0" : "0");

    public IReadOnlyList<string> EnumOptions => Definition.EnumOptions ?? [];
    public IReadOnlyList<string> ColorPresets { get; } = ["#FFFFFF", "#000000", "#66B2FF", "#FF4D6D", "#3BB273", "#F59E0B"];

    [ObservableProperty]
    private double _sliderValue;

    [ObservableProperty]
    private decimal? _numericValue;

    [ObservableProperty]
    private int _selectedEnumIndex;

    [ObservableProperty]
    private string _colorHex = "#FFFFFF";

    [ObservableProperty]
    private bool _isAnimated;

    [ObservableProperty]
    private bool _hasKeyframeAtPlayhead;

    public AppliedEffectParameterItem(
        Guid layerId,
        Guid effectId,
        string effectDisplayName,
        EffectParameterDefinition definition,
        IProjectSessionService session,
        IPlaybackService playback,
        IStudioStatusService statusService)
    {
        LayerId = layerId;
        EffectId = effectId;
        EffectDisplayName = effectDisplayName;
        Definition = definition;
        _session = session;
        _playback = playback;
        _statusService = statusService;
    }

    public void SyncFromDomain(EffectInstance effect, long currentFrame)
    {
        _isSyncing = true;
        try
        {
            var state = effect.GetParameter(Key);
            var evaluated = state?.Evaluate(currentFrame) ?? Definition.DefaultValue;
            var clamped = Definition.ClampValue(evaluated);

            SliderValue = clamped;
            NumericValue = (decimal)Math.Round(clamped, 3);
            if (IsEnum && EnumOptions.Count > 0)
            {
                SelectedEnumIndex = Math.Clamp((int)Math.Round(clamped), 0, EnumOptions.Count - 1);
            }

            if (IsColor)
            {
                ColorHex = effect.GetColorHex(Key, Definition.DefaultColorHex ?? "#FFFFFF");
            }

            IsAnimated = state?.IsAnimated ?? false;
            HasKeyframeAtPlayhead = state?.FindKeyframeAtFrame(currentFrame) is not null;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    partial void OnSliderValueChanged(double value)
    {
        if (_isSyncing)
        {
            return;
        }

        ApplyNumericEdit(value);
    }

    partial void OnNumericValueChanged(decimal? value)
    {
        if (_isSyncing || value is null)
        {
            return;
        }

        ApplyNumericEdit((double)value.Value);
    }

    partial void OnSelectedEnumIndexChanged(int value)
    {
        if (_isSyncing || !IsEnum || value < 0)
        {
            return;
        }

        _session.SetEffectParameterValue(LayerId, EffectId, Key, value);
    }

    partial void OnColorHexChanged(string value)
    {
        if (_isSyncing || !IsColor || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var trimmed = value.Trim();
        var raw = trimmed.StartsWith('#') ? trimmed[1..] : trimmed;
        if (raw.Length is 6 or 8 && raw.All(Uri.IsHexDigit))
        {
            _session.SetEffectParameterColor(LayerId, EffectId, Key, "#" + raw.ToUpperInvariant());
        }
    }

    [RelayCommand]
    private void PickPresetColor(string? hex)
    {
        if (!IsColor || string.IsNullOrWhiteSpace(hex))
        {
            return;
        }

        ColorHex = hex;
        _session.SetEffectParameterColor(LayerId, EffectId, Key, hex);
    }

    [RelayCommand]
    private void ToggleKeyframe()
    {
        if (!IsAnimatable)
        {
            return;
        }

        var layer = _session.ActiveComposition?.FindLayer(LayerId);
        var effect = layer?.FindEffect(EffectId);
        if (layer is null || layer.IsLocked || effect is null)
        {
            return;
        }

        var frame = _playback.CurrentFrame;
        var state = effect.GetParameter(Key);
        var existing = state?.FindKeyframeAtFrame(frame);

        if (existing is not null)
        {
            _session.RemoveEffectKeyframe(LayerId, EffectId, Key, existing.KeyframeId);
            _statusService.SetStatus($"Removed {EffectDisplayName} · {Definition.DisplayName} keyframe @ {frame}f");
        }
        else
        {
            var val = SliderValue;
            _session.AddOrUpdateEffectKeyframe(LayerId, EffectId, Key, frame, val);
            _statusService.SetStatus($"Added {EffectDisplayName} · {Definition.DisplayName} keyframe @ {frame}f ({val:0.##})");
        }
    }

    [RelayCommand]
    private void GoToPreviousKeyframe()
    {
        var prev = _session.ActiveComposition?
            .FindLayer(LayerId)?
            .FindEffect(EffectId)?
            .GetParameter(Key)?
            .GetPreviousKeyframeFrame(_playback.CurrentFrame);

        if (prev.HasValue)
        {
            _playback.Pause();
            _playback.SeekToFrame(prev.Value);
        }
    }

    [RelayCommand]
    private void GoToNextKeyframe()
    {
        var next = _session.ActiveComposition?
            .FindLayer(LayerId)?
            .FindEffect(EffectId)?
            .GetParameter(Key)?
            .GetNextKeyframeFrame(_playback.CurrentFrame);

        if (next.HasValue)
        {
            _playback.Pause();
            _playback.SeekToFrame(next.Value);
        }
    }

    private void ApplyNumericEdit(double rawValue)
    {
        var layer = _session.ActiveComposition?.FindLayer(LayerId);
        var effect = layer?.FindEffect(EffectId);
        if (layer is null || layer.IsLocked || effect is null)
        {
            return;
        }

        var clamped = Definition.ClampValue(rawValue);
        var frame = _playback.CurrentFrame;
        var state = effect.GetParameter(Key);

        _isSyncing = true;
        try
        {
            SliderValue = clamped;
            NumericValue = (decimal)Math.Round(clamped, 3);
        }
        finally
        {
            _isSyncing = false;
        }

        if (state is { IsAnimated: true })
        {
            var existing = state.FindKeyframeAtFrame(frame);
            if (existing is not null)
            {
                _session.UpdateEffectKeyframeValue(LayerId, EffectId, Key, existing.KeyframeId, clamped);
            }
            else
            {
                _session.AddOrUpdateEffectKeyframe(LayerId, EffectId, Key, frame, clamped);
            }
        }
        else
        {
            _session.SetEffectParameterValue(LayerId, EffectId, Key, clamped);
        }
    }
}

/// <summary>
/// ViewModel representing one applied effect card inside the Properties Panel stack.
/// </summary>
public sealed partial class AppliedEffectItem : ObservableObject
{
    private readonly IProjectSessionService _session;
    private readonly IStudioStatusService _statusService;
    private bool _isSyncing;

    public Guid LayerId { get; }
    public Guid EffectId { get; }
    public string EffectTypeId { get; }
    public string DisplayName { get; }
    public ObservableCollection<AppliedEffectParameterItem> Parameters { get; } = [];

    [ObservableProperty]
    private int _orderIndex;

    [ObservableProperty]
    private bool _isEnabled = true;

    [ObservableProperty]
    private bool _isExpanded = true;

    public string HeaderTitle => $"{OrderIndex + 1}. {DisplayName}";

    public AppliedEffectItem(
        Guid layerId,
        EffectInstance effect,
        int orderIndex,
        EffectDefinition? definition,
        IProjectSessionService session,
        IPlaybackService playback,
        IStudioStatusService statusService)
    {
        LayerId = layerId;
        EffectId = effect.EffectId;
        EffectTypeId = effect.EffectTypeId;
        DisplayName = effect.DisplayName;
        _orderIndex = orderIndex;
        _isEnabled = effect.IsEnabled;
        _isExpanded = effect.IsExpanded;
        _session = session;
        _statusService = statusService;

        if (definition is not null)
        {
            foreach (var paramDef in definition.Parameters)
            {
                var item = new AppliedEffectParameterItem(
                    layerId,
                    effect.EffectId,
                    effect.DisplayName,
                    paramDef,
                    session,
                    playback,
                    statusService);
                item.SyncFromDomain(effect, playback.CurrentFrame);
                Parameters.Add(item);
            }
        }
        else
        {
            foreach (var rawParam in effect.Parameters.Values)
            {
                var fallbackDef = new EffectParameterDefinition(
                    rawParam.Key,
                    rawParam.Key,
                    rawParam.ColorHex is not null ? EffectParameterKind.Color : EffectParameterKind.Float,
                    rawParam.BaseValue,
                    -1000.0,
                    1000.0,
                    1.0);
                var item = new AppliedEffectParameterItem(
                    layerId,
                    effect.EffectId,
                    effect.DisplayName,
                    fallbackDef,
                    session,
                    playback,
                    statusService);
                item.SyncFromDomain(effect, playback.CurrentFrame);
                Parameters.Add(item);
            }
        }
    }

    public void SyncFromDomain(EffectInstance effect, int orderIndex, long currentFrame)
    {
        _isSyncing = true;
        try
        {
            if (OrderIndex != orderIndex)
            {
                OrderIndex = orderIndex;
                OnPropertyChanged(nameof(HeaderTitle));
            }

            IsEnabled = effect.IsEnabled;
            IsExpanded = effect.IsExpanded;

            foreach (var paramItem in Parameters)
            {
                paramItem.SyncFromDomain(effect, currentFrame);
            }
        }
        finally
        {
            _isSyncing = false;
        }
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_isSyncing)
        {
            return;
        }

        _session.SetEffectEnabled(LayerId, EffectId, value);
        _statusService.SetStatus($"{(value ? "Enabled" : "Disabled")} {DisplayName}");
    }

    partial void OnIsExpandedChanged(bool value)
    {
        if (_isSyncing)
        {
            return;
        }

        var effect = _session.ActiveComposition?.FindLayer(LayerId)?.FindEffect(EffectId);
        if (effect is not null)
        {
            effect.IsExpanded = value;
        }
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        IsExpanded = !IsExpanded;
    }

    [RelayCommand]
    private void Remove()
    {
        if (_session.RemoveEffect(LayerId, EffectId))
        {
            _statusService.SetStatus($"Removed {DisplayName}");
        }
    }

    [RelayCommand]
    private void MoveUp()
    {
        if (OrderIndex > 0 && _session.ReorderEffect(LayerId, EffectId, OrderIndex - 1))
        {
            _statusService.SetStatus($"Moved {DisplayName} up");
        }
    }

    [RelayCommand]
    private void MoveDown()
    {
        var layer = _session.ActiveComposition?.FindLayer(LayerId);
        if (layer is not null && OrderIndex < layer.Effects.Count - 1 && _session.ReorderEffect(LayerId, EffectId, OrderIndex + 1))
        {
            _statusService.SetStatus($"Moved {DisplayName} down");
        }
    }
}
