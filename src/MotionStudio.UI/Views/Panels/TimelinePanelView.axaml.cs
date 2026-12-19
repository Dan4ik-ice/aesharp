using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MotionStudio.UI.Models;
using MotionStudio.UI.ViewModels;

namespace MotionStudio.UI.Views.Panels;

public partial class TimelinePanelView : UserControl
{
    public const string TimelineLayerIdDragFormat = "MotionStudio.TimelineLayerId";

    private enum ClipDragMode { None, Move, TrimLeft, TrimRight }

    private const double ClipEdgeTrimPx = 8.0;
    private const double RowDragThresholdPx = 5.0;
    private const double ClipVerticalReorderThresholdPx = 12.0;

    private bool _isScrubbingRuler;
    private KeyframeMarker? _draggedKeyframe;
    private TimelineLayerItem? _draggedClipItem;
    private ClipDragMode _clipDragMode;
    private double _clipDragStartMouseX;
    private double _clipDragStartContentY;
    private double _clipDragInitialStartSec;
    private double _clipDragInitialDurationSec;
    private bool _clipDragChanged;
    private bool _clipVerticalDragActive;
    private int? _pendingClipTargetCompIdx;
    private double _lastContextMenuPixelX;
    private TimelinePropertyTrackItem? _lastContextMenuTrack;
    private bool _isSyncingVerticalScroll;

    private TimelineLayerItem? _rowDragItem;
    private double _rowDragStartY;
    private bool _isDraggingLayerRow;
    private int? _pendingRowTargetCompIdx;

    public TimelinePanelView()
    {
        InitializeComponent();
        Focusable = true;
        TracksScrollViewer.ScrollChanged += OnTracksScrollChanged;
        LeftLayersList.AddHandler(ScrollViewer.ScrollChangedEvent, OnLeftListScrollChanged);
        AddHandler(DragDrop.DragOverEvent, OnTimelineDragOver);
        AddHandler(DragDrop.DropEvent, OnTimelineDrop);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _draggedKeyframe = null;
        _draggedClipItem = null;
        _clipDragMode = ClipDragMode.None;
        _clipVerticalDragActive = false;
        _pendingClipTargetCompIdx = null;
        _isScrubbingRuler = false;
        _rowDragItem = null;
        _isDraggingLayerRow = false;
        _pendingRowTargetCompIdx = null;
        if (DataContext is TimelinePanelViewModel vm)
        {
            vm.ClearLayerDragVisual();
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnFitTimelineClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TimelinePanelViewModel vm)
        {
            vm.FitTimelineToViewCommand.Execute(TracksScrollViewer.Bounds.Width);
        }
    }

