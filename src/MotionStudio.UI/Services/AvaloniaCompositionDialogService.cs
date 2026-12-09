using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using MotionStudio.UI.Views.Dialogs;

namespace MotionStudio.UI.Services;

public sealed record CompositionSettingsInput(
    string Name,
    int Width,
    int Height,
    double FrameRate,
    double DurationSeconds);

public interface ICompositionDialogService
{
    Task<CompositionSettingsInput?> ShowCompositionSettingsAsync(
        string dialogTitle,
        CompositionSettingsInput initialValues);
}

public sealed class AvaloniaCompositionDialogService : ICompositionDialogService
{
    public async Task<CompositionSettingsInput?> ShowCompositionSettingsAsync(
        string dialogTitle,
        CompositionSettingsInput initialValues)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var dialog = new CompositionSettingsDialog(dialogTitle, initialValues);
        if (owner is null)
        {
            return null;
        }

        return await dialog.ShowDialog<CompositionSettingsInput?>(owner);
    }
}
