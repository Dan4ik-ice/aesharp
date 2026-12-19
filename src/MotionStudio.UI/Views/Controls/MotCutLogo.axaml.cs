using Avalonia;
using Avalonia.Controls;

namespace MotionStudio.UI.Views.Controls;

public partial class MotCutLogo : UserControl
{
    public static readonly StyledProperty<double> WordmarkFontSizeProperty =
        AvaloniaProperty.Register<MotCutLogo, double>(nameof(WordmarkFontSize), 16.0);

    public static readonly StyledProperty<double> DotSizeProperty =
        AvaloniaProperty.Register<MotCutLogo, double>(nameof(DotSize), 6.5);

    public static readonly StyledProperty<double> DotSpacingProperty =
        AvaloniaProperty.Register<MotCutLogo, double>(nameof(DotSpacing), 4.0);

    public static readonly StyledProperty<double> WordmarkToDotsSpacingProperty =
        AvaloniaProperty.Register<MotCutLogo, double>(nameof(WordmarkToDotsSpacing), 7.0);

    public double WordmarkFontSize
    {
        get => GetValue(WordmarkFontSizeProperty);
        set => SetValue(WordmarkFontSizeProperty, value);
    }

    public double DotSize
    {
        get => GetValue(DotSizeProperty);
        set => SetValue(DotSizeProperty, value);
    }

    public double DotSpacing
    {
        get => GetValue(DotSpacingProperty);
        set => SetValue(DotSpacingProperty, value);
    }

    public double WordmarkToDotsSpacing
    {
        get => GetValue(WordmarkToDotsSpacingProperty);
        set => SetValue(WordmarkToDotsSpacingProperty, value);
    }

    public MotCutLogo()
    {
        InitializeComponent();
    }
}
