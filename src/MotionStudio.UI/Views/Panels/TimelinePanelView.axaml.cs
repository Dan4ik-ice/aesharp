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

    private bool _isScrubbingRuler;
    private KeyframeMarker? _draggedKeyframe;
    private double _lastContextMenuPixelX;
    private TimelinePropertyTrackItem? _lastContextMenuTrack;
    private bool _isSyncingVerticalScroll;

    private Point? _layerDragStartPoint;
    private Guid? _layerDragCandidateId;
    private bool _isDraggingLayerRow;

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
        _isScrubbingRuler = false;
        _layerDragStartPoint = null;
        _layerDragCandidateId = null;
        _isDraggingLayerRow = false;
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

        if (sender is Control { DataContext: TimelineLayerItem item } control &&
            e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
        {
            _layerDragStartPoint = e.GetPosition(this);
            _layerDragCandidateId = item.LayerId;
            _isDraggingLayerRow = false;
        }
    }

    private async void OnLayerRowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isDraggingLayerRow || !_layerDragCandidateId.HasValue || !_layerDragStartPoint.HasValue)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _layerDragStartPoint = null;
            _layerDragCandidateId = null;
            return;
        }

        var delta = e.GetPosition(this) - _layerDragStartPoint.Value;
        if (Math.Abs(delta.Y) < 6.0 && Math.Abs(delta.X) < 6.0)
        {
            return;
        }

        var draggedId = _layerDragCandidateId.Value;
        _isDraggingLayerRow = true;
        _layerDragStartPoint = null;
        _layerDragCandidateId = null;

        try
        {
            var data = new DataObject();
            data.Set(TimelineLayerIdDragFormat, draggedId.ToString("D"));
            await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
        }
        catch
        {
            // Ignore cancelled drag
        }
        finally
        {
            _isDraggingLayerRow = false;
        }
    }

    private void OnLayerRowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _layerDragStartPoint = null;
        _layerDragCandidateId = null;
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
            e.GetCurrentPoint(control).Properties.IsLeftButtonPressed &&
            DataContext is TimelinePanelViewModel vm)
        {
            vm.SelectKeyframeCommand.Execute(marker);
            _draggedKeyframe = marker;
            e.Pointer.Capture(TracksScrollViewer);
            e.Handled = true;
        }
    }

    private void OnTracksPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggedKeyframe is null || DataContext is not TimelinePanelViewModel vm)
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
        if (_draggedKeyframe is null)
        {
            return;
        }

        FinishKeyframeDrag(e.Pointer);
        e.Handled = true;
    }

    private void OnTracksPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _draggedKeyframe = null;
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
