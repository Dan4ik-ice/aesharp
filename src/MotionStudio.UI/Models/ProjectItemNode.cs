using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MotionStudio.Domain;

namespace MotionStudio.UI.Models;

public sealed partial class ProjectItemNode : ObservableObject
{
    public required Guid ItemId { get; init; }
    public Guid? CompositionId { get; init; }
    public Guid? MediaAssetId { get; init; }
    public string? SourcePath { get; init; }
    public required ProjectItemKind Kind { get; init; }
    public required string Name { get; init; }
    public required string ItemType { get; init; }
    public required string Details { get; init; }
    public required string IconKey { get; init; }
    public Bitmap? ThumbnailBitmap { get; init; }
    public bool HasThumbnail => ThumbnailBitmap is not null;
    public bool IsMissing { get; init; }
    public bool IsFolder => Kind == ProjectItemKind.Folder;
    public bool CanRenameOrRemove => !IsFolder;
    public bool CanRevealInExplorer => !string.IsNullOrWhiteSpace(SourcePath);

    public bool CanDrag => !IsMissing && Kind is
        ProjectItemKind.Solid or ProjectItemKind.Text or ProjectItemKind.Shape or
        ProjectItemKind.Image or ProjectItemKind.Footage or ProjectItemKind.Audio;

    public bool CanDropToViewer => !IsMissing && Kind is
        ProjectItemKind.Solid or ProjectItemKind.Text or ProjectItemKind.Shape or
        ProjectItemKind.Image or ProjectItemKind.Footage;

    public bool CanDropToTimeline => !IsMissing && Kind is
        ProjectItemKind.Audio or ProjectItemKind.Solid or ProjectItemKind.Text or
        ProjectItemKind.Shape or ProjectItemKind.Image or ProjectItemKind.Footage;

    public ObservableCollection<ProjectItemNode> Children { get; init; } = [];

    [ObservableProperty]
    private bool _isExpanded = true;

    [ObservableProperty]
    private bool _isRenaming;

    [ObservableProperty]
    private string _editableName = string.Empty;
}
