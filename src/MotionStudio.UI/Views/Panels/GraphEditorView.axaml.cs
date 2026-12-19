using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using MotionStudio.UI.ViewModels;

namespace MotionStudio.UI.Views.Panels;

public partial class GraphEditorView : UserControl
{
    private enum CanvasDragMode
    {
        None = 0,
        NodeDrag = 1,
        TangentDrag = 2,
        CurveDrag = 3,
        PlayheadScrub = 4,
        EmptyClickOrBoxSelect = 5,
        BoxSelect = 6,
        PanDrag = 7
    }

    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor SizeAllCursor = new(StandardCursorType.SizeAll);
    private static readonly Cursor SizeWeCursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor SizeNsCursor = new(StandardCursorType.SizeNorthSouth);

    private CanvasDragMode _dragMode;
    private Point _dragStartPoint;
    private Point _lastPanPoint;
    private bool _boxSelectAdditive;
    private bool _isRulerScrubbing;

    public GraphEditorView()
    {
        InitializeComponent();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        FinishCanvasInteraction(null);
        _isRulerScrubbing = false;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnCanvasSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is GraphEditorViewModel vm)
        {
            vm.UpdateViewportSize(e.NewSize.Width, e.NewSize.Height);
        }
    }

    // -------------------------------------------------------------------------
    // Top Graph Time Ruler Pointer Handling (Playhead Scrubbing)
    // -------------------------------------------------------------------------

    private void OnRulerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not GraphEditorViewModel vm)
        {
            return;
        }

        if (e.GetCurrentPoint(GraphRulerSurface).Properties.IsLeftButtonPressed)
        {
            _isRulerScrubbing = true;
            var pt = e.GetPosition(GraphRulerSurface);
            vm.ScrubPlayheadToCanvasX(pt.X);
            e.Pointer.Capture(GraphRulerSurface);
            e.Handled = true;
        }
    }

    private void OnRulerPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isRulerScrubbing || DataContext is not GraphEditorViewModel vm)
        {
            return;
        }

        if (!e.GetCurrentPoint(GraphRulerSurface).Properties.IsLeftButtonPressed)
        {
            FinishRulerScrub(e.Pointer);
            return;
        }

        var pt = e.GetPosition(GraphRulerSurface);
        vm.ScrubPlayheadToCanvasX(pt.X);
        e.Handled = true;
    }

    private void OnRulerPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isRulerScrubbing)
        {
            return;
        }

        FinishRulerScrub(e.Pointer);
        e.Handled = true;
    }

    private void OnRulerPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isRulerScrubbing = false;
    }

    private void FinishRulerScrub(IPointer? pointer)
    {
        _isRulerScrubbing = false;
        if (pointer is not null && ReferenceEquals(pointer.Captured, GraphRulerSurface))
        {
            pointer.Capture(null);
        }
    }

    // -------------------------------------------------------------------------
    // Main Graph Canvas Pointer Handling (Unified Hit-Test, Drag, Scrub, Pan & Zoom)
    // -------------------------------------------------------------------------

    private void OnCanvasPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not GraphEditorViewModel vm)
        {
            return;
        }

        var pt = e.GetPosition(GraphCanvasSurface);
        var props = e.GetCurrentPoint(GraphCanvasSurface).Properties;

        // Middle-mouse or Right-mouse drag -> Pan graph canvas (allowed even when layer is locked)
        if (props.IsMiddleButtonPressed || props.IsRightButtonPressed)
        {
            _dragMode = CanvasDragMode.PanDrag;
            _lastPanPoint = pt;
            GraphCanvasSurface.Cursor = HandCursor;
            e.Pointer.Capture(GraphCanvasSurface);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        GraphCanvasSurface.Focus();
        var hit = vm.HitTestCanvas(pt);

        // Double-click on curve or empty space -> insert a keyframe immediately & allow instant dragging
        if (e.ClickCount == 2 &&
            hit.Kind is GraphHitTargetKind.Curve or GraphHitTargetKind.Empty &&
            !vm.IsSelectedLayerLocked)
        {
            var created = vm.AddKeyframeAtCanvasPoint(pt, hit.Curve);
            if (created is not null && vm.BeginNodeDrag(created, pt, toggleMultiSelect: false))
            {
                _dragMode = CanvasDragMode.NodeDrag;
                GraphCanvasSurface.Cursor = SizeAllCursor;
                e.Pointer.Capture(GraphCanvasSurface);
            }
            e.Handled = true;
            return;
        }

        switch (hit.Kind)
        {
            case GraphHitTargetKind.TangentHandle when hit.TangentHandle is not null:
                if (vm.BeginTangentDrag(hit.TangentHandle))
                {
                    _dragMode = CanvasDragMode.TangentDrag;
                    GraphCanvasSurface.Cursor = HandCursor;
                    e.Pointer.Capture(GraphCanvasSurface);
                }
                e.Handled = true;
                return;

            case GraphHitTargetKind.KeyframeNode when hit.Node is not null:
                var isCtrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
                if (vm.BeginNodeDrag(hit.Node, pt, toggleMultiSelect: isCtrl))
                {
                    _dragMode = CanvasDragMode.NodeDrag;
                    GraphCanvasSurface.Cursor = SizeAllCursor;
                    e.Pointer.Capture(GraphCanvasSurface);
                }
                else
                {
                    vm.SelectNodeWithModifiers(hit.Node, toggleMultiSelect: isCtrl);
                }
                e.Handled = true;
                return;

            case GraphHitTargetKind.Playhead:
                _dragMode = CanvasDragMode.PlayheadScrub;
                GraphCanvasSurface.Cursor = SizeWeCursor;
                vm.ScrubPlayheadToCanvasX(pt.X);
                e.Pointer.Capture(GraphCanvasSurface);
                e.Handled = true;
                return;

            case GraphHitTargetKind.Curve when hit.Curve is not null:
                if (!vm.IsSelectedLayerLocked && vm.BeginCurveDrag(hit.Curve, pt))
                {
                    _dragMode = CanvasDragMode.CurveDrag;
                    GraphCanvasSurface.Cursor = SizeNsCursor;
                    e.Pointer.Capture(GraphCanvasSurface);
                    e.Handled = true;
                    return;
                }

                // On locked layer, clicking a curve still lets you scrub playhead safely
                _dragMode = CanvasDragMode.PlayheadScrub;
                GraphCanvasSurface.Cursor = SizeWeCursor;
                vm.ScrubPlayheadToCanvasX(pt.X);
                e.Pointer.Capture(GraphCanvasSurface);
                e.Handled = true;
                return;

            default:
                // Empty canvas space: click scrubs playhead cleanly; drag > 4px draws marquee box-selection
                _dragMode = CanvasDragMode.EmptyClickOrBoxSelect;
                _dragStartPoint = pt;
                _boxSelectAdditive = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                e.Pointer.Capture(GraphCanvasSurface);
                e.Handled = true;
                return;
        }
    }

    private void OnCanvasPointerMoved(object? sender, PointerEventArgs e)
    {
        if (DataContext is not GraphEditorViewModel vm)
        {
            return;
        }

        var current = e.GetPosition(GraphCanvasSurface);
        var props = e.GetCurrentPoint(GraphCanvasSurface).Properties;

        // Live hover cursor feedback when not actively dragging
        if (_dragMode == CanvasDragMode.None)
        {
            UpdateHoverCursor(current, vm);
            return;
        }

        if (_dragMode == CanvasDragMode.PanDrag)
        {
            if (!props.IsMiddleButtonPressed && !props.IsRightButtonPressed)
            {
                FinishCanvasInteraction(e.Pointer);
                return;
            }

            var dx = current.X - _lastPanPoint.X;
            var dy = current.Y - _lastPanPoint.Y;
            _lastPanPoint = current;
            vm.PanByDelta(dx, dy);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
        {
            FinishCanvasInteraction(e.Pointer);
            return;
        }

        switch (_dragMode)
        {
            case CanvasDragMode.TangentDrag:
                var breakModifier = e.KeyModifiers.HasFlag(KeyModifiers.Shift) || e.KeyModifiers.HasFlag(KeyModifiers.Alt);
                vm.UpdateTangentDrag(current, breakModifier);
                break;

            case CanvasDragMode.NodeDrag:
                vm.UpdateNodeDrag(current);
                break;

            case CanvasDragMode.CurveDrag:
                vm.UpdateCurveDrag(current);
                break;

            case CanvasDragMode.PlayheadScrub:
                vm.ScrubPlayheadToCanvasX(current.X);
                break;

            case CanvasDragMode.EmptyClickOrBoxSelect:
                if (double.Hypot(current.X - _dragStartPoint.X, current.Y - _dragStartPoint.Y) >= 4.0)
                {
                    if (vm.Nodes.Count > 0)
                    {
                        _dragMode = CanvasDragMode.BoxSelect;
                        vm.BeginBoxSelection(_dragStartPoint, _boxSelectAdditive);
                        vm.UpdateBoxSelection(current);
                    }
                    else
                    {
                        // When no keyframes exist on the curve, dragging empty canvas scrubs the playhead
                        _dragMode = CanvasDragMode.PlayheadScrub;
                        GraphCanvasSurface.Cursor = SizeWeCursor;
                        vm.ScrubPlayheadToCanvasX(current.X);
                    }
                }
                break;

            case CanvasDragMode.BoxSelect:
                vm.UpdateBoxSelection(current);
                break;
        }

        e.Handled = true;
    }

    private void OnCanvasPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragMode == CanvasDragMode.None)
        {
            return;
        }

        if (_dragMode == CanvasDragMode.EmptyClickOrBoxSelect && DataContext is GraphEditorViewModel vm)
        {
            // Clean single-click on empty canvas space: clear selection (unless additive) & scrub playhead
            if (!_boxSelectAdditive)
            {
                vm.ClearSelection();
            }
            vm.ScrubPlayheadToCanvasX(e.GetPosition(GraphCanvasSurface).X);
        }

        FinishCanvasInteraction(e.Pointer);
        if (DataContext is GraphEditorViewModel vmAfter)
        {
            UpdateHoverCursor(e.GetPosition(GraphCanvasSurface), vmAfter);
        }
        e.Handled = true;
    }

    private void OnCanvasPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        FinishCanvasInteraction(null);
    }

    private void OnCanvasPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is not GraphEditorViewModel vm)
        {
            return;
        }

        var pt = e.GetPosition(GraphCanvasSurface);
        var zoomVertical = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        vm.ZoomAtPoint(e.Delta.Y, pt, zoomVertical);
        e.Handled = true;
    }

    private void UpdateHoverCursor(Point pt, GraphEditorViewModel vm)
    {
        var hit = vm.HitTestCanvas(pt);
        GraphCanvasSurface.Cursor = hit.Kind switch
        {
            GraphHitTargetKind.TangentHandle => HandCursor,
            GraphHitTargetKind.KeyframeNode => vm.IsSelectedLayerLocked ? ArrowCursor : SizeAllCursor,
            GraphHitTargetKind.Playhead => SizeWeCursor,
            GraphHitTargetKind.Curve => vm.IsSelectedLayerLocked ? ArrowCursor : SizeNsCursor,
            _ => ArrowCursor
        };
    }

    private void FinishCanvasInteraction(IPointer? pointer)
    {
        var mode = _dragMode;
        _dragMode = CanvasDragMode.None;

        if (DataContext is GraphEditorViewModel vm)
        {
            switch (mode)
            {
                case CanvasDragMode.TangentDrag:
                    vm.EndTangentDrag();
                    break;
                case CanvasDragMode.NodeDrag:
                    vm.EndNodeDrag();
                    break;
                case CanvasDragMode.CurveDrag:
                    vm.EndCurveDrag();
                    break;
                case CanvasDragMode.BoxSelect:
                    vm.EndBoxSelection();
                    break;
            }
        }

        if (pointer is not null && ReferenceEquals(pointer.Captured, GraphCanvasSurface))
        {
            pointer.Capture(null);
        }
    }
}
