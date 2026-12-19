using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;

namespace MotionStudio.UI.Models;

public sealed record TimelineFilmstripTile(Bitmap Thumbnail, double TileWidthPx);

public sealed partial class KeyframeMarker : ObservableObject
{
    public required Guid KeyframeId { get; init; }
    public required Guid LayerId { get; init; }
    public required AnimatedPropertyType PropertyType { get; init; }
    public required long Frame { get; init; }
    public required double Value { get; init; }
    public required KeyframeInterpolation Interpolation { get; init; }
    public Guid? EffectId { get; init; }
    public string? EffectParameterKey { get; init; }
    public string? CustomLabel { get; init; }

    public bool IsEffectKeyframe => EffectId.HasValue && !string.IsNullOrEmpty(EffectParameterKey);
    public string DisplayPropertyLabel => !string.IsNullOrEmpty(CustomLabel) ? CustomLabel! : PropertyType.ToString();
    public string ToolTipText => $"{DisplayPropertyLabel} @ {Frame}f ({Value:0.##}) [{Interpolation}]";

    [ObservableProperty]
    private double _leftPx;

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
    public Guid? MediaAssetId { get; init; }
    public bool IsMissingMedia { get; init; }
    public float[]? SourceWaveformPeaks { get; init; }
    public bool HasWaveform => WaveformPoints.Count > 1;
    public bool IsEffectLayer => string.Equals(LayerType, nameof(Domain.LayerType.Effect), StringComparison.OrdinalIgnoreCase);
    public bool IsImageLayer => string.Equals(LayerType, nameof(Domain.LayerType.Image), StringComparison.OrdinalIgnoreCase);
    public bool IsVideoLayer => string.Equals(LayerType, nameof(Domain.LayerType.Video), StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BarLeftPx), nameof(BarWidthPx))]
    private double _startSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BarLeftPx), nameof(BarWidthPx))]
    private double _durationSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BarLeftPx), nameof(BarWidthPx))]
    private double _pixelsPerSecond = 80.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWaveform))]
    private IList<Point> _waveformPoints = [];

    public ObservableCollection<TimelineFilmstripTile> FilmstripTiles { get; } = [];

    [ObservableProperty]
    private bool _hasFilmstrip;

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
    [NotifyPropertyChangedFor(nameof(DragVisualOpacity))]
    private bool _isDragging;

    [ObservableProperty]
    private bool _isRenaming;

    [ObservableProperty]
    private string _editableName = string.Empty;

    public double DragVisualOpacity => IsDragging ? 0.52 : 1.0;
    public double RowTotalHeightPx => 32.0 + (IsExpanded ? PropertyTracks.Count * 24.0 : 0.0);
}
