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

public sealed partial class TimelinePanelViewModel : ObservableObject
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
    private readonly HashSet<Guid> _expandedLayerIds = [];
    private bool _isSyncingFromSession;
    private bool _isSyncingFromPlayback;
    private int _syncFramePending;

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

    public TimelinePanelViewModel(
        IProjectSessionService session,
        IPlaybackService playback,
        IStudioStatusService statusService,
        GraphEditorViewModel graphEditor)
    {
        _session = session;
        _playback = playback;
        _statusService = statusService;
        GraphEditor = graphEditor;

        _session.ActiveCompositionChanged += (_, _) => DispatchToUi(RefreshCompositionAndLayers);
        _session.LayersChanged += (_, _) => DispatchToUi(RefreshLayersOnly);
        _session.AnimationChanged += (_, _) => DispatchToUi(RefreshLayersOnly);
        _session.EffectsChanged += (_, _) => DispatchToUi(RefreshLayersOnly);
        _session.SelectedLayerChanged += (_, _) => DispatchToUi(SyncSelectionFromSession);
        _session.ProjectStateChanged += (_, _) => DispatchToUi(RefreshCompositionAndLayers);

        _playback.FrameChanged += (_, _) =>
        {
            if (Interlocked.Exchange(ref _syncFramePending, 1) == 0)
            {
                DispatchToUi(() =>
                {
                    Interlocked.Exchange(ref _syncFramePending, 0);
                    SyncFromPlayback();
                });
            }
        };
        _playback.PlaybackStateChanged += (_, _) => DispatchToUi(() =>
        {
            IsPlaying = _playback.IsPlaying;
            PlayCommand.NotifyCanExecuteChanged();
            PauseCommand.NotifyCanExecuteChanged();
            SyncFromPlayback();
        });

        RefreshCompositionAndLayers();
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
        RefreshLayersOnly();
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
        var comp = _session.ActiveComposition;
        if (comp is null)
        {
            return;
        }

        var frame = _playback.CurrentFrame;
        foreach (var layerItem in Layers)
        {
            if (!layerItem.IsExpanded)
            {
                continue;
            }

            var domainLayer = comp.FindLayer(layerItem.LayerId);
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

        var majorStep = PixelsPerSecond switch
        {
            >= 160.0 => 0.5,
            >= 55.0 => 1.0,
            >= 30.0 => 2.0,
            _ => 5.0
        };
        var subDivisions = majorStep <= 0.5 ? 2 : 4;
        var minorStep = majorStep / subDivisions;

        var totalSteps = (int)Math.Ceiling(DurationSeconds / minorStep);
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
                        ? _session.CurrentProject.FindMediaAsset(layer.MediaAssetId.Value)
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
                        StartSeconds = layer.StartTime.TotalSeconds,
                        DurationSeconds = durationSeconds,
                        PixelsPerSecond = PixelsPerSecond,
                        IsMissingMedia = isMissingMedia,
                        WaveformPoints = waveform,
                        IsExpanded = _expandedLayerIds.Contains(layer.LayerId),
                        IsVisible = layer.IsVisible,
                        IsLocked = layer.IsLocked,
                        EditableName = layer.Name
                    };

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
        if (target is null)
        {
            return;
        }

        var currentIdx = Layers.IndexOf(target);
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
        if (target is null)
        {
            return;
        }

        var currentIdx = Layers.IndexOf(target);
        if (currentIdx >= 0 && currentIdx < Layers.Count - 1 &&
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

    public void MoveKeyframeToPixel(KeyframeMarker marker, double x)
    {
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
        if (SelectedKeyframe is null)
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
}
