using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;
using MotionStudio.Domain.Media;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed record TimeRulerTick(double TimeSeconds, string Label, double LeftPx, bool IsMajor = true);

public sealed partial class TimelinePanelViewModel : ObservableObject, IDisposable
{
    private static readonly AnimatedPropertyType[] AnimatableProperties =
    [
        AnimatedPropertyType.PositionX,
        AnimatedPropertyType.PositionY,
        AnimatedPropertyType.ScaleX,
        AnimatedPropertyType.ScaleY,
        AnimatedPropertyType.Rotation,
        AnimatedPropertyType.Opacity
    ];

    private readonly IProjectSessionService _session;
    private readonly IPlaybackService _playback;
    private readonly IStudioStatusService _statusService;
    private readonly IUndoRedoService? _undoRedo;
    private readonly TimelineThumbnailCache _thumbnailCache;
    private readonly HashSet<Guid> _expandedLayerIds = [];
    private Guid _lastThumbnailProjectId;
    private bool _isSyncingFromSession;
    private bool _isSyncingFromPlayback;
    private bool _isSuppressingLayerRefreshForClipDrag;
    private int _syncFramePending;
    private bool _disposed;

    [ObservableProperty]
    private string _compositionTitle = "Timeline: Main Comp";

    [ObservableProperty]
    private string _frameRateLabel = "29.97 fps";

    [ObservableProperty]
    private double _pixelsPerSecond = 80.0;

    [ObservableProperty]
    private double _durationSeconds = 10.0;

    [ObservableProperty]
    private double _frameRate = 29.97;

    [ObservableProperty]
    private double _currentTimeSeconds;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isLooping = true;

    [ObservableProperty]
    private bool _isGraphEditorVisible;

    [ObservableProperty]
    private string _layerSearchQuery = string.Empty;

    [ObservableProperty]
    private TimelineLayerItem? _selectedLayer;

    [ObservableProperty]
    private TimelinePropertyTrackItem? _selectedPropertyTrack;

    [ObservableProperty]
    private KeyframeMarker? _selectedKeyframe;

    [ObservableProperty]
    private bool _isSnappingEnabled = true;

    [ObservableProperty]
    private bool _isDragReordering;

    [ObservableProperty]
    private double _dropIndicatorTopPx;

    [ObservableProperty]
    private double _leftDropIndicatorTopPx;

    [ObservableProperty]
    private int _pendingDropSlotIndex = -1;

    public Guid? ActiveDragLayerId { get; private set; }

    public GraphEditorViewModel GraphEditor { get; }

    public ObservableCollection<TimelineLayerItem> Layers { get; } = [];
    public ObservableCollection<TimeRulerTick> RulerTicks { get; } = [];
    public ObservableCollection<TimeRulerTick> MajorGridTicks { get; } = [];

    public double TimelineWidthPx => Math.Max(480.0, DurationSeconds * PixelsPerSecond + 48.0);
    public double PlayheadLeftPx => CurrentTimeSeconds * PixelsPerSecond;
    public bool HasSelectedLayer => SelectedLayer is not null;
    public bool HasSelectedKeyframe => SelectedKeyframe is not null;
    public bool HasNoLayers => Layers.Count == 0;
    public string LayerCountSummary => Layers.Count == 1
        ? $"1 layer · {DurationSeconds:0.##}s"
        : $"{Layers.Count} layers · {DurationSeconds:0.##}s";
    public string TimecodeDisplay => _playback.Timecode;
    public string FrameCounterDisplay => $"{_playback.CurrentFrame:00000}f ({FrameRate:0.##} fps)";
    public bool CanUndo => _undoRedo?.CanUndo ?? false;
    public bool CanRedo => _undoRedo?.CanRedo ?? false;
    public string UndoTooltip => _undoRedo is { CanUndo: true } ? $"Undo {_undoRedo.NextUndoDescription} (Ctrl+Z)" : "Undo (Ctrl+Z)";
    public string RedoTooltip => _undoRedo is { CanRedo: true } ? $"Redo {_undoRedo.NextRedoDescription} (Ctrl+Y)" : "Redo (Ctrl+Y)";

    public TimelinePanelViewModel(
        IProjectSessionService session,
        IPlaybackService playback,
        IStudioStatusService statusService,
        GraphEditorViewModel graphEditor,
        IMediaFrameDecoder? frameDecoder = null,
        IUndoRedoService? undoRedo = null)
    {
        _session = session;
        _playback = playback;
        _statusService = statusService;
        _undoRedo = undoRedo;
        _thumbnailCache = new TimelineThumbnailCache(frameDecoder);
        _lastThumbnailProjectId = session.CurrentProject.ProjectId;
        GraphEditor = graphEditor;

        _session.ActiveCompositionChanged += OnSessionCompositionOrProjectChanged;
        _session.LayersChanged += OnSessionLayersOrAnimationChanged;
        _session.AnimationChanged += OnSessionLayersOrAnimationChanged;
        _session.EffectsChanged += OnSessionLayersOrAnimationChanged;
        _session.SelectedLayerChanged += OnSessionSelectedLayerChanged;
        _session.ProjectStateChanged += OnSessionCompositionOrProjectChanged;

        _playback.FrameChanged += OnPlaybackFrameChanged;
        _playback.PlaybackStateChanged += OnPlaybackStateChanged;
        if (_undoRedo is not null)
        {
            _undoRedo.HistoryChanged += OnUndoRedoHistoryChanged;
        }

        RefreshCompositionAndLayers();
    }

    private void OnUndoRedoHistoryChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        DispatchToUi(() =>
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

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (_undoRedo is null)
        {
            return;
        }

        var desc = _undoRedo.NextUndoDescription;
        if (_undoRedo.Undo())
        {
            _statusService.SetStatus($"Undo: {desc}");
        }
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (_undoRedo is null)
        {
            return;
        }

        var desc = _undoRedo.NextRedoDescription;
        if (_undoRedo.Redo())
        {
            _statusService.SetStatus($"Redo: {desc}");
        }
    }

    [RelayCommand]
    private void SplitSelectedLayer()
    {
        var comp = _session.ActiveComposition;
        if (comp is null)
        {
            return;
        }

        var splitTime = TimeSpan.FromSeconds(CurrentTimeSeconds);
        var minMargin = TimeSpan.FromSeconds(0.05);

        Layer? targetLayer = SelectedLayer is not null
            ? comp.FindLayer(SelectedLayer.LayerId)
            : null;

        if (targetLayer is null)
        {
            // No layer explicitly selected: pick the active/topmost visible unlocked layer under the playhead
            targetLayer = comp.Layers.FirstOrDefault(l =>
                l.IsVisible &&
                !l.IsLocked &&
                splitTime > l.StartTime + minMargin &&
                splitTime < l.StartTime + l.Duration - minMargin);

            // Fallback: topmost unlocked layer spanning the playhead even if hidden
            targetLayer ??= comp.Layers.FirstOrDefault(l =>
                !l.IsLocked &&
                splitTime > l.StartTime + minMargin &&
                splitTime < l.StartTime + l.Duration - minMargin);
        }

        if (targetLayer is null)
        {
            _statusService.SetStatus("Move the playhead inside a clip to split it");
            return;
        }

        if (targetLayer.IsLocked)
        {
            _statusService.SetStatus($"Layer '{targetLayer.Name}' is locked");
            return;
        }

        var rightSegment = _session.SplitLayerAtTime(targetLayer.LayerId, splitTime);
        if (rightSegment is not null)
        {
            _statusService.SetStatus($"Split '{targetLayer.Name}' at {TimecodeDisplay}");
        }
        else
        {
            _statusService.SetStatus("Move the playhead inside the selected clip to split it");
        }
    }

    private void OnSessionCompositionOrProjectChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            DispatchToUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (_session.CurrentProject.ProjectId != _lastThumbnailProjectId)
                {
                    _lastThumbnailProjectId = _session.CurrentProject.ProjectId;
                    ClearLayerFilmstrips();
                    _thumbnailCache.Clear();
                }
                RefreshCompositionAndLayers();
            });
        }
    }

    private void OnSessionLayersOrAnimationChanged(object? sender, EventArgs e)
    {
        if (!_disposed && !_isSuppressingLayerRefreshForClipDrag)
        {
            DispatchToUi(RefreshLayersOnly);
        }
    }

    private void OnSessionSelectedLayerChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            DispatchToUi(SyncSelectionFromSession);
        }
    }

    private void OnPlaybackFrameChanged(object? sender, EventArgs e)
    {
        if (!_disposed && Interlocked.Exchange(ref _syncFramePending, 1) == 0)
        {
            DispatchToUi(() =>
            {
                Interlocked.Exchange(ref _syncFramePending, 0);
                if (!_disposed)
                {
                    SyncFromPlayback();
                }
            });
        }
    }

    private void OnPlaybackStateChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        DispatchToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsPlaying = _playback.IsPlaying;
            PlayCommand.NotifyCanExecuteChanged();
            PauseCommand.NotifyCanExecuteChanged();
            SyncFromPlayback();
        });
    }

    partial void OnCurrentTimeSecondsChanged(double value)
    {
        if (_isSyncingFromPlayback)
        {
            return;
        }

        _playback.SeekToTime(value);
    }

    partial void OnIsLoopingChanged(bool value)
        => _playback.IsLooping = value;

    partial void OnPixelsPerSecondChanged(double value)
    {
        RebuildRulerTicks();
        OnPropertyChanged(nameof(TimelineWidthPx));
        OnPropertyChanged(nameof(PlayheadLeftPx));
        UpdateZoomPositionsInPlace(value);
    }

    private void UpdateZoomPositionsInPlace(double pixelsPerSecond)
    {
        var safeFps = Math.Max(1.0, FrameRate);
        for (var i = 0; i < Layers.Count; i++)
        {
            var layerItem = Layers[i];
            layerItem.PixelsPerSecond = pixelsPerSecond;

            if (layerItem.SourceWaveformPeaks is { Length: >= 2 } peaks)
            {
                var barWidth = Math.Max(24.0, layerItem.DurationSeconds * pixelsPerSecond);
                layerItem.WaveformPoints = BuildWaveformPoints(peaks, barWidth, 20.0);
            }

            if (layerItem.MediaAssetId.HasValue && (layerItem.IsImageLayer || layerItem.IsVideoLayer))
            {
                RebuildLayerFilmstripTiles(layerItem);
            }

            for (var k = 0; k < layerItem.Keyframes.Count; k++)
            {
                var marker = layerItem.Keyframes[k];
                marker.LeftPx = (marker.Frame / safeFps) * pixelsPerSecond;
            }

            for (var t = 0; t < layerItem.PropertyTracks.Count; t++)
            {
                var track = layerItem.PropertyTracks[t];
                for (var k = 0; k < track.Keyframes.Count; k++)
                {
                    var marker = track.Keyframes[k];
                    marker.LeftPx = (marker.Frame / safeFps) * pixelsPerSecond;
                }
            }
        }
    }

    partial void OnLayerSearchQueryChanged(string value)
    {
        RefreshLayersOnly();
    }

    partial void OnSelectedLayerChanged(TimelineLayerItem? value)
    {
        foreach (var layer in Layers)
        {
            layer.IsSelected = ReferenceEquals(layer, value);
        }

        OnPropertyChanged(nameof(HasSelectedLayer));

        if (!_isSyncingFromSession)
        {
            _session.SelectLayer(value?.LayerId);
        }

        if (value is not null)
        {
            _statusService.SetStatus($"Layer selected: #{value.Index} {value.Name}");
        }
    }

    private void SyncFromPlayback()
    {
        _isSyncingFromPlayback = true;
        try
        {
            CurrentTimeSeconds = _playback.CurrentTimeSeconds;
            OnPropertyChanged(nameof(PlayheadLeftPx));
            OnPropertyChanged(nameof(TimecodeDisplay));
            OnPropertyChanged(nameof(FrameCounterDisplay));
            _statusService.SetActiveTimecode(_playback.Timecode);
            RefreshPropertyTrackReadouts();
        }
        finally
        {
            _isSyncingFromPlayback = false;
        }
    }

    private void RefreshPropertyTrackReadouts()
    {
        if (_expandedLayerIds.Count == 0)
        {
            return;
        }

        var comp = _session.ActiveComposition;
        if (comp is null)
        {
            return;
        }

        Dictionary<Guid, Layer>? layerLookup = null;
        if (comp.Layers.Count > 12)
        {
            layerLookup = new Dictionary<Guid, Layer>(comp.Layers.Count);
            for (var i = 0; i < comp.Layers.Count; i++)
            {
                var l = comp.Layers[i];
                layerLookup[l.LayerId] = l;
            }
        }

        var frame = _playback.CurrentFrame;
        foreach (var layerItem in Layers)
        {
            if (!layerItem.IsExpanded)
            {
                continue;
            }

            var domainLayer = layerLookup is not null
                ? layerLookup.GetValueOrDefault(layerItem.LayerId)
                : comp.FindLayer(layerItem.LayerId);
            if (domainLayer is null)
            {
                continue;
            }

            foreach (var track in layerItem.PropertyTracks)
            {
                if (track.IsEffectTrack)
                {
                    var fx = domainLayer.FindEffect(track.EffectId!.Value);
                    var paramState = fx?.GetParameter(track.EffectParameterKey!);
                    var val = paramState?.Evaluate(frame) ?? 0.0;
                    track.FormattedValue = $"{val:0.#}";
                    track.HasKeyframeAtPlayhead = paramState?.FindKeyframeAtFrame(frame) is not null;
                    track.IsAnimated = paramState?.IsAnimated ?? false;
                    continue;
                }

                var prop = domainLayer.GetAnimatedProperty(track.PropertyType);
                var evalVal = AnimationEvaluator.Evaluate(prop, frame, domainLayer.GetBasePropertyValue(track.PropertyType));
                track.FormattedValue = FormatPropertyValue(track.PropertyType, evalVal);
                track.HasKeyframeAtPlayhead = prop?.FindKeyframeAtFrame(frame) is not null;
                track.IsAnimated = prop?.IsAnimated ?? false;
            }
        }
    }

    private void RefreshCompositionAndLayers()
    {
        _playback.Pause();

        var comp = _session.ActiveComposition;
        if (comp is null)
        {
            CompositionTitle = "Timeline: (No Composition)";
            FrameRate = 29.97;
            FrameRateLabel = "29.97 fps";
            DurationSeconds = 10.0;
        }
        else
        {
            CompositionTitle = comp.Name;
            FrameRate = comp.FrameRate;
            FrameRateLabel = $"{comp.FrameRate:0.##} fps";
            DurationSeconds = Math.Max(0.1, comp.Duration.TotalSeconds);
            _playback.Configure(comp.FrameRate, comp.Duration);
        }

        RebuildRulerTicks();
        OnPropertyChanged(nameof(TimelineWidthPx));
        OnPropertyChanged(nameof(FrameCounterDisplay));
        SyncFromPlayback();
        RefreshLayersOnly();
    }

    private void RebuildRulerTicks()
    {
        RulerTicks.Clear();
        MajorGridTicks.Clear();

        double[] majorStepLadder = [0.5, 1.0, 2.0, 5.0, 10.0, 15.0, 30.0, 60.0, 120.0, 300.0, 600.0];
        var majorStep = PixelsPerSecond switch
        {
            >= 160.0 => 0.5,
            >= 55.0 => 1.0,
            >= 30.0 => 2.0,
            _ => 5.0
        };
        var subDivisions = majorStep <= 0.5 ? 2 : 4;
        var minorStep = majorStep / subDivisions;

        // Keep total ruler tick count bounded for very long compositions (e.g., 30-120 min clips)
        const int maxRulerTicks = 800;
        if (DurationSeconds / minorStep > maxRulerTicks)
        {
            for (var s = 0; s < majorStepLadder.Length; s++)
            {
                var candidate = majorStepLadder[s];
                if (candidate < majorStep)
                {
                    continue;
                }

                var candidateSub = candidate <= 0.5 ? 2 : 4;
                var candidateMinor = candidate / candidateSub;
                majorStep = candidate;
                subDivisions = candidateSub;
                minorStep = candidateMinor;
                if (DurationSeconds / minorStep <= maxRulerTicks)
                {
                    break;
                }
            }

            if (DurationSeconds / minorStep > maxRulerTicks)
            {
                subDivisions = 1;
                majorStep = Math.Max(majorStep, Math.Ceiling(DurationSeconds / maxRulerTicks));
                minorStep = majorStep;
            }
        }

        var totalSteps = Math.Min(maxRulerTicks + 4, (int)Math.Ceiling(DurationSeconds / minorStep));
        for (var i = 0; i <= totalSteps; i++)
        {
            var sec = Math.Round(i * minorStep, 4);
            if (sec > DurationSeconds + 0.001)
            {
                break;
            }

            var isMajor = i % subDivisions == 0;
            var label = isMajor ? FormatRulerLabel(sec) : string.Empty;
            var tick = new TimeRulerTick(sec, label, sec * PixelsPerSecond, isMajor);
            RulerTicks.Add(tick);
            if (isMajor)
            {
                MajorGridTicks.Add(tick);
            }
        }
    }

    private static string FormatRulerLabel(double seconds)
    {
        var whole = (int)Math.Floor(seconds);
        var frac = seconds - whole;
        var mins = whole / 60;
        var remSec = whole % 60;
        if (mins > 0)
        {
            return $"{mins:00}:{remSec:00}s";
        }

        return frac >= 0.25 ? $"{remSec:00}.{Math.Round(frac * 10):0}s" : $"{remSec:00}s";
    }

    private void RefreshLayersOnly()
    {
        _isSyncingFromSession = true;
        try
        {
            var selectedKfId = SelectedKeyframe?.KeyframeId;
            var selectedPropTrack = SelectedPropertyTrack is null
                ? ((Guid, AnimatedPropertyType)?)null
                : (SelectedPropertyTrack.LayerId, SelectedPropertyTrack.PropertyType);
            var frame = _playback.CurrentFrame;

            Layers.Clear();
            var comp = _session.ActiveComposition;
            var query = LayerSearchQuery.Trim();
            if (comp is not null)
            {
                Dictionary<Guid, MediaAsset>? assetLookup = null;
                var mediaAssets = _session.CurrentProject.MediaAssets;
                if (mediaAssets.Count > 8)
                {
                    assetLookup = new Dictionary<Guid, MediaAsset>(mediaAssets.Count);
                    for (var m = 0; m < mediaAssets.Count; m++)
                    {
                        var ma = mediaAssets[m];
                        assetLookup[ma.AssetId] = ma;
                    }
                }

                for (var i = 0; i < comp.Layers.Count; i++)
                {
                    var layer = comp.Layers[i];
                    if (!string.IsNullOrEmpty(query) &&
                        !layer.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                        !layer.LayerType.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var asset = layer.MediaAssetId.HasValue
                        ? (assetLookup is not null
                            ? assetLookup.GetValueOrDefault(layer.MediaAssetId.Value)
                            : _session.CurrentProject.FindMediaAsset(layer.MediaAssetId.Value))
                        : null;
                    var isMissingMedia = asset?.Status == MediaImportStatus.Missing;
                    var durationSeconds = layer.Duration.TotalSeconds;
                    var barWidth = Math.Max(24.0, durationSeconds * PixelsPerSecond);
                    var waveform = BuildWaveformPoints(asset?.WaveformPeaks, barWidth, 20.0);

                    var item = new TimelineLayerItem
                    {
                        LayerId = layer.LayerId,
                        Index = i + 1,
                        Name = layer.Name,
                        LayerType = layer.LayerType.ToString(),
                        LabelColor = layer.LabelColorHex,
                        BlendMode = layer.BlendMode.ToString(),
                        MediaAssetId = layer.MediaAssetId,
                        StartSeconds = layer.StartTime.TotalSeconds,
                        DurationSeconds = durationSeconds,
                        PixelsPerSecond = PixelsPerSecond,
                        IsMissingMedia = isMissingMedia,
                        SourceWaveformPeaks = asset?.WaveformPeaks,
                        WaveformPoints = waveform,
                        IsExpanded = _expandedLayerIds.Contains(layer.LayerId),
                        IsVisible = layer.IsVisible,
                        IsLocked = layer.IsLocked,
                        EditableName = layer.Name
                    };

                    if (asset is not null && !isMissingMedia && (layer.LayerType is LayerType.Image or LayerType.Video))
                    {
                        RebuildLayerFilmstripTiles(item);
                        ScheduleLayerThumbnailLoad(item, asset);
                    }

                    foreach (var propType in AnimatableProperties)
                    {
                        var prop = layer.GetAnimatedProperty(propType);
                        var evalVal = AnimationEvaluator.Evaluate(prop, frame, layer.GetBasePropertyValue(propType));
                        var propTrack = new TimelinePropertyTrackItem
                        {
                            LayerId = layer.LayerId,
                            PropertyType = propType,
                            DisplayName = GetPropertyDisplayName(propType),
                            FormattedValue = FormatPropertyValue(propType, evalVal),
                            IsAnimated = prop?.IsAnimated ?? false,
                            HasKeyframeAtPlayhead = prop?.FindKeyframeAtFrame(frame) is not null,
                            IsSelected = selectedPropTrack == (layer.LayerId, propType)
                        };

                        if (prop is not null)
                        {
                            foreach (var kf in prop.Keyframes)
                            {
                                var trackMarker = new KeyframeMarker
                                {
                                    KeyframeId = kf.KeyframeId,
                                    LayerId = layer.LayerId,
                                    PropertyType = propType,
                                    Frame = kf.Frame,
                                    Value = kf.Value,
                                    Interpolation = kf.Interpolation,
                                    LeftPx = (kf.Frame / FrameRate) * PixelsPerSecond,
                                    IsSelected = selectedKfId == kf.KeyframeId
                                };
                                propTrack.Keyframes.Add(trackMarker);

                                var layerMarker = new KeyframeMarker
                                {
                                    KeyframeId = kf.KeyframeId,
                                    LayerId = layer.LayerId,
                                    PropertyType = propType,
                                    Frame = kf.Frame,
                                    Value = kf.Value,
                                    Interpolation = kf.Interpolation,
                                    LeftPx = trackMarker.LeftPx,
                                    IsSelected = selectedKfId == kf.KeyframeId
                                };
                                item.Keyframes.Add(layerMarker);

                                if (trackMarker.IsSelected)
                                {
                                    SelectedKeyframe = trackMarker;
                                }
                            }
                        }

                        if (propTrack.IsSelected)
                        {
                            SelectedPropertyTrack = propTrack;
                        }

                        item.PropertyTracks.Add(propTrack);
                    }

                    // Append animatable effect parameter tracks right below the 6 transform tracks
                    foreach (var fx in layer.Effects)
                    {
                        var fxDef = _session.EffectRegistry.FindByTypeId(fx.EffectTypeId);
                        foreach (var paramState in fx.Parameters.Values)
                        {
                            var paramDef = fxDef?.FindParameter(paramState.Key);
                            if (paramDef is not null && (!paramDef.IsAnimatable || paramDef.Kind != EffectParameterKind.Float))
                            {
                                continue;
                            }

                            var trackDisplayName = $"{fx.DisplayName} · {paramDef?.DisplayName ?? paramState.Key}";
                            var evalVal = paramState.Evaluate(frame);
                            var fxTrack = new TimelinePropertyTrackItem
                            {
                                LayerId = layer.LayerId,
                                PropertyType = AnimatedPropertyType.Opacity,
                                DisplayName = trackDisplayName,
                                EffectId = fx.EffectId,
                                EffectParameterKey = paramState.Key,
                                FormattedValue = $"{evalVal:0.#}",
                                IsAnimated = paramState.IsAnimated,
                                HasKeyframeAtPlayhead = paramState.FindKeyframeAtFrame(frame) is not null,
                                IsSelected = SelectedPropertyTrack is { IsEffectTrack: true } selFx &&
                                             selFx.LayerId == layer.LayerId &&
                                             selFx.EffectId == fx.EffectId &&
                                             string.Equals(selFx.EffectParameterKey, paramState.Key, StringComparison.OrdinalIgnoreCase)
                            };

                            foreach (var kf in paramState.Keyframes)
                            {
                                var leftPx = (kf.Frame / FrameRate) * PixelsPerSecond;
                                var trackMarker = new KeyframeMarker
                                {
                                    KeyframeId = kf.KeyframeId,
                                    LayerId = layer.LayerId,
                                    PropertyType = AnimatedPropertyType.Opacity,
                                    EffectId = fx.EffectId,
                                    EffectParameterKey = paramState.Key,
                                    CustomLabel = trackDisplayName,
                                    Frame = kf.Frame,
                                    Value = kf.Value,
                                    Interpolation = kf.Interpolation,
                                    LeftPx = leftPx,
                                    IsSelected = selectedKfId == kf.KeyframeId
                                };
                                fxTrack.Keyframes.Add(trackMarker);

                                var layerMarker = new KeyframeMarker
                                {
                                    KeyframeId = kf.KeyframeId,
                                    LayerId = layer.LayerId,
                                    PropertyType = AnimatedPropertyType.Opacity,
                                    EffectId = fx.EffectId,
                                    EffectParameterKey = paramState.Key,
                                    CustomLabel = trackDisplayName,
                                    Frame = kf.Frame,
                                    Value = kf.Value,
                                    Interpolation = kf.Interpolation,
                                    LeftPx = leftPx,
                                    IsSelected = selectedKfId == kf.KeyframeId
                                };
                                item.Keyframes.Add(layerMarker);

                                if (trackMarker.IsSelected)
                                {
                                    SelectedKeyframe = trackMarker;
                                }
                            }

                            if (fxTrack.IsSelected)
                            {
                                SelectedPropertyTrack = fxTrack;
                            }

                            item.PropertyTracks.Add(fxTrack);
                        }
                    }

                    Layers.Add(item);
                }
            }

            SyncSelectionCore();
            OnPropertyChanged(nameof(HasNoLayers));
            OnPropertyChanged(nameof(LayerCountSummary));
        }
        finally
        {
            _isSyncingFromSession = false;
        }
    }

    private void SyncSelectionFromSession()
    {
        _isSyncingFromSession = true;
        try
        {
            SyncSelectionCore();
            RefreshPropertyTrackReadouts();
        }
        finally
        {
            _isSyncingFromSession = false;
        }
    }

    private void SyncSelectionCore()
    {
        var activeId = _session.SelectedLayer?.LayerId;
        SelectedLayer = activeId.HasValue
            ? Layers.FirstOrDefault(l => l.LayerId == activeId.Value)
            : null;
    }

    private static string GetPropertyDisplayName(AnimatedPropertyType propertyType) => propertyType switch
    {
        AnimatedPropertyType.PositionX => "Position X",
        AnimatedPropertyType.PositionY => "Position Y",
        AnimatedPropertyType.ScaleX => "Scale X",
        AnimatedPropertyType.ScaleY => "Scale Y",
        AnimatedPropertyType.Rotation => "Rotation",
        AnimatedPropertyType.Opacity => "Opacity",
        _ => propertyType.ToString()
    };

    private static string FormatPropertyValue(AnimatedPropertyType propertyType, double value) => propertyType switch
    {
        AnimatedPropertyType.ScaleX or AnimatedPropertyType.ScaleY or AnimatedPropertyType.Opacity => $"{value:0.0}%",
        AnimatedPropertyType.Rotation => $"{value:0.0}°",
        _ => $"{value:0.0}"
    };

    private static void DispatchToUi(Action action)
    {
        if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private static IList<Point> BuildWaveformPoints(float[]? peaks, double widthPx, double heightPx)
    {
        if (peaks is null || peaks.Length < 2 || widthPx <= 2)
        {
            return [];
        }

        var points = new List<Point>(peaks.Length * 2);
        var midY = heightPx / 2.0;
        var stepX = widthPx / (peaks.Length - 1);
        for (var i = 0; i < peaks.Length; i++)
        {
            var amp = Math.Max(1.0, peaks[i] * (heightPx * 0.42));
            var x = i * stepX;
            points.Add(new Point(x, midY - amp));
            points.Add(new Point(x, midY + amp));
        }

        return points;
    }

    public bool CanDropToTimeline(ProjectItemNode? node)
        => node is not null && _session.ActiveComposition is not null && node.CanDropToTimeline;

    public bool CanDropProjectItemByIdToTimeline(Guid projectItemId)
    {
        if (_session.ActiveComposition is null || projectItemId == Guid.Empty)
        {
            return false;
        }

        var item = _session.FindProjectItem(projectItemId);
        if (item is null)
        {
            return false;
        }

        if (item.MediaAssetId.HasValue)
        {
            var asset = _session.CurrentProject.FindMediaAsset(item.MediaAssetId.Value);
            if (asset is null || asset.Status is MediaImportStatus.Missing or MediaImportStatus.Error)
            {
                return false;
            }
        }

        return _session.CanDropProjectItem(item.Kind);
    }

    public Layer? DropProjectItemToTimeline(ProjectItemNode? node)
    {
        if (!CanDropToTimeline(node) || _session.ActiveComposition is null)
        {
            return null;
        }

        return DropProjectItemByIdToTimeline(node!.ItemId);
    }

    public Layer? DropProjectItemByIdToTimeline(Guid projectItemId)
    {
        var comp = _session.ActiveComposition;
        if (comp is null || !CanDropProjectItemByIdToTimeline(projectItemId))
        {
            return null;
        }

        var layer = _session.AddLayerFromProjectItem(projectItemId, comp.Width / 2.0, comp.Height / 2.0);
        if (layer is not null)
        {
            _statusService.SetStatus($"Added {layer.LayerType} layer '{layer.Name}' to timeline");
        }

        return layer;
    }

    public async Task<IReadOnlyList<Layer>> DropFilesToTimelineAsync(IEnumerable<string> filePaths)
    {
        var added = new List<Layer>();
        var comp = _session.ActiveComposition;
        if (comp is null)
        {
            return added;
        }

        var paths = filePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (paths.Count == 0)
        {
            return added;
        }

        try
        {
            var outcomes = await _session.ImportMediaAsync(paths);
            foreach (var outcome in outcomes)
            {
                if (outcome.Asset is not null)
                {
                    var layer = _session.AddMediaLayer(outcome.Asset.AssetId, comp.Width / 2.0, comp.Height / 2.0);
                    if (layer is not null)
                    {
                        added.Add(layer);
                    }
                }
            }

            if (added.Count > 0)
            {
                _statusService.SetStatus($"Imported and added {added.Count} layer(s) to timeline");
            }
            else
            {
                var err = outcomes.FirstOrDefault(o => !o.IsSuccess)?.ErrorMessage;
                if (!string.IsNullOrEmpty(err))
                {
                    _statusService.SetStatus($"Timeline drop failed: {err}");
                }
            }
        }
        catch (Exception ex)
        {
            _statusService.SetStatus($"Timeline drop error: {ex.Message}");
        }

        return added;
    }

    [RelayCommand]
    private void ToggleLayerExpand(TimelineLayerItem? item)
    {
        if (item is null)
        {
            return;
        }

        item.IsExpanded = !item.IsExpanded;
        if (item.IsExpanded)
        {
            _expandedLayerIds.Add(item.LayerId);
            RefreshPropertyTrackReadouts();
        }
        else
        {
            _expandedLayerIds.Remove(item.LayerId);
        }
    }

    [RelayCommand]
    private void SelectPropertyTrack(TimelinePropertyTrackItem? track)
    {
        if (track is null)
        {
            return;
        }

        foreach (var layer in Layers)
        {
            foreach (var prop in layer.PropertyTracks)
            {
                prop.IsSelected = ReferenceEquals(prop, track);
            }
        }

        SelectedPropertyTrack = track;
        _session.SelectLayer(track.LayerId);
        GraphEditor.SelectedProperty = track.PropertyType;
        _statusService.SetStatus($"Selected property: {track.DisplayName}");
    }

    [RelayCommand]
    private void TogglePropertyKeyframe(TimelinePropertyTrackItem? track)
    {
        if (track is null)
        {
            return;
        }

        var domainLayer = _session.ActiveComposition?.FindLayer(track.LayerId);
        if (domainLayer is null || domainLayer.IsLocked)
        {
            return;
        }

        var frame = _playback.CurrentFrame;
        if (track.IsEffectTrack)
        {
            var fx = domainLayer.FindEffect(track.EffectId!.Value);
            var paramState = fx?.GetParameter(track.EffectParameterKey!);
            var existingFxKf = paramState?.FindKeyframeAtFrame(frame);
            if (existingFxKf is not null)
            {
                _session.RemoveEffectKeyframe(track.LayerId, track.EffectId.Value, track.EffectParameterKey!, existingFxKf.KeyframeId);
                _statusService.SetStatus($"Removed {track.DisplayName} keyframe @ {frame}f");
            }
            else
            {
                var val = paramState?.Evaluate(frame) ?? 0.0;
                _session.AddOrUpdateEffectKeyframe(track.LayerId, track.EffectId.Value, track.EffectParameterKey!, frame, val);
                _statusService.SetStatus($"Added {track.DisplayName} keyframe @ {frame}f ({val:0.##})");
            }

            SelectPropertyTrack(track);
            return;
        }

        var prop = domainLayer.GetAnimatedProperty(track.PropertyType);
        var existing = prop?.FindKeyframeAtFrame(frame);

        if (existing is not null)
        {
            _session.RemoveKeyframe(track.LayerId, track.PropertyType, existing.KeyframeId);
            _statusService.SetStatus($"Removed {track.DisplayName} keyframe @ {frame}f");
        }
        else
        {
            var val = AnimationEvaluator.Evaluate(prop, frame, domainLayer.GetBasePropertyValue(track.PropertyType));
            _session.AddOrUpdateKeyframe(track.LayerId, track.PropertyType, frame, val);
            _statusService.SetStatus($"Added {track.DisplayName} keyframe @ {frame}f ({val:0.##})");
        }

        SelectPropertyTrack(track);
    }

    [RelayCommand]
    private void GoToPreviousPropertyKeyframe(TimelinePropertyTrackItem? track)
    {
        if (track is null)
        {
            return;
        }

        var prev = track.IsEffectTrack
            ? _session.ActiveComposition?
                .FindLayer(track.LayerId)?
                .FindEffect(track.EffectId!.Value)?
                .GetParameter(track.EffectParameterKey!)?
                .GetPreviousKeyframeFrame(_playback.CurrentFrame)
            : _session.ActiveComposition?
                .FindLayer(track.LayerId)?
                .GetAnimatedProperty(track.PropertyType)?
                .GetPreviousKeyframeFrame(_playback.CurrentFrame);

        if (prev.HasValue)
        {
            _playback.Pause();
            _playback.SeekToFrame(prev.Value);
        }
    }

    [RelayCommand]
    private void GoToNextPropertyKeyframe(TimelinePropertyTrackItem? track)
    {
        if (track is null)
        {
            return;
        }

        var next = track.IsEffectTrack
            ? _session.ActiveComposition?
                .FindLayer(track.LayerId)?
                .FindEffect(track.EffectId!.Value)?
                .GetParameter(track.EffectParameterKey!)?
                .GetNextKeyframeFrame(_playback.CurrentFrame)
            : _session.ActiveComposition?
                .FindLayer(track.LayerId)?
                .GetAnimatedProperty(track.PropertyType)?
                .GetNextKeyframeFrame(_playback.CurrentFrame);

        if (next.HasValue)
        {
            _playback.Pause();
            _playback.SeekToFrame(next.Value);
        }
    }

    public Keyframe? AddKeyframeOnTrackAtPixel(TimelinePropertyTrackItem track, double pixelX)
    {
        var domainLayer = _session.ActiveComposition?.FindLayer(track.LayerId);
        if (domainLayer is null || domainLayer.IsLocked)
        {
            return null;
        }

        var frame = Math.Clamp((long)Math.Round((pixelX / PixelsPerSecond) * FrameRate), 0, _playback.TotalFrames);
        if (track.IsEffectTrack)
        {
            var paramState = domainLayer.FindEffect(track.EffectId!.Value)?.GetParameter(track.EffectParameterKey!);
            var fxVal = paramState?.Evaluate(frame) ?? 0.0;
            var fxKf = _session.AddOrUpdateEffectKeyframe(track.LayerId, track.EffectId.Value, track.EffectParameterKey!, frame, fxVal);
            SelectPropertyTrack(track);
            _statusService.SetStatus($"Added {track.DisplayName} keyframe @ {frame}f ({fxVal:0.##})");
            return fxKf;
        }

        var prop = domainLayer.GetAnimatedProperty(track.PropertyType);
        var val = AnimationEvaluator.Evaluate(prop, frame, domainLayer.GetBasePropertyValue(track.PropertyType));

        var kf = _session.AddOrUpdateKeyframe(track.LayerId, track.PropertyType, frame, val);
        SelectPropertyTrack(track);
        _statusService.SetStatus($"Added {track.DisplayName} keyframe @ {frame}f ({val:0.##})");
        return kf;
    }

    [RelayCommand]
    private void AddKeyframeOnTrackAtPlayhead(TimelinePropertyTrackItem? track)
    {
        if (track is null)
        {
            return;
        }

        var domainLayer = _session.ActiveComposition?.FindLayer(track.LayerId);
        if (domainLayer is null || domainLayer.IsLocked)
        {
            return;
        }

        var frame = _playback.CurrentFrame;
        if (track.IsEffectTrack)
        {
            var paramState = domainLayer.FindEffect(track.EffectId!.Value)?.GetParameter(track.EffectParameterKey!);
            var fxVal = paramState?.Evaluate(frame) ?? 0.0;
            _session.AddOrUpdateEffectKeyframe(track.LayerId, track.EffectId.Value, track.EffectParameterKey!, frame, fxVal);
            SelectPropertyTrack(track);
            _statusService.SetStatus($"Added {track.DisplayName} keyframe @ {frame}f ({fxVal:0.##})");
            return;
        }

        var prop = domainLayer.GetAnimatedProperty(track.PropertyType);
        var val = AnimationEvaluator.Evaluate(prop, frame, domainLayer.GetBasePropertyValue(track.PropertyType));
        _session.AddOrUpdateKeyframe(track.LayerId, track.PropertyType, frame, val);
        SelectPropertyTrack(track);
        _statusService.SetStatus($"Added {track.DisplayName} keyframe @ {frame}f ({val:0.##})");
    }

    [RelayCommand]
    private void OpenTrackInGraphEditor(TimelinePropertyTrackItem? track)
    {
        if (track is null)
        {
            return;
        }

        SelectPropertyTrack(track);
        IsGraphEditorVisible = true;
    }

    [RelayCommand]
    private void ZoomInTimeline()
        => PixelsPerSecond = Math.Min(320.0, PixelsPerSecond * 1.25);

    [RelayCommand]
    private void ZoomOutTimeline()
        => PixelsPerSecond = Math.Max(20.0, PixelsPerSecond / 1.25);

    [RelayCommand]
    private void FitTimelineToView(double availableWidthPx)
    {
        var usable = availableWidthPx > 120.0 ? availableWidthPx - 48.0 : 720.0;
        var targetPps = Math.Clamp(usable / Math.Max(0.5, DurationSeconds), 20.0, 320.0);
        PixelsPerSecond = Math.Round(targetPps, 1);
        _statusService.SetStatus("Timeline fitted to composition duration");
    }

    [RelayCommand]
    private void ToggleExpandAllLayers()
    {
        var anyCollapsed = Layers.Any(l => !l.IsExpanded);
        foreach (var layer in Layers)
        {
            layer.IsExpanded = anyCollapsed;
            if (anyCollapsed)
            {
                _expandedLayerIds.Add(layer.LayerId);
            }
            else
            {
                _expandedLayerIds.Remove(layer.LayerId);
            }
        }

        if (anyCollapsed)
        {
            RefreshPropertyTrackReadouts();
        }
    }

    public bool ReorderLayerToTarget(Guid draggedLayerId, Guid targetLayerId)
    {
        var comp = _session.ActiveComposition;
        if (comp is null || draggedLayerId == targetLayerId)
        {
            return false;
        }

        var targetIndex = comp.IndexOfLayer(targetLayerId);
        if (targetIndex < 0)
        {
            return false;
        }

        if (_session.ReorderLayer(draggedLayerId, targetIndex))
        {
            _statusService.SetStatus("Reordered timeline layers");
            return true;
        }

        return false;
    }

    [RelayCommand]
    private void SelectLayer(TimelineLayerItem? layer)
    {
        if (layer is not null)
        {
            SelectedLayer = layer;
        }
    }

    [RelayCommand]
    private void AddLayer(LayerType layerType)
    {
        if (_session.ActiveComposition is null)
        {
            return;
        }

        var created = _session.AddLayer(layerType);
        _statusService.SetStatus($"Added {layerType} layer: {created.Name}");
    }

    [RelayCommand]
    private void RemoveSelectedLayer() => RemoveLayer(SelectedLayer);

    [RelayCommand]
    private void RemoveLayer(TimelineLayerItem? item)
    {
        var target = item ?? SelectedLayer;
        if (target is null)
        {
            return;
        }

        var name = target.Name;
        if (_session.RemoveLayer(target.LayerId))
        {
            _statusService.SetStatus($"Removed layer: {name}");
        }
    }

    [RelayCommand]
    private void DuplicateSelectedLayer() => DuplicateLayer(SelectedLayer);

    [RelayCommand]
    private void DuplicateLayer(TimelineLayerItem? item)
    {
        var target = item ?? SelectedLayer;
        if (target is null)
        {
            return;
        }

        var copy = _session.DuplicateLayer(target.LayerId);
        if (copy is not null)
        {
            _statusService.SetStatus($"Duplicated layer: {copy.Name}");
        }
    }

    [RelayCommand]
    private void MoveSelectedLayerUp() => MoveLayerUp(SelectedLayer);

    [RelayCommand]
    private void MoveLayerUp(TimelineLayerItem? item)
    {
        var target = item ?? SelectedLayer;
        var comp = _session.ActiveComposition;
        if (target is null || comp is null)
        {
            return;
        }

        var currentIdx = comp.IndexOfLayer(target.LayerId);
        if (currentIdx > 0 && _session.ReorderLayer(target.LayerId, currentIdx - 1))
        {
            _statusService.SetStatus($"Moved {target.Name} up");
        }
    }

    [RelayCommand]
    private void MoveSelectedLayerDown() => MoveLayerDown(SelectedLayer);

    [RelayCommand]
    private void MoveLayerDown(TimelineLayerItem? item)
    {
        var target = item ?? SelectedLayer;
        var comp = _session.ActiveComposition;
        if (target is null || comp is null)
        {
            return;
        }

        var currentIdx = comp.IndexOfLayer(target.LayerId);
        if (currentIdx >= 0 && currentIdx < comp.Layers.Count - 1 &&
            _session.ReorderLayer(target.LayerId, currentIdx + 1))
        {
            _statusService.SetStatus($"Moved {target.Name} down");
        }
    }

    [RelayCommand]
    private void BeginRenameSelectedLayer() => BeginRenameLayer(SelectedLayer);

    [RelayCommand]
    private void BeginRenameLayer(TimelineLayerItem? item)
    {
        var target = item ?? SelectedLayer;
        if (target is null)
        {
            return;
        }

        SelectedLayer = target;
        foreach (var layer in Layers)
        {
            layer.IsRenaming = ReferenceEquals(layer, target);
            if (layer.IsRenaming)
            {
                layer.EditableName = layer.Name;
            }
        }
    }

    [RelayCommand]
    private void CommitLayerRename(TimelineLayerItem? item)
    {
        if (item is null || !item.IsRenaming)
        {
            return;
        }

        item.IsRenaming = false;
        var candidate = item.EditableName.Trim();
        if (string.IsNullOrWhiteSpace(candidate) || string.Equals(candidate, item.Name, StringComparison.Ordinal))
        {
            item.EditableName = item.Name;
            return;
        }

        _session.RenameLayer(item.LayerId, candidate);
        _statusService.SetStatus($"Renamed layer to {candidate}");
    }

    [RelayCommand]
    private void CancelLayerRename(TimelineLayerItem? item)
    {
        if (item is null)
        {
            return;
        }

        item.EditableName = item.Name;
        item.IsRenaming = false;
    }

    [RelayCommand]
    private void ToggleLayerVisibility(TimelineLayerItem? item)
    {
        if (item is null)
        {
            return;
        }

        _session.SetLayerVisibility(item.LayerId, !item.IsVisible);
    }

    [RelayCommand]
    private void ToggleLayerLock(TimelineLayerItem? item)
    {
        if (item is null)
        {
            return;
        }

        _session.SetLayerLocked(item.LayerId, !item.IsLocked);
    }

    [RelayCommand]
    private void SelectKeyframe(KeyframeMarker? keyframe)
    {
        if (keyframe is null)
        {
            return;
        }

        TimelineLayerItem? owner = null;
        foreach (var layer in Layers)
        {
            foreach (var marker in layer.Keyframes)
            {
                var isMatch = marker.KeyframeId == keyframe.KeyframeId;
                marker.IsSelected = isMatch;
                if (isMatch)
                {
                    owner = layer;
                }
            }

            foreach (var propTrack in layer.PropertyTracks)
            {
                foreach (var marker in propTrack.Keyframes)
                {
                    marker.IsSelected = marker.KeyframeId == keyframe.KeyframeId;
                }
            }
        }

        SelectedKeyframe = keyframe;
        OnPropertyChanged(nameof(HasSelectedKeyframe));
        if (owner is not null)
        {
            SelectedLayer = owner;
        }

        GraphEditor.SelectedProperty = keyframe.PropertyType;
        _statusService.SetStatus($"Keyframe selected: {keyframe.PropertyType} @ {keyframe.Frame}f ({keyframe.Value:0.##})");
    }

    [RelayCommand]
    private void ApplySelectedKeyframeEasingPreset(string? presetName)
    {
        if (SelectedKeyframe is null || SelectedKeyframe.IsEffectKeyframe || string.IsNullOrWhiteSpace(presetName))
        {
            return;
        }

        var domainLayer = _session.ActiveComposition?.FindLayer(SelectedKeyframe.LayerId);
        if (domainLayer is null || domainLayer.IsLocked)
        {
            return;
        }

        var (interp, inH, outH, tangentMode) = GraphEditorViewModel.ResolveEasingPreset(presetName);
        _session.UpdateKeyframeInterpolation(
            SelectedKeyframe.LayerId,
            SelectedKeyframe.PropertyType,
            SelectedKeyframe.KeyframeId,
            interp,
            inH,
            outH,
            tangentMode);

        _statusService.SetStatus($"Applied {presetName} easing to {SelectedKeyframe.PropertyType} @ {SelectedKeyframe.Frame}f");
    }

    public void MoveKeyframeToPixel(KeyframeMarker marker, double x)
    {
        var domainLayer = _session.ActiveComposition?.FindLayer(marker.LayerId);
        if (domainLayer is null || domainLayer.IsLocked)
        {
            return;
        }

        var targetFrame = Math.Clamp((long)Math.Round((x / PixelsPerSecond) * FrameRate), 0, _playback.TotalFrames);
        if (marker.IsEffectKeyframe)
        {
            if (_session.MoveEffectKeyframe(marker.LayerId, marker.EffectId!.Value, marker.EffectParameterKey!, marker.KeyframeId, targetFrame))
            {
                _statusService.SetStatus($"Moved {marker.DisplayPropertyLabel} keyframe to {targetFrame}f");
            }
            return;
        }

        if (_session.MoveKeyframe(marker.LayerId, marker.PropertyType, marker.KeyframeId, targetFrame))
        {
            _statusService.SetStatus($"Moved {marker.PropertyType} keyframe to {targetFrame}f");
        }
    }

    [RelayCommand]
    private void DeleteSelectedKeyframe()
    {
        if (SelectedKeyframe is null)
        {
            return;
        }

        var kf = SelectedKeyframe;
        var domainLayer = _session.ActiveComposition?.FindLayer(kf.LayerId);
        if (domainLayer is null || domainLayer.IsLocked)
        {
            return;
        }

        var removed = kf.IsEffectKeyframe
            ? _session.RemoveEffectKeyframe(kf.LayerId, kf.EffectId!.Value, kf.EffectParameterKey!, kf.KeyframeId)
            : _session.RemoveKeyframe(kf.LayerId, kf.PropertyType, kf.KeyframeId);

        if (removed)
        {
            SelectedKeyframe = null;
            OnPropertyChanged(nameof(HasSelectedKeyframe));
            _statusService.SetStatus($"Deleted {kf.DisplayPropertyLabel} keyframe @ {kf.Frame}f");
        }
    }

    [RelayCommand]
    private void CopySelectedKeyframe()
    {
        if (SelectedKeyframe is null || SelectedKeyframe.IsEffectKeyframe)
        {
            return;
        }

        var domainKf = _session.ActiveComposition?
            .FindLayer(SelectedKeyframe.LayerId)?
            .GetAnimatedProperty(SelectedKeyframe.PropertyType)?
            .FindKeyframe(SelectedKeyframe.KeyframeId);

        if (domainKf is null)
        {
            return;
        }

        _session.CopyKeyframes([(SelectedKeyframe.PropertyType, domainKf)]);
        _statusService.SetStatus($"Copied {SelectedKeyframe.PropertyType} keyframe");
    }

    [RelayCommand]
    private void PasteKeyframes()
    {
        if (SelectedLayer is null)
        {
            return;
        }

        var pasted = _session.PasteKeyframes(SelectedLayer.LayerId, _playback.CurrentFrame);
        if (pasted.Count > 0)
        {
            _statusService.SetStatus($"Pasted {pasted.Count} keyframe(s) @ {_playback.CurrentFrame}f");
        }
    }

    [RelayCommand]
    private void SeekToPixel(double x)
    {
        var targetSeconds = Math.Clamp(x / PixelsPerSecond, 0.0, DurationSeconds);
        _playback.SeekToTime(targetSeconds);
        _statusService.SetStatus($"Playhead moved to {_playback.Timecode}");
    }

    [RelayCommand]
    private void FirstFrame()
    {
        _playback.GoToStart();
        _statusService.SetStatus("Playhead moved to start (00:00:00:00)");
    }

    [RelayCommand]
    private void PreviousFrame() => _playback.StepBackward();

    public bool CanPlay => !IsPlaying;
    public bool CanPause => IsPlaying;

    [RelayCommand(CanExecute = nameof(CanPlay))]
    private void Play()
    {
        _playback.Play();
        _statusService.SetStatus($"Playing at {FrameRate:0.##} fps");
    }

    [RelayCommand(CanExecute = nameof(CanPause))]
    private void Pause()
    {
        _playback.Pause();
        _statusService.SetStatus($"Playback paused at {_playback.Timecode}");
    }

    [RelayCommand]
    private void TogglePlay()
    {
        if (_playback.IsPlaying)
        {
            Pause();
        }
        else
        {
            Play();
        }
    }

    [RelayCommand]
    private void Stop()
    {
        _playback.Stop();
        _statusService.SetStatus("Playback stopped (00:00:00:00)");
    }

    [RelayCommand]
    private void NextFrame() => _playback.StepForward();

    [RelayCommand]
    private void LastFrame()
    {
        _playback.GoToEnd();
        _statusService.SetStatus($"Playhead moved to end ({_playback.Timecode})");
    }

    public double SnapClipStartSeconds(Guid draggedLayerId, double rawStartSeconds, double durationSeconds)
    {
        if (!IsSnappingEnabled)
        {
            return rawStartSeconds;
        }

        var thresholdSec = 8.0 / Math.Max(1.0, PixelsPerSecond);
        var bestStart = rawStartSeconds;
        var bestDist = thresholdSec;

        void ConsiderAnchor(double anchorSec)
        {
            var distStart = Math.Abs(rawStartSeconds - anchorSec);
            if (distStart < bestDist)
            {
                bestDist = distStart;
                bestStart = anchorSec;
            }

            var distEnd = Math.Abs((rawStartSeconds + durationSeconds) - anchorSec);
            if (distEnd < bestDist)
            {
                bestDist = distEnd;
                bestStart = anchorSec - durationSeconds;
            }
        }

        ConsiderAnchor(0.0);
        ConsiderAnchor(DurationSeconds);
        ConsiderAnchor(CurrentTimeSeconds);

        for (var i = 0; i < Layers.Count; i++)
        {
            var other = Layers[i];
            if (other.LayerId == draggedLayerId)
            {
                continue;
            }

            ConsiderAnchor(other.StartSeconds);
            ConsiderAnchor(other.StartSeconds + other.DurationSeconds);
        }

        return Math.Clamp(bestStart, 0.0, Math.Max(0.0, DurationSeconds - durationSeconds));
    }

    public (int SlotIndex, double IndicatorTopPx, int? TargetCompositionIndex) ResolveDropSlotFromY(
        Guid draggedLayerId,
        double contentY)
    {
        if (Layers.Count == 0 || _session.ActiveComposition is not { } comp)
        {
            return (-1, 0.0, null);
        }

        var sourceVisibleIdx = -1;
        for (var i = 0; i < Layers.Count; i++)
        {
            if (Layers[i].LayerId == draggedLayerId)
            {
                sourceVisibleIdx = i;
                break;
            }
        }

        if (sourceVisibleIdx < 0)
        {
            return (-1, 0.0, null);
        }

        var y = Math.Max(0.0, contentY);
        var cursorY = 0.0;
        var slotIndex = Layers.Count;
        var indicatorY = 0.0;

        for (var i = 0; i < Layers.Count; i++)
        {
            var rowH = Layers[i].RowTotalHeightPx;
            var midY = cursorY + (rowH * 0.5);
            if (y < midY)
            {
                slotIndex = i;
                indicatorY = cursorY;
                break;
            }

            cursorY += rowH;
            indicatorY = cursorY;
        }

        // Dropping immediately above or below the dragged row itself is a no-op
        if (slotIndex == sourceVisibleIdx || slotIndex == sourceVisibleIdx + 1)
        {
            return (slotIndex, indicatorY, null);
        }

        var targetVisibleIdx = slotIndex < sourceVisibleIdx ? slotIndex : slotIndex - 1;
        targetVisibleIdx = Math.Clamp(targetVisibleIdx, 0, Layers.Count - 1);
        var targetCompIdx = comp.IndexOfLayer(Layers[targetVisibleIdx].LayerId);
        if (targetCompIdx < 0)
        {
            return (slotIndex, indicatorY, null);
        }

        return (slotIndex, indicatorY, targetCompIdx);
    }

    public void BeginLayerDragVisual(Guid layerId)
    {
        ActiveDragLayerId = layerId;
        for (var i = 0; i < Layers.Count; i++)
        {
            Layers[i].IsDragging = Layers[i].LayerId == layerId;
        }
    }

    public int? UpdateLayerDragVerticalTarget(Guid layerId, double contentY, double leftScrollOffsetY = 0.0)
    {
        var (slotIndex, indicatorY, targetCompIdx) = ResolveDropSlotFromY(layerId, contentY);
        PendingDropSlotIndex = slotIndex;
        DropIndicatorTopPx = Math.Max(0.0, indicatorY - 1.0);
        LeftDropIndicatorTopPx = Math.Max(0.0, indicatorY - leftScrollOffsetY - 1.0);
        IsDragReordering = targetCompIdx.HasValue;
        return targetCompIdx;
    }

    public void ClearLayerDragVisual()
    {
        ActiveDragLayerId = null;
        IsDragReordering = false;
        PendingDropSlotIndex = -1;
        for (var i = 0; i < Layers.Count; i++)
        {
            if (Layers[i].IsDragging)
            {
                Layers[i].IsDragging = false;
            }
        }
    }

    public bool CommitRowReorder(Guid layerId, int? targetCompositionIndex)
    {
        ClearLayerDragVisual();
        if (!targetCompositionIndex.HasValue || _session.ActiveComposition is null)
        {
            return false;
        }

        var layer = _session.ActiveComposition.FindLayer(layerId);
        if (layer is null || layer.IsLocked)
        {
            return false;
        }

        if (_session.ReorderLayer(layerId, targetCompositionIndex.Value))
        {
            _statusService.SetStatus($"Moved '{layer.Name}' to track #{targetCompositionIndex.Value + 1}");
            return true;
        }

        return false;
    }

    public void CommitClipTimingAndOptionalReorder(
        TimelineLayerItem item,
        double initialStartSeconds,
        double initialDurationSeconds,
        double finalStartSeconds,
        double finalDurationSeconds,
        int? targetCompositionIndex)
    {
        ClearLayerDragVisual();

        if (item.IsLocked || _session.ActiveComposition is null)
        {
            return;
        }

        if (targetCompositionIndex.HasValue)
        {
            _session.CommitLayerTimingAndReorder(
                item.LayerId,
                TimeSpan.FromSeconds(initialStartSeconds),
                TimeSpan.FromSeconds(initialDurationSeconds),
                TimeSpan.FromSeconds(finalStartSeconds),
                TimeSpan.FromSeconds(finalDurationSeconds),
                targetCompositionIndex.Value);
            _statusService.SetStatus($"Moved '{item.Name}' to track #{targetCompositionIndex.Value + 1}");
            return;
        }

        _session.CommitLayerTiming(
            item.LayerId,
            TimeSpan.FromSeconds(initialStartSeconds),
            TimeSpan.FromSeconds(initialDurationSeconds),
            TimeSpan.FromSeconds(finalStartSeconds),
            TimeSpan.FromSeconds(finalDurationSeconds));
        _statusService.SetStatus($"Updated '{item.Name}' timing ({item.StartSeconds:0.##}s – {(item.StartSeconds + item.DurationSeconds):0.##}s)");
    }

    public void PreviewClipTiming(TimelineLayerItem item, double newStartSeconds, double newDurationSeconds)
    {
        if (item.IsLocked || _session.ActiveComposition is null)
        {
            return;
        }

        var compDur = Math.Max(0.2, DurationSeconds);
        const double minDur = 0.1;
        var clampedStart = Math.Clamp(newStartSeconds, 0.0, Math.Max(0.0, compDur - minDur));
        var clampedDur = Math.Clamp(newDurationSeconds, minDur, Math.Max(minDur, compDur - clampedStart));

        item.StartSeconds = clampedStart;
        item.DurationSeconds = clampedDur;
        if (item.SourceWaveformPeaks is { Length: >= 2 } peaks)
        {
            item.WaveformPoints = BuildWaveformPoints(peaks, item.BarWidthPx, 20.0);
        }
        if (item.MediaAssetId.HasValue && (item.IsImageLayer || item.IsVideoLayer))
        {
            RebuildLayerFilmstripTiles(item);
        }

        _isSuppressingLayerRefreshForClipDrag = true;
        try
        {
            _session.PreviewLayerTiming(
                item.LayerId,
                TimeSpan.FromSeconds(clampedStart),
                TimeSpan.FromSeconds(clampedDur));
        }
        finally
        {
            _isSuppressingLayerRefreshForClipDrag = false;
        }
    }

    public void CommitClipTiming(
        TimelineLayerItem item,
        double initialStartSeconds,
        double initialDurationSeconds,
        double finalStartSeconds,
        double finalDurationSeconds)
    {
        if (item.IsLocked || _session.ActiveComposition is null)
        {
            return;
        }

        _session.CommitLayerTiming(
            item.LayerId,
            TimeSpan.FromSeconds(initialStartSeconds),
            TimeSpan.FromSeconds(initialDurationSeconds),
            TimeSpan.FromSeconds(finalStartSeconds),
            TimeSpan.FromSeconds(finalDurationSeconds));
        _statusService.SetStatus($"Updated '{item.Name}' timing ({item.StartSeconds:0.##}s – {(item.StartSeconds + item.DurationSeconds):0.##}s)");
    }

    public Layer? DropEffectToTimeline(string effectTypeId, double dropPixelX)
    {
        if (_session.ActiveComposition is null || string.IsNullOrWhiteSpace(effectTypeId))
        {
            return null;
        }

        var startSeconds = Math.Max(0.0, dropPixelX / Math.Max(1.0, PixelsPerSecond));
        var layer = _session.AddEffectLayer(effectTypeId, TimeSpan.FromSeconds(startSeconds));
        if (layer is not null)
        {
            _statusService.SetStatus($"Added Effect layer '{layer.Name}' at {startSeconds:0.##}s");
        }

        return layer;
    }

    private void ScheduleLayerThumbnailLoad(TimelineLayerItem item, MediaAsset asset)
    {
        var layerId = item.LayerId;
        var assetId = asset.AssetId;

        if (item.IsImageLayer)
        {
            _thumbnailCache.RequestImageThumbnail(asset, () => RefreshFilmstripForAsset(layerId, assetId));
        }
        else if (item.IsVideoLayer)
        {
            _thumbnailCache.RequestVideoFilmstrip(asset, () => RefreshFilmstripForAsset(layerId, assetId));
        }
    }

    private void RefreshFilmstripForAsset(Guid layerId, Guid assetId)
    {
        if (_disposed)
        {
            return;
        }

        for (var i = 0; i < Layers.Count; i++)
        {
            var layerItem = Layers[i];
            if (layerItem.LayerId == layerId && layerItem.MediaAssetId == assetId)
            {
                RebuildLayerFilmstripTiles(layerItem);
                break;
            }
        }
    }

    private void RebuildLayerFilmstripTiles(TimelineLayerItem item)
    {
        if (!item.MediaAssetId.HasValue || Avalonia.Application.Current is null)
        {
            return;
        }

        var assetId = item.MediaAssetId.Value;
        var barW = Math.Max(24.0, item.BarWidthPx);
        const double targetTileWidth = 46.0;
        var tileCount = Math.Clamp((int)Math.Ceiling(barW / targetTileWidth), 1, 32);
        var actualTileW = barW / tileCount;

        item.FilmstripTiles.Clear();

        if (item.IsImageLayer)
        {
            var imgThumb = _thumbnailCache.TryGetImageThumbnail(assetId);
            if (imgThumb is not null)
            {
                for (var t = 0; t < tileCount; t++)
                {
                    item.FilmstripTiles.Add(new TimelineFilmstripTile(imgThumb, actualTileW));
                }
            }
        }
        else if (item.IsVideoLayer)
        {
            // Collect whichever video sample buckets have decoded so far, falling back to nearest available bucket
            var fallbackThumb = _thumbnailCache.TryGetVideoFilmstripBucket(assetId, 0);
            for (var t = 0; t < tileCount; t++)
            {
                var bucket = tileCount == 1
                    ? 0
                    : Math.Clamp((int)Math.Floor(((double)t / tileCount) * TimelineThumbnailCache.VideoFilmstripBucketCount), 0, TimelineThumbnailCache.VideoFilmstripBucketCount - 1);

                var thumb = _thumbnailCache.TryGetVideoFilmstripBucket(assetId, bucket) ?? fallbackThumb;
                if (thumb is not null)
                {
                    fallbackThumb ??= thumb;
                    item.FilmstripTiles.Add(new TimelineFilmstripTile(thumb, actualTileW));
                }
            }
        }

        item.HasFilmstrip = item.FilmstripTiles.Count > 0;
    }

    private void ClearLayerFilmstrips()
    {
        for (var i = 0; i < Layers.Count; i++)
        {
            Layers[i].FilmstripTiles.Clear();
            Layers[i].HasFilmstrip = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.ActiveCompositionChanged -= OnSessionCompositionOrProjectChanged;
        _session.LayersChanged -= OnSessionLayersOrAnimationChanged;
        _session.AnimationChanged -= OnSessionLayersOrAnimationChanged;
        _session.EffectsChanged -= OnSessionLayersOrAnimationChanged;
        _session.SelectedLayerChanged -= OnSessionSelectedLayerChanged;
        _session.ProjectStateChanged -= OnSessionCompositionOrProjectChanged;
        _playback.FrameChanged -= OnPlaybackFrameChanged;
        _playback.PlaybackStateChanged -= OnPlaybackStateChanged;
        if (_undoRedo is not null)
        {
            _undoRedo.HistoryChanged -= OnUndoRedoHistoryChanged;
        }
        ClearLayerFilmstrips();
        _thumbnailCache.Dispose();
    }
}
