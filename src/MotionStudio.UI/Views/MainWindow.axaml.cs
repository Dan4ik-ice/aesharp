using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MotionStudio.UI.ViewModels;
using MotionStudio.UI.Views.Dialogs;

namespace MotionStudio.UI.Views;

public partial class MainWindow : Window
{
    private bool _suppressNextSpaceKeyUp;
    private MainWindowViewModel? _attachedViewModel;
    private GridLength _savedLeftDrawerWidth = new(286);
    private GridLength _savedRightWidth = new(324);
    private GridLength _savedTimelineHeight = new(286);

    public MainWindow()
    {
        InitializeComponent();

        // Single authoritative Tunnel handler prevents Space from clicking focused buttons
        // and prevents Delete from executing twice via event bubbling or duplicate ListBox KeyBindings.
        AddHandler(KeyDownEvent, OnWindowPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnWindowPreviewKeyUp, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_attachedViewModel is not null)
        {
            _attachedViewModel.WorkspaceLayoutChanged -= OnWorkspaceLayoutChanged;
            _attachedViewModel.KeyboardShortcutsRequested -= OnKeyboardShortcutsRequested;
        }

        _attachedViewModel = DataContext as MainWindowViewModel;
        if (_attachedViewModel is not null)
        {
            _attachedViewModel.WorkspaceLayoutChanged += OnWorkspaceLayoutChanged;
            _attachedViewModel.KeyboardShortcutsRequested += OnKeyboardShortcutsRequested;
            ApplyWorkspaceGridLengths(_attachedViewModel);
        }
    }

    private void OnWorkspaceLayoutChanged(object? sender, EventArgs e)
    {
        if (_attachedViewModel is not null)
        {
            ApplyWorkspaceGridLengths(_attachedViewModel);
        }
    }

    private async void OnKeyboardShortcutsRequested(object? sender, EventArgs e)
    {
        var dialog = new KeyboardShortcutsDialog();
        await dialog.ShowDialog(this);
    }

    private void ApplyWorkspaceGridLengths(MainWindowViewModel vm)
    {
        // Col 0: Narrow Vertical Tool Rail
        var railCol = TopWorkspaceGrid.ColumnDefinitions[0];
        railCol.Width = vm.IsToolRailVisible ? new GridLength(48) : new GridLength(0);

        // Col 1: Collapsible Left Drawer (Media / Effects / Tools)
        var leftDrawerCol = TopWorkspaceGrid.ColumnDefinitions[1];
        if (vm.IsLeftDrawerOpen)
        {
            leftDrawerCol.MinWidth = 220;
            leftDrawerCol.Width = _savedLeftDrawerWidth.Value >= 200 ? _savedLeftDrawerWidth : new GridLength(286);
        }
        else
        {
            if (leftDrawerCol.Width.IsAbsolute && leftDrawerCol.Width.Value >= 200)
            {
                _savedLeftDrawerWidth = leftDrawerCol.Width;
            }
            leftDrawerCol.MinWidth = 0;
            leftDrawerCol.Width = new GridLength(0);
        }

        // Col 5: Dedicated Full-Height Right Properties Panel
        var rightCol = TopWorkspaceGrid.ColumnDefinitions[5];
        if (vm.IsPropertiesPanelVisible)
        {
            rightCol.MinWidth = 260;
            rightCol.Width = _savedRightWidth.Value >= 220 ? _savedRightWidth : new GridLength(324);
        }
        else
        {
            if (rightCol.Width.IsAbsolute && rightCol.Width.Value >= 220)
            {
                _savedRightWidth = rightCol.Width;
            }
            rightCol.MinWidth = 0;
            rightCol.Width = new GridLength(0);
        }

        // Bottom Timeline Row
        var timelineRow = WorkspaceRootGrid.RowDefinitions[2];
        if (vm.IsTimelinePanelVisible)
        {
            timelineRow.MinHeight = 180;
            timelineRow.Height = vm.ActiveWorkspacePreset == "Animation"
                ? new GridLength(360)
                : (_savedTimelineHeight.Value >= 180 ? _savedTimelineHeight : new GridLength(286));
        }
        else
        {
            if (timelineRow.Height.IsAbsolute && timelineRow.Height.Value >= 180)
            {
                _savedTimelineHeight = timelineRow.Height;
            }
            timelineRow.MinHeight = 0;
            timelineRow.Height = new GridLength(0);
        }
    }

    private void OnWindowPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var focused = FocusManager?.GetFocusedElement();
        if (IsTextEditingElement(focused) || IsTextEditingElement(e.Source))
        {
            return;
        }

        if (e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
                _suppressNextSpaceKeyUp = true;
                vm.TogglePlaybackCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.Delete:
                vm.DeleteLayerCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.Escape when vm.IsFullScreenPreview:
                vm.ExitFullScreenPreview();
                e.Handled = true;
                return;

            case Key.Escape when vm.CropTool.IsCropModeActive:
                vm.CropTool.CancelCropEditCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.Enter when vm.CropTool.IsCropModeActive:
                vm.CropTool.ApplyCropCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.Left:
                vm.TimelinePanel.PreviousFrameCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.Right:
                vm.TimelinePanel.NextFrameCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.Home:
                vm.TimelinePanel.FirstFrameCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.End:
                vm.TimelinePanel.LastFrameCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.V:
                if (vm.SelectToolByShortcut("V")) e.Handled = true;
                return;
            case Key.H:
                if (vm.SelectToolByShortcut("H")) e.Handled = true;
                return;
            case Key.Z:
                if (vm.SelectToolByShortcut("Z")) e.Handled = true;
                return;
            case Key.W:
                if (vm.SelectToolByShortcut("W")) e.Handled = true;
                return;
            case Key.Y:
                if (vm.SelectToolByShortcut("Y")) e.Handled = true;
                return;
            case Key.G:
                if (vm.SelectToolByShortcut("G")) e.Handled = true;
                return;
            case Key.Q:
                if (vm.SelectToolByShortcut("Q")) e.Handled = true;
                return;
            case Key.T:
                if (vm.SelectToolByShortcut("T")) e.Handled = true;
                return;
        }
    }

    private void OnWindowPreviewKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && _suppressNextSpaceKeyUp)
        {
            _suppressNextSpaceKeyUp = false;
            e.Handled = true;
        }
    }

    public static bool IsTextEditingElement(object? element)
    {
        if (element is null)
        {
            return false;
        }

        if (element is Visual visual)
        {
            var current = visual;
            while (current is not null)
            {
                if (current is TextBox or NumericUpDown or MaskedTextBox or AutoCompleteBox)
                {
                    return true;
                }

                if (current is ComboBox { IsDropDownOpen: true })
                {
                    return true;
                }

                current = current.GetVisualParent();
            }
        }

        return element is TextBox or NumericUpDown or MaskedTextBox or AutoCompleteBox;
    }
}
