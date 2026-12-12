using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using MotionStudio.UI.Models;
using MotionStudio.UI.ViewModels;
using MotionStudio.UI.Views.Panels;

namespace MotionStudio.UI.Views.Controls;

public sealed class ViewportDropEventArgs(ProjectItemNode? item, Guid? itemId, Point surfaceLocalPoint, Size surfaceSize) : EventArgs
{
    public ProjectItemNode? Item { get; } = item;
    public Guid? ItemId { get; } = itemId;
    public Point SurfaceLocalPoint { get; } = surfaceLocalPoint;
    public Size SurfaceSize { get; } = surfaceSize;
}

public sealed class ViewportFilesDropEventArgs(IReadOnlyList<string> filePaths, Point surfaceLocalPoint, Size surfaceSize) : EventArgs
{
    public IReadOnlyList<string> FilePaths { get; } = filePaths;
    public Point SurfaceLocalPoint { get; } = surfaceLocalPoint;
    public Size SurfaceSize { get; } = surfaceSize;
}

public sealed class ViewportLayerDragUpdateEventArgs(Guid layerId, Vector totalSurfaceDelta, Size surfaceSize) : EventArgs
{
    public Guid LayerId { get; } = layerId;
    public Vector TotalSurfaceDelta { get; } = totalSurfaceDelta;
    public Size SurfaceSize { get; } = surfaceSize;
}

public sealed class ViewportLayerDragCompletedEventArgs(Guid layerId, bool cancelled) : EventArgs
{
    public Guid LayerId { get; } = layerId;
    public bool Cancelled { get; } = cancelled;
}

public sealed class ViewportLayerScaleEventArgs(Guid layerId, Point surfacePoint, Size surfaceSize) : EventArgs
{
    public Guid LayerId { get; } = layerId;
    public Point SurfacePoint { get; } = surfacePoint;
    public Size SurfaceSize { get; } = surfaceSize;
}

public sealed class ViewportCropDragEventArgs(Guid layerId, CropHandleKind handle, Point surfacePoint) : EventArgs
{
    public Guid LayerId { get; } = layerId;
    public CropHandleKind Handle { get; } = handle;
    public Point SurfacePoint { get; } = surfacePoint;
}

public partial class CompositionViewportHost : UserControl
{
    public static readonly StyledProperty<double> SurfaceWidthProperty =
        AvaloniaProperty.Register<CompositionViewportHost, double>(nameof(SurfaceWidth), 480.0);

    public static readonly StyledProperty<double> SurfaceHeightProperty =
        AvaloniaProperty.Register<CompositionViewportHost, double>(nameof(SurfaceHeight), 270.0);

    public static readonly StyledProperty<bool> ShowCheckerboardProperty =
        AvaloniaProperty.Register<CompositionViewportHost, bool>(nameof(ShowCheckerboard), false);

    public static readonly StyledProperty<bool> ShowSafeMarginsProperty =
        AvaloniaProperty.Register<CompositionViewportHost, bool>(nameof(ShowSafeMargins));

    public static readonly StyledProperty<bool> ShowGridGuidesProperty =
        AvaloniaProperty.Register<CompositionViewportHost, bool>(nameof(ShowGridGuides));

    public static readonly StyledProperty<bool> ShowSnapGuideVerticalProperty =
        AvaloniaProperty.Register<CompositionViewportHost, bool>(nameof(ShowSnapGuideVertical));

    public static readonly StyledProperty<bool> ShowSnapGuideHorizontalProperty =
        AvaloniaProperty.Register<CompositionViewportHost, bool>(nameof(ShowSnapGuideHorizontal));

    public static readonly StyledProperty<bool> IsDragFeedbackVisibleProperty =
        AvaloniaProperty.Register<CompositionViewportHost, bool>(nameof(IsDragFeedbackVisible));

    public static readonly StyledProperty<string> DragFeedbackTextProperty =
        AvaloniaProperty.Register<CompositionViewportHost, string>(nameof(DragFeedbackText), string.Empty);

