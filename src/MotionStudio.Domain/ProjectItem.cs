namespace MotionStudio.Domain;

/// <summary>
/// Represents an entry in the project hierarchy (folders, compositions, media assets, solids).
/// Prepared for imported media, proxies, previews, and asset metadata.
/// </summary>
public sealed class ProjectItem
{
    public Guid ItemId { get; }
    public string Name { get; private set; }
    public ProjectItemKind Kind { get; }
    public Guid? CompositionId { get; }
    public Guid? MediaAssetId { get; }
    public string? SourcePath { get; set; }
    public string? ProxyPath { get; set; }
    public string Details { get; set; }
    public List<ProjectItem> Children { get; } = [];

    public ProjectItem(
        Guid itemId,
        string name,
        ProjectItemKind kind,
        Guid? compositionId = null,
        string? details = null,
        string? sourcePath = null,
        string? proxyPath = null,
        IEnumerable<ProjectItem>? children = null,
        Guid? mediaAssetId = null)
    {
        if (itemId == Guid.Empty)
        {
            throw new DomainValidationException("ItemId cannot be empty.", nameof(itemId));
        }

        ItemId = itemId;
        Name = DomainValidation.RequireNonEmptyName(name, nameof(name));
        Kind = kind;
        CompositionId = compositionId;
        MediaAssetId = mediaAssetId;
        Details = details ?? string.Empty;
        SourcePath = sourcePath;
        ProxyPath = proxyPath;

        if (children is not null)
        {
            Children.AddRange(children);
        }
    }

    public void Rename(string name)
        => Name = DomainValidation.RequireNonEmptyName(name, nameof(name));
}
