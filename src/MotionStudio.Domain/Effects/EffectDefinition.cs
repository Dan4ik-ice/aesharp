namespace MotionStudio.Domain.Effects;

/// <summary>
/// Immutable schema for a single parameter of an effect type.
/// </summary>
public sealed record EffectParameterDefinition(
    string Key,
    string DisplayName,
    EffectParameterKind Kind,
    double DefaultValue = 0.0,
    double MinValue = 0.0,
    double MaxValue = 100.0,
    double Step = 1.0,
    string Unit = "",
    bool UseSlider = true,
    bool IsAnimatable = true,
    string? DefaultColorHex = null,
    IReadOnlyList<string>? EnumOptions = null)
{
    public double ClampValue(double value)
    {
        if (!double.IsFinite(value))
        {
            return DefaultValue;
        }

        return Math.Clamp(value, MinValue, MaxValue);
    }
}

/// <summary>
/// Immutable metadata and parameter schema describing a registered effect type.
/// </summary>
public sealed record EffectDefinition(
    string TypeId,
    string DisplayName,
    string Category,
    string Description,
    string BackendTag,
    IReadOnlyList<EffectParameterDefinition> Parameters)
{
    public EffectParameterDefinition? FindParameter(string key)
        => Parameters.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
}