    public static readonly StyledProperty<IEnumerable?> ViewportLayersProperty =
        AvaloniaProperty.Register<CompositionViewportHost, IEnumerable?>(nameof(ViewportLayers));

    public static readonly StyledProperty<bool> IsDragOverProperty =
        AvaloniaProperty.Register<CompositionViewportHost, bool>(nameof(IsDragOver));

    public static readonly StyledProperty<Bitmap?> GpuFrameBitmapProperty =
        AvaloniaProperty.Register<CompositionViewportHost, Bitmap?>(nameof(GpuFrameBitmap));

    public static readonly StyledProperty<bool> IsGpuRenderingActiveProperty =
        AvaloniaProperty.Register<CompositionViewportHost, bool>(nameof(IsGpuRenderingActive));

    public static readonly StyledProperty<bool> ShowEmptyGuideProperty =
        AvaloniaProperty.Register<CompositionViewportHost, bool>(nameof(ShowEmptyGuide), true);

    public static readonly DirectProperty<CompositionViewportHost, bool> ShowCpuCheckerboardProperty =
        AvaloniaProperty.RegisterDirect<CompositionViewportHost, bool>(
            nameof(ShowCpuCheckerboard),
            o => o.ShowCpuCheckerboard);

    private Guid? _draggingLayerId;
    private Guid? _scalingLayerId;
    private (Guid LayerId, CropHandleKind Handle)? _cropDrag;
    private Point _dragStartSurfacePoint;

    public double SurfaceWidth { get => GetValue(SurfaceWidthProperty); set => SetValue(SurfaceWidthProperty, value); }
    public double SurfaceHeight { get => GetValue(SurfaceHeightProperty); set => SetValue(SurfaceHeightProperty, value); }
    public bool ShowCheckerboard { get => GetValue(ShowCheckerboardProperty); set => SetValue(ShowCheckerboardProperty, value); }
    public bool ShowSafeMargins { get => GetValue(ShowSafeMarginsProperty); set => SetValue(ShowSafeMarginsProperty, value); }
    public bool ShowGridGuides { get => GetValue(ShowGridGuidesProperty); set => SetValue(ShowGridGuidesProperty, value); }
    public bool ShowSnapGuideVertical { get => GetValue(ShowSnapGuideVerticalProperty); set => SetValue(ShowSnapGuideVerticalProperty, value); }
    public bool ShowSnapGuideHorizontal { get => GetValue(ShowSnapGuideHorizontalProperty); set => SetValue(ShowSnapGuideHorizontalProperty, value); }
    public bool IsDragFeedbackVisible { get => GetValue(IsDragFeedbackVisibleProperty); set => SetValue(IsDragFeedbackVisibleProperty, value); }
    public string DragFeedbackText { get => GetValue(DragFeedbackTextProperty); set => SetValue(DragFeedbackTextProperty, value); }
    public IEnumerable? ViewportLayers { get => GetValue(ViewportLayersProperty); set => SetValue(ViewportLayersProperty, value); }
    public bool IsDragOver { get => GetValue(IsDragOverProperty); set => SetValue(IsDragOverProperty, value); }
    public Bitmap? GpuFrameBitmap { get => GetValue(GpuFrameBitmapProperty); set => SetValue(GpuFrameBitmapProperty, value); }
    public bool IsGpuRenderingActive { get => GetValue(IsGpuRenderingActiveProperty); set => SetValue(IsGpuRenderingActiveProperty, value); }
    public bool ShowEmptyGuide { get => GetValue(ShowEmptyGuideProperty); set => SetValue(ShowEmptyGuideProperty, value); }

    public bool ShowCpuCheckerboard => ShowCheckerboard && !IsGpuRenderingActive;

