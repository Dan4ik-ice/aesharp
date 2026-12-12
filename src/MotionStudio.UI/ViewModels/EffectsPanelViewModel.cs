using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed partial class EffectsPanelViewModel : ObservableObject
{
    private readonly IStudioStatusService _statusService;
    private readonly IProjectSessionService _session;
    private readonly List<EffectCategoryGroup> _allCategories = [];

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _selectedCategoryFilter = "All";

    [ObservableProperty]
    private EffectCatalogItem? _selectedEffect;

    [ObservableProperty]
    private string _feedbackMessage = "Click + or double-click an effect to apply";

    [ObservableProperty]
    private bool _hasAppliedFeedback;

    public ObservableCollection<EffectCategoryGroup> Categories { get; } = [];
    public ObservableCollection<string> CategoryFilterChips { get; } = ["All"];
    public bool HasNoMatchingEffects => Categories.Count == 0;
    public bool HasSearchOrFilter => !string.IsNullOrWhiteSpace(SearchQuery) || SelectedCategoryFilter != "All";

    public EffectsPanelViewModel(IStudioStatusService statusService, IProjectSessionService session)
    {
        _statusService = statusService;
        _session = session;

        LoadFromRegistry();
        RebuildCategories();
    }

    public void ReloadCatalog()
    {
        LoadFromRegistry();
        RebuildCategories();
    }

    private void LoadFromRegistry()
    {
        _allCategories.Clear();
        CategoryFilterChips.Clear();
        CategoryFilterChips.Add("All");
        var registry = _session.EffectRegistry;

        foreach (var categoryName in registry.GetCategories())
        {
            var group = new EffectCategoryGroup
            {
                Name = categoryName,
                IsExpanded = true
            };

            foreach (var def in registry.GetByCategory(categoryName))
            {
                group.Effects.Add(new EffectCatalogItem
                {
                    TypeId = def.TypeId,
                    Name = def.DisplayName,
                    Category = def.Category,
                    BackendTag = def.BackendTag,
                    Description = def.Description
                });
            }

            if (group.Effects.Count > 0)
            {
                _allCategories.Add(group);
                CategoryFilterChips.Add(categoryName);
            }
        }
    }

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchOrFilter));
        RebuildCategories();
    }

    partial void OnSelectedCategoryFilterChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchOrFilter));
        RebuildCategories();
    }

    [RelayCommand]
    private void SelectCategoryFilter(string? category)
    {
        SelectedCategoryFilter = string.IsNullOrWhiteSpace(category) ? "All" : category;
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SearchQuery = string.Empty;
        SelectedCategoryFilter = "All";
    }

    [RelayCommand]
    private void SelectEffect(EffectCatalogItem? effect)
    {
        if (effect is null)
        {
            return;
        }

        foreach (var category in _allCategories)
        {
            foreach (var item in category.Effects)
            {
                item.IsSelected = ReferenceEquals(item, effect);
            }
        }

        SelectedEffect = effect;
        HasAppliedFeedback = false;
        FeedbackMessage = $"Selected: {effect.Name} ({effect.BackendTag})";
        _statusService.SetStatus($"Effect selected: {effect.Name} ({effect.Category} · {effect.BackendTag})");
    }

    [RelayCommand]
    private void ApplyEffect(EffectCatalogItem? effect)
    {
        var target = effect ?? SelectedEffect;
        if (target is null)
        {
            HasAppliedFeedback = false;
            FeedbackMessage = "Select an effect before clicking Apply";
            _statusService.SetStatus("No effect selected to apply");
            return;
        }

        if (!ReferenceEquals(SelectedEffect, target))
        {
            SelectEffect(target);
        }

        var layer = _session.SelectedLayer;
        if (layer is null)
        {
            HasAppliedFeedback = false;
            FeedbackMessage = $"Select a layer to apply {target.Name}";
            _statusService.SetStatus(FeedbackMessage);
            return;
        }

        if (layer.IsLocked)
        {
            HasAppliedFeedback = false;
            FeedbackMessage = $"Cannot apply {target.Name}: '{layer.Name}' is locked";
            _statusService.SetStatus(FeedbackMessage);
            return;
        }

        if (layer.LayerType == LayerType.Audio)
        {
            HasAppliedFeedback = false;
            FeedbackMessage = $"Visual effects cannot be applied to Audio layer '{layer.Name}'";
            _statusService.SetStatus(FeedbackMessage);
            return;
        }

        var instance = _session.AddEffect(layer.LayerId, target.TypeId);
        if (instance is null)
        {
            HasAppliedFeedback = false;
            FeedbackMessage = $"Could not apply {target.Name}";
            _statusService.SetStatus(FeedbackMessage);
            return;
        }

        var feedback = $"Applied {instance.DisplayName} to {layer.Name}";
        HasAppliedFeedback = true;
        FeedbackMessage = feedback;
        _statusService.SetStatus(feedback);
    }

    private void RebuildCategories()
    {
        Categories.Clear();
        var query = SearchQuery.Trim();
        var catFilter = SelectedCategoryFilter;

        foreach (var category in _allCategories)
        {
            if (catFilter != "All" && !string.Equals(category.Name, catFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrEmpty(query))
            {
                Categories.Add(category);
                continue;
            }

            var matchingEffects = category.Effects
                .Where(e => e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            e.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            e.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matchingEffects.Count > 0 || category.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                var group = new EffectCategoryGroup
                {
                    Name = category.Name,
                    IsExpanded = true
                };
                foreach (var effect in matchingEffects.Count > 0 ? matchingEffects : category.Effects.ToList())
                {
                    group.Effects.Add(effect);
                }
                Categories.Add(group);
            }
        }

        OnPropertyChanged(nameof(HasNoMatchingEffects));
    }
}
