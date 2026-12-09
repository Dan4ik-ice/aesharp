using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using MotionStudio.Domain.Animation;

namespace MotionStudio.UI.Models;

public sealed partial class KeyframeMarker : ObservableObject
{
    public required Guid KeyframeId { get; init; }
    public required Guid LayerId { get; init; }
    public required AnimatedPropertyType PropertyType { get; init; }
    public required long Frame { get; init; }
    public required double Value { get; init; }
    public required KeyframeInterpolation Interpolation { get; init; }
    public required double LeftPx { get; init; }
    public Guid? EffectId { get; init; }
    public string? EffectParameterKey { get; init; }
    public string? CustomLabel { get; init; }

    public bool IsEffectKeyframe => EffectId.HasValue && !string.IsNullOrEmpty(EffectParameterKey);
    public string DisplayPropertyLabel => !string.IsNullOrEmpty(CustomLabel) ? CustomLabel! : PropertyType.ToString();
    public string ToolTipText => $"{DisplayPropertyLabel} @ {Frame}f ({Value:0.##}) [{Interpolation}]";

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class TimelinePropertyTrackItem : ObservableObject
{
    public required Guid LayerId { get; init; }
    public required AnimatedPropertyType PropertyType { get; init; }
    public required string DisplayName { get; init; }
    public Guid? EffectId { get; init; }
    public string? EffectParameterKey { get; init; }
    public bool IsEffectTrack => EffectId.HasValue && !string.IsNullOrEmpty(EffectParameterKey);
    public ObservableCollection<KeyframeMarker> Keyframes { get; init; } = [];

    [ObservableProperty]
    private string _formattedValue = "0.0";

    [ObservableProperty]
    private bool _isAnimated;

    [ObservableProperty]
    private bool _hasKeyframeAtPlayhead;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class TimelineLayerItem : ObservableObject
{
    public required Guid LayerId { get; init; }
    public required int Index { get; init; }
    public required string Name { get; init; }
    public required string LayerType { get; init; }
    public required string LabelColor { get; init; }
    public required string BlendMode { get; init; }
    public required double StartSeconds { get; init; }
    public required double DurationSeconds { get; init; }
    public double PixelsPerSecond { get; init; } = 80.0;
    public bool IsMissingMedia { get; init; }
    public IList<Point> WaveformPoints { get; init; } = [];
    public bool HasWaveform => WaveformPoints.Count > 1;

    public double BarLeftPx => StartSeconds * PixelsPerSecond;
    public double BarWidthPx => Math.Max(24.0, DurationSeconds * PixelsPerSecond);

    public ObservableCollection<KeyframeMarker> Keyframes { get; init; } = [];
    public ObservableCollection<TimelinePropertyTrackItem> PropertyTracks { get; init; } = [];

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isVisible = true;

    [ObservableProperty]
    private bool _isLocked;

    [ObservableProperty]
    private bool _isSolo;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isRenaming;

    [ObservableProperty]
    private string _editableName = string.Empty;
}