    public Func<Guid, bool>? CanAcceptProjectItemId { get; set; }
    public event EventHandler<Size>? ContainerSizeChanged;
    public event EventHandler<Size>? ViewportSizeChanged;
    public event EventHandler<int>? ZoomStepRequested;
    public event EventHandler<ViewportDropEventArgs>? ProjectItemDropped;
    public event EventHandler<ViewportFilesDropEventArgs>? ExternalFilesDropped;
    public event EventHandler<Guid>? ViewportLayerSelected;
    public event EventHandler<Guid>? ViewportLayerDragStarted;
    public event EventHandler<ViewportLayerDragUpdateEventArgs>? ViewportLayerDragUpdated;
    public event EventHandler<ViewportLayerDragCompletedEventArgs>? ViewportLayerDragCompleted;
    public event EventHandler<ViewportLayerScaleEventArgs>? ViewportLayerScaleStarted;
    public event EventHandler<ViewportLayerScaleEventArgs>? ViewportLayerScaleUpdated;
    public event EventHandler<ViewportLayerDragCompletedEventArgs>? ViewportLayerScaleCompleted;
    public event EventHandler<ViewportCropDragEventArgs>? ViewportCropDragStarted;
    public event EventHandler<Point>? ViewportCropDragUpdated;
    public event EventHandler? ViewportCropDragCompleted;

    public CompositionViewportHost()
    {
        InitializeComponent();
        Focusable = true;
        AddHandler(DragDrop.DragEnterEvent, OnDragEnterOrOver);
        AddHandler(DragDrop.DragOverEvent, OnDragEnterOrOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowCheckerboardProperty || change.Property == IsGpuRenderingActiveProperty)
        {
            RaisePropertyChanged(ShowCpuCheckerboardProperty, !ShowCpuCheckerboard, ShowCpuCheckerboard);
        }
    }

