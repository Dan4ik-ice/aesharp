using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MotionStudio.UI.Models;
using MotionStudio.UI.ViewModels;

namespace MotionStudio.UI.Views.Panels;

public partial class EffectsPanelView : UserControl
{
    public const string EffectTypeIdDragFormat = "MotionStudio.EffectTypeId";

    private Point? _dragStartPoint;
    private EffectCatalogItem? _dragCandidate;
    private bool _isDraggingEffect;

    public EffectsPanelView()
    {
        InitializeComponent();
    }

    private void OnEffectRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: EffectCatalogItem item } &&
            DataContext is EffectsPanelViewModel vm)
        {
            vm.ApplyEffectCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnEffectRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: EffectCatalogItem item } control &&
            e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
        {
            _dragStartPoint = e.GetPosition(this);
            _dragCandidate = item;
            _isDraggingEffect = false;
        }
    }

    private async void OnEffectRowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isDraggingEffect || _dragCandidate is null || !_dragStartPoint.HasValue)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragStartPoint = null;
            _dragCandidate = null;
            return;
        }

        var delta = e.GetPosition(this) - _dragStartPoint.Value;
        if (Math.Abs(delta.X) < 6.0 && Math.Abs(delta.Y) < 6.0)
        {
            return;
        }

        var candidate = _dragCandidate;
        _isDraggingEffect = true;
        _dragStartPoint = null;
        _dragCandidate = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(candidate.TypeId))
            {
                // Pure string payload guarantees Win32 OLE DragDrop compatibility without BinaryFormatter.
                var data = new DataObject();
                data.Set(EffectTypeIdDragFormat, candidate.TypeId);
                await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
            }
        }
        catch
        {
            // Ignore cancelled OLE drag operation
        }
        finally
        {
            _isDraggingEffect = false;
        }
    }

    private void OnEffectRowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragStartPoint = null;
        _dragCandidate = null;
    }
}
