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
    private Control? _pressedHostControl;
    private bool _dragStarted;

    public ProjectPanelView()
    {
        InitializeComponent();

        AddHandler(DragDrop.DragEnterEvent, OnPanelDragOver);
        AddHandler(DragDrop.DragOverEvent, OnPanelDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnPanelDragLeave);
        AddHandler(DragDrop.DropEvent, OnPanelDrop);

        AttachDragHandlers(MediaGridList);
        AttachDragHandlers(MediaListView);
        AttachDragHandlers(GeneratedAssetsList);
    }

    private void AttachDragHandlers(Control host)
    {
        host.AddHandler(PointerPressedEvent, OnItemsPointerPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        host.AddHandler(PointerMovedEvent, OnItemsPointerMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        host.AddHandler(PointerReleasedEvent, OnItemsPointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        host.AddHandler(PointerCaptureLostEvent, OnItemsPointerCaptureLost, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ResetDragState(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnMediaSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox listBox || DataContext is not ProjectPanelViewModel vm)
        {
            return;
        }

        var selected = listBox.SelectedItems?
            .OfType<ProjectItemNode>()
            .ToList() ?? [];

        vm.UpdateSelectedMediaItems(selected);
    }

    private void OnCompositionCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: ProjectItemNode node } control &&
            e.GetCurrentPoint(control).Properties.IsLeftButtonPressed &&
            !IsInteractiveSubControl(e.Source as Visual) &&
            DataContext is ProjectPanelViewModel vm)
        {
            vm.ActivateItemCommand.Execute(node);
        }
    }

    private void OnPanelDragOver(object? sender, DragEventArgs e)
    {
        if (e.Data.Contains(DataFormats.Files))
        {
            e.DragEffects = DragDropEffects.Copy;
            FileDropOverlay.IsVisible = true;
            e.Handled = true;
        }
    }

    private void OnPanelDragLeave(object? sender, DragEventArgs e)
    {
        FileDropOverlay.IsVisible = false;
    }

    private async void OnPanelDrop(object? sender, DragEventArgs e)
    {
        FileDropOverlay.IsVisible = false;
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
            MotionStudio.Media.MediaDiagnosticsLogger.Shared.LogError("MediaLibraryDrop", "Unhandled exception during file drop.", ex);
        }
    }

    private void OnItemsPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Route != RoutingStrategies.Tunnel || sender is not Control host)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (IsInteractiveSubControl(e.Source as Visual))
        {
            ResetDragState(null);
            return;
        }

        var node = FindProjectItemNode(e.Source as Visual, host);
        if (node is null)
        {
            ResetDragState(null);
            return;
        }

        _pressedNode = node;
        _pressedHostControl = host;
        _dragStartPoint = point.Position;
        _dragStarted = false;
    }

    private async void OnItemsPointerMoved(object? sender, PointerEventArgs e)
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

        if (_pressedHostControl is not null && ReferenceEquals(e.Pointer.Captured, _pressedHostControl))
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
            MotionStudio.Media.MediaDiagnosticsLogger.Shared.LogError("MediaLibraryDrag", "Exception during DragDrop.DoDragDrop.", ex);
        }
        finally
        {
            ResetDragState(null);
        }
    }

    private void OnItemsPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Route != RoutingStrategies.Tunnel)
        {
            return;
        }

        ResetDragState(e.Pointer);
    }

    private void OnItemsPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_dragStarted)
        {
            _pressedNode = null;
        }
    }

    private void ResetDragState(IPointer? pointer)
    {
        var host = _pressedHostControl;
        _pressedNode = null;
        _pressedHostControl = null;
        _dragStarted = false;
        if (pointer is not null && host is not null && ReferenceEquals(pointer.Captured, host))
        {
            pointer.Capture(null);
        }
    }

    private static bool IsInteractiveSubControl(Visual? source)
    {
        var current = source;
        while (current is not null && current is not ListBoxItem && current is not ListBox)
        {
            if (current is TextBox or Button or ToggleButton)
            {
                return true;
            }
            current = current.GetVisualParent();
        }
        return false;
    }

    private static ProjectItemNode? FindProjectItemNode(Visual? source, Control host)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, host))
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
