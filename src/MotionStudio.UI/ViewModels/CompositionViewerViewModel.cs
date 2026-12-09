using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Media;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed partial class CompositionViewerViewModel : ObservableObject
{
    private sealed class PingPongBitmaps(WriteableBitmap front, WriteableBitmap back)
    {
        public WriteableBitmap Front { get; set; } = front;
        public WriteableBitmap Back { get; set; } = back;
    }

    private sealed record ActiveLayerDragState(
        Guid LayerId,
        long Frame,
        Transform InitialTransform,
        double StartPositionX,
        double StartPositionY,
        bool IsPosXAnimated,
        bool IsPosYAnimated,
        double? OriginalPosXKeyframeValue,
        double? OriginalPosYKeyframeValue)
    {
        public double LatestPositionX { get; set; } = StartPositionX;
        public double LatestPositionY { get; set; } = StartPositionY;
        public bool HasMoved { get; set; }
    }

    private readonly IProjectSessionService _session;
    private readonly IPlaybackService _playback;
    private readonly IStudioStatusService _statusService;
    private readonly IMediaFrameDecoder? _frameDecoder;
    private readonly IRenderEngine? _renderEngine;
    private readonly object _syncLock = new();
    private readonly object _viewportSyncLock = new();
    private readonly Dictionary<Guid, PingPongBitmaps> _layerBitmapBuffers = [];
    private readonly Dictionary<Guid, DecodedFrameData> _lastUploadedFrameByLayer = [];
    private readonly Dictionary<Guid, DecodedFrameData?> _resolvedLayerFrames = [];
    private readonly HashSet<Guid> _assetsAwaitingCurrentFrame = [];
    private PingPongBitmaps? _gpuCompositeBuffers;
    private GpuRenderedFrame? _lastGpuRenderedFrame;
    private RenderSceneSnapshot? _lastSubmittedScene;
    private ActiveLayerDragState? _activeDrag;
    private Size _lastObservedSurfaceSize;
    private int _viewportSyncPending;
    private int _gpuUploadPending;

    [ObservableProperty]
    private string _compositionTitle = "Main Comp";

    [ObservableProperty]
    private string _compositionResolutionBadge = "1920 × 1080 · 29.97 fps";

    [ObservableProperty]
    private bool _isGpuRenderingActive;

    [ObservableProperty]
    private WriteableBitmap? _gpuFrameBitmap;

    [ObservableProperty]
    private bool _showEmptyViewportGuide = true;

    [ObservableProperty]
    private string _selectedZoom = "100%";

    [ObservableProperty]
    private double _zoomScale = 1.0;

    [ObservableProperty]
    private string _selectedResolution = "Full";

    [ObservableProperty]
    private string _selectedChannel = "RGB";

    [ObservableProperty]
    private bool _showCheckerboard = true;

    [ObservableProperty]
    private bool _showSafeMargins;

    [ObservableProperty]
    private string _timecode = "00:00:00:00";

    [ObservableProperty]
    private double _panOffsetX;

    [ObservableProperty]
    private double _panOffsetY;

    public bool IsDraggingLayer => _activeDrag is not null;

    public ObservableCollection<string> ZoomPresets { get; } = ["Fit", "25%", "50%", "100%", "150%", "200%"];
    public ObservableCollection<string> ResolutionPresets { get; } = ["Full", "Half", "Third", "Quarter"];
    public ObservableCollection<string> ChannelPresets { get; } = ["RGB", "Alpha", "Red", "Green", "Blue"];
    public ObservableCollection<ViewportLayerItem> ViewportLayers { get; } = [];

    public double CanvasDisplayWidth
    {
        get
        {
            var comp = _session.ActiveComposition;
            var baseWidth = 480.0;
            if (comp is not null && comp.Height > 0)
            {
                var aspect = (double)comp.Width / comp.Height;
                return Math.Clamp(270.0 * aspect, 180.0, 640.0) * ZoomScale;
            }

            return baseWidth * ZoomScale;
        }
    }

    public double CanvasDisplayHeight => 270.0 * ZoomScale;

    public CompositionViewerViewModel(
        IProjectSessionService session,
        IPlaybackService playback,
        IStudioStatusService statusService,
        IMediaFrameDecoder? frameDecoder = null,
        IRenderEngine? renderEngine = null)
    {
        _session = session;
        _playback = playback;
        _statusService = statusService;
        _frameDecoder = frameDecoder;
        _renderEngine = renderEngine;

        if (_renderEngine is not null)
        {
            _renderEngine.FrameRendered += OnGpuFrameRendered;
            if (_renderEngine.EnsureInitialized())
            {
                IsGpuRenderingActive = true;
            }
            else
            {
                IsGpuRenderingActive = false;
                if (!string.IsNullOrWhiteSpace(_renderEngine.InitializationError))
                {
                    _statusService.SetStatus($"GPU unavailable, using CPU preview fallback: {_renderEngine.InitializationError}");
                }
            }
        }

        _timecode = _statusService.ActiveTimecode;
        SyncFromActiveComposition();

        _statusService.StatusChanged += (_, _) => UiThread.Run(() =>
        {
            Timecode = _statusService.ActiveTimecode;
        });

        _session.ActiveCompositionChanged += (_, _) => UiThread.Run(() =>
        {
            CancelLayerDrag();
            ClearBitmapBuffers();
            _renderEngine?.ClearTextureCache();
            SyncFromActiveComposition();
        });
        _session.ProjectStateChanged += (_, _) => UiThread.Run(() =>
        {
            CancelLayerDrag();
            ClearBitmapBuffers();
            _renderEngine?.ClearTextureCache();
            SyncFromActiveComposition();
        });
        _session.LayersChanged += (_, _) => UiThread.Run(SyncViewportLayers);
        _session.SelectedLayerChanged += (_, _) => UiThread.Run(SyncViewportLayers);
        _session.AnimationChanged += (_, _) => UiThread.Run(SyncViewportLayers);
        _session.EffectsChanged += (_, _) => UiThread.Run(SyncViewportLayers);

        if (_frameDecoder is not null)
        {
            _frameDecoder.FrameDecoded += (_, assetId) =>
            {
                bool needsSync;
                lock (_syncLock)
                {
                    needsSync = _assetsAwaitingCurrentFrame.Contains(assetId);
                }

                if (needsSync)
                {
                    QueueViewportSync();
                }
            };
        }

        _playback.PlaybackStateChanged += (_, _) => QueueViewportSync();

        _playback.FrameChanged += (_, _) =>
        {
            if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
            {
                SyncViewportLayers();
            }
            else
            {
                QueueViewportSync();
            }
        };
    }

    public GpuRenderedFrame? LastGpuRenderedFrame
    {
        get { lock (_syncLock) { return _lastGpuRenderedFrame; } }
    }

    public GpuRenderDiagnostics? GetGpuDiagnostics() => _renderEngine?.GetDiagnostics();

    public GpuRenderedFrame? RenderGpuFrameNow()
    {
        if (!IsGpuRenderingActive || _renderEngine is null)
        {
            return null;
        }

        SyncViewportLayers();
        RenderSceneSnapshot? scene;
        lock (_syncLock)
        {
            scene = _lastSubmittedScene;
        }

        return scene is null ? null : _renderEngine.RenderFrame(scene);
    }

    public void OnViewportSizeChanged(Size surfaceSize)
    {
        if (surfaceSize.Width <= 1.0 || surfaceSize.Height <= 1.0)
        {
            return;
        }

        if (Math.Abs(surfaceSize.Width - _lastObservedSurfaceSize.Width) < 1.0 &&
            Math.Abs(surfaceSize.Height - _lastObservedSurfaceSize.Height) < 1.0)
        {
            return;
        }

        _lastObservedSurfaceSize = surfaceSize;
        if (IsGpuRenderingActive && _renderEngine is not null)
        {
            var (targetW, targetH) = GetGpuTargetResolution();
            _renderEngine.Resize(targetW, targetH);
            SyncViewportLayers();
        }
    }

    public DecodedFrameData? GetResolvedFrameForLayer(Guid layerId)
    {
        lock (_syncLock)
        {
            return _resolvedLayerFrames.GetValueOrDefault(layerId);
        }
    }

    private void ClearBitmapBuffers()
    {
        lock (_syncLock)
        {
            _layerBitmapBuffers.Clear();
            _lastUploadedFrameByLayer.Clear();
            _resolvedLayerFrames.Clear();
            _assetsAwaitingCurrentFrame.Clear();
        }
    }

    private void QueueViewportSync()
    {
        if (Avalonia.Application.Current is null)
        {
            SyncViewportLayers();
            return;
        }

        if (Interlocked.Exchange(ref _viewportSyncPending, 1) == 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _viewportSyncPending, 0);
                SyncViewportLayers();
            });
        }
    }

    partial void OnSelectedZoomChanged(string value)
    {
        ZoomScale = value switch
        {
            "25%" => 0.45,
            "50%" => 0.7,
            "Fit" => 1.0,
            "100%" => 1.0,
            "150%" => 1.35,
            "200%" => 1.75,
            _ => 1.0
        };

        OnPropertyChanged(nameof(CanvasDisplayWidth));
        OnPropertyChanged(nameof(CanvasDisplayHeight));
        SyncViewportLayers();
        _statusService.SetStatus($"Viewport zoom set to {value}");
    }

    partial void OnSelectedResolutionChanged(string value)
    {
        _frameDecoder?.ClearCache();
        ClearBitmapBuffers();
        if (IsGpuRenderingActive && _renderEngine is not null)
        {
            var (targetW, targetH) = GetGpuTargetResolution();
            _renderEngine.Resize(targetW, targetH);
        }
        SyncViewportLayers();
        _statusService.SetStatus($"Preview resolution set to {value}");
    }

    partial void OnSelectedChannelChanged(string value)
    {
        SyncViewportLayers();
        _statusService.SetStatus($"Color channel set to {value}");
    }

    partial void OnShowCheckerboardChanged(bool value)
    {
        SyncViewportLayers();
        _statusService.SetStatus(value ? "Transparency grid enabled" : "Neutral matte background enabled");
    }

    partial void OnShowSafeMarginsChanged(bool value)
    {
        _statusService.SetStatus(value ? "Title/Action safe margins visible" : "Safe margins hidden");
    }

    public bool CanDropProjectItem(ProjectItemNode? node)
        => node is not null && _session.ActiveComposition is not null && node.CanDropToViewer && _session.CanDropProjectItem(node.Kind);

    public bool CanDropProjectItemById(Guid projectItemId)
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

        if (item.Kind is not (ProjectItemKind.Solid or ProjectItemKind.Text or ProjectItemKind.Shape or ProjectItemKind.Image or ProjectItemKind.Footage))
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

    public (double CompX, double CompY) ScreenPointToComposition(Point surfaceLocalPoint, Size? actualSurfaceSize = null)
    {
        var comp = _session.ActiveComposition;
        if (comp is null)
        {
            return (0.0, 0.0);
        }

        var surfaceW = actualSurfaceSize is { Width: > 1.0 }
            ? actualSurfaceSize.Value.Width
            : Math.Max(1.0, CanvasDisplayWidth);
        var surfaceH = actualSurfaceSize is { Height: > 1.0 }
            ? actualSurfaceSize.Value.Height
            : Math.Max(1.0, CanvasDisplayHeight);

        var normX = Math.Clamp(surfaceLocalPoint.X / surfaceW, 0.0, 1.0);
        var normY = Math.Clamp(surfaceLocalPoint.Y / surfaceH, 0.0, 1.0);

        return (Math.Round(normX * comp.Width, 1), Math.Round(normY * comp.Height, 1));
    }

    public Layer? DropProjectItemAtSurfacePoint(ProjectItemNode? node, Point surfaceLocalPoint, Size? actualSurfaceSize = null)
    {
        if (!CanDropProjectItem(node))
        {
            _statusService.SetStatus("Only Solid, Text, Shape, Image, or Video items can be dropped onto the composition viewer");
            return null;
        }

        return DropProjectItemByIdAtSurfacePoint(node!.ItemId, surfaceLocalPoint, actualSurfaceSize);
    }

    public Layer? DropProjectItemByIdAtSurfacePoint(Guid projectItemId, Point surfaceLocalPoint, Size? actualSurfaceSize = null)
    {
        if (!CanDropProjectItemById(projectItemId))
        {
            _statusService.SetStatus("Item cannot be dropped onto the composition viewer (missing media or audio-only asset — drop audio onto the Timeline)");
            return null;
        }

        var (compX, compY) = ScreenPointToComposition(surfaceLocalPoint, actualSurfaceSize);
        var created = _session.AddLayerFromProjectItem(projectItemId, compX, compY);
        if (created is not null)
        {
            _statusService.SetStatus($"Added '{created.Name}' to composition at ({compX:0}, {compY:0})");
        }

        return created;
    }

    public async Task<IReadOnlyList<Layer>> DropFilesAtSurfacePointAsync(
        IEnumerable<string> filePaths,
        Point surfaceLocalPoint,
        Size? actualSurfaceSize = null)
    {
        var addedLayers = new List<Layer>();
        if (_session.ActiveComposition is null)
        {
            return addedLayers;
        }

        var paths = filePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (paths.Count == 0)
        {
            return addedLayers;
        }

        try
        {
            var outcomes = await _session.ImportMediaAsync(paths);
            var (compX, compY) = ScreenPointToComposition(surfaceLocalPoint, actualSurfaceSize);

            foreach (var outcome in outcomes)
            {
                var asset = outcome.Asset;
                if (asset is null)
                {
                    continue;
                }

                // Place visual media at drop point; audio assets go to timeline layer stack as well
                var layer = _session.AddMediaLayer(asset.AssetId, compX, compY);
                if (layer is not null)
                {
                    addedLayers.Add(layer);
                }
            }

            if (addedLayers.Count > 0)
            {
                _statusService.SetStatus($"Imported and added {addedLayers.Count} layer(s) to composition");
            }
            else
            {
                var err = outcomes.FirstOrDefault(o => !o.IsSuccess)?.ErrorMessage;
                if (!string.IsNullOrEmpty(err))
                {
                    _statusService.SetStatus($"Drop failed: {err}");
                }
            }
        }
        catch (Exception ex)
        {
            _statusService.SetStatus($"Drop error: {ex.Message}");
        }

        return addedLayers;
    }

    public void SelectViewportLayer(Guid layerId)
    {
        _session.SelectLayer(layerId);
    }

    public bool BeginLayerDrag(Guid layerId)
    {
        CancelLayerDrag();

        var comp = _session.ActiveComposition;
        var layer = comp?.FindLayer(layerId);
        if (comp is null || layer is null || layer.IsLocked)
        {
            return false;
        }

        _session.SelectLayer(layerId);

        var frame = _playback.CurrentFrame;
        var (evalTransform, _) = AnimationEvaluator.EvaluateLayerState(layer, frame);
        var posXProp = layer.GetAnimatedProperty(AnimatedPropertyType.PositionX);
        var posYProp = layer.GetAnimatedProperty(AnimatedPropertyType.PositionY);
        var isPosXAnim = posXProp is { IsAnimated: true };
        var isPosYAnim = posYProp is { IsAnimated: true };

        _activeDrag = new ActiveLayerDragState(
            LayerId: layerId,
            Frame: frame,
            InitialTransform: layer.Transform with { },
            StartPositionX: evalTransform.PositionX,
            StartPositionY: evalTransform.PositionY,
            IsPosXAnimated: isPosXAnim,
            IsPosYAnimated: isPosYAnim,
            OriginalPosXKeyframeValue: posXProp?.FindKeyframeAtFrame(frame)?.Value,
            OriginalPosYKeyframeValue: posYProp?.FindKeyframeAtFrame(frame)?.Value);

        return true;
    }

    public void UpdateLayerDrag(Vector totalSurfaceDelta, Size? actualSurfaceSize = null)
    {
        var drag = _activeDrag;
        var comp = _session.ActiveComposition;
        var layer = drag is null ? null : comp?.FindLayer(drag.LayerId);
        if (drag is null || comp is null || layer is null || layer.IsLocked)
        {
            _activeDrag = null;
            return;
        }

        var surfaceW = actualSurfaceSize is { Width: > 1.0 }
            ? actualSurfaceSize.Value.Width
            : Math.Max(1.0, CanvasDisplayWidth);
        var surfaceH = actualSurfaceSize is { Height: > 1.0 }
            ? actualSurfaceSize.Value.Height
            : Math.Max(1.0, CanvasDisplayHeight);

        var deltaCompX = (totalSurfaceDelta.X / surfaceW) * comp.Width;
        var deltaCompY = (totalSurfaceDelta.Y / surfaceH) * comp.Height;

        var nextX = Math.Round(drag.StartPositionX + deltaCompX, 1);
        var nextY = Math.Round(drag.StartPositionY + deltaCompY, 1);

        if (Math.Abs(nextX - drag.LatestPositionX) < 0.05 && Math.Abs(nextY - drag.LatestPositionY) < 0.05)
        {
            return;
        }

        drag.LatestPositionX = nextX;
        drag.LatestPositionY = nextY;
        drag.HasMoved = Math.Abs(nextX - drag.StartPositionX) >= 0.1 || Math.Abs(nextY - drag.StartPositionY) >= 0.1;

        if (!drag.IsPosXAnimated && !drag.IsPosYAnimated)
        {
            _session.PreviewLayerTransform(
                drag.LayerId,
                drag.InitialTransform with { PositionX = nextX, PositionY = nextY });
        }
        else
        {
            if (drag.IsPosXAnimated)
            {
                _session.AddOrUpdateKeyframe(drag.LayerId, AnimatedPropertyType.PositionX, drag.Frame, nextX);
            }
            else
            {
                _session.PreviewLayerTransform(drag.LayerId, layer.Transform with { PositionX = nextX });
            }

            if (drag.IsPosYAnimated)
            {
                _session.AddOrUpdateKeyframe(drag.LayerId, AnimatedPropertyType.PositionY, drag.Frame, nextY);
            }
            else
            {
                _session.PreviewLayerTransform(drag.LayerId, layer.Transform with { PositionY = nextY });
            }
        }
    }

    public void EndLayerDrag()
    {
        var drag = _activeDrag;
        _activeDrag = null;
        if (drag is null)
        {
            return;
        }

        var comp = _session.ActiveComposition;
        var layer = comp?.FindLayer(drag.LayerId);
        if (layer is null || layer.IsLocked)
        {
            return;
        }

        if (!drag.HasMoved)
        {
            if (!drag.IsPosXAnimated && !drag.IsPosYAnimated)
            {
                _session.PreviewLayerTransform(drag.LayerId, drag.InitialTransform);
            }
            return;
        }

        if (!drag.IsPosXAnimated && !drag.IsPosYAnimated)
        {
            _session.CommitLayerTransform(
                drag.LayerId,
                drag.InitialTransform,
                drag.InitialTransform with
                {
                    PositionX = drag.LatestPositionX,
                    PositionY = drag.LatestPositionY
                });
        }
        else if (!drag.IsPosXAnimated)
        {
            _session.CommitLayerTransform(
                drag.LayerId,
                drag.InitialTransform,
                drag.InitialTransform with { PositionX = drag.LatestPositionX });
        }
        else if (!drag.IsPosYAnimated)
        {
            _session.CommitLayerTransform(
                drag.LayerId,
                drag.InitialTransform,
                drag.InitialTransform with { PositionY = drag.LatestPositionY });
        }
    }

    public void CancelLayerDrag()
    {
        var drag = _activeDrag;
        _activeDrag = null;
        if (drag is null)
        {
            return;
        }

        var comp = _session.ActiveComposition;
        var layer = comp?.FindLayer(drag.LayerId);
        if (layer is null)
        {
            return;
        }

        _session.PreviewLayerTransform(drag.LayerId, drag.InitialTransform);

        if (drag.IsPosXAnimated)
        {
            var propX = layer.GetAnimatedProperty(AnimatedPropertyType.PositionX);
            var kfX = propX?.FindKeyframeAtFrame(drag.Frame);
            if (kfX is not null)
            {
                if (drag.OriginalPosXKeyframeValue.HasValue)
                {
                    _session.UpdateKeyframeValue(drag.LayerId, AnimatedPropertyType.PositionX, kfX.KeyframeId, drag.OriginalPosXKeyframeValue.Value);
                }
                else
                {
                    _session.RemoveKeyframe(drag.LayerId, AnimatedPropertyType.PositionX, kfX.KeyframeId);
                }
            }
        }

        if (drag.IsPosYAnimated)
        {
            var propY = layer.GetAnimatedProperty(AnimatedPropertyType.PositionY);
            var kfY = propY?.FindKeyframeAtFrame(drag.Frame);
            if (kfY is not null)
            {
                if (drag.OriginalPosYKeyframeValue.HasValue)
                {
                    _session.UpdateKeyframeValue(drag.LayerId, AnimatedPropertyType.PositionY, kfY.KeyframeId, drag.OriginalPosYKeyframeValue.Value);
                }
                else
                {
                    _session.RemoveKeyframe(drag.LayerId, AnimatedPropertyType.PositionY, kfY.KeyframeId);
                }
            }
        }

        SyncViewportLayers();
    }

    public void MoveLayerBySurfaceDelta(Guid layerId, Vector surfaceDelta)
    {
        var comp = _session.ActiveComposition;
        var layer = comp?.FindLayer(layerId);
        if (comp is null || layer is null || layer.IsLocked)
        {
            return;
        }

        var surfaceW = Math.Max(1.0, CanvasDisplayWidth);
        var surfaceH = Math.Max(1.0, CanvasDisplayHeight);
        var deltaCompX = (surfaceDelta.X / surfaceW) * comp.Width;
        var deltaCompY = (surfaceDelta.Y / surfaceH) * comp.Height;

        var frame = _playback.CurrentFrame;
        var (evalTransform, _) = AnimationEvaluator.EvaluateLayerState(layer, frame);
        var nextX = Math.Round(evalTransform.PositionX + deltaCompX, 1);
        var nextY = Math.Round(evalTransform.PositionY + deltaCompY, 1);

        var posXProp = layer.GetAnimatedProperty(AnimatedPropertyType.PositionX);
        var posYProp = layer.GetAnimatedProperty(AnimatedPropertyType.PositionY);

        if (posXProp is { IsAnimated: true } || posYProp is { IsAnimated: true })
        {
            if (posXProp is { IsAnimated: true })
            {
                _session.AddOrUpdateKeyframe(layerId, AnimatedPropertyType.PositionX, frame, nextX);
            }
            else
            {
                _session.UpdateLayerTransform(layerId, layer.Transform with { PositionX = nextX });
            }

            if (posYProp is { IsAnimated: true })
            {
                _session.AddOrUpdateKeyframe(layerId, AnimatedPropertyType.PositionY, frame, nextY);
            }
            else
            {
                _session.UpdateLayerTransform(layerId, layer.Transform with { PositionY = nextY });
            }
        }
        else
        {
            _session.UpdateLayerTransform(layerId, layer.Transform with { PositionX = nextX, PositionY = nextY });
        }
    }

    [RelayCommand]
    private void ZoomIn()
    {
        var idx = ZoomPresets.IndexOf(SelectedZoom);
        if (idx >= 0 && idx < ZoomPresets.Count - 1)
        {
            SelectedZoom = ZoomPresets[idx + 1];
        }
    }

    [RelayCommand]
    private void ZoomOut()
    {
        var idx = ZoomPresets.IndexOf(SelectedZoom);
        if (idx > 0)
        {
            SelectedZoom = ZoomPresets[idx - 1];
        }
    }

    [RelayCommand]
    private void ResetViewport()
    {
        PanOffsetX = 0;
        PanOffsetY = 0;
        SelectedZoom = "Fit";
        _statusService.SetStatus("Viewport navigation reset");
    }

    private void SyncFromActiveComposition()
    {
        var comp = _session.ActiveComposition;
        if (comp is null)
        {
            CompositionTitle = "No Composition";
            CompositionResolutionBadge = "No active composition";
            ViewportLayers.Clear();
            return;
        }

        CompositionTitle = comp.Name;
        var gpuTag = IsGpuRenderingActive ? " · D3D11 GPU" : string.Empty;
        CompositionResolutionBadge = $"{comp.Width} × {comp.Height} · {comp.FrameRate:0.##} fps{gpuTag}";
        OnPropertyChanged(nameof(CanvasDisplayWidth));
        OnPropertyChanged(nameof(CanvasDisplayHeight));
        SyncViewportLayers();
    }

    /// <summary>
    /// Updates ViewportLayers in-place without calling ViewportLayers.Clear(),
    /// preserving visual controls and pointer stability during dragging and playback.
    /// </summary>
    private void SyncViewportLayers()
    {
        lock (_viewportSyncLock)
        {
            SyncViewportLayersCore();
        }
    }

    private void SyncViewportLayersCore()
    {
        var comp = _session.ActiveComposition;
        if (comp is null)
        {
            ViewportLayers.Clear();
            return;
        }

        var surfaceW = Math.Max(1.0, CanvasDisplayWidth);
        var surfaceH = Math.Max(1.0, CanvasDisplayHeight);
        var scaleXRatio = surfaceW / comp.Width;
        var scaleYRatio = surfaceH / comp.Height;
        var selectedId = _session.SelectedLayer?.LayerId;
        var frame = _playback.CurrentFrame;

        // Build target bottom-to-top visible layer order so index 0 appears on top.
        var desiredLayers = new List<Layer>(comp.Layers.Count);
        for (var i = comp.Layers.Count - 1; i >= 0; i--)
        {
            var layer = comp.Layers[i];
            if (!layer.IsVisible || layer.LayerType == LayerType.Audio)
            {
                continue;
            }
            desiredLayers.Add(layer);
        }

        var desiredIds = desiredLayers.Select(l => l.LayerId).ToHashSet();

        // Remove items no longer visible/present
        for (var i = ViewportLayers.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(ViewportLayers[i].LayerId))
            {
                var removedId = ViewportLayers[i].LayerId;
                ViewportLayers.RemoveAt(i);
                _renderEngine?.EvictTexture(removedId);
                lock (_syncLock)
                {
                    _layerBitmapBuffers.Remove(removedId);
                    _lastUploadedFrameByLayer.Remove(removedId);
                    _resolvedLayerFrames.Remove(removedId);
                }
            }
        }

        var existingById = ViewportLayers.ToDictionary(v => v.LayerId);
        var gpuActive = IsGpuRenderingActive && _renderEngine is not null;
        var gpuLayerCommands = gpuActive ? new List<RenderLayerCommand>(desiredLayers.Count) : null;

        lock (_syncLock)
        {
            _assetsAwaitingCurrentFrame.Clear();
        }

        for (var targetIdx = 0; targetIdx < desiredLayers.Count; targetIdx++)
        {
            var layer = desiredLayers[targetIdx];
            var (evalTransform, evalOpacity) = AnimationEvaluator.EvaluateLayerState(layer, frame);
            var asset = layer.MediaAssetId.HasValue
                ? _session.CurrentProject.FindMediaAsset(layer.MediaAssetId.Value)
                : null;
            var isMissingMedia = asset?.Status == MediaImportStatus.Missing;
            var resolvedPixelFrame = ResolveLayerPixelFrame(layer, asset, frame, comp.FrameRate);
            var previewBitmap = gpuActive
                ? null
                : ResolveCpuPreviewBitmap(layer, resolvedPixelFrame);

            var (baseCompW, baseCompH) = asset is { Width: > 0, Height: > 0 }
                ? ((double)asset.Width.Value, (double)asset.Height.Value)
                : GetPreviewBaseDimensions(layer.LayerType);

            var displayW = Math.Max(24.0, baseCompW * (Math.Abs(evalTransform.ScaleX) / 100.0) * scaleXRatio);
            var displayH = Math.Max(18.0, baseCompH * (Math.Abs(evalTransform.ScaleY) / 100.0) * scaleYRatio);

            var centerX = evalTransform.PositionX * scaleXRatio;
            var centerY = evalTransform.PositionY * scaleYRatio;
            var displayText = layer.LayerType == LayerType.Text
                ? (layer.TextContent ?? layer.Name)
                : layer.Name;
            var opacityNormalized = Math.Clamp(evalOpacity / 100.0, 0.0, 1.0);

            if (gpuLayerCommands is not null)
            {
                List<RenderEffectCommand>? evaluatedEffects = null;
                if (layer.Effects.Count > 0)
                {
                    for (var fxIdx = 0; fxIdx < layer.Effects.Count; fxIdx++)
                    {
                        var fx = layer.Effects[fxIdx];
                        if (!fx.IsEnabled)
                        {
                            continue;
                        }

                        evaluatedEffects ??= new List<RenderEffectCommand>(layer.Effects.Count);
                        var nums = new Dictionary<string, double>(fx.Parameters.Count, StringComparer.OrdinalIgnoreCase);
                        var cols = new Dictionary<string, RenderColorRgba>(StringComparer.OrdinalIgnoreCase);
                        foreach (var param in fx.Parameters.Values)
                        {
                            nums[param.Key] = param.Evaluate(frame);
                            if (!string.IsNullOrWhiteSpace(param.ColorHex))
                            {
                                cols[param.Key] = RenderColorRgba.FromHex(param.ColorHex);
                            }
                        }

                        evaluatedEffects.Add(new RenderEffectCommand(fx.EffectTypeId, nums, cols));
                    }
                }

                gpuLayerCommands.Add(new RenderLayerCommand(
                    LayerId: layer.LayerId,
                    LayerType: layer.LayerType,
                    PositionX: evalTransform.PositionX,
                    PositionY: evalTransform.PositionY,
                    ScaleX: evalTransform.ScaleX,
                    ScaleY: evalTransform.ScaleY,
                    RotationDegrees: evalTransform.Rotation,
                    AnchorPointX: evalTransform.AnchorPointX,
                    AnchorPointY: evalTransform.AnchorPointY,
                    OpacityNormalized: opacityNormalized,
                    BaseWidth: baseCompW,
                    BaseHeight: baseCompH,
                    FillColor: RenderColorRgba.FromHex(layer.LabelColorHex),
                    TextContent: layer.LayerType == LayerType.Text ? displayText : null,
                    PixelFrame: resolvedPixelFrame,
                    TextureKeyId: asset?.AssetId ?? layer.LayerId,
                    IsMissingMedia: isMissingMedia,
                    CornerRadiusPx: layer.LayerType == LayerType.Shape ? 16.0 : 0.0,
                    Effects: evaluatedEffects));
            }

            if (existingById.TryGetValue(layer.LayerId, out var existingItem))
            {
                var currentIdx = ViewportLayers.IndexOf(existingItem);
                if (currentIdx >= 0 && currentIdx != targetIdx)
                {
                    ViewportLayers.Move(currentIdx, targetIdx);
                }

                existingItem.Name = layer.Name;
                existingItem.DisplayText = displayText;
                existingItem.LabelColorHex = layer.LabelColorHex;
                existingItem.CanvasLeftPx = centerX - (displayW / 2.0);
                existingItem.CanvasTopPx = centerY - (displayH / 2.0);
                existingItem.DisplayWidthPx = displayW;
                existingItem.DisplayHeightPx = displayH;
                existingItem.Rotation = evalTransform.Rotation;
                existingItem.OpacityNormalized = opacityNormalized;
                existingItem.IsLocked = layer.IsLocked;
                existingItem.IsMissingMedia = isMissingMedia;
                existingItem.IsGpuRendered = gpuActive;
                if (!ReferenceEquals(existingItem.PreviewBitmap, previewBitmap))
                {
                    existingItem.PreviewBitmap = previewBitmap;
                }
                existingItem.IsSelected = selectedId == layer.LayerId;
            }
            else
            {
                var newItem = new ViewportLayerItem
                {
                    LayerId = layer.LayerId,
                    LayerType = layer.LayerType,
                    Name = layer.Name,
                    DisplayText = displayText,
                    LabelColorHex = layer.LabelColorHex,
                    CanvasLeftPx = centerX - (displayW / 2.0),
                    CanvasTopPx = centerY - (displayH / 2.0),
                    DisplayWidthPx = displayW,
                    DisplayHeightPx = displayH,
                    Rotation = evalTransform.Rotation,
                    OpacityNormalized = opacityNormalized,
                    IsLocked = layer.IsLocked,
                    PreviewBitmap = previewBitmap,
                    IsMissingMedia = isMissingMedia,
                    IsGpuRendered = gpuActive,
                    IsSelected = selectedId == layer.LayerId
                };

                if (targetIdx <= ViewportLayers.Count)
                {
                    ViewportLayers.Insert(targetIdx, newItem);
                }
                else
                {
                    ViewportLayers.Add(newItem);
                }
            }
        }

        ShowEmptyViewportGuide = desiredLayers.Count == 0;

        if (gpuLayerCommands is not null && _renderEngine is not null)
        {
            var (targetW, targetH) = GetGpuTargetResolution();
            var scene = new RenderSceneSnapshot(
                CompositionWidth: comp.Width,
                CompositionHeight: comp.Height,
                TargetWidth: targetW,
                TargetHeight: targetH,
                ShowCheckerboard: ShowCheckerboard,
                Channel: ParseRenderChannel(SelectedChannel),
                Layers: gpuLayerCommands,
                FrameNumber: frame);

            lock (_syncLock)
            {
                _lastSubmittedScene = scene;
            }

            _renderEngine.RequestRender(scene);
        }
    }

    private (int Width, int Height) GetGpuTargetResolution()
    {
        var comp = _session.ActiveComposition;
        var compAspect = comp is { Width: > 0, Height: > 0 }
            ? (double)comp.Width / comp.Height
            : (16.0 / 9.0);

        var (maxW, maxH) = GetPreviewDecodeBounds();

        // Scale to surface size (capped by selected preview resolution bounds)
        var desiredW = _lastObservedSurfaceSize.Width > 32.0
            ? Math.Min(maxW, (int)Math.Round(_lastObservedSurfaceSize.Width * 1.5))
            : maxW;
        var desiredH = (int)Math.Round(desiredW / Math.Max(0.1, compAspect));
        if (desiredH > maxH)
        {
            desiredH = maxH;
            desiredW = (int)Math.Round(desiredH * compAspect);
        }

        var evenW = Math.Clamp(desiredW & ~1, 64, 1920);
        var evenH = Math.Clamp(desiredH & ~1, 64, 1080);
        return (evenW, evenH);
    }

    private static RenderColorChannel ParseRenderChannel(string channel) => channel switch
    {
        "Alpha" => RenderColorChannel.Alpha,
        "Red" => RenderColorChannel.Red,
        "Green" => RenderColorChannel.Green,
        "Blue" => RenderColorChannel.Blue,
        _ => RenderColorChannel.Rgb
    };

    private void OnGpuFrameRendered(object? sender, GpuRenderedFrame frame)
    {
        lock (_syncLock)
        {
            _lastGpuRenderedFrame = frame;
        }

        if (Avalonia.Application.Current is null)
        {
            return;
        }

        if (Interlocked.Exchange(ref _gpuUploadPending, 1) == 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _gpuUploadPending, 0);
                UploadLatestGpuFrameToUi();
            });
        }
    }

    private void UploadLatestGpuFrameToUi()
    {
        GpuRenderedFrame? frame;
        lock (_syncLock)
        {
            frame = _lastGpuRenderedFrame;
        }

        if (frame is null || frame.Width <= 0 || frame.Height <= 0 || frame.BgraPixels.Length < frame.Width * frame.Height * 4)
        {
            return;
        }

        try
        {
            var size = new PixelSize(frame.Width, frame.Height);
            if (_gpuCompositeBuffers is null ||
                _gpuCompositeBuffers.Front.PixelSize != size ||
                _gpuCompositeBuffers.Back.PixelSize != size)
            {
                var front = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                var back = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                _gpuCompositeBuffers = new PingPongBitmaps(front, back);
            }

            var target = _gpuCompositeBuffers.Back;
            using (var locked = target.Lock())
            {
                var rowBytes = frame.Width * 4;
                if (locked.RowBytes == rowBytes)
                {
                    Marshal.Copy(frame.BgraPixels, 0, locked.Address, rowBytes * frame.Height);
                }
                else
                {
                    for (var y = 0; y < frame.Height; y++)
                    {
                        Marshal.Copy(
                            frame.BgraPixels,
                            y * rowBytes,
                            IntPtr.Add(locked.Address, y * locked.RowBytes),
                            rowBytes);
                    }
                }
            }

            _gpuCompositeBuffers.Back = _gpuCompositeBuffers.Front;
            _gpuCompositeBuffers.Front = target;
            GpuFrameBitmap = _gpuCompositeBuffers.Front;
        }
        catch
        {
            // Keep previous valid bitmap if upload fails transiently
        }
    }

    private (int MaxWidth, int MaxHeight) GetPreviewDecodeBounds() => SelectedResolution switch
    {
        "Half" => (640, 360),
        "Third" => (480, 270),
        "Quarter" => (320, 180),
        _ => (960, 540)
    };

    private DecodedFrameData? ResolveLayerPixelFrame(Layer layer, MediaAsset? asset, long frame, double fps)
    {
        if (asset is null || _frameDecoder is null || asset.Status == MediaImportStatus.Missing)
        {
            lock (_syncLock)
            {
                _resolvedLayerFrames.Remove(layer.LayerId);
            }
            return null;
        }

        if (asset.MediaType is not (MediaType.Image or MediaType.Video))
        {
            return null;
        }

        var startSeconds = layer.StartTime.TotalSeconds;
        var cached = _frameDecoder.TryGetCachedFrame(asset, frame, fps, startSeconds);
        var (maxW, maxH) = GetPreviewDecodeBounds();

        if (asset.MediaType == MediaType.Video)
        {
            var lookAhead = _playback.IsPlaying ? 12 : 0;
            _frameDecoder.RequestPrefetch(asset, frame, fps, maxW, maxH, startSeconds, lookAhead);
        }

        if (cached is null)
        {
            if (asset.MediaType == MediaType.Image)
            {
                _frameDecoder.RequestPrefetch(asset, 0, fps, maxW, maxH, 0.0, 0);
            }

            lock (_syncLock)
            {
                _assetsAwaitingCurrentFrame.Add(asset.AssetId);
                return _resolvedLayerFrames.GetValueOrDefault(layer.LayerId);
            }
        }

        lock (_syncLock)
        {
            _resolvedLayerFrames[layer.LayerId] = cached;
            return cached;
        }
    }

    private WriteableBitmap? ResolveCpuPreviewBitmap(Layer layer, DecodedFrameData? cached)
    {
        if (cached is null)
        {
            lock (_syncLock)
            {
                return _layerBitmapBuffers.TryGetValue(layer.LayerId, out var previous) ? previous.Front : null;
            }
        }

        lock (_syncLock)
        {
            if (Avalonia.Application.Current is null)
            {
                return null;
            }

            if (_lastUploadedFrameByLayer.TryGetValue(layer.LayerId, out var prevData) &&
                ReferenceEquals(prevData, cached) &&
                _layerBitmapBuffers.TryGetValue(layer.LayerId, out var existingPair))
            {
                return existingPair.Front;
            }

            var bmp = UploadToPingPongWriteableBitmap(layer.LayerId, cached);
            if (bmp is not null)
            {
                _lastUploadedFrameByLayer[layer.LayerId] = cached;
            }
            return bmp;
        }
    }

    private WriteableBitmap? UploadToPingPongWriteableBitmap(Guid layerId, DecodedFrameData frameData)
    {
        if (frameData.Width <= 0 || frameData.Height <= 0 || frameData.BgraPixels.Length < frameData.Width * frameData.Height * 4)
        {
            return null;
        }

        try
        {
            var size = new PixelSize(frameData.Width, frameData.Height);
            if (!_layerBitmapBuffers.TryGetValue(layerId, out var pair) ||
                pair.Front.PixelSize != size ||
                pair.Back.PixelSize != size)
            {
                var front = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                var back = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                pair = new PingPongBitmaps(front, back);
                _layerBitmapBuffers[layerId] = pair;
            }

            var target = pair.Back;
            using (var locked = target.Lock())
            {
                var rowBytes = frameData.Width * 4;
                if (locked.RowBytes == rowBytes)
                {
                    Marshal.Copy(frameData.BgraPixels, 0, locked.Address, rowBytes * frameData.Height);
                }
                else
                {
                    for (var y = 0; y < frameData.Height; y++)
                    {
                        Marshal.Copy(
                            frameData.BgraPixels,
                            y * rowBytes,
                            IntPtr.Add(locked.Address, y * locked.RowBytes),
                            rowBytes);
                    }
                }
            }

            // Swap Back -> Front so the bound <Image> receives a distinct WriteableBitmap reference and updates GPU texture
            pair.Back = pair.Front;
            pair.Front = target;
            return pair.Front;
        }
        catch
        {
            return null;
        }
    }

    private static (double Width, double Height) GetPreviewBaseDimensions(LayerType layerType) => layerType switch
    {
        LayerType.Text => (460.0, 110.0),
        LayerType.Shape => (260.0, 260.0),
        LayerType.Solid => (480.0, 270.0),
        _ => (400.0, 225.0)
    };
}
