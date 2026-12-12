using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MotionStudio.UI.Views.Dialogs;

public partial class KeyboardShortcutsDialog : Window
{
    public KeyboardShortcutsDialog()
    {
        InitializeComponent();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
        => Close();
}
