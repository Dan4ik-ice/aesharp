using MotionStudio.Domain.Effects;

namespace MotionStudio.Core;

/// <summary>
/// Registry and factory service for built-in and custom layer effects.
/// </summary>
public interface IEffectRegistry
{
    IReadOnlyList<EffectDefinition> GetAll();
    IReadOnlyList<string> GetCategories();
    IReadOnlyList<EffectDefinition> GetByCategory(string category);
    EffectDefinition? FindByTypeId(string effectTypeId);
    void Register(EffectDefinition definition);
    EffectInstance? CreateInstance(string effectTypeId);
}
