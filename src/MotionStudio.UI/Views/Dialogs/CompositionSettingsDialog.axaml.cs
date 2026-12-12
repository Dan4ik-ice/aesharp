using Avalonia.Controls;
using Avalonia.Interactivity;
using MotionStudio.Domain;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.Views.Dialogs;

public partial class CompositionSettingsDialog : Window
{
    public CompositionSettingsDialog()
    {
        InitializeComponent();
    }

    public CompositionSettingsDialog(string title, CompositionSettingsInput initialValues)
        : this()
    {
        Title = title;
        DialogHeading.Text = title;
        NameBox.Text = initialValues.Name;
        WidthBox.Value = initialValues.Width;
        HeightBox.Value = initialValues.Height;
        FrameRateBox.Value = (decimal)initialValues.FrameRate;
        DurationBox.Value = (decimal)initialValues.DurationSeconds;
    }

    private void OnPreset1080pClick(object? sender, RoutedEventArgs e)
    {
        WidthBox.Value = 1920;
        HeightBox.Value = 1080;
    }

    private void OnPreset4kClick(object? sender, RoutedEventArgs e)
    {
        WidthBox.Value = 3840;
        HeightBox.Value = 2160;
    }

    private void OnPresetVerticalClick(object? sender, RoutedEventArgs e)
    {
        WidthBox.Value = 1080;
        HeightBox.Value = 1920;
    }

    private void OnPresetSquareClick(object? sender, RoutedEventArgs e)
    {
        WidthBox.Value = 1080;
        HeightBox.Value = 1080;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
        => Close(null);

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        var name = NameBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowError("Composition name cannot be empty.");
            return;
        }

        var width = (int)(WidthBox.Value ?? 1920m);
        var height = (int)(HeightBox.Value ?? 1080m);
        var fps = (double)(FrameRateBox.Value ?? 29.97m);
        var duration = (double)(DurationBox.Value ?? 10m);

        try
        {
            DomainValidation.ValidateDimension(width, nameof(width));
            DomainValidation.ValidateDimension(height, nameof(height));
            DomainValidation.ValidateFrameRate(fps);
            DomainValidation.ValidatePositiveDuration(TimeSpan.FromSeconds(duration), nameof(duration));
        }
        catch (DomainValidationException ex)
        {
            ShowError(ex.Message);
            return;
        }

        Close(new CompositionSettingsInput(name, width, height, fps, duration));
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }
}