    private void OnTracksPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && DataContext is TimelinePanelViewModel vm)
        {
            if (e.Delta.Y >= 0)
            {
                vm.ZoomInTimelineCommand.Execute(null);
            }
            else
            {
                vm.ZoomOutTimelineCommand.Execute(null);
            }
            e.Handled = true;
        }
    }

    private void OnLayerRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Do not initiate drag reorder if clicking interactive toggle/button/textbox inside the row
        if (e.Source is Visual src)
        {
            var curr = src;
            while (curr is not null && !ReferenceEquals(curr, sender))
            {
                if (curr is Button or ToggleButton or TextBox)
                {
                    return;
                }
                curr = curr.GetVisualParent();
            }
        }

        if (sender is not Control { DataContext: TimelineLayerItem item } control ||
            DataContext is not TimelinePanelViewModel vm)
        {
            return;
        }

        if (!e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus();
        vm.SelectLayerCommand.Execute(item);

        // Respect IsLocked: locked layers cannot be dragged or reordered
        if (item.IsLocked)
        {
            e.Handled = true;
            return;
        }

        _rowDragItem = item;
        _rowDragStartY = e.GetPosition(LeftLayersList).Y;
        _isDraggingLayerRow = false;
        _pendingRowTargetCompIdx = null;

        e.Pointer.Capture(LeftLayersList);
        e.Handled = true;
    }

    private void OnLeftLayersPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_rowDragItem is null || DataContext is not TimelinePanelViewModel vm)
        {
            return;
        }

        if (!e.GetCurrentPoint(LeftLayersList).Properties.IsLeftButtonPressed)
        {
            FinishRowDrag(vm, e.Pointer);
            return;
        }

        var localPos = e.GetPosition(LeftLayersList);
        if (!_isDraggingLayerRow && Math.Abs(localPos.Y - _rowDragStartY) < RowDragThresholdPx)
        {
            return;
        }

        if (!_isDraggingLayerRow)
        {
            _isDraggingLayerRow = true;
            vm.BeginLayerDragVisual(_rowDragItem.LayerId);
        }

        var leftScrollY = GetLeftScrollOffsetY();
        var contentY = localPos.Y + leftScrollY;
        _pendingRowTargetCompIdx = vm.UpdateLayerDragVerticalTarget(_rowDragItem.LayerId, contentY, leftScrollY);
        e.Handled = true;
    }

    private void OnLeftLayersPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_rowDragItem is null || DataContext is not TimelinePanelViewModel vm)
        {
            return;
        }

        FinishRowDrag(vm, e.Pointer);
        e.Handled = true;
    }

    private void OnLeftLayersPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_rowDragItem is not null && DataContext is TimelinePanelViewModel vm)
        {
            FinishRowDrag(vm, null);
        }
    }

    private void FinishRowDrag(TimelinePanelViewModel vm, IPointer? pointer)
    {
        var item = _rowDragItem;
        var active = _isDraggingLayerRow;
        var targetCompIdx = _pendingRowTargetCompIdx;

        _rowDragItem = null;
        _isDraggingLayerRow = false;
        _pendingRowTargetCompIdx = null;

        if (pointer is not null && ReferenceEquals(pointer.Captured, LeftLayersList))
        {
            pointer.Capture(null);
        }

        if (item is not null && active && targetCompIdx.HasValue)
        {
            vm.CommitRowReorder(item.LayerId, targetCompIdx);
        }
        else
        {
            vm.ClearLayerDragVisual();
        }
    }

    private double GetLeftScrollOffsetY()
    {
        var leftScroller = LeftLayersList.FindDescendantOfType<ScrollViewer>();
        return leftScroller?.Offset.Y ?? 0.0;
    }

    private void OnTimelineDragOver(object? sender, DragEventArgs e)
    {
        try
        {
            if (DataContext is not TimelinePanelViewModel vm)
            {
                e.DragEffects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            if (e.Data.Contains(TimelineLayerIdDragFormat))
            {
                e.DragEffects = DragDropEffects.Move;
                e.Handled = true;
                return;
            }

            if (e.Data.Contains(EffectsPanelView.EffectTypeIdDragFormat) &&
                e.Data.Get(EffectsPanelView.EffectTypeIdDragFormat) is string fxId &&
                !string.IsNullOrWhiteSpace(fxId))
            {
                e.DragEffects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }

            if (e.Data.Contains(ProjectPanelView.ProjectItemIdDragFormat) &&
                e.Data.Get(ProjectPanelView.ProjectItemIdDragFormat) is string idText &&
                Guid.TryParse(idText, out var parsedId) &&
                vm.CanDropProjectItemByIdToTimeline(parsedId))
            {
                e.DragEffects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }

            if (e.Data.Contains(DataFormats.Files))
            {
                e.DragEffects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
        }
        catch (Exception ex)
        {
            MotionStudio.Media.MediaDiagnosticsLogger.Shared.LogError("TimelineDragOver", "Exception evaluating timeline DragOver payload.", ex);
        }

        e.DragEffects = DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnTimelineDrop(object? sender, DragEventArgs e)
    {
        try
        {
            if (DataContext is not TimelinePanelViewModel vm)
            {
                return;
            }

            if (e.Data.Contains(TimelineLayerIdDragFormat) &&
                e.Data.Get(TimelineLayerIdDragFormat) is string draggedLayerText &&
                Guid.TryParse(draggedLayerText, out var draggedLayerId))
            {
                var targetLayer = FindTimelineLayerFromVisual(e.Source as Visual);
                if (targetLayer is not null && targetLayer.LayerId != draggedLayerId)
                {
                    vm.ReorderLayerToTarget(draggedLayerId, targetLayer.LayerId);
                    e.Handled = true;
                }
                return;
            }

            if (e.Data.Contains(EffectsPanelView.EffectTypeIdDragFormat) &&
                e.Data.Get(EffectsPanelView.EffectTypeIdDragFormat) is string fxId &&
                !string.IsNullOrWhiteSpace(fxId))
            {
                var dropX = e.GetPosition(RulerSurface).X;
                vm.DropEffectToTimeline(fxId, dropX);
                e.Handled = true;
                return;
            }

            if (e.Data.Contains(ProjectPanelView.ProjectItemIdDragFormat) &&
                e.Data.Get(ProjectPanelView.ProjectItemIdDragFormat) is string idText &&
                Guid.TryParse(idText, out var parsedId))
            {
                vm.DropProjectItemByIdToTimeline(parsedId);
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
                        e.Handled = true;
                        await vm.DropFilesToTimelineAsync(paths);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            MotionStudio.Media.MediaDiagnosticsLogger.Shared.LogError("TimelineDrop", "Unhandled exception during timeline drop.", ex);
        }
    }

    private static TimelineLayerItem? FindTimelineLayerFromVisual(Visual? visual)
    {
        var current = visual;
        while (current is not null)
        {
            if (current is StyledElement { DataContext: TimelineLayerItem item })
            {
                return item;
            }
            current = current.GetVisualParent();
        }
        return null;
    }

    private void OnTracksScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        RulerScrollViewer.Offset = new Vector(TracksScrollViewer.Offset.X, 0);

        if (_isSyncingVerticalScroll)
        {
            return;
        }

        var leftScroller = LeftLayersList.FindDescendantOfType<ScrollViewer>();
        if (leftScroller is not null)
        {
            _isSyncingVerticalScroll = true;
            try
            {
                leftScroller.Offset = new Vector(leftScroller.Offset.X, TracksScrollViewer.Offset.Y);
            }
            finally
            {
                _isSyncingVerticalScroll = false;
            }
        }
    }

    private void OnLeftListScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_isSyncingVerticalScroll || sender is not ScrollViewer leftScroller)
        {
            return;
        }

        _isSyncingVerticalScroll = true;
        try
        {
            TracksScrollViewer.Offset = new Vector(TracksScrollViewer.Offset.X, leftScroller.Offset.Y);
        }
        finally
        {
            _isSyncingVerticalScroll = false;
        }
    }

    private void OnPropertyTrackPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: TimelinePropertyTrackItem track } trackSurface ||
            DataContext is not TimelinePanelViewModel vm)
        {
            return;
        }

        var point = e.GetCurrentPoint(trackSurface);
        var x = point.Position.X;

        if (point.Properties.IsRightButtonPressed)
        {
            _lastContextMenuTrack = track;
            _lastContextMenuPixelX = x;
            vm.SelectPropertyTrackCommand.Execute(track);
            return;
        }

        if (point.Properties.IsLeftButtonPressed)
        {
            vm.AddKeyframeOnTrackAtPixel(track, x);
            e.Handled = true;
        }
    }

    private void OnContextAddKeyframeHereClick(object? sender, RoutedEventArgs e)
    {
        if (_lastContextMenuTrack is null || DataContext is not TimelinePanelViewModel vm)
        {
            return;
        }

        vm.AddKeyframeOnTrackAtPixel(_lastContextMenuTrack, _lastContextMenuPixelX);
    }

    private void OnKeyframePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: KeyframeMarker marker } control &&
            DataContext is TimelinePanelViewModel vm)
        {
            var props = e.GetCurrentPoint(control).Properties;
            if (props.IsLeftButtonPressed)
            {
                vm.SelectKeyframeCommand.Execute(marker);
                _draggedKeyframe = marker;
                e.Pointer.Capture(TracksScrollViewer);
                e.Handled = true;
            }
            else if (props.IsRightButtonPressed)
            {
                // Select keyframe before ContextMenu opens so easing presets target the right-clicked marker
                vm.SelectKeyframeCommand.Execute(marker);
            }
        }
    }

    private void OnClipBodyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var mode = ClipDragMode.Move;
        if (sender is Control clipBar && clipBar.Bounds.Width > ClipEdgeTrimPx * 2.0)
        {
            var localX = e.GetPosition(clipBar).X;
            if (localX <= ClipEdgeTrimPx)
            {
                mode = ClipDragMode.TrimLeft;
            }
            else if (localX >= clipBar.Bounds.Width - ClipEdgeTrimPx)
            {
                mode = ClipDragMode.TrimRight;
            }
        }

        BeginClipDrag(sender, e, mode);
    }

    private void OnClipLeftTrimPointerPressed(object? sender, PointerPressedEventArgs e)
        => BeginClipDrag(sender, e, ClipDragMode.TrimLeft);

    private void OnClipRightTrimPointerPressed(object? sender, PointerPressedEventArgs e)
        => BeginClipDrag(sender, e, ClipDragMode.TrimRight);

    private void BeginClipDrag(object? sender, PointerPressedEventArgs e, ClipDragMode mode)
    {
        if (sender is not Control { DataContext: TimelineLayerItem item } control ||
            DataContext is not TimelinePanelViewModel vm)
        {
            return;
        }

        var props = e.GetCurrentPoint(control).Properties;
        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        Focus();
        vm.SelectLayerCommand.Execute(item);

        if (item.IsLocked)
        {
            e.Handled = true;
            return;
        }

        _draggedClipItem = item;
        _clipDragMode = mode;
        _clipDragStartMouseX = e.GetPosition(RulerSurface).X;
        _clipDragStartContentY = e.GetPosition(RightTracksList).Y;
        _clipDragInitialStartSec = item.StartSeconds;
        _clipDragInitialDurationSec = item.DurationSeconds;
        _clipDragChanged = false;
        _clipVerticalDragActive = false;
        _pendingClipTargetCompIdx = null;

        e.Pointer.Capture(TracksScrollViewer);
        e.Handled = true;
    }

    private void OnTracksPointerMoved(object? sender, PointerEventArgs e)
    {
        if (DataContext is not TimelinePanelViewModel vm)
        {
            return;
        }

        if (_draggedClipItem is not null && _clipDragMode != ClipDragMode.None)
        {
            if (!e.GetCurrentPoint(TracksScrollViewer).Properties.IsLeftButtonPressed)
            {
                FinishClipDrag(vm, e.Pointer);
                return;
            }

            var currentX = e.GetPosition(RulerSurface).X;
            var deltaSec = (currentX - _clipDragStartMouseX) / Math.Max(1.0, vm.PixelsPerSecond);
            const double minDur = 0.1;

            double nextStart = _clipDragInitialStartSec;
            double nextDur = _clipDragInitialDurationSec;

            switch (_clipDragMode)
            {
                case ClipDragMode.Move:
                    var rawStart = Math.Clamp(_clipDragInitialStartSec + deltaSec, 0.0, Math.Max(0.0, vm.DurationSeconds - _clipDragInitialDurationSec));
                    nextStart = vm.SnapClipStartSeconds(_draggedClipItem.LayerId, rawStart, _clipDragInitialDurationSec);

                    // Natural 2D drag on clip body: vertical movement past threshold reorders the layer track
                    var currentContentY = e.GetPosition(RightTracksList).Y;
                    if (_clipVerticalDragActive || Math.Abs(currentContentY - _clipDragStartContentY) >= ClipVerticalReorderThresholdPx)
                    {
                        if (!_clipVerticalDragActive)
                        {
                            _clipVerticalDragActive = true;
                            vm.BeginLayerDragVisual(_draggedClipItem.LayerId);
                        }

                        _pendingClipTargetCompIdx = vm.UpdateLayerDragVerticalTarget(
                            _draggedClipItem.LayerId,
                            currentContentY,
                            GetLeftScrollOffsetY());
                    }
                    break;

                case ClipDragMode.TrimLeft:
                    var initialEnd = _clipDragInitialStartSec + _clipDragInitialDurationSec;
                    nextStart = Math.Clamp(_clipDragInitialStartSec + deltaSec, 0.0, Math.Max(0.0, initialEnd - minDur));
                    nextDur = Math.Max(minDur, initialEnd - nextStart);
                    break;

                case ClipDragMode.TrimRight:
                    var maxDur = Math.Max(minDur, vm.DurationSeconds - _clipDragInitialStartSec);
                    nextDur = Math.Clamp(_clipDragInitialDurationSec + deltaSec, minDur, maxDur);
                    break;
            }

            if (Math.Abs(nextStart - _draggedClipItem.StartSeconds) > 0.0005 ||
                Math.Abs(nextDur - _draggedClipItem.DurationSeconds) > 0.0005)
            {
                _clipDragChanged = true;
                vm.PreviewClipTiming(_draggedClipItem, nextStart, nextDur);
            }

            e.Handled = true;
            return;
        }

        if (_draggedKeyframe is null)
        {
            return;
        }

        if (!e.GetCurrentPoint(TracksScrollViewer).Properties.IsLeftButtonPressed)
        {
            FinishKeyframeDrag(e.Pointer);
            return;
        }

        var x = e.GetPosition(RulerSurface).X;
        vm.MoveKeyframeToPixel(_draggedKeyframe, x);
        e.Handled = true;
    }

    private void OnTracksPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggedClipItem is not null && DataContext is TimelinePanelViewModel vm)
        {
            FinishClipDrag(vm, e.Pointer);
            e.Handled = true;
            return;
        }

        if (_draggedKeyframe is null)
        {
            return;
        }

        FinishKeyframeDrag(e.Pointer);
        e.Handled = true;
    }

    private void OnTracksPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_draggedClipItem is not null && DataContext is TimelinePanelViewModel vm)
        {
            FinishClipDrag(vm, null);
        }
        _draggedKeyframe = null;
    }

    private void FinishClipDrag(TimelinePanelViewModel vm, IPointer? pointer)
    {
        var item = _draggedClipItem;
        var changed = _clipDragChanged;
        var initStart = _clipDragInitialStartSec;
        var initDur = _clipDragInitialDurationSec;
        var targetCompIdx = _clipVerticalDragActive ? _pendingClipTargetCompIdx : null;

        _draggedClipItem = null;
        _clipDragMode = ClipDragMode.None;
        _clipDragChanged = false;
        _clipVerticalDragActive = false;
        _pendingClipTargetCompIdx = null;

        if (pointer is not null && ReferenceEquals(pointer.Captured, TracksScrollViewer))
        {
            pointer.Capture(null);
        }

        if (item is not null && (changed || targetCompIdx.HasValue))
        {
            vm.CommitClipTimingAndOptionalReorder(item, initStart, initDur, item.StartSeconds, item.DurationSeconds, targetCompIdx);
        }
        else
        {
            vm.ClearLayerDragVisual();
        }
    }

    private void FinishKeyframeDrag(IPointer? pointer)
    {
        _draggedKeyframe = null;
        if (pointer is not null && ReferenceEquals(pointer.Captured, TracksScrollViewer))
        {
            pointer.Capture(null);
        }
    }

    private void OnRulerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control ruler || DataContext is not TimelinePanelViewModel vm)
        {
            return;
        }

        if (e.GetCurrentPoint(ruler).Properties.IsLeftButtonPressed)
        {
            Focus();
            _isScrubbingRuler = true;
            e.Pointer.Capture(ruler);
            vm.SeekToPixelCommand.Execute(e.GetPosition(ruler).X);
            e.Handled = true;
        }
    }

    private void OnRulerPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isScrubbingRuler || sender is not Control ruler || DataContext is not TimelinePanelViewModel vm)
        {
            return;
        }

        if (!e.GetCurrentPoint(ruler).Properties.IsLeftButtonPressed)
        {
            FinishRulerScrub(ruler, e.Pointer);
            return;
        }

        vm.SeekToPixelCommand.Execute(e.GetPosition(ruler).X);
        e.Handled = true;
    }

    private void OnRulerPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isScrubbingRuler || sender is not Control ruler)
        {
            return;
        }

        FinishRulerScrub(ruler, e.Pointer);
        e.Handled = true;
    }

    private void OnRulerPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isScrubbingRuler = false;
    }

    private void FinishRulerScrub(Control ruler, IPointer? pointer)
    {
        _isScrubbingRuler = false;
        if (pointer is not null && ReferenceEquals(pointer.Captured, ruler))
        {
            pointer.Capture(null);
        }
    }

    private void OnLayerNameDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: TimelineLayerItem item } &&
            DataContext is TimelinePanelViewModel vm)
        {
            vm.BeginRenameLayerCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnRenameBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty &&
            sender is TextBox { IsVisible: true } tb)
        {
            tb.Focus();
            tb.SelectAll();
        }
    }

    private void OnRenameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Control { DataContext: TimelineLayerItem item } || DataContext is not TimelinePanelViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            vm.CommitLayerRenameCommand.Execute(item);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.CancelLayerRenameCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnRenameBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TimelineLayerItem item } &&
            item.IsRenaming &&
            DataContext is TimelinePanelViewModel vm)
        {
            vm.CommitLayerRenameCommand.Execute(item);
        }
    }
}
