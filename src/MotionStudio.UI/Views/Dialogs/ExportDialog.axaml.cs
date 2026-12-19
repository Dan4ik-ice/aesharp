using Avalonia.Controls;
using MotionStudio.UI.ViewModels;

namespace MotionStudio.UI.Views.Dialogs;

/// <summary>
/// Non-modal Export &amp; Render Queue window. Rendering runs in the background, so the
/// user can keep editing while jobs process; closing the window never cancels the queue.
/// </summary>
public partial class ExportDialog : Window
{
    public ExportDialog()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is ExportDialogViewModel vm)
        {
            vm.DialogOwner = this;
            vm.RefreshCompositionsFromSession();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is ExportDialogViewModel vm && ReferenceEquals(vm.DialogOwner, this))
        {
            vm.DialogOwner = null;
        }

        base.OnClosed(e);
    }
}
