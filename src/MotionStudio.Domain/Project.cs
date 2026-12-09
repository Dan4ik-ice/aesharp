using MotionStudio.Domain.Media;

namespace MotionStudio.Domain;

/// <summary>
/// Root domain entity representing a Motion Studio project.
/// </summary>
public sealed class Project
{
    private readonly List<Composition> _compositions = [];
    private readonly List<ProjectItem> _projectItems = [];
    private readonly List<MediaAsset> _mediaAssets = [];

    public Guid ProjectId { get; }
    public string Name { get; private set; }
    public string? FilePath { get; set; }
    public IReadOnlyList<Composition> Compositions => _compositions;
    public IReadOnlyList<ProjectItem> ProjectItems => _projectItems;
    public IReadOnlyList<MediaAsset> MediaAssets => _mediaAssets;
    public Guid? ActiveCompositionId { get; set; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset ModifiedAt { get; private set; }

    public Project(
        Guid projectId,
        string name,
        string? filePath = null,
        IEnumerable<Composition>? compositions = null,
        IEnumerable<ProjectItem>? projectItems = null,
        Guid? activeCompositionId = null,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? modifiedAt = null,
        IEnumerable<MediaAsset>? mediaAssets = null)
    {
        if (projectId == Guid.Empty)
        {
            throw new DomainValidationException("ProjectId cannot be empty.", nameof(projectId));
        }

        ProjectId = projectId;
        Name = DomainValidation.RequireNonEmptyName(name, nameof(name));
        FilePath = filePath;
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow;
        ModifiedAt = modifiedAt ?? CreatedAt;

        if (compositions is not null)
        {
            _compositions.AddRange(compositions);
        }

        if (projectItems is not null)
        {
            _projectItems.AddRange(projectItems);
        }

        if (mediaAssets is not null)
        {
            _mediaAssets.AddRange(mediaAssets);
        }

        ActiveCompositionId = activeCompositionId ?? _compositions.FirstOrDefault()?.CompositionId;
    }

    public void Rename(string name)
    {
        Name = DomainValidation.RequireNonEmptyName(name, nameof(name));
        TouchModified();
    }

    public void TouchModified()
        => ModifiedAt = DateTimeOffset.UtcNow;

    public Composition? GetActiveComposition()
        => ActiveCompositionId.HasValue
            ? _compositions.FirstOrDefault(c => c.CompositionId == ActiveCompositionId.Value) ?? _compositions.FirstOrDefault()
            : _compositions.FirstOrDefault();

    public void AddComposition(Composition composition)
    {
        ArgumentNullException.ThrowIfNull(composition);
        if (_compositions.Any(c => c.CompositionId == composition.CompositionId))
        {
            throw new DomainValidationException("Duplicate composition ID.", nameof(composition));
        }

        _compositions.Add(composition);
        AddCompositionProjectItem(composition);
        ActiveCompositionId ??= composition.CompositionId;
        TouchModified();
    }

    public bool RemoveComposition(Guid compositionId)
    {
        var idx = _compositions.FindIndex(c => c.CompositionId == compositionId);
        if (idx < 0)
        {
            return false;
        }

        _compositions.RemoveAt(idx);
        RemoveCompositionProjectItem(compositionId);

        if (ActiveCompositionId == compositionId)
        {
            ActiveCompositionId = _compositions.FirstOrDefault()?.CompositionId;
        }

        TouchModified();
        return true;
    }

    public void SyncCompositionProjectItem(Composition composition)
    {
        ArgumentNullException.ThrowIfNull(composition);
        var item = FindCompositionItem(_projectItems, composition.CompositionId);
        if (item is not null)
        {
            item.Rename(composition.Name);
            item.Details = FormatCompositionDetails(composition);
        }
        TouchModified();
    }

    private void AddCompositionProjectItem(Composition composition)
    {
        var compsFolder = _projectItems.FirstOrDefault(
            i => i.Kind == ProjectItemKind.Folder &&
                 string.Equals(i.Name, "Compositions", StringComparison.OrdinalIgnoreCase));

        if (compsFolder is null)
        {
            compsFolder = new ProjectItem(Guid.NewGuid(), "Compositions", ProjectItemKind.Folder);
            _projectItems.Insert(0, compsFolder);
        }

        compsFolder.Children.Add(new ProjectItem(
            Guid.NewGuid(),
            composition.Name,
            ProjectItemKind.Composition,
            composition.CompositionId,
            FormatCompositionDetails(composition)));
        compsFolder.Details = $"{compsFolder.Children.Count} {(compsFolder.Children.Count == 1 ? "item" : "items")}";
    }

    public ProjectItem AddAssetItem(string name, ProjectItemKind kind, string? details = null)
    {
        var folderName = kind switch
        {
            ProjectItemKind.Solid => "Solids",
            ProjectItemKind.Text or ProjectItemKind.Shape => "Graphics",
            ProjectItemKind.Audio => "Audio",
            _ => "Footage"
        };

        var folder = _projectItems.FirstOrDefault(
            i => i.Kind == ProjectItemKind.Folder &&
                 string.Equals(i.Name, folderName, StringComparison.OrdinalIgnoreCase));

        if (folder is null)
        {
            folder = new ProjectItem(Guid.NewGuid(), folderName, ProjectItemKind.Folder);
            _projectItems.Add(folder);
        }

        var item = new ProjectItem(Guid.NewGuid(), name, kind, details: details ?? kind.ToString());
        folder.Children.Add(item);
        folder.Details = $"{folder.Children.Count} {(folder.Children.Count == 1 ? "item" : "items")}";
        TouchModified();
        return item;
    }

    public MediaAsset? FindMediaAsset(Guid assetId)
        => _mediaAssets.FirstOrDefault(a => a.AssetId == assetId);

    public MediaAsset? FindMediaAssetByPath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var normalized = NormalizeFilePath(filePath);
        return _mediaAssets.FirstOrDefault(a =>
            string.Equals(NormalizeFilePath(a.FilePath), normalized, StringComparison.OrdinalIgnoreCase));
    }

