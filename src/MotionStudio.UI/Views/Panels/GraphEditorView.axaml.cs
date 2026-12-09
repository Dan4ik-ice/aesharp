using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using MotionStudio.UI.ViewModels;

namespace MotionStudio.UI.Views.Panels;

public partial class GraphEditorView : UserControl
{
    private GraphKeyframeNode? _draggedNode;
    private Point _lastDragPoint;

    public GraphEditorView()
    {
        InitializeComponent();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _draggedNode = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnNodePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: GraphKeyframeNode node } control &&
            e.GetCurrentPoint(control).Properties.IsLeftButtonPressed &&
            DataContext is GraphEditorViewModel vm)
        {
            vm.SelectNodeCommand.Execute(node);
            _draggedNode = node;
            _lastDragPoint = e.GetPosition(GraphCanvasSurface);
            // Capture on persistent GraphCanvasSurface so rebuilding Nodes never drops pointer capture
            e.Pointer.Capture(GraphCanvasSurface);
            e.Handled = true;
        }
    }

    private void OnCanvasPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggedNode is null || DataContext is not GraphEditorViewModel vm)
        {
            return;
        }

        if (!e.GetCurrentPoint(GraphCanvasSurface).Properties.IsLeftButtonPressed)
        {
            FinishNodeDrag(e.Pointer);
            return;
        }

        var current = e.GetPosition(GraphCanvasSurface);
        var dx = current.X - _lastDragPoint.X;
        var dy = current.Y - _lastDragPoint.Y;
        if (Math.Abs(dx) >= 2.0 || Math.Abs(dy) >= 2.0)
        {
            vm.MoveNodeByDelta(_draggedNode, dx, dy);
            _lastDragPoint = current;
        }
        e.Handled = true;
    }

    private void OnCanvasPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggedNode is null)
        {
            return;
        }

        FinishNodeDrag(e.Pointer);
        e.Handled = true;
    }

    private void OnCanvasPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _draggedNode = null;
    }

    private void FinishNodeDrag(IPointer? pointer)
    {
        _draggedNode = null;
        if (pointer is not null && ReferenceEquals(pointer.Captured, GraphCanvasSurface))
        {
            pointer.Capture(null);
        }
    }
}
