using MotionStudio.Core;
using MotionStudio.Domain.Effects;

namespace MotionStudio.Application.Services;

/// <summary>
/// Thread-safe modular registry for built-in and dynamically registered layer effects.
/// </summary>
public sealed class EffectRegistry : IEffectRegistry
{
    private readonly object _sync = new();
    private readonly List<EffectDefinition> _orderedDefinitions = [];
    private readonly Dictionary<string, EffectDefinition> _byTypeId = new(StringComparer.OrdinalIgnoreCase);

    public EffectRegistry()
    {
        foreach (var builtIn in BuiltInEffectDefinitions.All)
        {
            Register(builtIn);
        }
    }

    public IReadOnlyList<EffectDefinition> GetAll()
    {
        lock (_sync)
        {
            return [.. _orderedDefinitions];
        }
    }

    public IReadOnlyList<string> GetCategories()
    {
        lock (_sync)
        {
            var categories = new List<string>();
            foreach (var def in _orderedDefinitions)
            {
                if (!categories.Any(c => string.Equals(c, def.Category, StringComparison.OrdinalIgnoreCase)))
                {
                    categories.Add(def.Category);
                }
            }
            return categories;
        }
    }

    public IReadOnlyList<EffectDefinition> GetByCategory(string category)
    {
        lock (_sync)
        {
            return _orderedDefinitions
                .Where(d => string.Equals(d.Category, category, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public EffectDefinition? FindByTypeId(string effectTypeId)
    {
        if (string.IsNullOrWhiteSpace(effectTypeId))
        {
            return null;
        }

        lock (_sync)
        {
            return _byTypeId.GetValueOrDefault(effectTypeId.Trim());
        }
    }

    public void Register(EffectDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.TypeId))
        {
            throw new ArgumentException("Effect TypeId cannot be empty.", nameof(definition));
        }

        lock (_sync)
        {
            var key = definition.TypeId.Trim();
            if (_byTypeId.ContainsKey(key))
            {
                var idx = _orderedDefinitions.FindIndex(d => string.Equals(d.TypeId, key, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    _orderedDefinitions[idx] = definition;
                }
            }
            else
            {
                _orderedDefinitions.Add(definition);
            }

            _byTypeId[key] = definition;
        }
    }

    public EffectInstance? CreateInstance(string effectTypeId)
    {
        var def = FindByTypeId(effectTypeId);
        return def is null ? null : EffectInstance.CreateFromDefinition(def);
    }
}
