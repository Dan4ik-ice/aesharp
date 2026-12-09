using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using MotionStudio.UI.Models;
using MotionStudio.UI.ViewModels;

namespace MotionStudio.UI.Views.Panels;

public partial class PropertiesPanelView : UserControl
{
    public const string AppliedEffectIdDragFormat = "MotionStudio.AppliedEffectId";

    private Point? _dragStartPoint;
    private Guid? _dragCandidateEffectId;
    private bool _isDraggingEffect;

    public PropertiesPanelView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnPanelDragOver);
        AddHandler(DragDrop.DropEvent, OnPanelDrop);
    }

    private void OnEffectHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Do not start a card drag if the user clicked an interactive button/toggle inside the header
        if (e.Source is Visual src)
        {
            var curr = src;
            while (curr is not null && !ReferenceEquals(curr, sender))
            {
                if (curr is Button)
                {
                    return;
                }
                curr = curr.GetVisualParent();
            }
        }

        if (sender is Control { DataContext: AppliedEffectItem effectItem } control &&
            e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
        {
            _dragStartPoint = e.GetPosition(this);
            _dragCandidateEffectId = effectItem.EffectId;
            _isDraggingEffect = false;
        }
    }

    private async void OnEffectCardPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isDraggingEffect || !_dragCandidateEffectId.HasValue || !_dragStartPoint.HasValue)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragStartPoint = null;
            _dragCandidateEffectId = null;
            return;
        }

        var delta = e.GetPosition(this) - _dragStartPoint.Value;
        if (Math.Abs(delta.X) < 5.0 && Math.Abs(delta.Y) < 5.0)
        {
            return;
        }

        var draggedId = _dragCandidateEffectId.Value;
        _isDraggingEffect = true;
        _dragStartPoint = null;
        _dragCandidateEffectId = null;

        try
        {
            // Pure string payload avoids BinaryFormatter on Win32 OLE DragDrop.
            var data = new DataObject();
            data.Set(AppliedEffectIdDragFormat, draggedId.ToString("D"));
            await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
        }
        catch
        {
            // Ignore cancelled drag
        }
        finally
        {
            _isDraggingEffect = false;
        }
    }

    private void OnEffectCardPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragStartPoint = null;
        _dragCandidateEffectId = null;
    }

    private void OnPanelDragOver(object? sender, DragEventArgs e)
    {
        if (DataContext is not PropertiesPanelViewModel vm || !vm.CanEditSelectedLayer)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.Contains(AppliedEffectIdDragFormat))
        {
            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
            return;
        }

        if (e.Data.Contains(EffectsPanelView.EffectTypeIdDragFormat))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            return;
        }

        e.DragEffects = DragDropEffects.None;
    }

    private void OnPanelDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not PropertiesPanelViewModel vm || !vm.CanEditSelectedLayer)
        {
            return;
        }

        if (e.Data.Contains(AppliedEffectIdDragFormat) &&
            e.Data.Get(AppliedEffectIdDragFormat) is string draggedIdText &&
            Guid.TryParse(draggedIdText, out var draggedEffectId))
        {
            var targetEffect = FindTargetEffectFromVisual(e.Source as Visual);
            if (targetEffect is not null && targetEffect.EffectId != draggedEffectId)
            {
                vm.ReorderAppliedEffect(draggedEffectId, targetEffect.EffectId);
                e.Handled = true;
            }
            return;
        }

        if (e.Data.Contains(EffectsPanelView.EffectTypeIdDragFormat) &&
            e.Data.Get(EffectsPanelView.EffectTypeIdDragFormat) is string effectTypeId)
        {
            if (vm.ApplyEffectByTypeId(effectTypeId))
            {
                e.Handled = true;
            }
        }
    }

    private static AppliedEffectItem? FindTargetEffectFromVisual(Visual? visual)
    {
        var current = visual;
        while (current is not null)
        {
            if (current is StyledElement { DataContext: AppliedEffectItem item })
            {
                return item;
            }
            current = current.GetVisualParent();
        }
        return null;
    }
}
