using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public enum GraphTangentHandleKind
{
    Incoming = 0,
    Outgoing = 1
}

public enum GraphHitTargetKind
{
    Empty = 0,
    TangentHandle = 1,
    KeyframeNode = 2,
    Playhead = 3,
    Curve = 4
}

public sealed record GraphHitTestResult(
    GraphHitTargetKind Kind,
    GraphTangentHandleNode? TangentHandle = null,
    GraphKeyframeNode? Node = null,
    GraphCurveSeries? Curve = null,
    double DistancePx = double.MaxValue);

public sealed record GraphRulerTick(double X, string Label);

public sealed partial class GraphPropertySeriesItem : ObservableObject
{
    public required AnimatedPropertyType PropertyType { get; init; }
    public required string ShortName { get; init; }
    public required string ColorHex { get; init; }

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private bool _isFocused;

    [ObservableProperty]
    private int _keyframeCount;

    public bool HasKeyframes => KeyframeCount > 0;
    public string BadgeText => KeyframeCount > 0 ? $"{ShortName} ({KeyframeCount})" : ShortName;
    public string ToolTipText => $"Toggle {PropertyType} curve in Graph Editor";

    partial void OnKeyframeCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasKeyframes));
        OnPropertyChanged(nameof(BadgeText));
    }
}

public sealed class GraphCurveSeries
{
    public required AnimatedPropertyType PropertyType { get; init; }
    public required string DisplayName { get; init; }
    public required string ColorHex { get; init; }
    public required IList<Point> Points { get; init; }
    public required bool IsFocused { get; init; }
    public required double MinPlot { get; init; }
    public required double MaxPlot { get; init; }

    public double StrokeThickness => IsFocused ? 2.1 : 1.45;
    public double CurveOpacity => IsFocused ? 1.0 : 0.78;
}

public sealed partial class GraphKeyframeNode : ObservableObject
{
    public required Guid KeyframeId { get; init; }
    public required AnimatedPropertyType PropertyType { get; init; }
    public required string ColorHex { get; init; }
    public required long Frame { get; init; }
    public required double Value { get; init; }
    public required KeyframeInterpolation Interpolation { get; init; }
    public required TangentMode TangentMode { get; init; }
    public required double X { get; init; }
    public required double Y { get; init; }

    public double VisualLeft => X - 8.0;
    public double VisualTop => Y - 8.0;
    public bool IsHold => Interpolation == KeyframeInterpolation.Hold;
    public string ToolTipText => $"{PropertyType} · Frame {Frame} · Value {Value:0.##} ({Interpolation})";

    [ObservableProperty]
    private bool _isSelected;
}

public sealed class GraphTangentHandleNode
{
    public required Guid KeyframeId { get; init; }
    public required AnimatedPropertyType PropertyType { get; init; }
    public required GraphTangentHandleKind Kind { get; init; }
    public required string ColorHex { get; init; }
    public required double AnchorX { get; init; }
    public required double AnchorY { get; init; }
    public required double HandleX { get; init; }
    public required double HandleY { get; init; }
    public required double SegmentStartX { get; init; }
    public required double SegmentStartY { get; init; }
    public required double SegmentEndX { get; init; }
    public required double SegmentEndY { get; init; }
    public required bool IsBroken { get; init; }

    public double HandleVisualLeft => HandleX - 8.0;
    public double HandleVisualTop => HandleY - 8.0;
    public Point LineStart => new(AnchorX, AnchorY);
    public Point LineEnd => new(HandleX, HandleY);

    public string ToolTipText => Kind == GraphTangentHandleKind.Outgoing
        ? "Outgoing Bezier tangent — drag to sculpt easing (hold Shift/Alt to break tangent)"
        : "Incoming Bezier tangent — drag to sculpt easing (hold Shift/Alt to break tangent)";
}

public sealed partial class GraphEditorViewModel : ObservableObject, IDisposable
{
    private const double DefaultGraphWidth = 640.0;
    private const double DefaultGraphHeight = 168.0;
    private const double PaddingX = 14.0;
    private const double PaddingY = 18.0;
    private const double HandleHitRadiusPx = 12.0;
    private const double NodeHitRadiusPx = 12.0;
    private const double PlayheadHitRadiusPx = 8.0;
    private const double CurveHitRadiusPx = 9.0;

    private sealed record ActiveTangentDragState(
        Guid LayerId,
        AnimatedPropertyType PropertyType,
        Guid KeyframeId,
        GraphTangentHandleKind HandleKind,
        IReadOnlyList<KeyframeTangentChange> InitialStates,
        IReadOnlyList<KeyframeTangentChange> LatestStates,
        bool HasChanged)
    {
        public IReadOnlyList<KeyframeTangentChange> LatestStates { get; set; } = LatestStates;
        public bool HasChanged { get; set; } = HasChanged;
    }

    private sealed record ActiveNodeDragState(
        Guid LayerId,
        Point StartCanvasPoint,
        IReadOnlyList<KeyframeTransformDelta> InitialStates,
        IReadOnlyDictionary<AnimatedPropertyType, double> PlotSpans,
        IReadOnlyList<KeyframeTransformDelta> LatestStates,
        bool HasMoved)
    {
        public IReadOnlyList<KeyframeTransformDelta> LatestStates { get; set; } = LatestStates;
        public bool HasMoved { get; set; } = HasMoved;
    }

    private sealed record ActiveCurveDragState(
        Guid LayerId,
        AnimatedPropertyType PropertyType,
        Point StartCanvasPoint,
        double PlotSpan,
        bool IsFlatBaseValue,
        Transform InitialTransform,
        double InitialBaseValue,
        IReadOnlyList<KeyframeTransformDelta> InitialKeyframes)
    {
        public Transform LatestTransform { get; set; } = InitialTransform;
        public double LatestBaseValue { get; set; } = InitialBaseValue;
        public IReadOnlyList<KeyframeTransformDelta> LatestKeyframes { get; set; } = InitialKeyframes;
        public bool HasMoved { get; set; }
    }

    private readonly IProjectSessionService _session;
    private readonly IPlaybackService _playback;
    private readonly IStudioStatusService _statusService;
    private readonly HashSet<AnimatedPropertyType> _visibleProperties = [AnimatedPropertyType.PositionX];
    private readonly HashSet<(AnimatedPropertyType PropertyType, Guid KeyframeId)> _selectedKeys = [];
    private readonly Dictionary<AnimatedPropertyType, (double MinPlot, double MaxPlot)> _plotRanges = [];
    private Dictionary<int, (double MinPlot, double MaxPlot, double RawMin, double RawMax)>? _frozenGroupRanges;
    private Guid? _lastLayerIdForAutoVisibility;
    private bool _isLoadingSelectedNode;
    private bool _suppressPropertyRebuild;
    private int _playheadSyncPending;
    private bool _disposed;

    private ActiveTangentDragState? _activeTangentDrag;
    private ActiveNodeDragState? _activeNodeDrag;
    private ActiveCurveDragState? _activeCurveDrag;
    private Point? _boxSelectOrigin;
    private HashSet<(AnimatedPropertyType PropertyType, Guid KeyframeId)> _boxSelectBaseline = [];

    [ObservableProperty]
    private double _canvasWidth = DefaultGraphWidth;

    [ObservableProperty]
    private double _canvasHeight = DefaultGraphHeight;

    [ObservableProperty]
    private double _zoomX = 1.0;

    [ObservableProperty]
    private double _zoomY = 1.0;

    [ObservableProperty]
    private double _panOffsetX;

    [ObservableProperty]
    private double _panOffsetY;

    [ObservableProperty]
    private AnimatedPropertyType _selectedProperty = AnimatedPropertyType.PositionX;

    [ObservableProperty]
    private GraphKeyframeNode? _selectedNode;

    [ObservableProperty]
    private KeyframeInterpolation _selectedInterpolation = KeyframeInterpolation.Linear;

    [ObservableProperty]
    private TangentMode _selectedTangentMode = TangentMode.Unified;

    [ObservableProperty]
    private decimal? _outHandleX = 0.42m;

    [ObservableProperty]
    private decimal? _outHandleY = 0.0m;

    [ObservableProperty]
    private decimal? _inHandleX = 0.58m;

    [ObservableProperty]
    private decimal? _inHandleY = 1.0m;

    [ObservableProperty]
    private IList<Point> _curvePoints = [];

    [ObservableProperty]
    private double _playheadX;

    [ObservableProperty]
    private string _maxValueLabel = "100";

    [ObservableProperty]
    private string _minValueLabel = "0";

    [ObservableProperty]
    private bool _isBoxSelecting;

    [ObservableProperty]
    private double _selectionBoxLeft;

    [ObservableProperty]
    private double _selectionBoxTop;

    [ObservableProperty]
    private double _selectionBoxWidth;

    [ObservableProperty]
    private double _selectionBoxHeight;

    public ObservableCollection<AnimatedPropertyType> AvailableProperties { get; } =
    [
        AnimatedPropertyType.PositionX,
        AnimatedPropertyType.PositionY,
        AnimatedPropertyType.ScaleX,
        AnimatedPropertyType.ScaleY,
        AnimatedPropertyType.Rotation,
        AnimatedPropertyType.Opacity
    ];

    public ObservableCollection<KeyframeInterpolation> InterpolationOptions { get; } =
    [
        KeyframeInterpolation.Linear,
        KeyframeInterpolation.EaseIn,
        KeyframeInterpolation.EaseOut,
        KeyframeInterpolation.EaseInOut,
        KeyframeInterpolation.Bezier,
        KeyframeInterpolation.Hold
    ];

