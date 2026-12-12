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
    public bool IsComposition => Kind == ProjectItemKind.Composition;
    public bool IsVideo => Kind == ProjectItemKind.Footage;
    public bool IsImage => Kind == ProjectItemKind.Image;
    public bool IsAudio => Kind == ProjectItemKind.Audio;
    public bool IsImportedMedia => Kind is ProjectItemKind.Footage or ProjectItemKind.Image or ProjectItemKind.Audio;
    public bool IsGeneratedAsset => Kind is ProjectItemKind.Solid or ProjectItemKind.Text or ProjectItemKind.Shape;
    public bool CanRenameOrRemove => !IsFolder;
    public bool CanRevealInExplorer => !string.IsNullOrWhiteSpace(SourcePath);

    public string ShortTypeBadge => Kind switch
    {
        ProjectItemKind.Footage => "VIDEO",
        ProjectItemKind.Image => "IMAGE",
        ProjectItemKind.Audio => "AUDIO",
        ProjectItemKind.Composition => "COMP",
        ProjectItemKind.Solid => "SOLID",
        ProjectItemKind.Text => "TEXT",
        ProjectItemKind.Shape => "SHAPE",
        _ => ItemType.ToUpperInvariant()
    };

    public string FriendlyTypeLabel => Kind switch
    {
        ProjectItemKind.Footage => "Video",
        ProjectItemKind.Image => "Image",
        ProjectItemKind.Audio => "Audio",
        ProjectItemKind.Composition => "Composition",
        ProjectItemKind.Solid => "Solid",
        ProjectItemKind.Text => "Text",
        ProjectItemKind.Shape => "Shape",
        _ => ItemType
    };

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
    private bool _isActiveComposition;

    [ObservableProperty]
    private string _editableName = string.Empty;
}
