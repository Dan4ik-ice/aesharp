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
using MotionStudio.Rendering;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed partial class CompositionViewerViewModel : ObservableObject, IDisposable
{
    private sealed class PingPongBitmaps(WriteableBitmap front, WriteableBitmap back) : IDisposable
    {
        public WriteableBitmap Front { get; set; } = front;
        public WriteableBitmap Back { get; set; } = back;

        public void Dispose()
        {
            try { Front.Dispose(); } catch { }
            try { Back.Dispose(); } catch { }
        }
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

    private sealed record ActiveLayerScaleState(
        Guid LayerId,
        Transform InitialTransform,
        double StartScaleX,
        double StartScaleY,
        Point ReferenceCenterSurfacePx,
        double StartDistanceFromCenter)
    {
        public double LatestScaleX { get; set; } = StartScaleX;
        public double LatestScaleY { get; set; } = StartScaleY;
        public bool HasScaled { get; set; }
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
    private ActiveLayerScaleState? _activeScale;
    private CropToolViewModel? _cropTool;
    private Action<EditorToolItem>? _selectPlayerToolCallback;
    private (Guid LayerId, CropHandleKind Handle, CropRect StartCrop, Point StartSurfacePoint, double LayerDisplayW, double LayerDisplayH, double LayerRotationDeg)? _activeCropDrag;
    private Size _lastObservedSurfaceSize;
    private Size _containerViewportSize;
    private int _viewportSyncPending;
    private int _gpuUploadPending;
    private bool _isUpdatingZoomProgrammatically;
    private string? _customZoomPresetLabel;

    private static readonly string[] BaseZoomPresets =
        ["Fit", "25%", "50%", "75%", "100%", "125%", "150%", "175%", "200%", "250%", "300%", "400%"];

    public const double MinZoomScale = 0.25;
    public const double MaxZoomScale = 4.00;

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
    private string _selectedZoom = "Fit";

    [ObservableProperty]
    private double _zoomScale = 1.0;

    [ObservableProperty]
    private string _selectedResolution = "Full";

    [ObservableProperty]
    private string _selectedChannel = "RGB";

    [ObservableProperty]
    private bool _showCheckerboard = false;

    [ObservableProperty]
    private bool _showSafeMargins;

    [ObservableProperty]
    private bool _showGridGuides;

    [ObservableProperty]
    private bool _isSnappingEnabled = true;

    [ObservableProperty]
    private bool _isFullScreenPreview;

    [ObservableProperty]
    private bool _isDragFeedbackVisible;

    [ObservableProperty]
    private string _dragFeedbackText = string.Empty;

    [ObservableProperty]
    private bool _showSnapGuideVertical;

    [ObservableProperty]
    private bool _showSnapGuideHorizontal;

    [ObservableProperty]
    private string _timecode = "00:00:00:00";

    [ObservableProperty]
    private double _panOffsetX;

    [ObservableProperty]
    private double _panOffsetY;

    [ObservableProperty]
    private string _activeCanvasToolId = "select";

    [ObservableProperty]
    private bool _isSpacePanHeld;

    [ObservableProperty]
    private bool _isAltKeyHeld;

    public bool DidPanDuringSpaceHold { get; set; }

    partial void OnIsSpacePanHeldChanged(bool value)
    {
        if (value)
        {
            DidPanDuringSpaceHold = false;
        }
    }

    public bool IsDraggingLayer => _activeDrag is not null || _activeScale is not null || _activeCropDrag is not null;
    public bool IsCropOverlayActive => _cropTool?.ShowCropOverlayOnViewer ?? false;
    public string CropOverlayStatusText => _cropTool is null
        ? string.Empty
        : $"Crop: {_cropTool.ActivePresetDisplayName} · {_cropTool.CroppedDimensionsLabel}";

    public event EventHandler? FullScreenToggleRequested;

    public ObservableCollection<string> ZoomPresets { get; } =
        ["Fit", "25%", "50%", "75%", "100%", "125%", "150%", "175%", "200%", "250%", "300%", "400%"];
    public ObservableCollection<string> ResolutionPresets { get; } = ["Full", "Half", "Third", "Quarter"];
    public ObservableCollection<string> ChannelPresets { get; } = ["RGB", "Alpha", "Red", "Green", "Blue"];
    public ObservableCollection<ViewportLayerItem> ViewportLayers { get; } = [];
    public ObservableCollection<EditorToolItem> PlayerTools { get; } = [];

    public string RenderBackendLabel => IsGpuRenderingActive ? "D3D11 GPU" : "CPU";

    partial void OnIsGpuRenderingActiveChanged(bool value)
        => OnPropertyChanged(nameof(RenderBackendLabel));

    public void AttachPlayerTools(IEnumerable<EditorToolItem> tools, Action<EditorToolItem> selectCallback)
    {
        _selectPlayerToolCallback = selectCallback;
        PlayerTools.Clear();
        foreach (var tool in tools)
        {
            PlayerTools.Add(tool);
        }
    }

    [RelayCommand]
    private void SelectPlayerTool(EditorToolItem? tool)
    {
        if (tool is not null)
        {
            _selectPlayerToolCallback?.Invoke(tool);
        }
    }

    public void CancelActiveInteractions()
    {
        CancelLayerDrag();
        CancelLayerScale();
        _activeCropDrag = null;
        IsDragFeedbackVisible = false;
        ShowSnapGuideVertical = false;
        ShowSnapGuideHorizontal = false;
    }

    private (double Width, double Height) ComputeCanvasDisplaySize()
    {
        var comp = _session.ActiveComposition;
        var aspect = comp is { Width: > 0, Height: > 0 }
            ? (double)comp.Width / comp.Height
            : (16.0 / 9.0);

        double baseW;
        double baseH;

        if (_containerViewportSize.Width > 80.0 && _containerViewportSize.Height > 60.0)
        {
            var availW = Math.Max(180.0, _containerViewportSize.Width - 40.0);
            var availH = Math.Max(120.0, _containerViewportSize.Height - 40.0);

            if (availW / availH > aspect)
            {
                baseH = availH;
                baseW = baseH * aspect;
            }
            else
            {
                baseW = availW;
                baseH = baseW / aspect;
            }
        }
        else
        {
            baseH = 270.0;
            baseW = Math.Clamp(270.0 * aspect, 180.0, 640.0);
        }

        if (string.Equals(SelectedZoom, "Fit", StringComparison.OrdinalIgnoreCase))
        {
            return (Math.Round(baseW), Math.Round(baseH));
        }

        var scale = Math.Clamp(ZoomScale, MinZoomScale, MaxZoomScale);
        return (Math.Round(baseW * scale), Math.Round(baseH * scale));
    }

    public double CanvasDisplayWidth => ComputeCanvasDisplaySize().Width;
    public double CanvasDisplayHeight => ComputeCanvasDisplaySize().Height;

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

        _statusService.StatusChanged += OnStatusChanged;
        _session.ActiveCompositionChanged += OnSessionCompositionOrProjectChanged;
        _session.ProjectStateChanged += OnSessionCompositionOrProjectChanged;
        _session.LayersChanged += OnSessionLayersChanged;
        _session.SelectedLayerChanged += OnSessionLayersChanged;
        _session.AnimationChanged += OnSessionLayersChanged;
        _session.EffectsChanged += OnSessionLayersChanged;

        if (_frameDecoder is not null)
        {
            _frameDecoder.FrameDecoded += OnFrameDecoded;
        }

        _playback.PlaybackStateChanged += OnPlaybackStateChanged;
        _playback.FrameChanged += OnPlaybackFrameChanged;
    }

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        UiThread.Run(() => Timecode = _statusService.ActiveTimecode);
    }

    private void OnSessionCompositionOrProjectChanged(object? sender, EventArgs e)
    {
        UiThread.Run(() =>
        {
            CancelLayerDrag();
            ClearBitmapBuffers();
            _renderEngine?.ClearTextureCache();
            SyncFromActiveComposition();
        });
    }

    private void OnSessionLayersChanged(object? sender, EventArgs e)
    {
        UiThread.Run(SyncViewportLayers);
    }

    private void OnFrameDecoded(object? sender, Guid assetId)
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
    }

    private void OnPlaybackStateChanged(object? sender, EventArgs e)
        => QueueViewportSync();

    private void OnPlaybackFrameChanged(object? sender, EventArgs e)
    {
        if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            SyncViewportLayers();
        }
        else
        {
            QueueViewportSync();
        }
    }

    public void AttachCropTool(CropToolViewModel cropTool)
    {
        if (_cropTool is not null)
        {
            _cropTool.CropOverlayChanged -= OnCropToolOverlayChanged;
        }

        _cropTool = cropTool;
        _cropTool.CropOverlayChanged += OnCropToolOverlayChanged;
        OnCropToolOverlayChanged(this, EventArgs.Empty);
    }

    private void OnCropToolOverlayChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(IsCropOverlayActive));
        OnPropertyChanged(nameof(CropOverlayStatusText));
        SyncViewportLayers();
    }

    [RelayCommand]
    private void ApplyActiveCrop() => _cropTool?.ApplyCropCommand.Execute(null);

    [RelayCommand]
    private void ResetActiveCrop() => _cropTool?.ResetCropCommand.Execute(null);

    [RelayCommand]
    private void CancelActiveCrop() => _cropTool?.CancelCropEditCommand.Execute(null);

    public bool BeginCropHandleDrag(Guid layerId, CropHandleKind handle, Point surfacePoint)
    {
        if (_cropTool is null || !_cropTool.ShowCropOverlayOnViewer || _cropTool.SelectedLayer?.LayerId != layerId)
        {
            return false;
        }

        var item = ViewportLayers.FirstOrDefault(v => v.LayerId == layerId);
        if (item is null || item.DisplayWidthPx <= 1.0 || item.DisplayHeightPx <= 1.0)
        {
            return false;
        }

        _activeCropDrag = (layerId, handle, _cropTool.DraftCrop with { }, surfacePoint, item.DisplayWidthPx, item.DisplayHeightPx, item.Rotation);
        DragFeedbackText = $"Crop: {_cropTool.CroppedDimensionsLabel}";
        IsDragFeedbackVisible = true;
        return true;
    }

    public void UpdateCropHandleDrag(Point currentSurfacePoint)
    {
        if (_activeCropDrag is null || _cropTool is null)
        {
            return;
        }

        var drag = _activeCropDrag.Value;
        var rawDx = currentSurfacePoint.X - drag.StartSurfacePoint.X;
        var rawDy = currentSurfacePoint.Y - drag.StartSurfacePoint.Y;

        double localDx = rawDx;
        double localDy = rawDy;
        if (Math.Abs(drag.LayerRotationDeg) > 0.0001)
        {
            var rad = -(drag.LayerRotationDeg * Math.PI / 180.0);
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            localDx = rawDx * cos - rawDy * sin;
            localDy = rawDx * sin + rawDy * cos;
        }

        var deltaNormX = localDx / Math.Max(1.0, drag.LayerDisplayW);
        var deltaNormY = localDy / Math.Max(1.0, drag.LayerDisplayH);
        _cropTool.UpdateDraftFromInteractiveDrag(drag.Handle, drag.StartCrop, deltaNormX, deltaNormY);
        DragFeedbackText = $"Crop: {_cropTool.ActivePresetDisplayName} · {_cropTool.CroppedDimensionsLabel}";
        IsDragFeedbackVisible = true;
    }

    public void EndCropHandleDrag()
    {
        _activeCropDrag = null;
        ClearDragFeedback();
    }

    /// <summary>
    /// Returns the topmost visible viewport layer whose visible (cropped &amp; rotated) bounds contain surfacePoint.
    /// </summary>
    public ViewportLayerItem? HitTestLayerAtSurfacePoint(Point surfacePoint)
    {
        // ViewportLayers is ordered bottom-to-top; iterate from top to bottom.
        for (var i = ViewportLayers.Count - 1; i >= 0; i--)
        {
            var item = ViewportLayers[i];
            if (item.HitTestVisibleBounds(surfacePoint))
            {
                return item;
            }
        }

        return null;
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

    public void OnContainerSizeChanged(Size containerSize)
    {
        if (containerSize.Width <= 80.0 || containerSize.Height <= 60.0)
        {
            return;
        }

        if (Math.Abs(containerSize.Width - _containerViewportSize.Width) < 2.0 &&
            Math.Abs(containerSize.Height - _containerViewportSize.Height) < 2.0)
        {
            return;
        }

        _containerViewportSize = containerSize;
        OnPropertyChanged(nameof(CanvasDisplayWidth));
        OnPropertyChanged(nameof(CanvasDisplayHeight));
        SyncViewportLayers();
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
        foreach (var item in ViewportLayers)
        {
            item.PreviewBitmap = null;
        }

        List<PingPongBitmaps> toDispose;
        lock (_syncLock)
        {
            toDispose = [.. _layerBitmapBuffers.Values];
            _layerBitmapBuffers.Clear();
            _lastUploadedFrameByLayer.Clear();
            _resolvedLayerFrames.Clear();
            _assetsAwaitingCurrentFrame.Clear();
        }

        foreach (var pair in toDispose)
        {
            pair.Dispose();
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
        if (_isUpdatingZoomProgrammatically || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (string.Equals(value, "Fit", StringComparison.OrdinalIgnoreCase))
        {
            ZoomScale = 1.0;
            PanOffsetX = 0;
            PanOffsetY = 0;
            RemoveCustomZoomPreset();
        }
        else
        {
            var parsed = ParseZoomPercent(value);
            ZoomScale = Math.Clamp(parsed, MinZoomScale, MaxZoomScale);
        }

        OnPropertyChanged(nameof(CanvasDisplayWidth));
        OnPropertyChanged(nameof(CanvasDisplayHeight));
        SyncViewportLayers();
        _statusService.SetStatus($"Viewport zoom set to {value}");
    }

    private static double ParseZoomPercent(string label)
    {
        var trimmed = label.Trim().TrimEnd('%');
        return double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct) && pct > 0
            ? pct / 100.0
            : 1.0;
    }

    private void RemoveCustomZoomPreset()
    {
        if (_customZoomPresetLabel is not null)
        {
            ZoomPresets.Remove(_customZoomPresetLabel);
            _customZoomPresetLabel = null;
        }
    }

    private void SyncSelectedZoomLabel(double scale)
    {
        var pct = Math.Clamp((int)Math.Round(scale * 100.0), 25, 400);
        var label = $"{pct}%";

        RemoveCustomZoomPreset();
        if (!ZoomPresets.Contains(label))
        {
            // Insert custom wheel percentage in sorted order so the ComboBox always displays the live value
            var insertIdx = ZoomPresets.Count;
            for (var i = 1; i < ZoomPresets.Count; i++)
            {
                if (ParseZoomPercent(ZoomPresets[i]) * 100.0 > pct)
                {
                    insertIdx = i;
                    break;
                }
            }
            ZoomPresets.Insert(insertIdx, label);
            _customZoomPresetLabel = label;
        }

        _isUpdatingZoomProgrammatically = true;
        try
        {
            SelectedZoom = label;
        }
        finally
        {
            _isUpdatingZoomProgrammatically = false;
        }
    }

    /// <summary>
    /// Zooms the viewport by <paramref name="scaleDelta"/> (e.g., +0.25 for +25%),
    /// keeping the composition pixel directly under <paramref name="containerCursorPoint"/> anchored in place.
    /// </summary>
    public void ZoomAtContainerPoint(
        double scaleDelta,
        Point? containerCursorPoint = null,
        Size? containerSize = null,
        bool snapToQuarterStep = false)
    {
        var oldW = CanvasDisplayWidth;
        var oldH = CanvasDisplayHeight;
        var currentScale = string.Equals(SelectedZoom, "Fit", StringComparison.OrdinalIgnoreCase)
            ? 1.0
            : ZoomScale;

        double targetScale;
        if (snapToQuarterStep)
        {
            targetScale = scaleDelta >= 0
                ? (Math.Floor(currentScale * 4.0 + 1e-6) + 1.0) * 0.25
                : (Math.Ceiling(currentScale * 4.0 - 1e-6) - 1.0) * 0.25;
        }
        else
        {
            targetScale = Math.Round((currentScale + scaleDelta) * 20.0) / 20.0;
        }

        targetScale = Math.Clamp(targetScale, MinZoomScale, MaxZoomScale);
        if (Math.Abs(targetScale - currentScale) < 1e-4 && !string.Equals(SelectedZoom, "Fit", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ZoomScale = targetScale;
        SyncSelectedZoomLabel(targetScale);

        var newW = CanvasDisplayWidth;
        var newH = CanvasDisplayHeight;

        var effectiveContainer = containerSize is { Width: > 1.0, Height: > 1.0 }
            ? containerSize.Value
            : _containerViewportSize;

        if (containerCursorPoint.HasValue && oldW > 1.0 && oldH > 1.0 && effectiveContainer.Width > 1.0 && effectiveContainer.Height > 1.0)
        {
            var cx = effectiveContainer.Width * 0.5 + PanOffsetX;
            var cy = effectiveContainer.Height * 0.5 + PanOffsetY;
            var ratioX = newW / oldW;
            var ratioY = newH / oldH;

            PanOffsetX = ClampPanOffset(PanOffsetX + (containerCursorPoint.Value.X - cx) * (1.0 - ratioX), newW, effectiveContainer.Width);
            PanOffsetY = ClampPanOffset(PanOffsetY + (containerCursorPoint.Value.Y - cy) * (1.0 - ratioY), newH, effectiveContainer.Height);
        }

        OnPropertyChanged(nameof(CanvasDisplayWidth));
        OnPropertyChanged(nameof(CanvasDisplayHeight));
        SyncViewportLayers();
        _statusService.SetStatus($"Viewport zoom: {SelectedZoom}");
    }

    public void PanBy(double deltaX, double deltaY, Size? containerSize = null)
    {
        if (Math.Abs(deltaX) < 1e-6 && Math.Abs(deltaY) < 1e-6)
        {
            return;
        }

        var effectiveContainer = containerSize is { Width: > 1.0, Height: > 1.0 }
            ? containerSize.Value
            : _containerViewportSize;

        PanOffsetX = ClampPanOffset(PanOffsetX + deltaX, CanvasDisplayWidth, effectiveContainer.Width);
        PanOffsetY = ClampPanOffset(PanOffsetY + deltaY, CanvasDisplayHeight, effectiveContainer.Height);
    }

    private static double ClampPanOffset(double offset, double surfaceExtent, double containerExtent)
    {
        var maxPan = Math.Max(400.0, (surfaceExtent + Math.Max(200.0, containerExtent)) * 0.75);
        return Math.Clamp(offset, -maxPan, maxPan);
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

    partial void OnShowGridGuidesChanged(bool value)
    {
        _statusService.SetStatus(value ? "Grid and center guides visible" : "Grid and center guides hidden");
    }

    [RelayCommand]
    private void ToggleFullScreenPreview()
    {
        FullScreenToggleRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void QuickAddLayer(LayerType layerType)
    {
        if (_session.ActiveComposition is null)
        {
            return;
        }

        var created = _session.AddLayer(layerType);
        _statusService.SetStatus($"Added {layerType} layer: {created.Name}");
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

        DragFeedbackText = $"X: {evalTransform.PositionX:0.0}   Y: {evalTransform.PositionY:0.0}";
        IsDragFeedbackVisible = true;
        ShowSnapGuideVertical = false;
        ShowSnapGuideHorizontal = false;

        return true;
    }

    public void UpdateLayerDrag(Vector totalSurfaceDelta, Size? actualSurfaceSize = null)
    {
        var drag = _activeDrag;
        var comp = _session.ActiveComposition;
        var layer = drag is null ? null : comp?.FindLayer(drag.LayerId);
        if (drag is null || comp is null || layer is null || layer.IsLocked)
        {
            ClearDragFeedback();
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

        // Gentle center snapping when Snapping is enabled
        var snappedX = false;
        var snappedY = false;
        if (IsSnappingEnabled)
        {
            var centerX = comp.Width / 2.0;
            var centerY = comp.Height / 2.0;
            if (Math.Abs(nextX - centerX) <= 12.0)
            {
                nextX = Math.Round(centerX, 1);
                snappedX = true;
            }
            if (Math.Abs(nextY - centerY) <= 12.0)
            {
                nextY = Math.Round(centerY, 1);
                snappedY = true;
            }
        }

        ShowSnapGuideVertical = snappedX;
        ShowSnapGuideHorizontal = snappedY;
        DragFeedbackText = $"X: {nextX:0.0}   Y: {nextY:0.0}";
        IsDragFeedbackVisible = true;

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
        ClearDragFeedback();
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
        ClearDragFeedback();
        CancelLayerScale();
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

    public bool BeginLayerScale(Guid layerId, Point surfacePoint, Size? actualSurfaceSize = null)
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

        var surfaceW = actualSurfaceSize is { Width: > 1.0 } ? actualSurfaceSize.Value.Width : Math.Max(1.0, CanvasDisplayWidth);
        var surfaceH = actualSurfaceSize is { Height: > 1.0 } ? actualSurfaceSize.Value.Height : Math.Max(1.0, CanvasDisplayHeight);
        var centerPx = ComputeVisibleCenterSurfacePoint(layer, evalTransform, comp, surfaceW, surfaceH);
        var dist = Math.Max(8.0, double.Hypot(surfacePoint.X - centerPx.X, surfacePoint.Y - centerPx.Y));

        _activeScale = new ActiveLayerScaleState(
            LayerId: layerId,
            InitialTransform: layer.Transform with { },
            StartScaleX: evalTransform.ScaleX,
            StartScaleY: evalTransform.ScaleY,
            ReferenceCenterSurfacePx: centerPx,
            StartDistanceFromCenter: dist);

        DragFeedbackText = $"Scale: {evalTransform.ScaleX:0.#}% × {evalTransform.ScaleY:0.#}%";
        IsDragFeedbackVisible = true;
        return true;
    }

    private Point ComputeVisibleCenterSurfacePoint(Layer layer, Transform evalTransform, Composition comp, double surfaceW, double surfaceH)
    {
        var pivotPx = new Point(
            (evalTransform.PositionX / comp.Width) * surfaceW,
            (evalTransform.PositionY / comp.Height) * surfaceH);

        if (!layer.Crop.IsCropped)
        {
            return pivotPx;
        }

        var item = ViewportLayers.FirstOrDefault(v => v.LayerId == layer.LayerId);
        if (item is null || item.DisplayWidthPx <= 1.0 || item.DisplayHeightPx <= 1.0)
        {
            return pivotPx;
        }

        var localOffsetX = (item.SelectionLeftPx + (item.SelectionWidthPx * 0.5)) - (item.DisplayWidthPx * 0.5);
        var localOffsetY = (item.SelectionTopPx + (item.SelectionHeightPx * 0.5)) - (item.DisplayHeightPx * 0.5);

        if (Math.Abs(evalTransform.Rotation) > 0.0001)
        {
            var rad = evalTransform.Rotation * Math.PI / 180.0;
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            var rx = localOffsetX * cos - localOffsetY * sin;
            var ry = localOffsetX * sin + localOffsetY * cos;
            localOffsetX = rx;
            localOffsetY = ry;
        }

        return new Point(pivotPx.X + localOffsetX, pivotPx.Y + localOffsetY);
    }

    public void UpdateLayerScale(Point currentSurfacePoint, Size? actualSurfaceSize = null)
    {
        var scale = _activeScale;
        var comp = _session.ActiveComposition;
        var layer = scale is null ? null : comp?.FindLayer(scale.LayerId);
        if (scale is null || comp is null || layer is null || layer.IsLocked)
        {
            ClearDragFeedback();
            _activeScale = null;
            return;
        }

        var centerPx = scale.ReferenceCenterSurfacePx;
        var currentDist = Math.Max(4.0, double.Hypot(currentSurfacePoint.X - centerPx.X, currentSurfacePoint.Y - centerPx.Y));
        var ratio = currentDist / scale.StartDistanceFromCenter;

        var nextScaleX = Math.Clamp(Math.Round(scale.StartScaleX * ratio, 1), 5.0, 2000.0);
        var nextScaleY = Math.Clamp(Math.Round(scale.StartScaleY * ratio, 1), 5.0, 2000.0);

        scale.LatestScaleX = nextScaleX;
        scale.LatestScaleY = nextScaleY;
        scale.HasScaled = Math.Abs(nextScaleX - scale.StartScaleX) >= 0.1 || Math.Abs(nextScaleY - scale.StartScaleY) >= 0.1;

        DragFeedbackText = $"Scale: {nextScaleX:0.#}% × {nextScaleY:0.#}%";
        IsDragFeedbackVisible = true;

        _session.PreviewLayerTransform(
            scale.LayerId,
            scale.InitialTransform with { ScaleX = nextScaleX, ScaleY = nextScaleY });
    }

    public void EndLayerScale()
    {
        ClearDragFeedback();
        var scale = _activeScale;
        _activeScale = null;
        if (scale is null)
        {
            return;
        }

        var layer = _session.ActiveComposition?.FindLayer(scale.LayerId);
        if (layer is null || layer.IsLocked)
        {
            return;
        }

        if (!scale.HasScaled)
        {
            _session.PreviewLayerTransform(scale.LayerId, scale.InitialTransform);
            return;
        }

        _session.CommitLayerTransform(
            scale.LayerId,
            scale.InitialTransform,
            scale.InitialTransform with { ScaleX = scale.LatestScaleX, ScaleY = scale.LatestScaleY });
        _statusService.SetStatus($"Scaled {layer.Name} to {scale.LatestScaleX:0.#}%");
    }

    public void CancelLayerScale()
    {
        var scale = _activeScale;
        _activeScale = null;
        if (scale is null)
        {
            return;
        }

        _session.PreviewLayerTransform(scale.LayerId, scale.InitialTransform);
        ClearDragFeedback();
        SyncViewportLayers();
    }

    private void ClearDragFeedback()
    {
        IsDragFeedbackVisible = false;
        ShowSnapGuideVertical = false;
        ShowSnapGuideHorizontal = false;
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
        ZoomAtContainerPoint(+0.25, containerCursorPoint: null, snapToQuarterStep: true);
    }

    [RelayCommand]
    private void ZoomOut()
    {
        ZoomAtContainerPoint(-0.25, containerCursorPoint: null, snapToQuarterStep: true);
    }

    [RelayCommand]
    private void ResetViewport()
    {
        PanOffsetX = 0;
        PanOffsetY = 0;
        ZoomScale = 1.0;
        RemoveCustomZoomPreset();
        _isUpdatingZoomProgrammatically = true;
        try
        {
            SelectedZoom = "Fit";
        }
        finally
        {
            _isUpdatingZoomProgrammatically = false;
        }
        OnPropertyChanged(nameof(CanvasDisplayWidth));
        OnPropertyChanged(nameof(CanvasDisplayHeight));
        SyncViewportLayers();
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
        var timeSeconds = frame / Math.Max(1.0, comp.FrameRate);

        // Build target bottom-to-top visible layer order so index 0 appears on top.
        // Effect (Adjustment) layers are rendered in GPU stack order within their StartTime..EndTime
        // without creating interactive visual cards on the viewport canvas.
        var desiredLayers = new List<Layer>(comp.Layers.Count);
        var gpuStackLayers = new List<Layer>(comp.Layers.Count);
        for (var i = comp.Layers.Count - 1; i >= 0; i--)
        {
            var layer = comp.Layers[i];
            if (!layer.IsVisible || layer.LayerType == LayerType.Audio)
            {
                continue;
            }

            if (layer.LayerType == LayerType.Effect)
            {
                var startSec = layer.StartTime.TotalSeconds;
                var endSec = (layer.StartTime + layer.Duration).TotalSeconds;
                if (timeSeconds + 1e-6 >= startSec && timeSeconds < endSec - 1e-6)
                {
                    gpuStackLayers.Add(layer);
                }
                continue;
            }

            desiredLayers.Add(layer);
            gpuStackLayers.Add(layer);
        }

        var desiredIds = desiredLayers.Select(l => l.LayerId).ToHashSet();
        var activeTextureKeys = desiredLayers
            .Select(l => l.MediaAssetId ?? l.LayerId)
            .ToHashSet();

        // Remove items no longer visible/present and deterministically release their GPU & CPU buffers
        for (var i = ViewportLayers.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(ViewportLayers[i].LayerId))
            {
                var removedItem = ViewportLayers[i];
                var removedId = removedItem.LayerId;
                var removedTexKey = removedItem.TextureKeyId;
                removedItem.PreviewBitmap = null;
                ViewportLayers.RemoveAt(i);

                _renderEngine?.EvictTexture(removedId);
                if (removedTexKey != Guid.Empty &&
                    removedTexKey != removedId &&
                    !activeTextureKeys.Contains(removedTexKey))
                {
                    _renderEngine?.EvictTexture(removedTexKey);
                }

                PingPongBitmaps? oldBuffers = null;
                lock (_syncLock)
                {
                    if (_layerBitmapBuffers.Remove(removedId, out var pair))
                    {
                        oldBuffers = pair;
                    }
                    _lastUploadedFrameByLayer.Remove(removedId);
                    _resolvedLayerFrames.Remove(removedId);
                }
                oldBuffers?.Dispose();
            }
        }

        var existingById = ViewportLayers.ToDictionary(v => v.LayerId);
        var gpuActive = IsGpuRenderingActive && _renderEngine is not null;
        var gpuLayerCommands = gpuActive ? new List<RenderLayerCommand>(gpuStackLayers.Count) : null;

        lock (_syncLock)
        {
            _assetsAwaitingCurrentFrame.Clear();
        }

        Dictionary<Guid, MediaAsset>? mediaAssetLookup = null;
        var projectMediaAssets = _session.CurrentProject.MediaAssets;
        if (projectMediaAssets.Count > 8)
        {
            mediaAssetLookup = new Dictionary<Guid, MediaAsset>(projectMediaAssets.Count);
            for (var m = 0; m < projectMediaAssets.Count; m++)
            {
                var ma = projectMediaAssets[m];
                mediaAssetLookup[ma.AssetId] = ma;
            }
        }

        var viewportIdx = 0;
        for (var stackIdx = 0; stackIdx < gpuStackLayers.Count; stackIdx++)
        {
            var layer = gpuStackLayers[stackIdx];
            var (evalTransform, evalOpacity) = AnimationEvaluator.EvaluateLayerState(layer, frame);
            var opacityNormalized = Math.Clamp(evalOpacity / 100.0, 0.0, 1.0);

            if (layer.LayerType == LayerType.Effect)
            {
                if (gpuLayerCommands is not null && layer.Effects.Count > 0 && opacityNormalized > 0.0001)
                {
                    List<RenderEffectCommand>? evaluatedAdjustmentEffects = null;
                    for (var fxIdx = 0; fxIdx < layer.Effects.Count; fxIdx++)
                    {
                        var fx = layer.Effects[fxIdx];
                        if (!fx.IsEnabled)
                        {
                            continue;
                        }

                        evaluatedAdjustmentEffects ??= new List<RenderEffectCommand>(layer.Effects.Count);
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

                        evaluatedAdjustmentEffects.Add(new RenderEffectCommand(fx.EffectTypeId, nums, cols));
                    }

                    if (evaluatedAdjustmentEffects is { Count: > 0 })
                    {
                        gpuLayerCommands.Add(new RenderLayerCommand(
                            LayerId: layer.LayerId,
                            LayerType: LayerType.Effect,
                            PositionX: comp.Width * 0.5,
                            PositionY: comp.Height * 0.5,
                            ScaleX: 100.0,
                            ScaleY: 100.0,
                            RotationDegrees: 0.0,
                            AnchorPointX: 0.0,
                            AnchorPointY: 0.0,
                            OpacityNormalized: opacityNormalized,
                            BaseWidth: comp.Width,
                            BaseHeight: comp.Height,
                            FillColor: RenderColorRgba.FromHex(layer.LabelColorHex),
                            Effects: evaluatedAdjustmentEffects));
                    }
                }
                continue;
            }

            var targetIdx = viewportIdx++;
            var asset = layer.MediaAssetId.HasValue
                ? (mediaAssetLookup is not null
                    ? mediaAssetLookup.GetValueOrDefault(layer.MediaAssetId.Value)
                    : _session.CurrentProject.FindMediaAsset(layer.MediaAssetId.Value))
                : null;
            var isMissingMedia = asset?.Status == MediaImportStatus.Missing;
            var resolvedPixelFrame = ResolveLayerPixelFrame(layer, asset, frame, comp.FrameRate);
            var previewBitmap = gpuActive
                ? null
                : ResolveCpuPreviewBitmap(layer, resolvedPixelFrame);

            var displayText = layer.LayerType == LayerType.Text
                ? (layer.TextContent ?? layer.Name)
                : layer.Name;

            var (baseCompW, baseCompH) = asset is { Width: > 0, Height: > 0 }
                ? ((double)asset.Width.Value, (double)asset.Height.Value)
                : layer.LayerType == LayerType.Text
                    ? MeasureTextSelectionBounds(displayText, layer.TextStyle)
                    : GetPreviewBaseDimensions(layer.LayerType);

            var displayW = Math.Max(24.0, baseCompW * (Math.Abs(evalTransform.ScaleX) / 100.0) * scaleXRatio);
            var displayH = Math.Max(18.0, baseCompH * (Math.Abs(evalTransform.ScaleY) / 100.0) * scaleYRatio);

            var centerX = evalTransform.PositionX * scaleXRatio;
            var centerY = evalTransform.PositionY * scaleYRatio;

            var isEditingCropOnLayer = _cropTool is { ShowCropOverlayOnViewer: true } &&
                                       _cropTool.SelectedLayer?.LayerId == layer.LayerId;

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

                // During active interactive Crop editing on this layer, render the full source texture so
                // the user sees the darkened cropped-out margin while adjusting the interactive crop box.
                var gpuCrop = isEditingCropOnLayer ? CropRect.Full : layer.Crop;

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
                    Effects: evaluatedEffects,
                    CropLeft: gpuCrop.Left,
                    CropTop: gpuCrop.Top,
                    CropRight: gpuCrop.Right,
                    CropBottom: gpuCrop.Bottom,
                    TextStyle: layer.LayerType == LayerType.Text ? layer.TextStyle : null));
            }

            // Committed visible cropped bounds (for Selection / Transform bounding box & hit-testing)
            var committedCrop = layer.Crop;
            var selectionLeftPx = Math.Clamp(committedCrop.Left, 0.0, 1.0) * displayW;
            var selectionTopPx = Math.Clamp(committedCrop.Top, 0.0, 1.0) * displayH;
            var selectionRightPx = Math.Clamp(committedCrop.Right, 0.0, 1.0) * displayW;
            var selectionBottomPx = Math.Clamp(committedCrop.Bottom, 0.0, 1.0) * displayH;
            var selectionWidthPx = Math.Max(4.0, selectionRightPx - selectionLeftPx);
            var selectionHeightPx = Math.Max(4.0, selectionBottomPx - selectionTopPx);
            Avalonia.Media.Geometry? visibleCropClip = !isEditingCropOnLayer && committedCrop.IsCropped && Avalonia.Application.Current is not null
                ? new Avalonia.Media.RectangleGeometry(new Rect(selectionLeftPx, selectionTopPx, selectionWidthPx, selectionHeightPx))
                : null;

            // Active Crop Overlay draft bounds (always relative to full uncropped DisplayWidthPx x DisplayHeightPx)
            var activeDraftCrop = isEditingCropOnLayer ? _cropTool!.DraftCrop : committedCrop;
            var cropLeftPx = Math.Clamp(activeDraftCrop.Left, 0.0, 1.0) * displayW;
            var cropTopPx = Math.Clamp(activeDraftCrop.Top, 0.0, 1.0) * displayH;
            var cropRightPx = Math.Clamp(activeDraftCrop.Right, 0.0, 1.0) * displayW;
            var cropBottomPx = Math.Clamp(activeDraftCrop.Bottom, 0.0, 1.0) * displayH;
            var cropWidthPx = Math.Max(4.0, cropRightPx - cropLeftPx);
            var cropHeightPx = Math.Max(4.0, cropBottomPx - cropTopPx);
            var cropRightMaskWidth = Math.Max(0.0, displayW - cropRightPx);
            var cropBottomMaskHeight = Math.Max(0.0, displayH - cropBottomPx);

            if (existingById.TryGetValue(layer.LayerId, out var existingItem))
            {
                var currentIdx = ViewportLayers.IndexOf(existingItem);
                if (currentIdx >= 0 && currentIdx != targetIdx)
                {
                    ViewportLayers.Move(currentIdx, targetIdx);
                }

                existingItem.Name = layer.Name;
                existingItem.TextureKeyId = asset?.AssetId ?? layer.LayerId;
                existingItem.DisplayText = displayText;
                existingItem.LabelColorHex = layer.LabelColorHex;
                existingItem.CanvasLeftPx = centerX - (displayW / 2.0);
                existingItem.CanvasTopPx = centerY - (displayH / 2.0);
                existingItem.DisplayWidthPx = displayW;
                existingItem.DisplayHeightPx = displayH;
                existingItem.SelectionLeftPx = selectionLeftPx;
                existingItem.SelectionTopPx = selectionTopPx;
                existingItem.SelectionWidthPx = selectionWidthPx;
                existingItem.SelectionHeightPx = selectionHeightPx;
                existingItem.VisibleCropClip = visibleCropClip;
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
                existingItem.ShowCropOverlay = isEditingCropOnLayer;
                existingItem.CropLeftPx = cropLeftPx;
                existingItem.CropTopPx = cropTopPx;
                existingItem.CropWidthPx = cropWidthPx;
                existingItem.CropHeightPx = cropHeightPx;
                existingItem.CropRightMaskLeftPx = cropRightPx;
                existingItem.CropRightMaskWidthPx = cropRightMaskWidth;
                existingItem.CropBottomMaskTopPx = cropBottomPx;
                existingItem.CropBottomMaskHeightPx = cropBottomMaskHeight;
            }
            else
            {
                var newItem = new ViewportLayerItem
                {
                    LayerId = layer.LayerId,
                    LayerType = layer.LayerType,
                    TextureKeyId = asset?.AssetId ?? layer.LayerId,
                    Name = layer.Name,
                    DisplayText = displayText,
                    LabelColorHex = layer.LabelColorHex,
                    CanvasLeftPx = centerX - (displayW / 2.0),
                    CanvasTopPx = centerY - (displayH / 2.0),
                    DisplayWidthPx = displayW,
                    DisplayHeightPx = displayH,
                    SelectionLeftPx = selectionLeftPx,
                    SelectionTopPx = selectionTopPx,
                    SelectionWidthPx = selectionWidthPx,
                    SelectionHeightPx = selectionHeightPx,
                    VisibleCropClip = visibleCropClip,
                    Rotation = evalTransform.Rotation,
                    OpacityNormalized = opacityNormalized,
                    IsLocked = layer.IsLocked,
                    PreviewBitmap = previewBitmap,
                    IsMissingMedia = isMissingMedia,
                    IsGpuRendered = gpuActive,
                    IsSelected = selectedId == layer.LayerId,
                    ShowCropOverlay = isEditingCropOnLayer,
                    CropLeftPx = cropLeftPx,
                    CropTopPx = cropTopPx,
                    CropWidthPx = cropWidthPx,
                    CropHeightPx = cropHeightPx,
                    CropRightMaskLeftPx = cropRightPx,
                    CropRightMaskWidthPx = cropRightMaskWidth,
                    CropBottomMaskTopPx = cropBottomPx,
                    CropBottomMaskHeightPx = cropBottomMaskHeight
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
                var oldComposite = _gpuCompositeBuffers;
                _gpuCompositeBuffers = new PingPongBitmaps(front, back);
                GpuFrameBitmap = null;
                oldComposite?.Dispose();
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
                var oldPair = pair;
                var front = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                var back = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                pair = new PingPongBitmaps(front, back);
                _layerBitmapBuffers[layerId] = pair;
                oldPair?.Dispose();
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

    private static (double Width, double Height) MeasureTextSelectionBounds(string text, TextStyle? textStyle)
    {
        var layout = D3D11TextRasterizer.MeasureTextLayout(text, textStyle);
        return (layout.ContentWidth, layout.ContentHeight);
    }

    private static (double Width, double Height) GetPreviewBaseDimensions(LayerType layerType) => layerType switch
    {
        LayerType.Text => (760.0, 220.0),
        LayerType.Shape => (260.0, 260.0),
        LayerType.Solid => (480.0, 270.0),
        _ => (400.0, 225.0)
    };

    public void Dispose()
    {
        _statusService.StatusChanged -= OnStatusChanged;
        _session.ActiveCompositionChanged -= OnSessionCompositionOrProjectChanged;
        _session.ProjectStateChanged -= OnSessionCompositionOrProjectChanged;
        _session.LayersChanged -= OnSessionLayersChanged;
        _session.SelectedLayerChanged -= OnSessionLayersChanged;
        _session.AnimationChanged -= OnSessionLayersChanged;
        _session.EffectsChanged -= OnSessionLayersChanged;

        if (_frameDecoder is not null)
        {
            _frameDecoder.FrameDecoded -= OnFrameDecoded;
        }

        _playback.PlaybackStateChanged -= OnPlaybackStateChanged;
        _playback.FrameChanged -= OnPlaybackFrameChanged;

        if (_renderEngine is not null)
        {
            _renderEngine.FrameRendered -= OnGpuFrameRendered;
        }

        if (_cropTool is not null)
        {
            _cropTool.CropOverlayChanged -= OnCropToolOverlayChanged;
        }

        GpuFrameBitmap = null;
        var composite = _gpuCompositeBuffers;
        _gpuCompositeBuffers = null;
        composite?.Dispose();

        ClearBitmapBuffers();
    }
}
