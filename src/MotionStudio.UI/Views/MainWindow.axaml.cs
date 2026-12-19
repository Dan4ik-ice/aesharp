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
    private bool _isSpacePanHeld;
    private MainWindowViewModel? _attachedViewModel;
    private ExportDialog? _activeExportDialog;
    private GridLength _savedLeftZoneWidth = new(3.5, GridUnitType.Star);
    private GridLength _savedRightWidth = new(2.5, GridUnitType.Star);
    private GridLength _savedTimelineHeight = new(42, GridUnitType.Star);
    private bool _hasAppliedInitialWorkspaceLayout;
    private bool _isLeftDrawerCurrentlyAppliedOpen;
    private bool _isToolRailCurrentlyAppliedVisible;
    private bool _isApplyingWorkspaceLayout;

    public MainWindow()
    {
        InitializeComponent();

        // Single authoritative Tunnel handler prevents Space from clicking focused buttons
        // and prevents Delete from executing twice via event bubbling or duplicate ListBox KeyBindings.
        AddHandler(KeyDownEvent, OnWindowPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnWindowPreviewKeyUp, RoutingStrategies.Tunnel);
        Deactivated += OnWindowDeactivated;

        LeftZoneSplitter.DragDelta += OnLeftZoneSplitterDragDelta;
        LeftZoneSplitter.DragCompleted += OnLeftZoneSplitterDragCompleted;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        _isSpacePanHeld = false;
        _suppressNextSpaceKeyUp = false;
        if (_attachedViewModel is not null)
        {
            _attachedViewModel.CompositionViewer.IsSpacePanHeld = false;
            _attachedViewModel.CompositionViewer.IsAltKeyHeld = false;
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_attachedViewModel is not null)
        {
            _attachedViewModel.WorkspaceLayoutChanged -= OnWorkspaceLayoutChanged;
            _attachedViewModel.WorkspaceLayoutResetRequested -= OnWorkspaceLayoutResetRequested;
            _attachedViewModel.KeyboardShortcutsRequested -= OnKeyboardShortcutsRequested;
            _attachedViewModel.AboutDialogRequested -= OnAboutDialogRequested;
            _attachedViewModel.ExportDialogRequested -= OnExportDialogRequested;
        }

        _attachedViewModel = DataContext as MainWindowViewModel;
        if (_attachedViewModel is not null)
        {
            _attachedViewModel.WorkspaceLayoutChanged += OnWorkspaceLayoutChanged;
            _attachedViewModel.WorkspaceLayoutResetRequested += OnWorkspaceLayoutResetRequested;
            _attachedViewModel.KeyboardShortcutsRequested += OnKeyboardShortcutsRequested;
            _attachedViewModel.AboutDialogRequested += OnAboutDialogRequested;
            _attachedViewModel.ExportDialogRequested += OnExportDialogRequested;
            ApplyWorkspaceGridLengths(_attachedViewModel, forceReset: false);
        }
    }

    private void OnWorkspaceLayoutChanged(object? sender, EventArgs e)
    {
        if (_attachedViewModel is not null)
        {
            ApplyWorkspaceGridLengths(_attachedViewModel, forceReset: false);
        }
    }

    private void OnWorkspaceLayoutResetRequested(object? sender, EventArgs e)
    {
        if (_attachedViewModel is not null)
        {
            ApplyWorkspaceGridLengths(_attachedViewModel, forceReset: true);
        }
    }

    private void OnLeftZoneSplitterDragDelta(object? sender, VectorEventArgs e)
    {
        CaptureUserLeftDrawerWidth(pinPixelWidth: false);
    }

    private void OnLeftZoneSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        CaptureUserLeftDrawerWidth(pinPixelWidth: true);
    }

    private void CaptureUserLeftDrawerWidth(bool pinPixelWidth)
    {
        if (_isApplyingWorkspaceLayout || _attachedViewModel is not { IsLeftDrawerOpen: true, IsToolRailVisible: true } vm)
        {
            return;
        }

        var actualWidth = LeftZoneGrid.Bounds.Width;
        if (actualWidth < MainWindowViewModel.LeftDrawerMinWidthPx)
        {
            var colW = TopWorkspaceGrid.ColumnDefinitions[0].Width;
            if (colW.IsAbsolute && colW.Value >= MainWindowViewModel.LeftDrawerMinWidthPx)
            {
                actualWidth = colW.Value;
            }
        }

        if (actualWidth < MainWindowViewModel.LeftDrawerMinWidthPx)
        {
            return;
        }

        vm.SetCustomLeftDrawerWidth(actualWidth);
        if (vm.CustomLeftDrawerWidthPx is { } savedPx)
        {
            _savedLeftZoneWidth = new GridLength(savedPx, GridUnitType.Pixel);
            if (pinPixelWidth)
            {
                _isApplyingWorkspaceLayout = true;
                try
                {
                    TopWorkspaceGrid.ColumnDefinitions[0].Width = _savedLeftZoneWidth;
                    TopWorkspaceGrid.ColumnDefinitions[2].Width = new GridLength(4, GridUnitType.Star);
                }
                finally
                {
                    _isApplyingWorkspaceLayout = false;
                }
            }
        }
    }

    private async void OnKeyboardShortcutsRequested(object? sender, EventArgs e)
    {
        var dialog = new KeyboardShortcutsDialog();
        await dialog.ShowDialog(this);
    }

    private async void OnAboutDialogRequested(object? sender, EventArgs e)
    {
        var dialog = new AboutDialog();
        await dialog.ShowDialog(this);
    }

    private void OnExportDialogRequested(object? sender, EventArgs e)
    {
        if (_attachedViewModel?.ExportDialog is null)
        {
            return;
        }

        if (_activeExportDialog is not null)
        {
            _activeExportDialog.Activate();
            return;
        }

        _activeExportDialog = new ExportDialog
        {
            DataContext = _attachedViewModel.ExportDialog
        };
        _activeExportDialog.Closed += (_, _) => _activeExportDialog = null;
        _activeExportDialog.Show(this);
    }

    private void ApplyWorkspaceGridLengths(MainWindowViewModel vm, bool forceReset)
    {
        _isApplyingWorkspaceLayout = true;
        try
        {
            if (forceReset)
            {
                _savedLeftZoneWidth = new GridLength(3.5, GridUnitType.Star);
                _savedRightWidth = new GridLength(2.5, GridUnitType.Star);
                _savedTimelineHeight = new GridLength(42, GridUnitType.Star);
            }

            // Col 0: Left Zone (Icon-only Rail + Collapsible Media/Effects/Text/Shapes/AI Drawer) ~35% (MinWidth 340)
            var leftZoneCol = TopWorkspaceGrid.ColumnDefinitions[0];
            if (!vm.IsToolRailVisible)
            {
                if (_isLeftDrawerCurrentlyAppliedOpen)
                {
                    SnapshotLeftZoneWidthForCollapse(vm, leftZoneCol);
                }
                leftZoneCol.MinWidth = 0;
                leftZoneCol.Width = new GridLength(0);
            }
            else if (vm.IsLeftDrawerOpen)
            {
                leftZoneCol.MinWidth = MainWindowViewModel.LeftDrawerMinWidthPx;
                // Only assign width on initial attach, explicit reset, or expanding from collapsed/fullscreen.
                // Never overwrite the user's current manually-resized width when already expanded!
                if (!_hasAppliedInitialWorkspaceLayout || forceReset || !_isLeftDrawerCurrentlyAppliedOpen || !_isToolRailCurrentlyAppliedVisible)
                {
                    if (vm.CustomLeftDrawerWidthPx is { } customPx && customPx >= MainWindowViewModel.LeftDrawerMinWidthPx)
                    {
                        _savedLeftZoneWidth = new GridLength(customPx, GridUnitType.Pixel);
                        leftZoneCol.Width = _savedLeftZoneWidth;
                    }
                    else
                    {
                        leftZoneCol.Width = _savedLeftZoneWidth.Value > 0
                            ? _savedLeftZoneWidth
                            : new GridLength(3.5, GridUnitType.Star);
                    }
                }
            }
            else
            {
                if (_isLeftDrawerCurrentlyAppliedOpen)
                {
                    SnapshotLeftZoneWidthForCollapse(vm, leftZoneCol);
                }
                // Keep the narrow icon-only rail visible (48px + 8px margin) while giving remaining space to Player
                leftZoneCol.MinWidth = 56;
                leftZoneCol.Width = new GridLength(56);
            }

            _hasAppliedInitialWorkspaceLayout = true;
            _isToolRailCurrentlyAppliedVisible = vm.IsToolRailVisible;
            _isLeftDrawerCurrentlyAppliedOpen = vm.IsToolRailVisible && vm.IsLeftDrawerOpen;

            // Col 2: Center Player (~40% star)
            var centerCol = TopWorkspaceGrid.ColumnDefinitions[2];
            centerCol.MinWidth = 320;
            if (forceReset || !centerCol.Width.IsStar || centerCol.Width.Value <= 0)
            {
                centerCol.Width = new GridLength(4, GridUnitType.Star);
            }

            // Col 4: Right Properties / Inspector ~25% (MinWidth 260)
            var rightCol = TopWorkspaceGrid.ColumnDefinitions[4];
            if (vm.IsPropertiesPanelVisible)
            {
                rightCol.MinWidth = 260;
                if (forceReset || rightCol.Width.Value <= 0)
                {
                    rightCol.Width = _savedRightWidth.Value > 0
                        ? _savedRightWidth
                        : new GridLength(2.5, GridUnitType.Star);
                }
            }
            else
            {
                if (rightCol.Width.Value > 0 && (rightCol.Width.IsStar || rightCol.Width.Value >= 220))
                {
                    _savedRightWidth = rightCol.Width;
                }
                rightCol.MinWidth = 0;
                rightCol.Width = new GridLength(0);
            }

            // Bottom Timeline Row (~42% of window height; ~52% in Animation preset)
            var topRow = WorkspaceRootGrid.RowDefinitions[0];
            var timelineRow = WorkspaceRootGrid.RowDefinitions[2];
            if (vm.IsTimelinePanelVisible)
            {
                timelineRow.MinHeight = 200;
                if (vm.ActiveWorkspacePreset == "Animation")
                {
                    topRow.Height = new GridLength(48, GridUnitType.Star);
                    timelineRow.Height = new GridLength(52, GridUnitType.Star);
                }
                else
                {
                    topRow.Height = new GridLength(58, GridUnitType.Star);
                    timelineRow.Height = _savedTimelineHeight.Value > 0
                        ? _savedTimelineHeight
                        : new GridLength(42, GridUnitType.Star);
                }
            }
            else
            {
                if (timelineRow.Height.Value > 0 && (timelineRow.Height.IsStar || timelineRow.Height.Value >= 180))
                {
                    _savedTimelineHeight = timelineRow.Height;
                }
                topRow.Height = new GridLength(1, GridUnitType.Star);
                timelineRow.MinHeight = 0;
                timelineRow.Height = new GridLength(0);
            }
        }
        finally
        {
            _isApplyingWorkspaceLayout = false;
        }
    }

    private void SnapshotLeftZoneWidthForCollapse(MainWindowViewModel vm, ColumnDefinition leftZoneCol)
    {
        if (vm.CustomLeftDrawerWidthPx is { } customPx && customPx >= MainWindowViewModel.LeftDrawerMinWidthPx)
        {
            _savedLeftZoneWidth = new GridLength(customPx, GridUnitType.Pixel);
            return;
        }

        if (leftZoneCol.Width.IsAbsolute && leftZoneCol.Width.Value >= MainWindowViewModel.LeftDrawerMinWidthPx)
        {
            _savedLeftZoneWidth = leftZoneCol.Width;
        }
        else if (leftZoneCol.Width.IsStar && leftZoneCol.Width.Value > 0)
        {
            _savedLeftZoneWidth = leftZoneCol.Width;
        }
    }

    private void OnWindowPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (e.Key is Key.LeftAlt or Key.RightAlt)
        {
            vm.CompositionViewer.IsAltKeyHeld = true;
            return;
        }

        var focused = FocusManager?.GetFocusedElement();
        var isEditingText = IsTextEditingElement(focused) || IsTextEditingElement(e.Source);

        // Spacebar: quick tap toggles playback on KeyUp; holding Spacebar + Left-Drag temporarily pans from any tool.
        if (!isEditingText && e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None)
        {
            if (!_isSpacePanHeld)
            {
                _isSpacePanHeld = true;
                _suppressNextSpaceKeyUp = true;
                vm.CompositionViewer.IsSpacePanHeld = true;
            }
            e.Handled = true;
            return;
        }

        if (TryProcessEditorShortcut(vm, e.Key, e.KeyModifiers, isEditingText, out var suppressSpaceUp))
        {
            if (suppressSpaceUp)
            {
                _suppressNextSpaceKeyUp = true;
            }
            e.Handled = true;
        }
    }

    public static bool TryProcessEditorShortcut(
        MainWindowViewModel vm,
        Key key,
        KeyModifiers modifiers,
        bool isTextEditing,
        out bool suppressNextSpaceKeyUp)
    {
        suppressNextSpaceKeyUp = false;
        if (isTextEditing)
        {
            return false;
        }

        if (modifiers == KeyModifiers.Control)
        {
            switch (key)
            {
                case Key.Z:
                    if (vm.UndoCommand.CanExecute(null))
                    {
                        vm.UndoCommand.Execute(null);
                    }
                    return true;

                case Key.Y:
                    if (vm.RedoCommand.CanExecute(null))
                    {
                        vm.RedoCommand.Execute(null);
                    }
                    return true;

                case Key.D:
                    vm.DuplicateLayerCommand.Execute(null);
                    return true;
            }

            return false;
        }

        if (modifiers == (KeyModifiers.Control | KeyModifiers.Shift) && key == Key.Z)
        {
            if (vm.RedoCommand.CanExecute(null))
            {
                vm.RedoCommand.Execute(null);
            }
            return true;
        }

        if (modifiers != KeyModifiers.None)
        {
            return false;
        }

        switch (key)
        {
            case Key.Space:
                suppressNextSpaceKeyUp = true;
                vm.TogglePlaybackCommand.Execute(null);
                return true;

            case Key.Delete:
                vm.DeleteLayerCommand.Execute(null);
                return true;

            case Key.Escape when vm.IsFullScreenPreview:
                vm.ExitFullScreenPreview();
                return true;

            case Key.Escape when vm.CropTool.IsCropModeActive:
                vm.CropTool.CancelCropEditCommand.Execute(null);
                return true;

            case Key.Enter when vm.CropTool.IsCropModeActive:
                vm.CropTool.ApplyCropCommand.Execute(null);
                return true;

            case Key.Left:
                vm.TimelinePanel.PreviousFrameCommand.Execute(null);
                return true;

            case Key.Right:
                vm.TimelinePanel.NextFrameCommand.Execute(null);
                return true;

            case Key.Home:
                vm.TimelinePanel.FirstFrameCommand.Execute(null);
                return true;

            case Key.End:
                vm.TimelinePanel.LastFrameCommand.Execute(null);
                return true;

            case Key.V:
                return vm.SelectToolByShortcut("V");
            case Key.H:
                return vm.SelectToolByShortcut("H");
            case Key.Z:
                return vm.SelectToolByShortcut("Z");
            case Key.C:
                return vm.SelectToolByShortcut("C");
            case Key.S:
                vm.SplitLayerAtPlayheadCommand.Execute(null);
                return true;
            case Key.W:
                return vm.SelectToolByShortcut("W");
            case Key.Y:
                return vm.SelectToolByShortcut("Y");
            case Key.Q:
                return vm.SelectToolByShortcut("Q");
            case Key.T:
                return vm.SelectToolByShortcut("T");
            default:
                return false;
        }
    }

    private void OnWindowPreviewKeyUp(object? sender, KeyEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && e.Key is Key.LeftAlt or Key.RightAlt)
        {
            vm.CompositionViewer.IsAltKeyHeld = false;
            return;
        }

        if (e.Key == Key.Space && (_isSpacePanHeld || _suppressNextSpaceKeyUp))
        {
            var shouldTogglePlay = false;
            if (_isSpacePanHeld && DataContext is MainWindowViewModel activeVm)
            {
                shouldTogglePlay = !activeVm.CompositionViewer.DidPanDuringSpaceHold;
                activeVm.CompositionViewer.IsSpacePanHeld = false;
            }

            _isSpacePanHeld = false;
            _suppressNextSpaceKeyUp = false;

            if (shouldTogglePlay && DataContext is MainWindowViewModel playVm)
            {
                playVm.TogglePlaybackCommand.Execute(null);
            }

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