    public ProjectItem AddMediaAsset(MediaAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (_mediaAssets.Any(a => a.AssetId == asset.AssetId))
        {
            throw new DomainValidationException("Duplicate media asset ID.", nameof(asset));
        }

        _mediaAssets.Add(asset);

        var folderName = asset.MediaType switch
        {
            MediaType.Audio => "Audio",
            _ => "Footage"
        };

        var folder = _projectItems.FirstOrDefault(
            i => i.Kind == ProjectItemKind.Folder &&
                 string.Equals(i.Name, folderName, StringComparison.OrdinalIgnoreCase));

        if (folder is null)
        {
            folder = new ProjectItem(Guid.NewGuid(), folderName, ProjectItemKind.Folder);
            _projectItems.Add(folder);
        }

        var itemKind = asset.MediaType switch
        {
            MediaType.Image => ProjectItemKind.Image,
            MediaType.Audio => ProjectItemKind.Audio,
            _ => ProjectItemKind.Footage
        };

        var projectItem = new ProjectItem(
            Guid.NewGuid(),
            asset.FileName,
            itemKind,
            details: asset.FormatDetails(),
            sourcePath: asset.FilePath,
            mediaAssetId: asset.AssetId);

        folder.Children.Add(projectItem);
        folder.Details = $"{folder.Children.Count} {(folder.Children.Count == 1 ? "item" : "items")}";
        TouchModified();
        return projectItem;
    }

    public bool RemoveMediaAsset(Guid assetId)
    {
        var idx = _mediaAssets.FindIndex(a => a.AssetId == assetId);
        if (idx < 0)
        {
            return false;
        }

        _mediaAssets.RemoveAt(idx);
        foreach (var root in _projectItems)
        {
            var removed = root.Children.RemoveAll(c => c.MediaAssetId == assetId);
            if (removed > 0 && root.Kind == ProjectItemKind.Folder)
            {
                root.Details = $"{root.Children.Count} {(root.Children.Count == 1 ? "item" : "items")}";
            }
        }

        TouchModified();
        return true;
    }

    public void SyncMediaProjectItem(MediaAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var item = FindMediaProjectItem(_projectItems, asset.AssetId);
        if (item is not null)
        {
            item.Rename(asset.FileName);
            item.Details = asset.Status == MediaImportStatus.Missing
                ? "Missing File"
                : (asset.Status == MediaImportStatus.Error ? (asset.ErrorMessage ?? "Error") : asset.FormatDetails());
        }

        TouchModified();
    }

    public bool RemoveProjectItemById(Guid itemId)
    {
        foreach (var root in _projectItems)
        {
            var child = root.Children.FirstOrDefault(c => c.ItemId == itemId);
            if (child is not null)
            {
                root.Children.Remove(child);
                if (child.MediaAssetId.HasValue)
                {
                    _mediaAssets.RemoveAll(a => a.AssetId == child.MediaAssetId.Value);
                }

                if (root.Kind == ProjectItemKind.Folder)
                {
                    root.Details = $"{root.Children.Count} {(root.Children.Count == 1 ? "item" : "items")}";
                }

                TouchModified();
                return true;
            }
        }

        return false;
    }