    public ObservableCollection<GraphPropertySeriesItem> PropertyLegend { get; } = [];
    public ObservableCollection<GraphCurveSeries> Curves { get; } = [];
    public ObservableCollection<GraphKeyframeNode> Nodes { get; } = [];
    public ObservableCollection<GraphTangentHandleNode> TangentHandles { get; } = [];
    public ObservableCollection<GraphRulerTick> RulerTicks { get; } = [];

    public int SelectedNodeCount => _selectedKeys.Count;
    public bool HasSelectedNode => _selectedKeys.Count > 0 || SelectedNode is not null;
    public bool HasSelectedLayer => _session.SelectedLayer is not null;
    public bool IsSelectedLayerLocked => _session.SelectedLayer?.IsLocked ?? false;
    public bool CanEditGraph => HasSelectedLayer && !IsSelectedLayerLocked;
    public bool CanEditSelectedNodes => HasSelectedNode && CanEditGraph;
    public bool IsBezierSelected => SelectedInterpolation == KeyframeInterpolation.Bezier;
    public bool IsUnifiedTangents => SelectedTangentMode == TangentMode.Unified;
    public bool IsBrokenTangents => SelectedTangentMode == TangentMode.Broken;
    public string TangentModeLabel => IsBrokenTangents ? "Broken" : "Unified";
    public string ZoomLabel => $"{ZoomX * 100.0:0}%";
    public bool IsViewTransformed =>
        Math.Abs(ZoomX - 1.0) > 0.01 ||
        Math.Abs(ZoomY - 1.0) > 0.01 ||
        Math.Abs(PanOffsetX) > 0.5 ||
        Math.Abs(PanOffsetY) > 0.5;

    public string SelectionSummaryText => SelectedNodeCount switch
    {
        0 => IsSelectedLayerLocked ? "Layer locked" : "Drag curve, nodes, or double-click to add keyframe",
        1 => SelectedNode is not null ? $"{GetShortPropertyName(SelectedNode.PropertyType)} @ {SelectedNode.Frame}f ({SelectedNode.Value:0.##})" : "1 keyframe",
        _ => $"{SelectedNodeCount} keyframes selected"
    };

    private double PlotWidth => Math.Max(40.0, CanvasWidth - (PaddingX * 2.0));
    private double PlotHeight => Math.Max(40.0, CanvasHeight - (PaddingY * 2.0));

    public GraphEditorViewModel(
        IProjectSessionService session,
        IPlaybackService playback,
        IStudioStatusService statusService)
    {
        _session = session;
        _playback = playback;
        _statusService = statusService;

        foreach (var propType in AvailableProperties)
        {
            PropertyLegend.Add(new GraphPropertySeriesItem
            {
                PropertyType = propType,
                ShortName = GetShortPropertyName(propType),
                ColorHex = GetPropertyColorHex(propType),
                IsVisible = _visibleProperties.Contains(propType),
                IsFocused = propType == _selectedProperty
            });
        }

        _session.SelectedLayerChanged += OnSessionGraphChanged;
        _session.AnimationChanged += OnSessionGraphChanged;
        _session.LayersChanged += OnSessionGraphChanged;
        _session.ActiveCompositionChanged += OnSessionGraphChanged;
        _session.ProjectStateChanged += OnSessionGraphChanged;

        _playback.FrameChanged += OnPlaybackFrameChanged;

        RebuildGraph();
        UpdatePlayheadX();
    }

