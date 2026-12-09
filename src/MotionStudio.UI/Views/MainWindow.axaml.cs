using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MotionStudio.UI.ViewModels;

namespace MotionStudio.UI.Views;

public partial class MainWindow : Window
{
    private bool _suppressNextSpaceKeyUp;

    public MainWindow()
    {
        InitializeComponent();

        // Single authoritative Tunnel handler prevents Space from clicking focused buttons
        // and prevents Delete from executing twice via event bubbling or duplicate ListBox KeyBindings.
        AddHandler(KeyDownEvent, OnWindowPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnWindowPreviewKeyUp, RoutingStrategies.Tunnel);
    }

    private void OnWindowPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (e.Key is not (Key.Space or Key.Delete))
        {
            return;
        }

        var focused = FocusManager?.GetFocusedElement();
        if (IsTextEditingElement(focused) || IsTextEditingElement(e.Source))
        {
            return;
        }

        if (e.Key == Key.Space)
        {
            _suppressNextSpaceKeyUp = true;
            vm.TogglePlaybackCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Delete)
        {
            vm.DeleteLayerCommand.Execute(null);
            e.Handled = true;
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
