using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MotionStudio.UI.Models;
using MotionStudio.UI.ViewModels;

namespace MotionStudio.UI.Views.Panels;

public partial class ProjectPanelView : UserControl
{
    // Win32 OLE DragDrop on .NET 10 must only carry string/byte[]/Stream values — passing arbitrary CLR objects
    // causes Avalonia.Win32.DataObject.SerializeObject to call BinaryFormatter.Serialize (PlatformNotSupportedException).
    public const string ProjectItemIdDragFormat = "MotionStudio.ProjectItemId";

    private const double DragStartThresholdPixels = 4.0;

    private Point _dragStartPoint;
    private ProjectItemNode? _pressedNode;
    private bool _dragStarted;

    public ProjectPanelView()
    {
        InitializeComponent();

        AddHandler(DragDrop.DragOverEvent, OnPanelDragOver);
        AddHandler(DragDrop.DropEvent, OnPanelDrop);

        ItemsTreeView.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        ItemsTreeView.AddHandler(PointerMovedEvent, OnTreePointerMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        ItemsTreeView.AddHandler(PointerReleasedEvent, OnTreePointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        ItemsTreeView.AddHandler(PointerCaptureLostEvent, OnTreePointerCaptureLost, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ResetDragState(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnPanelDragOver(object? sender, DragEventArgs e)
    {
        if (e.Data.Contains(DataFormats.Files))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void OnPanelDrop(object? sender, DragEventArgs e)
    {
        try
        {
            if (DataContext is not ProjectPanelViewModel vm || !e.Data.Contains(DataFormats.Files))
            {
                return;
            }

            var files = e.Data.GetFiles();
            if (files is null)
            {
                return;
            }

            var paths = files
                .Select(f => f.Path.LocalPath)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            if (paths.Count > 0)
            {
                e.Handled = true;
                await vm.ImportFilesAsync(paths);
            }
        }
        catch (Exception ex)
        {
            MotionStudio.Media.MediaDiagnosticsLogger.Shared.LogError("ProjectPanelDrop", "Unhandled exception during file drop.", ex);
        }
    }

    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Route != RoutingStrategies.Tunnel)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        // Let inline rename TextBox and TreeViewItem expand/collapse ToggleButton work normally
        if (IsInteractiveSubControl(e.Source as Visual))
        {
            ResetDragState(null);
            return;
        }

        var node = FindProjectItemNode(e.Source as Visual);
        if (node is null)
        {
            ResetDragState(null);
            return;
        }

        _pressedNode = node;
        _dragStartPoint = point.Position;
        _dragStarted = false;

        // Capture on ItemsTreeView during the pre-drag threshold so upward/fast movement out of a 22px row never drops PointerMoved
        if (node.CanDrag)
        {
            e.Pointer.Capture(ItemsTreeView);
        }
    }

    private async void OnTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Route != RoutingStrategies.Tunnel || _pressedNode is null || _dragStarted)
        {
            return;
        }

        var current = e.GetCurrentPoint(this);
        if (!current.Properties.IsLeftButtonPressed)
        {
            ResetDragState(e.Pointer);
            return;
        }

        var delta = current.Position - _dragStartPoint;
        var distanceSq = (delta.X * delta.X) + (delta.Y * delta.Y);
        if (distanceSq < DragStartThresholdPixels * DragStartThresholdPixels)
        {
            return;
        }

        if (!_pressedNode.CanDrag)
        {
            ResetDragState(e.Pointer);
            return;
        }

        var node = _pressedNode;
        _dragStarted = true;
        _pressedNode = null;

        // Release Avalonia pointer capture BEFORE starting native OLE DoDragDrop so Windows drag loop owns mouse capture cleanly
        if (ReferenceEquals(e.Pointer.Captured, ItemsTreeView))
        {
            e.Pointer.Capture(null);
        }

        try
        {
            var data = new DataObject();
            data.Set(ProjectItemIdDragFormat, node.ItemId.ToString("D"));
            await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            MotionStudio.Media.MediaDiagnosticsLogger.Shared.LogError("ProjectPanelDrag", "Exception during DragDrop.DoDragDrop.", ex);
        }
        finally
        {
            ResetDragState(null);
        }
    }

    private void OnTreePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Route != RoutingStrategies.Tunnel)
        {
            return;
        }

        if (_pressedNode is not null && !_dragStarted && DataContext is ProjectPanelViewModel vm)
        {
            var node = _pressedNode;
            ResetDragState(e.Pointer);
            vm.ActivateItemCommand.Execute(node);
            return;
        }

        ResetDragState(e.Pointer);
    }

    private void OnTreePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_dragStarted)
        {
            _pressedNode = null;
        }
    }

    private void ResetDragState(IPointer? pointer)
    {
        _pressedNode = null;
        _dragStarted = false;
        if (pointer is not null && ReferenceEquals(pointer.Captured, ItemsTreeView))
        {
            pointer.Capture(null);
        }
    }

    private static bool IsInteractiveSubControl(Visual? source)
    {
        var current = source;
        while (current is not null && current is not TreeViewItem && current is not TreeView)
        {
            if (current is TextBox or ToggleButton)
            {
                return true;
            }
            current = current.GetVisualParent();
        }
        return false;
    }

    private static ProjectItemNode? FindProjectItemNode(Visual? source)
    {
        var current = source;
        while (current is not null && current is not TreeView)
        {
            if (current is StyledElement { DataContext: ProjectItemNode node })
            {
                return node;
            }
            current = current.GetVisualParent();
        }
        return null;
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
        if (sender is not Control { DataContext: ProjectItemNode item } || DataContext is not ProjectPanelViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            vm.CommitRenameItemCommand.Execute(item);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.CancelRenameItemCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnRenameBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ProjectItemNode item } &&
            item.IsRenaming &&
            DataContext is ProjectPanelViewModel vm)
        {
            vm.CommitRenameItemCommand.Execute(item);
        }
    }
}