    private void OnSessionGraphChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            UiThread.Run(() =>
            {
                if (!_disposed)
                {
                    RebuildGraph();
                }
            });
        }
    }

    private void OnPlaybackFrameChanged(object? sender, EventArgs e)
    {
        if (!_disposed && Interlocked.Exchange(ref _playheadSyncPending, 1) == 0)
        {
            UiThread.Run(() =>
            {
                Interlocked.Exchange(ref _playheadSyncPending, 0);
                if (!_disposed)
                {
                    UpdatePlayheadX();
                }
            });
        }
    }

    public static string GetPropertyColorHex(AnimatedPropertyType propertyType) => propertyType switch
    {
        AnimatedPropertyType.PositionX => "#C4635C",
        AnimatedPropertyType.PositionY => "#5FA36F",
        AnimatedPropertyType.ScaleX => "#4389D8",
        AnimatedPropertyType.ScaleY => "#549E9C",
        AnimatedPropertyType.Rotation => "#C99A49",
        AnimatedPropertyType.Opacity => "#9678B8",
        _ => "#4389D8"
    };

    public static string GetShortPropertyName(AnimatedPropertyType propertyType) => propertyType switch
    {
        AnimatedPropertyType.PositionX => "Pos X",
        AnimatedPropertyType.PositionY => "Pos Y",
        AnimatedPropertyType.ScaleX => "Scale X",
        AnimatedPropertyType.ScaleY => "Scale Y",
        AnimatedPropertyType.Rotation => "Rot",
        AnimatedPropertyType.Opacity => "Opacity",
        _ => propertyType.ToString()
    };

    // -------------------------------------------------------------------------
    // Viewport Sizing, Pan, Zoom & Coordinate Mapping
    // -------------------------------------------------------------------------

    public void UpdateViewportSize(double width, double height)
    {
        if (width < 120.0 || height < 60.0)
        {
            return;
        }

        if (Math.Abs(width - CanvasWidth) < 1.0 && Math.Abs(height - CanvasHeight) < 1.0)
        {
            return;
        }

        CanvasWidth = width;
        CanvasHeight = height;
        RebuildGraph();
    }

    public void ZoomAtPoint(double wheelDeltaY, Point anchorPoint, bool zoomVertical = false)
    {
        if (Math.Abs(wheelDeltaY) < 0.001)
        {
            return;
        }

        var factor = wheelDeltaY > 0 ? 1.18 : (1.0 / 1.18);
        if (zoomVertical)
        {
            var oldZoomY = ZoomY;
            var nextZoomY = Math.Clamp(oldZoomY * factor, 0.5, 8.0);
            if (Math.Abs(nextZoomY - oldZoomY) < 0.0001)
            {
                return;
            }

            var centerY = CanvasHeight * 0.5;
            var ratio = nextZoomY / oldZoomY;
            PanOffsetY = (anchorPoint.Y - centerY) - (((anchorPoint.Y - centerY) - PanOffsetY) * ratio);
            ZoomY = nextZoomY;
        }
        else
        {
            var oldZoomX = ZoomX;
            var nextZoomX = Math.Clamp(oldZoomX * factor, 0.5, 12.0);
            if (Math.Abs(nextZoomX - oldZoomX) < 0.0001)
            {
                return;
            }

            var ratio = nextZoomX / oldZoomX;
            var relX = anchorPoint.X - PaddingX;
            PanOffsetX = relX - ((relX - PanOffsetX) * ratio);
            ZoomX = nextZoomX;
        }

        ClampPanOffsets();
        NotifyViewTransformChanged();
        RebuildGraph();
    }

    public void PanByDelta(double deltaX, double deltaY)
    {
        if (Math.Abs(deltaX) < 0.01 && Math.Abs(deltaY) < 0.01)
        {
            return;
        }

        PanOffsetX += deltaX;
        PanOffsetY += deltaY;
        ClampPanOffsets();
        NotifyViewTransformChanged();
        RebuildGraph();
    }

    [RelayCommand]
    private void ResetView()
    {
        ZoomX = 1.0;
        ZoomY = 1.0;
        PanOffsetX = 0.0;
        PanOffsetY = 0.0;
        NotifyViewTransformChanged();
        RebuildGraph();
        _statusService.SetStatus("Graph Editor view reset to fit");
    }

    private void ClampPanOffsets()
    {
        var maxPanX = Math.Max(120.0, PlotWidth * ZoomX);
        var maxPanY = Math.Max(120.0, PlotHeight * ZoomY);
        PanOffsetX = Math.Clamp(PanOffsetX, -maxPanX, maxPanX);
        PanOffsetY = Math.Clamp(PanOffsetY, -maxPanY, maxPanY);
    }

    private void NotifyViewTransformChanged()
    {
        OnPropertyChanged(nameof(ZoomLabel));
        OnPropertyChanged(nameof(IsViewTransformed));
    }

    public double MapFrameToX(double frame)
    {
        var totalFrames = Math.Max(1.0, _playback.TotalFrames);
        return PaddingX + (((frame / totalFrames) * PlotWidth) * ZoomX) + PanOffsetX;
    }

    public double MapXToFrame(double x)
    {
        var totalFrames = Math.Max(1.0, _playback.TotalFrames);
        var norm = ((x - PaddingX - PanOffsetX) / Math.Max(0.01, ZoomX)) / PlotWidth;
        return Math.Clamp(norm * totalFrames, 0.0, totalFrames);
    }

    public double MapValueToY(double val, double minPlot, double maxPlot)
    {
        var plotSpan = Math.Max(1e-6, maxPlot - minPlot);
        var norm = (val - minPlot) / plotSpan;
        var baseY = (CanvasHeight - PaddingY) - (norm * PlotHeight);
        var centerY = CanvasHeight * 0.5;
        return centerY + ((baseY - centerY) * ZoomY) + PanOffsetY;
    }

    public double MapYToValue(double y, double minPlot, double maxPlot)
    {
        var plotSpan = Math.Max(1e-6, maxPlot - minPlot);
        var centerY = CanvasHeight * 0.5;
        var baseY = centerY + ((y - centerY - PanOffsetY) / Math.Max(0.01, ZoomY));
        var norm = ((CanvasHeight - PaddingY) - baseY) / PlotHeight;
        return minPlot + (norm * plotSpan);
    }

    // -------------------------------------------------------------------------
    // Authoritative Pixel-Space Hit-Testing
    // -------------------------------------------------------------------------

    public GraphHitTestResult HitTestCanvas(Point pt)
    {
        // 1. Bezier Tangent Handles (highest priority, generous 12px hit radius)
        if (!IsSelectedLayerLocked && TangentHandles.Count > 0)
        {
            GraphTangentHandleNode? bestHandle = null;
            var bestDist = HandleHitRadiusPx;
            for (var i = TangentHandles.Count - 1; i >= 0; i--)
            {
                var h = TangentHandles[i];
                var d = double.Hypot(pt.X - h.HandleX, pt.Y - h.HandleY);
                if (d <= bestDist)
                {
                    bestDist = d;
                    bestHandle = h;
                }
            }

            if (bestHandle is not null)
            {
                return new GraphHitTestResult(GraphHitTargetKind.TangentHandle, TangentHandle: bestHandle, DistancePx: bestDist);
            }
        }

        // 2. Keyframe Anchor Nodes (12px hit radius, preferring selected / focused nodes)
        if (Nodes.Count > 0)
        {
            GraphKeyframeNode? bestNode = null;
            var bestScore = NodeHitRadiusPx + 1.0;
            var bestDist = double.MaxValue;
            for (var i = Nodes.Count - 1; i >= 0; i--)
            {
                var n = Nodes[i];
                var d = double.Hypot(pt.X - n.X, pt.Y - n.Y);
                if (d <= NodeHitRadiusPx)
                {
                    var score = n.IsSelected ? d - 1.5 : d;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestDist = d;
                        bestNode = n;
                    }
                }
            }

            if (bestNode is not null)
            {
                return new GraphHitTestResult(GraphHitTargetKind.KeyframeNode, Node: bestNode, DistancePx: bestDist);
            }
        }

        // 3. Playhead Line (±8px horizontal hit band)
        var playheadDist = Math.Abs(pt.X - PlayheadX);
        if (playheadDist <= PlayheadHitRadiusPx && pt.X >= 0 && pt.X <= CanvasWidth)
        {
            return new GraphHitTestResult(GraphHitTargetKind.Playhead, DistancePx: playheadDist);
        }

        // 4. Curve / Flat Value Line (±9px perpendicular distance to any visible curve segment)
        if (Curves.Count > 0)
        {
            GraphCurveSeries? bestCurve = null;
            var bestScore = CurveHitRadiusPx + 1.0;
            var bestDist = double.MaxValue;
            foreach (var curve in Curves)
            {
                var dist = DistanceToPolyline(pt, curve.Points);
                if (dist <= CurveHitRadiusPx)
                {
                    var score = curve.IsFocused ? dist - 1.5 : dist;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestDist = dist;
                        bestCurve = curve;
                    }
                }
            }

            if (bestCurve is not null)
            {
                return new GraphHitTestResult(GraphHitTargetKind.Curve, Curve: bestCurve, DistancePx: bestDist);
            }
        }

        return new GraphHitTestResult(GraphHitTargetKind.Empty);
    }

    private static double DistanceToPolyline(Point pt, IList<Point> points)
    {
        if (points.Count == 0)
        {
            return double.MaxValue;
        }

        if (points.Count == 1)
        {
            return double.Hypot(pt.X - points[0].X, pt.Y - points[0].Y);
        }

        var minDist = double.MaxValue;
        for (var i = 0; i < points.Count - 1; i++)
        {
            var d = DistanceToSegment(pt, points[i], points[i + 1]);
            if (d < minDist)
            {
                minDist = d;
            }
        }

        return minDist;
    }

    private static double DistanceToSegment(Point p, Point a, Point b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lenSq = (dx * dx) + (dy * dy);
        if (lenSq <= 1e-9)
        {
            return double.Hypot(p.X - a.X, p.Y - a.Y);
        }

        var t = Math.Clamp((((p.X - a.X) * dx) + ((p.Y - a.Y) * dy)) / lenSq, 0.0, 1.0);
        var projX = a.X + (t * dx);
        var projY = a.Y + (t * dy);
        return double.Hypot(p.X - projX, p.Y - projY);
    }

    // -------------------------------------------------------------------------
    // Playhead Scrubbing & Double-Click Add Keyframe
    // -------------------------------------------------------------------------

    public void ScrubPlayheadToCanvasX(double canvasX)
    {
        var targetFrame = (long)Math.Round(MapXToFrame(canvasX));
        _playback.SeekToFrame(targetFrame);
        UpdatePlayheadX();
        _statusService.SetStatus($"Playhead: {_playback.Timecode} ({_playback.CurrentFrame}f)");
    }

    public GraphKeyframeNode? AddKeyframeAtCanvasPoint(Point canvasPoint, GraphCurveSeries? hitCurve = null)
    {
        var layer = _session.SelectedLayer;
        if (layer is null || layer.IsLocked)
        {
            return null;
        }

        var propType = hitCurve?.PropertyType ?? SelectedProperty;
        var frame = (long)Math.Round(MapXToFrame(canvasPoint.X));

        double value;
        if (hitCurve is not null)
        {
            var prop = layer.GetAnimatedProperty(propType);
            value = AnimationEvaluator.Evaluate(prop, frame, layer.GetBasePropertyValue(propType));
        }
        else if (_plotRanges.TryGetValue(propType, out var range))
        {
            value = Math.Round(MapYToValue(canvasPoint.Y, range.MinPlot, range.MaxPlot), 2);
        }
        else
        {
            value = layer.GetBasePropertyValue(propType);
        }

        if (propType == AnimatedPropertyType.Opacity)
        {
            value = Math.Clamp(value, 0.0, 100.0);
        }

        var kf = _session.AddOrUpdateKeyframe(layer.LayerId, propType, frame, value);
        var createdNode = Nodes.FirstOrDefault(n => n.KeyframeId == kf.KeyframeId && n.PropertyType == propType);
        if (createdNode is not null)
        {
            SelectNode(createdNode);
        }

        _statusService.SetStatus($"Added {propType} keyframe @ {frame}f ({value:0.##})");
        return createdNode;
    }

    // -------------------------------------------------------------------------
    // Flat Value Line / Curve Segment Vertical Drag (Atomic Single Undo Entry)
    // -------------------------------------------------------------------------

    public bool BeginCurveDrag(GraphCurveSeries curve, Point startCanvasPoint)
    {
        var layer = _session.SelectedLayer;
        if (layer is null || layer.IsLocked)
        {
            return false;
        }

        var propType = curve.PropertyType;
        if (SelectedProperty != propType)
        {
            _suppressPropertyRebuild = true;
            try
            {
                SelectedProperty = propType;
            }
            finally
            {
                _suppressPropertyRebuild = false;
            }
        }

        FreezePlotRanges(layer);
        var plotSpan = Math.Max(1.0, curve.MaxPlot - curve.MinPlot);
        var prop = layer.GetAnimatedProperty(propType);

        if (prop is null || prop.Keyframes.Count == 0)
        {
            _activeCurveDrag = new ActiveCurveDragState(
                LayerId: layer.LayerId,
                PropertyType: propType,
                StartCanvasPoint: startCanvasPoint,
                PlotSpan: plotSpan,
                IsFlatBaseValue: true,
                InitialTransform: layer.Transform with { },
                InitialBaseValue: layer.GetBasePropertyValue(propType),
                InitialKeyframes: []);
            return true;
        }

        // Keyframed curve: identify segment [k1 -> k2] under cursor (or all selected / single keyframe)
        var clickFrame = MapXToFrame(startCanvasPoint.X);
        var kfs = prop.Keyframes;
        var segmentKeys = new List<Keyframe>();

        if (kfs.Count == 1)
        {
            segmentKeys.Add(kfs[0]);
        }
        else if (clickFrame <= kfs[0].Frame)
        {
            segmentKeys.Add(kfs[0]);
        }
        else if (clickFrame >= kfs[^1].Frame)
        {
            segmentKeys.Add(kfs[^1]);
        }
        else
        {
            for (var i = 0; i < kfs.Count - 1; i++)
            {
                if (clickFrame >= kfs[i].Frame && clickFrame <= kfs[i + 1].Frame)
                {
                    segmentKeys.Add(kfs[i]);
                    segmentKeys.Add(kfs[i + 1]);
                    break;
                }
            }
        }

        if (segmentKeys.Count == 0)
        {
            return false;
        }

        _selectedKeys.Clear();
        var initialDeltas = new List<KeyframeTransformDelta>(segmentKeys.Count);
        foreach (var k in segmentKeys)
        {
            _selectedKeys.Add((propType, k.KeyframeId));
            initialDeltas.Add(new KeyframeTransformDelta(propType, k.KeyframeId, k.Frame, k.Value));
        }

        _activeCurveDrag = new ActiveCurveDragState(
            LayerId: layer.LayerId,
            PropertyType: propType,
            StartCanvasPoint: startCanvasPoint,
            PlotSpan: plotSpan,
            IsFlatBaseValue: false,
            InitialTransform: layer.Transform with { },
            InitialBaseValue: layer.GetBasePropertyValue(propType),
            InitialKeyframes: initialDeltas);

        SyncSelectionVisualsAndHandles(null);
        return true;
    }

    public void UpdateCurveDrag(Point currentCanvasPoint)
    {
        var drag = _activeCurveDrag;
        var layer = _session.SelectedLayer;
        if (drag is null || layer is null || layer.LayerId != drag.LayerId || layer.IsLocked)
        {
            return;
        }

        var dy = currentCanvasPoint.Y - drag.StartCanvasPoint.Y;
        var valueDelta = (-dy / Math.Max(1.0, PlotHeight * ZoomY)) * drag.PlotSpan;

        if (drag.IsFlatBaseValue)
        {
            var nextValue = Math.Round(drag.InitialBaseValue + valueDelta, 2);
            if (drag.PropertyType == AnimatedPropertyType.Opacity)
            {
                nextValue = Math.Clamp(nextValue, 0.0, 100.0);
                if (Math.Abs(nextValue - drag.LatestBaseValue) < 0.001)
                {
                    return;
                }

                drag.LatestBaseValue = nextValue;
                drag.HasMoved = Math.Abs(nextValue - drag.InitialBaseValue) > 0.001;
                layer.SetOpacity(nextValue);
                RebuildGraph();
                return;
            }

            var nextTransform = ApplyBaseTransformValue(drag.InitialTransform, drag.PropertyType, nextValue);
            drag.LatestBaseValue = nextValue;
            drag.LatestTransform = nextTransform;
            drag.HasMoved = Math.Abs(nextValue - drag.InitialBaseValue) > 0.001;
            _session.PreviewLayerTransform(drag.LayerId, nextTransform);
            RebuildGraph();
            return;
        }

        var updated = new List<KeyframeTransformDelta>(drag.InitialKeyframes.Count);
        var moved = false;
        foreach (var init in drag.InitialKeyframes)
        {
            var nextVal = Math.Round(init.Value + valueDelta, 3);
            if (init.PropertyType == AnimatedPropertyType.Opacity)
            {
                nextVal = Math.Clamp(nextVal, 0.0, 100.0);
            }

            if (Math.Abs(nextVal - init.Value) > 0.001)
            {
                moved = true;
            }

            updated.Add(init with { Value = nextVal });
        }

        drag.LatestKeyframes = updated;
        drag.HasMoved = moved;
        _session.PreviewBatchMoveKeyframes(drag.LayerId, updated);
    }

    public void EndCurveDrag()
    {
        var drag = _activeCurveDrag;
        _activeCurveDrag = null;
        UnfreezePlotRanges();

        if (drag is null || !drag.HasMoved)
        {
            RebuildGraph();
            return;
        }

        if (drag.IsFlatBaseValue)
        {
            if (drag.PropertyType == AnimatedPropertyType.Opacity)
            {
                var layer = _session.ActiveComposition?.FindLayer(drag.LayerId);
                if (layer is not null)
                {
                    // Restore initial opacity so SetLayerOpacity records a single clean Undo entry from initial -> final
                    layer.SetOpacity(drag.InitialBaseValue);
                    _session.SetLayerOpacity(drag.LayerId, drag.LatestBaseValue);
                }
            }
            else
            {
                _session.CommitLayerTransform(drag.LayerId, drag.InitialTransform, drag.LatestTransform);
            }

            _statusService.SetStatus($"Adjusted {drag.PropertyType} to {drag.LatestBaseValue:0.##}");
            RebuildGraph();
            return;
        }

        _session.CommitBatchMoveKeyframes(drag.LayerId, drag.InitialKeyframes, drag.LatestKeyframes);
        _statusService.SetStatus($"Adjusted {drag.PropertyType} curve segment");
        RebuildGraph();
    }

    private static Transform ApplyBaseTransformValue(Transform baseTransform, AnimatedPropertyType propType, double value)
        => propType switch
        {
            AnimatedPropertyType.PositionX => baseTransform with { PositionX = value },
            AnimatedPropertyType.PositionY => baseTransform with { PositionY = value },
            AnimatedPropertyType.ScaleX => baseTransform with { ScaleX = Math.Clamp(value, -10000.0, 10000.0) },
            AnimatedPropertyType.ScaleY => baseTransform with { ScaleY = Math.Clamp(value, -10000.0, 10000.0) },
            AnimatedPropertyType.Rotation => baseTransform with { Rotation = value },
            _ => baseTransform
        };

    // -------------------------------------------------------------------------
    // Property & Selection Commands
    // -------------------------------------------------------------------------

    partial void OnSelectedPropertyChanged(AnimatedPropertyType value)
    {
        _visibleProperties.Add(value);
        if (!_suppressPropertyRebuild)
        {
            RebuildGraph();
        }
    }

    partial void OnSelectedInterpolationChanged(KeyframeInterpolation value)
    {
        OnPropertyChanged(nameof(IsBezierSelected));
        if (!_isLoadingSelectedNode)
        {
            ApplyInterpolationToSelectedNodes();
        }
    }

    partial void OnSelectedTangentModeChanged(TangentMode value)
    {
        OnPropertyChanged(nameof(IsUnifiedTangents));
        OnPropertyChanged(nameof(IsBrokenTangents));
        OnPropertyChanged(nameof(TangentModeLabel));
        if (!_isLoadingSelectedNode)
        {
            ApplyInterpolationToSelectedNodes();
        }
    }

    partial void OnOutHandleXChanged(decimal? value)
    {
        if (!_isLoadingSelectedNode) ApplyInterpolationToSelectedNodes();
    }

    partial void OnOutHandleYChanged(decimal? value)
    {
        if (!_isLoadingSelectedNode) ApplyInterpolationToSelectedNodes();
    }

    partial void OnInHandleXChanged(decimal? value)
    {
        if (!_isLoadingSelectedNode) ApplyInterpolationToSelectedNodes();
    }

    partial void OnInHandleYChanged(decimal? value)
    {
        if (!_isLoadingSelectedNode) ApplyInterpolationToSelectedNodes();
    }

    [RelayCommand]
    private void TogglePropertyVisibility(GraphPropertySeriesItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (_visibleProperties.Contains(item.PropertyType))
        {
            if (_visibleProperties.Count > 1)
            {
                _visibleProperties.Remove(item.PropertyType);
                if (SelectedProperty == item.PropertyType)
                {
                    SelectedProperty = _visibleProperties.First();
                    return;
                }
            }
        }
        else
        {
            _visibleProperties.Add(item.PropertyType);
            SelectedProperty = item.PropertyType;
            return;
        }

        RebuildGraph();
    }

    [RelayCommand]
    private void ShowAllAnimatedProperties()
    {
        var layer = _session.SelectedLayer;
        if (layer is null)
        {
            return;
        }

        var animated = AvailableProperties
            .Where(p => layer.GetAnimatedProperty(p) is { IsAnimated: true })
            .ToList();

        _visibleProperties.Clear();
        if (animated.Count > 0)
        {
            foreach (var p in animated)
            {
                _visibleProperties.Add(p);
            }

            if (!_visibleProperties.Contains(SelectedProperty))
            {
                SelectedProperty = animated[0];
                return;
            }
        }
        else
        {
            _visibleProperties.Add(SelectedProperty);
        }

        RebuildGraph();
    }

    [RelayCommand]
    private void SelectNode(GraphKeyframeNode? node)
        => SelectNodeWithModifiers(node, toggleMultiSelect: false);

    public void SelectNodeWithModifiers(GraphKeyframeNode? node, bool toggleMultiSelect)
    {
        if (node is null)
        {
            if (!toggleMultiSelect)
            {
                ClearSelection();
            }
            return;
        }

        var key = (node.PropertyType, node.KeyframeId);
        if (toggleMultiSelect)
        {
            if (!_selectedKeys.Remove(key))
            {
                _selectedKeys.Add(key);
            }
        }
        else
        {
            _selectedKeys.Clear();
            _selectedKeys.Add(key);
        }

        if (SelectedProperty != node.PropertyType && _selectedKeys.Contains(key))
        {
            _suppressPropertyRebuild = true;
            try
            {
                SelectedProperty = node.PropertyType;
            }
            finally
            {
                _suppressPropertyRebuild = false;
            }
        }

        SyncSelectionVisualsAndHandles(preferredPrimary: _selectedKeys.Contains(key) ? node : null);
        _statusService.SetStatus(SelectedNodeCount > 1
            ? $"Selected {SelectedNodeCount} graph keyframes"
            : $"Graph keyframe: {node.PropertyType} @ {node.Frame}f ({node.Value:0.##})");
    }

    public void ClearSelection()
    {
        if (_selectedKeys.Count == 0 && SelectedNode is null)
        {
            return;
        }

        _selectedKeys.Clear();
        SyncSelectionVisualsAndHandles(preferredPrimary: null);
    }

    public bool IsNodeSelected(GraphKeyframeNode node)
        => _selectedKeys.Contains((node.PropertyType, node.KeyframeId));

    public void BeginBoxSelection(Point origin, bool additive)
    {
        _boxSelectOrigin = origin;
        _boxSelectBaseline = additive ? [.. _selectedKeys] : [];
        if (!additive)
        {
            _selectedKeys.Clear();
        }

        IsBoxSelecting = true;
        UpdateBoxSelection(origin);
    }

    public void UpdateBoxSelection(Point current)
    {
        if (!_boxSelectOrigin.HasValue)
        {
            return;
        }

        var origin = _boxSelectOrigin.Value;
        var left = Math.Clamp(Math.Min(origin.X, current.X), 0.0, CanvasWidth);
        var top = Math.Clamp(Math.Min(origin.Y, current.Y), 0.0, CanvasHeight);
        var right = Math.Clamp(Math.Max(origin.X, current.X), 0.0, CanvasWidth);
        var bottom = Math.Clamp(Math.Max(origin.Y, current.Y), 0.0, CanvasHeight);

        SelectionBoxLeft = left;
        SelectionBoxTop = top;
        SelectionBoxWidth = Math.Max(1.0, right - left);
        SelectionBoxHeight = Math.Max(1.0, bottom - top);

        _selectedKeys.Clear();
        foreach (var k in _boxSelectBaseline)
        {
            _selectedKeys.Add(k);
        }

        GraphKeyframeNode? lastHit = null;
        foreach (var node in Nodes)
        {
            if (node.X >= left && node.X <= right && node.Y >= top && node.Y <= bottom)
            {
                _selectedKeys.Add((node.PropertyType, node.KeyframeId));
                lastHit = node;
            }
        }

        SyncSelectionVisualsAndHandles(preferredPrimary: lastHit);
    }

    public void EndBoxSelection()
    {
        _boxSelectOrigin = null;
        _boxSelectBaseline.Clear();
        IsBoxSelecting = false;
        SelectionBoxWidth = 0;
        SelectionBoxHeight = 0;

        if (_selectedKeys.Count > 0)
        {
            _statusService.SetStatus($"Selected {_selectedKeys.Count} keyframe(s)");
        }
    }

    [RelayCommand]
    private void AddKeyframeAtPlayhead()
    {
        var layer = _session.SelectedLayer;
        if (layer is null || layer.IsLocked)
        {
            return;
        }

        var frame = _playback.CurrentFrame;
        var prop = layer.GetAnimatedProperty(SelectedProperty);
        var val = AnimationEvaluator.Evaluate(prop, frame, layer.GetBasePropertyValue(SelectedProperty));
        var kf = _session.AddOrUpdateKeyframe(layer.LayerId, SelectedProperty, frame, val);
        var matchingNode = Nodes.FirstOrDefault(n => n.KeyframeId == kf.KeyframeId && n.PropertyType == SelectedProperty);
        if (matchingNode is not null)
        {
            SelectNode(matchingNode);
        }

        _statusService.SetStatus($"Added {SelectedProperty} keyframe @ {frame}f ({val:0.##})");
    }

    [RelayCommand]
    private void DeleteSelectedNode()
    {
        var layer = _session.SelectedLayer;
        if (layer is null || layer.IsLocked || !HasSelectedNode)
        {
            return;
        }

        var targets = GetSelectedTargetsList();
        var removed = _session.BatchRemoveKeyframes(layer.LayerId, targets);
        if (removed > 0)
        {
            _selectedKeys.Clear();
            SelectedNode = null;
            NotifySelectionState();
            _statusService.SetStatus(removed == 1
                ? "Deleted 1 keyframe"
                : $"Deleted {removed} keyframes");
        }
    }

    [RelayCommand]
    private void ApplyEasingPreset(string? presetName)
    {
        var layer = _session.SelectedLayer;
        if (layer is null || layer.IsLocked || !HasSelectedNode || string.IsNullOrWhiteSpace(presetName))
        {
            return;
        }

        var targets = GetSelectedTargetsList();
        var (interp, inH, outH, tangentMode) = ResolveEasingPreset(presetName);

        _session.BatchUpdateKeyframeInterpolation(
            layer.LayerId,
            targets,
            interp,
            inH,
            outH,
            tangentMode);

        _statusService.SetStatus($"Applied {presetName} easing to {targets.Count} keyframe(s)");
    }

    [RelayCommand]
    private void ToggleTangentMode()
    {
        var layer = _session.SelectedLayer;
        if (layer is null || layer.IsLocked || !HasSelectedNode)
        {
            return;
        }

        var nextMode = SelectedTangentMode == TangentMode.Unified ? TangentMode.Broken : TangentMode.Unified;
        SelectedTangentMode = nextMode;
        _statusService.SetStatus($"Tangent mode: {nextMode}");
    }

    public static (KeyframeInterpolation Interpolation, BezierHandle InHandle, BezierHandle OutHandle, TangentMode TangentMode) ResolveEasingPreset(string presetName)
        => presetName.Trim().ToLowerInvariant() switch
        {
            "linear" => (KeyframeInterpolation.Linear, BezierHandle.LinearIn, BezierHandle.LinearOut, TangentMode.Unified),
            "easyease" or "easy ease" or "easeinout" => (KeyframeInterpolation.Bezier, BezierHandle.EasyEaseIn, BezierHandle.EasyEaseOut, TangentMode.Unified),
            "easein" or "ease in" => (KeyframeInterpolation.EaseIn, BezierHandle.EaseInInHandle, BezierHandle.EaseInOutHandle, TangentMode.Unified),
            "easeout" or "ease out" => (KeyframeInterpolation.EaseOut, BezierHandle.EaseOutInHandle, BezierHandle.EaseOutOutHandle, TangentMode.Unified),
            "hold" => (KeyframeInterpolation.Hold, BezierHandle.LinearIn, BezierHandle.LinearOut, TangentMode.Broken),
            _ => (KeyframeInterpolation.Bezier, BezierHandle.DefaultIn, BezierHandle.DefaultOut, TangentMode.Unified)
        };

    // -------------------------------------------------------------------------
    // Multi-Keyframe Interactive Node Drag (Atomic Single Undo/Redo Entry)
    // -------------------------------------------------------------------------

    public bool BeginNodeDrag(GraphKeyframeNode node, Point startCanvasPoint, bool toggleMultiSelect)
    {
        var layer = _session.SelectedLayer;
        if (layer is null || layer.IsLocked)
        {
            return false;
        }

        if (toggleMultiSelect)
        {
            SelectNodeWithModifiers(node, toggleMultiSelect: true);
        }
        else if (!IsNodeSelected(node))
        {
            SelectNodeWithModifiers(node, toggleMultiSelect: false);
        }

        FreezePlotRanges(layer);
        var initialStates = new List<KeyframeTransformDelta>(_selectedKeys.Count);
        var spans = new Dictionary<AnimatedPropertyType, double>();

        foreach (var (propType, kfId) in _selectedKeys)
        {
            var kf = layer.GetAnimatedProperty(propType)?.FindKeyframe(kfId);
            if (kf is null)
            {
                continue;
            }

            initialStates.Add(new KeyframeTransformDelta(propType, kfId, kf.Frame, kf.Value));
            if (!spans.ContainsKey(propType))
            {
                spans[propType] = _plotRanges.TryGetValue(propType, out var range)
                    ? Math.Max(1.0, range.MaxPlot - range.MinPlot)
                    : 100.0;
            }
        }

        if (initialStates.Count == 0)
        {
            UnfreezePlotRanges();
            return false;
        }

        _activeNodeDrag = new ActiveNodeDragState(
            LayerId: layer.LayerId,
            StartCanvasPoint: startCanvasPoint,
            InitialStates: initialStates,
            PlotSpans: spans,
            LatestStates: initialStates,
            HasMoved: false);
        return true;
    }

    public void UpdateNodeDrag(Point currentCanvasPoint)
    {
        var drag = _activeNodeDrag;
        var layer = _session.SelectedLayer;
        if (drag is null || layer is null || layer.LayerId != drag.LayerId || layer.IsLocked)
        {
            return;
        }

        var dx = currentCanvasPoint.X - drag.StartCanvasPoint.X;
        var dy = currentCanvasPoint.Y - drag.StartCanvasPoint.Y;
        var totalFrames = Math.Max(1L, _playback.TotalFrames);
        var deltaFrames = (long)Math.Round((dx / Math.Max(1.0, PlotWidth * ZoomX)) * totalFrames);
        var effectivePlotHeight = Math.Max(1.0, PlotHeight * ZoomY);

        var updated = new List<KeyframeTransformDelta>(drag.InitialStates.Count);
        var moved = false;

        foreach (var init in drag.InitialStates)
        {
            var nextFrame = Math.Clamp(init.Frame + deltaFrames, 0L, totalFrames);
            var span = drag.PlotSpans.GetValueOrDefault(init.PropertyType, 100.0);
            var valueDelta = (-dy / effectivePlotHeight) * span;
            var nextValue = Math.Round(init.Value + valueDelta, 3);
            if (init.PropertyType == AnimatedPropertyType.Opacity)
            {
                nextValue = Math.Clamp(nextValue, 0.0, 100.0);
            }

            if (nextFrame != init.Frame || Math.Abs(nextValue - init.Value) > 0.001)
            {
                moved = true;
            }

            updated.Add(new KeyframeTransformDelta(init.PropertyType, init.KeyframeId, nextFrame, nextValue));
        }

        drag.LatestStates = updated;
        drag.HasMoved = moved;
        _session.PreviewBatchMoveKeyframes(drag.LayerId, updated);
    }

    public void EndNodeDrag()
    {
        var drag = _activeNodeDrag;
        _activeNodeDrag = null;
        UnfreezePlotRanges();

        if (drag is null || !drag.HasMoved)
        {
            RebuildGraph();
            return;
        }

        _session.CommitBatchMoveKeyframes(drag.LayerId, drag.InitialStates, drag.LatestStates);
        _statusService.SetStatus(drag.LatestStates.Count == 1
            ? $"Moved keyframe to {drag.LatestStates[0].Frame}f ({drag.LatestStates[0].Value:0.##})"
            : $"Moved {drag.LatestStates.Count} keyframes");
    }

    public void MoveNodeByDelta(GraphKeyframeNode node, double deltaX, double deltaY)
    {
        var layer = _session.SelectedLayer;
        var comp = _session.ActiveComposition;
        if (layer is null || layer.IsLocked || comp is null)
        {
            return;
        }

        var totalFrames = Math.Max(1L, _playback.TotalFrames);
        var targetFrame = Math.Clamp((long)Math.Round(MapXToFrame(node.X + deltaX)), 0L, totalFrames);
        if (targetFrame != node.Frame)
        {
            _session.MoveKeyframe(layer.LayerId, node.PropertyType, node.KeyframeId, targetFrame);
        }

        if (Math.Abs(deltaY) > 0.5)
        {
            var range = _plotRanges.TryGetValue(node.PropertyType, out var r)
                ? Math.Max(1.0, r.MaxPlot - r.MinPlot)
                : 100.0;
            var valueDelta = (-deltaY / Math.Max(1.0, PlotHeight * ZoomY)) * range;
            var nextVal = node.Value + valueDelta;
            if (node.PropertyType == AnimatedPropertyType.Opacity)
            {
                nextVal = Math.Clamp(nextVal, 0.0, 100.0);
            }
            _session.UpdateKeyframeValue(layer.LayerId, node.PropertyType, node.KeyframeId, nextVal);
        }
    }

    // -------------------------------------------------------------------------
    // Interactive Bezier Tangent Handle Dragging (Unified / Broken + Single Undo)
    // -------------------------------------------------------------------------

    public bool BeginTangentDrag(GraphTangentHandleNode handle)
    {
        var layer = _session.SelectedLayer;
        if (layer is null || layer.IsLocked)
        {
            return false;
        }

        var prop = layer.GetAnimatedProperty(handle.PropertyType);
        var kf = prop?.FindKeyframe(handle.KeyframeId);
        if (prop is null || kf is null)
        {
            return false;
        }

        FreezePlotRanges(layer);
        var initialStates = new List<KeyframeTangentChange>
        {
            CaptureTangentState(handle.PropertyType, kf)
        };

        var idx = FindKeyframeIndex(prop, kf.KeyframeId);
        if (idx > 0)
        {
            var prevKf = prop.Keyframes[idx - 1];
            initialStates.Add(CaptureTangentState(handle.PropertyType, prevKf));
        }

        _activeTangentDrag = new ActiveTangentDragState(
            LayerId: layer.LayerId,
            PropertyType: handle.PropertyType,
            KeyframeId: handle.KeyframeId,
            HandleKind: handle.Kind,
            InitialStates: initialStates,
            LatestStates: initialStates,
            HasChanged: false);

        return true;
    }

    public void UpdateTangentDrag(Point canvasPoint, bool breakTangentModifier)
    {
        var drag = _activeTangentDrag;
        var layer = _session.SelectedLayer;
        if (drag is null || layer is null || layer.LayerId != drag.LayerId || layer.IsLocked)
        {
            return;
        }

        var prop = layer.GetAnimatedProperty(drag.PropertyType);
        if (prop is null)
        {
            return;
        }

        var idx = FindKeyframeIndex(prop, drag.KeyframeId);
        if (idx < 0)
        {
            return;
        }

        var kf = prop.Keyframes[idx];
        var prevKf = idx > 0 ? prop.Keyframes[idx - 1] : null;
        var nextKf = idx < prop.Keyframes.Count - 1 ? prop.Keyframes[idx + 1] : null;

        var (minPlot, maxPlot) = _plotRanges.TryGetValue(drag.PropertyType, out var r) ? r : (0.0, 100.0);

        var curX = MapFrameToX(kf.Frame);
        var curY = MapValueToY(kf.Value, minPlot, maxPlot);

        var isBroken = breakTangentModifier || kf.TangentMode == TangentMode.Broken;
        var effectiveMode = breakTangentModifier ? TangentMode.Broken : kf.TangentMode;

        var nextIn = kf.EffectiveInHandle;
        var nextOut = kf.EffectiveOutHandle;
        var curInterp = kf.Interpolation;
        var updatedList = new List<KeyframeTangentChange>();

        if (drag.HandleKind == GraphTangentHandleKind.Outgoing && nextKf is not null)
        {
            var segX = Math.Max(1.0, MapFrameToX(nextKf.Frame) - curX);
            var segY = MapValueToY(nextKf.Value, minPlot, maxPlot) - curY;
            var normX = Math.Clamp((canvasPoint.X - curX) / segX, 0.0, 1.0);
            var normY = Math.Abs(segY) > 1.0
                ? Math.Clamp((canvasPoint.Y - curY) / segY, -2.0, 3.0)
                : 0.0;

            nextOut = new BezierHandle(Math.Round(normX, 3), Math.Round(normY, 3)).Validate();
            curInterp = KeyframeInterpolation.Bezier;

            // Mirror slope across anchor onto Incoming handle when Unified
            if (!isBroken && prevKf is not null && prevKf.Interpolation != KeyframeInterpolation.Hold)
            {
                var prevX = MapFrameToX(prevKf.Frame);
                var prevY = MapValueToY(prevKf.Value, minPlot, maxPlot);
                var prevSegX = Math.Max(1.0, curX - prevX);
                var prevSegY = curY - prevY;

                var dragVx = Math.Max(1.0, canvasPoint.X - curX);
                var dragVy = canvasPoint.Y - curY;
                var dragLen = Math.Max(1.0, double.Hypot(dragVx, dragVy));

                var existingInScreenX = prevX + (kf.EffectiveInHandle.X * prevSegX);
                var existingInScreenY = prevY + (kf.EffectiveInHandle.Y * prevSegY);
                var existingInLen = Math.Clamp(double.Hypot(curX - existingInScreenX, curY - existingInScreenY), 14.0, prevSegX);

                var mirroredX = curX - ((dragVx / dragLen) * existingInLen);
                var mirroredY = curY - ((dragVy / dragLen) * existingInLen);

                var mirNormX = Math.Clamp((mirroredX - prevX) / prevSegX, 0.0, 1.0);
                var mirNormY = Math.Abs(prevSegY) > 1.0
                    ? Math.Clamp((mirroredY - prevY) / prevSegY, -2.0, 3.0)
                    : 1.0;

                nextIn = new BezierHandle(Math.Round(mirNormX, 3), Math.Round(mirNormY, 3)).Validate();
                updatedList.Add(new KeyframeTangentChange(
                    drag.PropertyType,
                    prevKf.KeyframeId,
                    KeyframeInterpolation.Bezier,
                    prevKf.EffectiveInHandle with { },
                    prevKf.EffectiveOutHandle with { },
                    prevKf.TangentMode));
            }
        }
        else if (drag.HandleKind == GraphTangentHandleKind.Incoming && prevKf is not null)
        {
            var prevX = MapFrameToX(prevKf.Frame);
            var prevY = MapValueToY(prevKf.Value, minPlot, maxPlot);
            var prevSegX = Math.Max(1.0, curX - prevX);
            var prevSegY = curY - prevY;

            var normX = Math.Clamp((canvasPoint.X - prevX) / prevSegX, 0.0, 1.0);
            var normY = Math.Abs(prevSegY) > 1.0
                ? Math.Clamp((canvasPoint.Y - prevY) / prevSegY, -2.0, 3.0)
                : 1.0;

            nextIn = new BezierHandle(Math.Round(normX, 3), Math.Round(normY, 3)).Validate();

            // Promote driving previous keyframe to Bezier so segment [prevKf -> kf] responds live
            updatedList.Add(new KeyframeTangentChange(
                drag.PropertyType,
                prevKf.KeyframeId,
                KeyframeInterpolation.Bezier,
                prevKf.EffectiveInHandle with { },
                prevKf.EffectiveOutHandle with { },
                prevKf.TangentMode));

            // Mirror slope across anchor onto Outgoing handle when Unified
            if (!isBroken && nextKf is not null && kf.Interpolation != KeyframeInterpolation.Hold)
            {
                var nextX = MapFrameToX(nextKf.Frame);
                var nextY = MapValueToY(nextKf.Value, minPlot, maxPlot);
                var nextSegX = Math.Max(1.0, nextX - curX);
                var nextSegY = nextY - curY;

                var dragVx = Math.Max(1.0, curX - canvasPoint.X);
                var dragVy = curY - canvasPoint.Y;
                var dragLen = Math.Max(1.0, double.Hypot(dragVx, dragVy));

                var existingOutScreenX = curX + (kf.EffectiveOutHandle.X * nextSegX);
                var existingOutScreenY = curY + (kf.EffectiveOutHandle.Y * nextSegY);
                var existingOutLen = Math.Clamp(double.Hypot(existingOutScreenX - curX, existingOutScreenY - curY), 14.0, nextSegX);

                var mirroredX = curX + ((dragVx / dragLen) * existingOutLen);
                var mirroredY = curY + ((dragVy / dragLen) * existingOutLen);

                var mirNormX = Math.Clamp((mirroredX - curX) / nextSegX, 0.0, 1.0);
                var mirNormY = Math.Abs(nextSegY) > 1.0
                    ? Math.Clamp((mirroredY - curY) / nextSegY, -2.0, 3.0)
                    : 0.0;

                nextOut = new BezierHandle(Math.Round(mirNormX, 3), Math.Round(mirNormY, 3)).Validate();
                curInterp = KeyframeInterpolation.Bezier;
            }
        }

        updatedList.Insert(0, new KeyframeTangentChange(
            drag.PropertyType,
            kf.KeyframeId,
            curInterp,
            nextIn,
            nextOut,
            effectiveMode));

        drag.LatestStates = updatedList;
        drag.HasChanged = true;
        _session.PreviewKeyframeTangents(drag.LayerId, updatedList);
    }

    public void EndTangentDrag()
    {
        var drag = _activeTangentDrag;
        _activeTangentDrag = null;
        UnfreezePlotRanges();

        if (drag is null || !drag.HasChanged)
        {
            RebuildGraph();
            return;
        }

        _session.CommitKeyframeTangents(
            drag.LayerId,
            drag.InitialStates,
            drag.LatestStates,
            "Edit Bezier Tangents");
        _statusService.SetStatus("Updated Bezier tangent handles");
    }

    private void FreezePlotRanges(Layer layer)
    {
        var visibleList = AvailableProperties.Where(p => _visibleProperties.Contains(p)).ToList();
        _frozenGroupRanges = ComputeUnitGroupPlotRanges(layer, visibleList);
    }

    private void UnfreezePlotRanges()
    {
        _frozenGroupRanges = null;
    }

    private void ApplyInterpolationToSelectedNodes()
    {
        var layer = _session.SelectedLayer;
        if (layer is null || layer.IsLocked || !HasSelectedNode)
        {
            return;
        }

        var inH = new BezierHandle((double)(InHandleX ?? 0.58m), (double)(InHandleY ?? 1.0m));
        var outH = new BezierHandle((double)(OutHandleX ?? 0.42m), (double)(OutHandleY ?? 0.0m));

        var targets = GetSelectedTargetsList();
        if (targets.Count == 1)
        {
            _session.UpdateKeyframeInterpolation(
                layer.LayerId,
                targets[0].PropertyType,
                targets[0].KeyframeId,
                SelectedInterpolation,
                inH,
                outH,
                SelectedTangentMode);
        }
        else
        {
            _session.BatchUpdateKeyframeInterpolation(
                layer.LayerId,
                targets,
                SelectedInterpolation,
                inH,
                outH,
                SelectedTangentMode);
        }
    }

    private void UpdatePlayheadX()
    {
        PlayheadX = MapFrameToX(_playback.CurrentFrame);
    }

    private void RebuildRulerTicks()
    {
        RulerTicks.Clear();
        var totalFrames = Math.Max(1L, _playback.TotalFrames);
        var pixelsPerFrame = (PlotWidth * ZoomX) / totalFrames;
        var targetTickPx = 72.0;
        var rawFrameStep = targetTickPx / Math.Max(0.01, pixelsPerFrame);
        long[] niceSteps = [1, 2, 5, 10, 15, 24, 30, 60, 120, 240, 300, 600];
        var step = niceSteps.FirstOrDefault(s => s >= rawFrameStep);
        if (step <= 0)
        {
            step = Math.Max(1L, (long)Math.Ceiling(rawFrameStep / 60.0) * 60L);
        }

        for (long f = 0; f <= totalFrames; f += step)
        {
            var x = MapFrameToX(f);
            if (x >= -24 && x <= CanvasWidth + 24)
            {
                RulerTicks.Add(new GraphRulerTick(x, $"{f}f"));
            }
        }
    }

    private void RebuildGraph()
    {
        OnPropertyChanged(nameof(HasSelectedLayer));
        OnPropertyChanged(nameof(IsSelectedLayerLocked));
        OnPropertyChanged(nameof(CanEditGraph));

        var layer = _session.SelectedLayer;
        var comp = _session.ActiveComposition;

        Curves.Clear();
        Nodes.Clear();
        TangentHandles.Clear();
        _plotRanges.Clear();

        RebuildRulerTicks();

        if (layer is null || comp is null)
        {
            _lastLayerIdForAutoVisibility = null;
            _selectedKeys.Clear();
            CurvePoints = [];
            SelectedNode = null;
            UpdateLegendCounts(null);
            NotifySelectionState();
            UpdatePlayheadX();
            return;
        }

        // Auto-populate visible curves with all animated properties when switching layers
        if (_lastLayerIdForAutoVisibility != layer.LayerId)
        {
            _lastLayerIdForAutoVisibility = layer.LayerId;
            _selectedKeys.Clear();
            var animatedOnLayer = AvailableProperties
                .Where(p => layer.GetAnimatedProperty(p) is { IsAnimated: true })
                .ToList();
            if (animatedOnLayer.Count > 0)
            {
                _visibleProperties.Clear();
                foreach (var p in animatedOnLayer)
                {
                    _visibleProperties.Add(p);
                }

                if (!_visibleProperties.Contains(SelectedProperty))
                {
                    _suppressPropertyRebuild = true;
                    try
                    {
                        SelectedProperty = animatedOnLayer[0];
                    }
                    finally
                    {
                        _suppressPropertyRebuild = false;
                    }
                }
            }
            else if (!_visibleProperties.Contains(SelectedProperty))
            {
                _visibleProperties.Add(SelectedProperty);
            }
        }
        else
        {
            _visibleProperties.Add(SelectedProperty);
        }

        UpdateLegendCounts(layer);

        var totalFrames = Math.Max(1L, _playback.TotalFrames);
        var visibleList = AvailableProperties
            .Where(p => _visibleProperties.Contains(p))
            .ToList();

        var groupRanges = _frozenGroupRanges ?? ComputeUnitGroupPlotRanges(layer, visibleList);

        foreach (var propType in visibleList)
        {
            var prop = layer.GetAnimatedProperty(propType);
            var baseValue = layer.GetBasePropertyValue(propType);
            var colorHex = GetPropertyColorHex(propType);
            var isFocused = propType == SelectedProperty;

            var unitGroup = GetUnitGroup(propType);
            var (minPlot, maxPlot, rawMin, rawMax) = groupRanges.TryGetValue(unitGroup, out var gr)
                ? gr
                : (baseValue - 50.0, baseValue + 50.0, baseValue, baseValue);
            _plotRanges[propType] = (minPlot, maxPlot);

            if (isFocused)
            {
                MinValueLabel = $"{rawMin:0.##}";
                MaxValueLabel = $"{rawMax:0.##}";
            }

            double MapX(double frame) => MapFrameToX(frame);
            double MapY(double val) => MapValueToY(val, minPlot, maxPlot);

            var points = BuildSmoothCurvePoints(prop, baseValue, totalFrames, MapX, MapY);
            Curves.Add(new GraphCurveSeries
            {
                PropertyType = propType,
                DisplayName = GetShortPropertyName(propType),
                ColorHex = colorHex,
                Points = points,
                IsFocused = isFocused,
                MinPlot = minPlot,
                MaxPlot = maxPlot
            });

            if (isFocused)
            {
                CurvePoints = points;
            }

            if (prop is not null)
            {
                foreach (var kf in prop.Keyframes)
                {
                    var node = new GraphKeyframeNode
                    {
                        KeyframeId = kf.KeyframeId,
                        PropertyType = propType,
                        ColorHex = colorHex,
                        Frame = kf.Frame,
                        Value = kf.Value,
                        Interpolation = kf.Interpolation,
                        TangentMode = kf.TangentMode,
                        X = MapX(kf.Frame),
                        Y = MapY(kf.Value),
                        IsSelected = _selectedKeys.Contains((propType, kf.KeyframeId))
                    };
                    Nodes.Add(node);
                }
            }
        }

        var presentKeys = Nodes.Select(n => (n.PropertyType, n.KeyframeId)).ToHashSet();
        _selectedKeys.IntersectWith(presentKeys);

        var primaryNode = SelectedNode is not null
            ? Nodes.FirstOrDefault(n => n.KeyframeId == SelectedNode.KeyframeId && n.PropertyType == SelectedNode.PropertyType)
            : null;
        primaryNode ??= Nodes.FirstOrDefault(n => n.IsSelected);

        SyncSelectionVisualsAndHandles(primaryNode);
        UpdatePlayheadX();
    }

    private void SyncSelectionVisualsAndHandles(GraphKeyframeNode? preferredPrimary)
    {
        GraphKeyframeNode? resolvedPrimary = null;
        foreach (var node in Nodes)
        {
            var isSel = _selectedKeys.Contains((node.PropertyType, node.KeyframeId));
            node.IsSelected = isSel;
            if (isSel && preferredPrimary is not null &&
                node.KeyframeId == preferredPrimary.KeyframeId &&
                node.PropertyType == preferredPrimary.PropertyType)
            {
                resolvedPrimary = node;
            }
        }

        resolvedPrimary ??= Nodes.FirstOrDefault(n => n.IsSelected);
        SelectedNode = resolvedPrimary;

        var layer = _session.SelectedLayer;
        if (resolvedPrimary is not null && layer is not null)
        {
            var kf = layer.GetAnimatedProperty(resolvedPrimary.PropertyType)?.FindKeyframe(resolvedPrimary.KeyframeId);
            if (kf is not null)
            {
                _isLoadingSelectedNode = true;
                try
                {
                    SelectedInterpolation = kf.Interpolation;
                    SelectedTangentMode = kf.TangentMode;
                    OutHandleX = (decimal)Math.Round(kf.EffectiveOutHandle.X, 2);
                    OutHandleY = (decimal)Math.Round(kf.EffectiveOutHandle.Y, 2);
                    InHandleX = (decimal)Math.Round(kf.EffectiveInHandle.X, 2);
                    InHandleY = (decimal)Math.Round(kf.EffectiveInHandle.Y, 2);
                }
                finally
                {
                    _isLoadingSelectedNode = false;
                }
            }
        }

        RebuildTangentHandles();
        NotifySelectionState();
    }

    private void RebuildTangentHandles()
    {
        TangentHandles.Clear();

        var layer = _session.SelectedLayer;
        if (layer is null || layer.IsLocked || _selectedKeys.Count == 0)
        {
            return;
        }

        foreach (var (propType, kfId) in _selectedKeys)
        {
            var prop = layer.GetAnimatedProperty(propType);
            if (prop is null || prop.Keyframes.Count < 2 || !_plotRanges.TryGetValue(propType, out var range))
            {
                continue;
            }

            var idx = FindKeyframeIndex(prop, kfId);
            if (idx < 0)
            {
                continue;
            }

            var kf = prop.Keyframes[idx];
            var curX = MapFrameToX(kf.Frame);
            var curY = MapValueToY(kf.Value, range.MinPlot, range.MaxPlot);
            var colorHex = GetPropertyColorHex(propType);

            // Outgoing tangent handle (controls segment [kf -> nextKf])
            if (idx < prop.Keyframes.Count - 1 && kf.Interpolation != KeyframeInterpolation.Hold)
            {
                var nextKf = prop.Keyframes[idx + 1];
                var nextX = MapFrameToX(nextKf.Frame);
                var nextY = MapValueToY(nextKf.Value, range.MinPlot, range.MaxPlot);
                var outH = kf.EffectiveOutHandle;
                var hx = curX + (outH.X * (nextX - curX));
                var hy = Math.Clamp(curY + (outH.Y * (nextY - curY)), 4.0, CanvasHeight - 4.0);

                TangentHandles.Add(new GraphTangentHandleNode
                {
                    KeyframeId = kf.KeyframeId,
                    PropertyType = propType,
                    Kind = GraphTangentHandleKind.Outgoing,
                    ColorHex = colorHex,
                    AnchorX = curX,
                    AnchorY = curY,
                    HandleX = hx,
                    HandleY = hy,
                    SegmentStartX = curX,
                    SegmentStartY = curY,
                    SegmentEndX = nextX,
                    SegmentEndY = nextY,
                    IsBroken = kf.TangentMode == TangentMode.Broken
                });
            }

            // Incoming tangent handle (controls segment [prevKf -> kf])
            if (idx > 0)
            {
                var prevKf = prop.Keyframes[idx - 1];
                if (prevKf.Interpolation != KeyframeInterpolation.Hold)
                {
                    var prevX = MapFrameToX(prevKf.Frame);
                    var prevY = MapValueToY(prevKf.Value, range.MinPlot, range.MaxPlot);
                    var inH = kf.EffectiveInHandle;
                    var hx = prevX + (inH.X * (curX - prevX));
                    var hy = Math.Clamp(prevY + (inH.Y * (curY - prevY)), 4.0, CanvasHeight - 4.0);

                    TangentHandles.Add(new GraphTangentHandleNode
                    {
                        KeyframeId = kf.KeyframeId,
                        PropertyType = propType,
                        Kind = GraphTangentHandleKind.Incoming,
                        ColorHex = colorHex,
                        AnchorX = curX,
                        AnchorY = curY,
                        HandleX = hx,
                        HandleY = hy,
                        SegmentStartX = prevX,
                        SegmentStartY = prevY,
                        SegmentEndX = curX,
                        SegmentEndY = curY,
                        IsBroken = kf.TangentMode == TangentMode.Broken
                    });
                }
            }
        }
    }

    private static List<Point> BuildSmoothCurvePoints(
        AnimatedProperty? prop,
        double baseValue,
        long totalFrames,
        Func<double, double> mapX,
        Func<double, double> mapY)
    {
        var points = new List<Point>(160);
        if (prop is null || prop.Keyframes.Count == 0)
        {
            var y = mapY(baseValue);
            points.Add(new Point(mapX(0), y));
            points.Add(new Point(mapX(totalFrames), y));
            return points;
        }

        var kfs = prop.Keyframes;
        if (kfs[0].Frame > 0)
        {
            points.Add(new Point(mapX(0), mapY(kfs[0].Value)));
        }

        points.Add(new Point(mapX(kfs[0].Frame), mapY(kfs[0].Value)));

        for (var i = 0; i < kfs.Count - 1; i++)
        {
            var k1 = kfs[i];
            var k2 = kfs[i + 1];

            if (k1.Interpolation == KeyframeInterpolation.Hold)
            {
                points.Add(new Point(mapX(k2.Frame), mapY(k1.Value)));
                points.Add(new Point(mapX(k2.Frame), mapY(k2.Value)));
                continue;
            }

            if (k1.Interpolation == KeyframeInterpolation.Linear || k2.Frame <= k1.Frame)
            {
                points.Add(new Point(mapX(k2.Frame), mapY(k2.Value)));
                continue;
            }

            const int segmentSteps = 28;
            for (var s = 1; s <= segmentSteps; s++)
            {
                var frac = (double)s / segmentSteps;
                var f = k1.Frame + ((k2.Frame - k1.Frame) * frac);
                var val = AnimationEvaluator.Evaluate(prop, f, baseValue);
                points.Add(new Point(mapX(f), mapY(val)));
            }
        }

        var last = kfs[^1];
        if (last.Frame < totalFrames)
        {
            points.Add(new Point(mapX(totalFrames), mapY(last.Value)));
        }

        return points;
    }

    private static Dictionary<int, (double MinPlot, double MaxPlot, double RawMin, double RawMax)> ComputeUnitGroupPlotRanges(
        Layer layer,
        IReadOnlyList<AnimatedPropertyType> visibleProperties)
    {
        var result = new Dictionary<int, (double MinPlot, double MaxPlot, double RawMin, double RawMax)>();
        foreach (var group in visibleProperties.GroupBy(GetUnitGroup))
        {
            var values = new List<double>();
            foreach (var propType in group)
            {
                var prop = layer.GetAnimatedProperty(propType);
                if (prop is not null && prop.Keyframes.Count > 0)
                {
                    foreach (var kf in prop.Keyframes)
                    {
                        values.Add(kf.Value);
                    }
                }
                else
                {
                    values.Add(layer.GetBasePropertyValue(propType));
                }
            }

            var minVal = values.Count > 0 ? values.Min() : 0.0;
            var maxVal = values.Count > 0 ? values.Max() : 100.0;
            var span = Math.Max(group.Key == 3 ? 100.0 : 100.0, maxVal - minVal);
            double minPlot, maxPlot;
            if (group.Key == 3 && maxVal <= 100.0 && minVal >= 0.0)
            {
                // Opacity: friendly 0..100 vertical scale so flat opacity lines can be dragged freely up/down
                minPlot = -8.0;
                maxPlot = 108.0;
            }
            else if (Math.Abs(maxVal - minVal) < 1.0)
            {
                // Flat unkeyframed property: center line nicely with generous headroom above & below for vertical dragging
                minPlot = minVal - (span * 0.5);
                maxPlot = maxVal + (span * 0.5);
            }
            else
            {
                minPlot = minVal - (span * 0.18);
                maxPlot = maxVal + (span * 0.18);
            }

            result[group.Key] = (minPlot, maxPlot, minVal, maxVal);
        }

        return result;
    }

    private static int GetUnitGroup(AnimatedPropertyType propertyType) => propertyType switch
    {
        AnimatedPropertyType.PositionX or AnimatedPropertyType.PositionY => 0,
        AnimatedPropertyType.ScaleX or AnimatedPropertyType.ScaleY => 1,
        AnimatedPropertyType.Rotation => 2,
        AnimatedPropertyType.Opacity => 3,
        _ => 4
    };

    private void UpdateLegendCounts(Layer? layer)
    {
        foreach (var item in PropertyLegend)
        {
            item.IsVisible = _visibleProperties.Contains(item.PropertyType);
            item.IsFocused = item.PropertyType == SelectedProperty;
            item.KeyframeCount = layer?.GetAnimatedProperty(item.PropertyType)?.Keyframes.Count ?? 0;
        }
    }

    private IReadOnlyList<(AnimatedPropertyType PropertyType, Guid KeyframeId)> GetSelectedTargetsList()
    {
        if (_selectedKeys.Count > 0)
        {
            return [.. _selectedKeys];
        }

        if (SelectedNode is not null)
        {
            return [(SelectedNode.PropertyType, SelectedNode.KeyframeId)];
        }

        return [];
    }

    private static KeyframeTangentChange CaptureTangentState(AnimatedPropertyType propType, Keyframe kf)
        => new(
            propType,
            kf.KeyframeId,
            kf.Interpolation,
            kf.EffectiveInHandle with { },
            kf.EffectiveOutHandle with { },
            kf.TangentMode);

    private static int FindKeyframeIndex(AnimatedProperty prop, Guid keyframeId)
    {
        for (var i = 0; i < prop.Keyframes.Count; i++)
        {
            if (prop.Keyframes[i].KeyframeId == keyframeId)
            {
                return i;
            }
        }
        return -1;
    }

    private void NotifySelectionState()
    {
        OnPropertyChanged(nameof(SelectedNodeCount));
        OnPropertyChanged(nameof(HasSelectedNode));
        OnPropertyChanged(nameof(CanEditSelectedNodes));
        OnPropertyChanged(nameof(IsBezierSelected));
        OnPropertyChanged(nameof(IsUnifiedTangents));
        OnPropertyChanged(nameof(IsBrokenTangents));
        OnPropertyChanged(nameof(TangentModeLabel));
        OnPropertyChanged(nameof(SelectionSummaryText));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.SelectedLayerChanged -= OnSessionGraphChanged;
        _session.AnimationChanged -= OnSessionGraphChanged;
        _session.LayersChanged -= OnSessionGraphChanged;
        _session.ActiveCompositionChanged -= OnSessionGraphChanged;
        _session.ProjectStateChanged -= OnSessionGraphChanged;
        _playback.FrameChanged -= OnPlaybackFrameChanged;
    }
}