    private void OnContainerSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 1.0 && e.NewSize.Height > 1.0)
        {
            ContainerSizeChanged?.Invoke(this, e.NewSize);
        }
    }

    private void OnContainerPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            ZoomStepRequested?.Invoke(this, e.Delta.Y >= 0 ? 1 : -1);
            e.Handled = true;
        }
    }

    private void OnSurfaceSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 1.0 && e.NewSize.Height > 1.0)
        {
            ViewportSizeChanged?.Invoke(this, e.NewSize);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        base.OnPointerPressed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_draggingLayerId.HasValue)
            {
                FinishLayerDrag(cancelled: true, pointer: null);
                e.Handled = true;
                return;
            }
            if (_scalingLayerId.HasValue)
            {
                FinishLayerScale(cancelled: true, pointer: null);
                e.Handled = true;
                return;
            }
        }

        base.OnKeyDown(e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_draggingLayerId.HasValue)
        {
            FinishLayerDrag(cancelled: true, pointer: null);
        }
        if (_scalingLayerId.HasValue)
        {
            FinishLayerScale(cancelled: true, pointer: null);
        }

        IsDragOver = false;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDragEnterOrOver(object? sender, DragEventArgs e)
    {
        try
        {
            if (TryGetProjectItemId(e.Data, out var itemId))
            {
                var canAccept = CanAcceptProjectItemId?.Invoke(itemId) ?? true;
                e.DragEffects = canAccept ? DragDropEffects.Copy : DragDropEffects.None;
                IsDragOver = canAccept;
                e.Handled = true;
                return;
            }

            if (e.Data.Contains(DataFormats.Files))
            {
                e.DragEffects = DragDropEffects.Copy;
                IsDragOver = true;
                e.Handled = true;
                return;
            }
        }
        catch (Exception ex)
        {
            MotionStudio.Media.MediaDiagnosticsLogger.Shared.LogError("ViewportDragOver", "Exception evaluating DragOver payload.", ex);
        }

        e.DragEffects = DragDropEffects.None;
        IsDragOver = false;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        IsDragOver = false;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        IsDragOver = false;

        try
        {
            var localPoint = ResolveDropSurfacePoint(e);
            var surfaceSize = GetEffectiveSurfaceSize();

            if (TryGetProjectItemId(e.Data, out var parsedId))
            {
                if (CanAcceptProjectItemId is null || CanAcceptProjectItemId(parsedId))
                {
                    ProjectItemDropped?.Invoke(this, new ViewportDropEventArgs(null, parsedId, localPoint, surfaceSize));
                }
                e.Handled = true;
                return;
            }

            if (e.Data.Contains(DataFormats.Files))
            {
                var files = e.Data.GetFiles();
                if (files is not null)
                {
                    var paths = files
                        .Select(f => f.Path.LocalPath)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .ToList();

                    if (paths.Count > 0)
                    {
                        ExternalFilesDropped?.Invoke(this, new ViewportFilesDropEventArgs(paths, localPoint, surfaceSize));
                        e.Handled = true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            MotionStudio.Media.MediaDiagnosticsLogger.Shared.LogError("ViewportDrop", "Exception handling viewport drop.", ex);
            e.Handled = true;
        }
    }

    private static bool TryGetProjectItemId(IDataObject data, out Guid itemId)
    {
        itemId = Guid.Empty;
        if (!data.Contains(ProjectPanelView.ProjectItemIdDragFormat))
        {
            return false;
        }

        return data.Get(ProjectPanelView.ProjectItemIdDragFormat) is string idText &&
               Guid.TryParse(idText, out itemId) &&
               itemId != Guid.Empty;
    }

    private Point ResolveDropSurfacePoint(DragEventArgs e)
    {
        var size = GetEffectiveSurfaceSize();
        var raw = e.GetPosition(SurfaceFrameBorder);

        if (raw.X < -24.0 || raw.Y < -24.0 || raw.X > size.Width + 24.0 || raw.Y > size.Height + 24.0)
        {
            return new Point(size.Width / 2.0, size.Height / 2.0);
        }

        return new Point(
            Math.Clamp(raw.X, 0.0, size.Width),
            Math.Clamp(raw.Y, 0.0, size.Height));
    }

    private Size GetEffectiveSurfaceSize()
    {
        var bounds = SurfaceFrameBorder.Bounds;
        var w = bounds.Width > 1.0 ? bounds.Width : Math.Max(1.0, SurfaceWidth);
        var h = bounds.Height > 1.0 ? bounds.Height : Math.Max(1.0, SurfaceHeight);
        return new Size(w, h);
    }

    private void OnCropHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: ViewportLayerItem layer, Tag: string handleTag } ||
            !Enum.TryParse<CropHandleKind>(handleTag, out var handle))
        {
            return;
        }

        var point = e.GetCurrentPoint(SurfaceFrameBorder);
        if (!point.Properties.IsLeftButtonPressed || layer.IsLocked)
        {
            return;
        }

        Focus();
        _cropDrag = (layer.LayerId, handle);
        ViewportCropDragStarted?.Invoke(this, new ViewportCropDragEventArgs(layer.LayerId, handle, point.Position));
        e.Pointer.Capture(SurfaceFrameBorder);
        e.Handled = true;
    }

    private void OnScaleHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: ViewportLayerItem layer })
        {
            return;
        }

        var point = e.GetCurrentPoint(SurfaceFrameBorder);
        if (!point.Properties.IsLeftButtonPressed || layer.IsLocked)
        {
            return;
        }

        Focus();
        _scalingLayerId = layer.LayerId;
        ViewportLayerScaleStarted?.Invoke(this, new ViewportLayerScaleEventArgs(layer.LayerId, point.Position, GetEffectiveSurfaceSize()));
        e.Pointer.Capture(SurfaceFrameBorder);
        e.Handled = true;
    }

    private void OnLayerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: ViewportLayerItem layer })
        {
            return;
        }

        var point = e.GetCurrentPoint(SurfaceFrameBorder);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (_draggingLayerId.HasValue)
        {
            FinishLayerDrag(cancelled: false, e.Pointer);
        }

        Focus();
        ViewportLayerSelected?.Invoke(this, layer.LayerId);

        if (!layer.IsLocked)
        {
            _draggingLayerId = layer.LayerId;
            _dragStartSurfacePoint = point.Position;
            ViewportLayerDragStarted?.Invoke(this, layer.LayerId);
            e.Pointer.Capture(SurfaceFrameBorder);
        }

        e.Handled = true;
    }

    private void OnSurfacePointerMoved(object? sender, PointerEventArgs e)
    {
        var currentPoint = e.GetCurrentPoint(SurfaceFrameBorder);

        if (_cropDrag.HasValue)
        {
            if (!currentPoint.Properties.IsLeftButtonPressed)
            {
                FinishCropDrag(e.Pointer);
                return;
            }

            ViewportCropDragUpdated?.Invoke(this, currentPoint.Position);
            e.Handled = true;
            return;
        }

        if (_scalingLayerId.HasValue)
        {
            if (!currentPoint.Properties.IsLeftButtonPressed)
            {
                FinishLayerScale(cancelled: false, e.Pointer);
                return;
            }

            ViewportLayerScaleUpdated?.Invoke(
                this,
                new ViewportLayerScaleEventArgs(_scalingLayerId.Value, currentPoint.Position, GetEffectiveSurfaceSize()));
            e.Handled = true;
            return;
        }

        if (!_draggingLayerId.HasValue)
        {
            return;
        }

        if (!currentPoint.Properties.IsLeftButtonPressed)
        {
            FinishLayerDrag(cancelled: false, e.Pointer);
            return;
        }

        var totalDelta = currentPoint.Position - _dragStartSurfacePoint;
        ViewportLayerDragUpdated?.Invoke(
            this,
            new ViewportLayerDragUpdateEventArgs(_draggingLayerId.Value, totalDelta, GetEffectiveSurfaceSize()));
        e.Handled = true;
    }

    private void OnSurfacePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_cropDrag.HasValue)
        {
            FinishCropDrag(e.Pointer);
            e.Handled = true;
            return;
        }

        if (_scalingLayerId.HasValue)
        {
            FinishLayerScale(cancelled: false, e.Pointer);
            e.Handled = true;
            return;
        }

        if (!_draggingLayerId.HasValue)
        {
            return;
        }

        FinishLayerDrag(cancelled: false, e.Pointer);
        e.Handled = true;
    }

    private void OnSurfacePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_cropDrag.HasValue)
        {
            FinishCropDrag(e.Pointer);
            return;
        }

        if (_scalingLayerId.HasValue)
        {
            FinishLayerScale(cancelled: false, e.Pointer);
            return;
        }

        if (!_draggingLayerId.HasValue)
        {
            return;
        }

        FinishLayerDrag(cancelled: false, e.Pointer);
    }

    private void FinishLayerDrag(bool cancelled, IPointer? pointer)
    {
        var activeId = _draggingLayerId;
        _draggingLayerId = null;

        if (pointer is not null && ReferenceEquals(pointer.Captured, SurfaceFrameBorder))
        {
            pointer.Capture(null);
        }

        if (activeId.HasValue)
        {
            ViewportLayerDragCompleted?.Invoke(this, new ViewportLayerDragCompletedEventArgs(activeId.Value, cancelled));
        }
    }

    private void FinishLayerScale(bool cancelled, IPointer? pointer)
    {
        var activeId = _scalingLayerId;
        _scalingLayerId = null;

        if (pointer is not null && ReferenceEquals(pointer.Captured, SurfaceFrameBorder))
        {
            pointer.Capture(null);
        }

        if (activeId.HasValue)
        {
            ViewportLayerScaleCompleted?.Invoke(this, new ViewportLayerDragCompletedEventArgs(activeId.Value, cancelled));
        }
    }

    private void FinishCropDrag(IPointer? pointer)
    {
        var wasDragging = _cropDrag.HasValue;
        _cropDrag = null;

        if (pointer is not null && ReferenceEquals(pointer.Captured, SurfaceFrameBorder))
        {
            pointer.Capture(null);
        }

        if (wasDragging)
        {
            ViewportCropDragCompleted?.Invoke(this, EventArgs.Empty);
        }
    }
}
