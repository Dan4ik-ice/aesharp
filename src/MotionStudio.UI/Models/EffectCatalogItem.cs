using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MotionStudio.UI.Models;

public sealed partial class EffectCatalogItem : ObservableObject
{
    public string TypeId { get; init; } = string.Empty;
    public required string Name { get; init; }
    public required string Category { get; init; }
    public required string BackendTag { get; init; }
    public required string Description { get; init; }

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class EffectCategoryGroup : ObservableObject
{
    public required string Name { get; init; }
    public ObservableCollection<EffectCatalogItem> Effects { get; init; } = [];

    [ObservableProperty]
    private bool _isExpanded = true;
}