    public void RefreshMissingMediaStates()
    {
        foreach (var asset in _mediaAssets)
        {
            if (File.Exists(asset.FilePath))
            {
                if (asset.Status == MediaImportStatus.Missing)
                {
                    asset.MarkReady();
                }
            }
            else
            {
                asset.MarkMissing();
            }

            SyncMediaProjectItem(asset);
        }
    }

    private static ProjectItem? FindMediaProjectItem(IEnumerable<ProjectItem> items, Guid assetId)
    {
        foreach (var item in items)
        {
            if (item.MediaAssetId == assetId)
            {
                return item;
            }

            var nested = FindMediaProjectItem(item.Children, assetId);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static string NormalizeFilePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private void RemoveCompositionProjectItem(Guid compositionId)
    {
        foreach (var root in _projectItems)
        {
            var removed = root.Children.RemoveAll(c => c.CompositionId == compositionId);
            if (removed > 0 && root.Kind == ProjectItemKind.Folder)
            {
                root.Details = $"{root.Children.Count} {(root.Children.Count == 1 ? "item" : "items")}";
            }
        }
    }

    private static ProjectItem? FindCompositionItem(IEnumerable<ProjectItem> items, Guid compositionId)
    {
        foreach (var item in items)
        {
            if (item.CompositionId == compositionId)
            {
                return item;
            }

            var nested = FindCompositionItem(item.Children, compositionId);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    public static string FormatCompositionDetails(Composition comp)
        => $"{comp.Width}×{comp.Height} · {comp.FrameRate:0.##} fps · {comp.Duration:hh\\:mm\\:ss}";

    public static Project CreateDefault(string name = "Untitled Project")
    {
        var mainComp = new Composition(
            Guid.NewGuid(),
            "Main Comp",
            1920,
            1080,
            29.97,
            TimeSpan.FromSeconds(10),
            [
                new Layer(
                    Guid.NewGuid(),
                    "Hero Title Text",
                    LayerType.Text,
                    Transform.CreateDefault(1920, 1080) with { PositionY = 480 },
                    TimeSpan.FromSeconds(0.5),
                    TimeSpan.FromSeconds(7.5)),
                new Layer(
                    Guid.NewGuid(),
                    "Logo Vector Shape",
                    LayerType.Shape,
                    Transform.CreateDefault(1920, 1080) with { ScaleX = 115, ScaleY = 115 },
                    TimeSpan.FromSeconds(1.0),
                    TimeSpan.FromSeconds(8.0),
                    blendMode: BlendMode.Screen),
                new Layer(
                    Guid.NewGuid(),
                    "Deep Slate Background",
                    LayerType.Solid,
                    Transform.CreateDefault(1920, 1080),
                    TimeSpan.Zero,
                    TimeSpan.FromSeconds(10.0))
            ]);

        var project = new Project(
            Guid.NewGuid(),
            name,
            null,
            [mainComp],
            [
                new ProjectItem(
                    Guid.NewGuid(),
                    "Compositions",
                    ProjectItemKind.Folder,
                    details: "1 item",
                    children:
                    [
                        new ProjectItem(
                            Guid.NewGuid(),
                            mainComp.Name,
                            ProjectItemKind.Composition,
                            mainComp.CompositionId,
                            FormatCompositionDetails(mainComp))
                    ]),
                new ProjectItem(Guid.NewGuid(), "Footage", ProjectItemKind.Folder, details: "0 items"),
                new ProjectItem(Guid.NewGuid(), "Audio", ProjectItemKind.Folder, details: "0 items"),
                new ProjectItem(
                    Guid.NewGuid(),
                    "Solids",
                    ProjectItemKind.Folder,
                    details: "2 items",
                    children:
                    [
                        new ProjectItem(Guid.NewGuid(), "Accent Blue Solid", ProjectItemKind.Solid, details: "1920×1080 · Solid"),
                        new ProjectItem(Guid.NewGuid(), "Dark Matte Solid", ProjectItemKind.Solid, details: "1920×1080 · Solid")
                    ]),
                new ProjectItem(
                    Guid.NewGuid(),
                    "Graphics",
                    ProjectItemKind.Folder,
                    details: "2 items",
                    children:
                    [
                        new ProjectItem(Guid.NewGuid(), "Title Text Preset", ProjectItemKind.Text, details: "Text Layer"),
                        new ProjectItem(Guid.NewGuid(), "Rectangle Shape", ProjectItemKind.Shape, details: "Shape Layer")
                    ])
            ],
            mainComp.CompositionId);

        return project;
    }
}
