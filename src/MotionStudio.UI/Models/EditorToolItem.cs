using CommunityToolkit.Mvvm.ComponentModel;

namespace MotionStudio.UI.Models;

public sealed partial class EditorToolItem : ObservableObject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Shortcut { get; init; }
    public required string IconKey { get; init; }
    public string? Description { get; init; }

    public string TooltipText => string.IsNullOrWhiteSpace(Description)
        ? $"{Name} ({Shortcut})"
        : $"{Name} ({Shortcut}) — {Description}";

    [ObservableProperty]
    private bool _isSelected;
}
