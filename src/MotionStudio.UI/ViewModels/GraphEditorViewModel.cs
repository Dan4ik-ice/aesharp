using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain.Animation;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed partial class GraphKeyframeNode : ObservableObject
{
    public required Guid KeyframeId { get; init; }
    public required long Frame { get; init; }
    public required double Value { get; init; }
    public required KeyframeInterpolation Interpolation { get; init; }
    public required double X { get; init; }
    public required double Y { get; init; }

    public string ToolTipText => $"Frame {Frame} · Value {Value:0.##} ({Interpolation})";

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class GraphEditorViewModel : ObservableObject
{
    private const double GraphWidth = 640.0;
    private const double GraphHeight = 160.0;
    private const double PaddingY = 16.0;

    private readonly IProjectSessionService _session;
    private readonly IPlaybackService _playback;
    private readonly IStudioStatusService _statusService;
    private bool _isLoadingSelectedNode;

    [ObservableProperty]
    private AnimatedPropertyType _selectedProperty = AnimatedPropertyType.PositionX;

    [ObservableProperty]
    private GraphKeyframeNode? _selectedNode;

    [ObservableProperty]
    private KeyframeInterpolation _selectedInterpolation = KeyframeInterpolation.Linear;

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
        KeyframeInterpolation.Bezier
    ];

    public ObservableCollection<GraphKeyframeNode> Nodes { get; } = [];

    public bool HasSelectedNode => SelectedNode is not null;
    public bool HasSelectedLayer => _session.SelectedLayer is not null;
    public bool IsBezierSelected => SelectedInterpolation == KeyframeInterpolation.Bezier;
    public double CanvasWidth => GraphWidth;
    public double CanvasHeight => GraphHeight;

    public GraphEditorViewModel(
        IProjectSessionService session,
        IPlaybackService playback,
        IStudioStatusService statusService)
    {
        _session = session;
        _playback = playback;
        _statusService = statusService;

        _session.SelectedLayerChanged += (_, _) => RebuildGraph();
        _session.AnimationChanged += (_, _) => RebuildGraph();
        _session.LayersChanged += (_, _) => RebuildGraph();
        _session.ActiveCompositionChanged += (_, _) => RebuildGraph();
        _session.ProjectStateChanged += (_, _) => RebuildGraph();

        _playback.FrameChanged += (_, _) =>
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                UpdatePlayheadX();
            }
            else
            {
                Dispatcher.UIThread.Post(UpdatePlayheadX);
            }
        };

        RebuildGraph();
        UpdatePlayheadX();
    }

    partial void OnSelectedPropertyChanged(AnimatedPropertyType value) => RebuildGraph();

    partial void OnSelectedInterpolationChanged(KeyframeInterpolation value)
    {
        OnPropertyChanged(nameof(IsBezierSelected));
        if (!_isLoadingSelectedNode)
        {
            ApplyInterpolationToSelectedNode();
        }
    }

    partial void OnOutHandleXChanged(decimal? value)
    {
        if (!_isLoadingSelectedNode) ApplyInterpolationToSelectedNode();
    }

    partial void OnOutHandleYChanged(decimal? value)
    {
        if (!_isLoadingSelectedNode) ApplyInterpolationToSelectedNode();
    }

    partial void OnInHandleXChanged(decimal? value)
    {
        if (!_isLoadingSelectedNode) ApplyInterpolationToSelectedNode();
    }

    partial void OnInHandleYChanged(decimal? value)
    {
        if (!_isLoadingSelectedNode) ApplyInterpolationToSelectedNode();
    }

    [RelayCommand]
    private void SelectNode(GraphKeyframeNode? node)
    {
        if (node is null)
        {
            return;
        }

        foreach (var item in Nodes)
        {
            item.IsSelected = ReferenceEquals(item, node);
        }

        SelectedNode = node;
        OnPropertyChanged(nameof(HasSelectedNode));

        var layer = _session.SelectedLayer;
        var kf = layer?.GetAnimatedProperty(SelectedProperty)?.FindKeyframe(node.KeyframeId);
        if (kf is not null)
        {
            _isLoadingSelectedNode = true;
            try
            {
                SelectedInterpolation = kf.Interpolation;
                OutHandleX = (decimal)(kf.OutHandle?.X ?? 0.42);
                OutHandleY = (decimal)(kf.OutHandle?.Y ?? 0.0);
                InHandleX = (decimal)(kf.InHandle?.X ?? 0.58);
                InHandleY = (decimal)(kf.InHandle?.Y ?? 1.0);
                OnPropertyChanged(nameof(IsBezierSelected));
            }
            finally
            {
                _isLoadingSelectedNode = false;
            }
        }

        _statusService.SetStatus($"Graph keyframe: {SelectedProperty} @ {node.Frame}f ({node.Value:0.##})");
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
        var matchingNode = Nodes.FirstOrDefault(n => n.KeyframeId == kf.KeyframeId);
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
        if (layer is null || SelectedNode is null)
        {
            return;
        }

        var node = SelectedNode;
        if (_session.RemoveKeyframe(layer.LayerId, SelectedProperty, node.KeyframeId))
        {
            SelectedNode = null;
            OnPropertyChanged(nameof(HasSelectedNode));
            _statusService.SetStatus($"Deleted {SelectedProperty} keyframe @ {node.Frame}f");
        }
    }

    public void MoveNodeByDelta(GraphKeyframeNode node, double deltaX, double deltaY)
    {
        var layer = _session.SelectedLayer;
        var comp = _session.ActiveComposition;
        if (layer is null || comp is null)
        {
            return;
        }

        var totalFrames = Math.Max(1, _playback.TotalFrames);
        var targetFrame = Math.Clamp((long)Math.Round(((node.X + deltaX) / GraphWidth) * totalFrames), 0, totalFrames);
        if (targetFrame != node.Frame)
        {
            _session.MoveKeyframe(layer.LayerId, SelectedProperty, node.KeyframeId, targetFrame);
        }

        if (Math.Abs(deltaY) > 0.5)
        {
            var prop = layer.GetAnimatedProperty(SelectedProperty);
            if (prop is not null && prop.Keyframes.Count > 0)
            {
                var minVal = prop.Keyframes.Min(k => k.Value);
                var maxVal = prop.Keyframes.Max(k => k.Value);
                var range = Math.Max(100.0, maxVal - minVal);
                var valueDelta = (-deltaY / (GraphHeight - (PaddingY * 2))) * range;
                _session.UpdateKeyframeValue(layer.LayerId, SelectedProperty, node.KeyframeId, node.Value + valueDelta);
            }
        }
    }

    private void ApplyInterpolationToSelectedNode()
    {
        var layer = _session.SelectedLayer;
        if (layer is null || SelectedNode is null)
        {
            return;
        }

        var inH = new BezierHandle((double)(InHandleX ?? 0.58m), (double)(InHandleY ?? 1.0m));
        var outH = new BezierHandle((double)(OutHandleX ?? 0.42m), (double)(OutHandleY ?? 0.0m));

        _session.UpdateKeyframeInterpolation(
            layer.LayerId,
            SelectedProperty,
            SelectedNode.KeyframeId,
            SelectedInterpolation,
            inH,
            outH);
    }

    private void UpdatePlayheadX()
    {
        var totalFrames = Math.Max(1, _playback.TotalFrames);
        PlayheadX = Math.Clamp((double)_playback.CurrentFrame / totalFrames, 0.0, 1.0) * GraphWidth;
    }

    private void RebuildGraph()
    {
        OnPropertyChanged(nameof(HasSelectedLayer));
        var prevSelectedId = SelectedNode?.KeyframeId;
        Nodes.Clear();

        var layer = _session.SelectedLayer;
        var comp = _session.ActiveComposition;
        if (layer is null || comp is null)
        {
            CurvePoints = [];
            SelectedNode = null;
            OnPropertyChanged(nameof(HasSelectedNode));
            return;
        }

        var prop = layer.GetAnimatedProperty(SelectedProperty);
        var baseValue = layer.GetBasePropertyValue(SelectedProperty);
        var totalFrames = Math.Max(1, _playback.TotalFrames);

        double minVal = prop is not null && prop.Keyframes.Count > 0
            ? prop.Keyframes.Min(k => k.Value)
            : baseValue;
        double maxVal = prop is not null && prop.Keyframes.Count > 0
            ? prop.Keyframes.Max(k => k.Value)
            : baseValue;

        var span = Math.Max(10.0, maxVal - minVal);
        var minPlot = minVal - (span * 0.15);
        var maxPlot = maxVal + (span * 0.15);
        var plotSpan = Math.Max(1.0, maxPlot - minPlot);

        MinValueLabel = $"{minVal:0.##}";
        MaxValueLabel = $"{maxVal:0.##}";

        double MapX(long frame) => ((double)frame / totalFrames) * GraphWidth;
        double MapY(double val)
        {
            var norm = (val - minPlot) / plotSpan;
            return GraphHeight - PaddingY - (norm * (GraphHeight - (PaddingY * 2)));
        }

        var points = new List<Point>(121);
        const int samples = 120;
        for (var i = 0; i <= samples; i++)
        {
            var sampleFrame = (long)Math.Round(((double)i / samples) * totalFrames);
            var val = AnimationEvaluator.Evaluate(prop, sampleFrame, baseValue);
            points.Add(new Point(MapX(sampleFrame), MapY(val)));
        }

        CurvePoints = points;

        GraphKeyframeNode? reselected = null;
        if (prop is not null)
        {
            foreach (var kf in prop.Keyframes)
            {
                var node = new GraphKeyframeNode
                {
                    KeyframeId = kf.KeyframeId,
                    Frame = kf.Frame,
                    Value = kf.Value,
                    Interpolation = kf.Interpolation,
                    X = MapX(kf.Frame),
                    Y = MapY(kf.Value),
                    IsSelected = prevSelectedId == kf.KeyframeId
                };
                Nodes.Add(node);
                if (node.IsSelected)
                {
                    reselected = node;
                }
            }
        }

        SelectedNode = reselected;
        OnPropertyChanged(nameof(HasSelectedNode));
        UpdatePlayheadX();
    }
}
