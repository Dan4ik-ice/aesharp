using CommunityToolkit.Mvvm.ComponentModel;

namespace MotionStudio.UI.Services;

public interface IStudioStatusService
{
    string StatusMessage { get; }
    string ActiveCompositionSummary { get; }
    string ActiveTimecode { get; }
    event EventHandler? StatusChanged;
    void SetStatus(string message);
    void SetActiveComposition(string summary);
    void SetActiveTimecode(string timecode);
}

public sealed class StudioStatusService : ObservableObject, IStudioStatusService
{
    private string _statusMessage = "Ready — UI Foundation Mode (No rendering engine attached)";
    private string _activeCompositionSummary = "Main Comp · 1920×1080 · 29.97 fps";
    private string _activeTimecode = "00:00:02:00";

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string ActiveCompositionSummary
    {
        get => _activeCompositionSummary;
        private set => SetProperty(ref _activeCompositionSummary, value);
    }

    public string ActiveTimecode
    {
        get => _activeTimecode;
        private set => SetProperty(ref _activeTimecode, value);
    }

    public event EventHandler? StatusChanged;

    public void SetStatus(string message)
    {
        StatusMessage = message;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetActiveComposition(string summary)
    {
        ActiveCompositionSummary = summary;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetActiveTimecode(string timecode)
    {
        ActiveTimecode = timecode;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
