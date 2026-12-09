namespace MotionStudio.Domain.Effects;

/// <summary>
/// Represents a single non-destructive effect instance applied to a composition layer.
/// </summary>
public sealed class EffectInstance
{
    private readonly Dictionary<string, EffectParameterState> _parameters = new(StringComparer.OrdinalIgnoreCase);

    public Guid EffectId { get; }
    public string EffectTypeId { get; }
    public string DisplayName { get; private set; }
    public bool IsEnabled { get; set; }
    public bool IsExpanded { get; set; } = true;
    public IReadOnlyDictionary<string, EffectParameterState> Parameters => _parameters;

    public EffectInstance(
        Guid effectId,
        string effectTypeId,
        string displayName,
        bool isEnabled = true,
        IEnumerable<EffectParameterState>? parameters = null)
    {
        if (effectId == Guid.Empty)
        {
            throw new DomainValidationException("EffectId cannot be empty.", nameof(effectId));
        }

        if (string.IsNullOrWhiteSpace(effectTypeId))
        {
            throw new DomainValidationException("EffectTypeId cannot be empty.", nameof(effectTypeId));
        }

        EffectId = effectId;
        EffectTypeId = effectTypeId.Trim().ToLowerInvariant();
        DisplayName = DomainValidation.RequireNonEmptyName(displayName, nameof(displayName));
        IsEnabled = isEnabled;

        if (parameters is not null)
        {
            foreach (var param in parameters)
            {
                ArgumentNullException.ThrowIfNull(param);
                _parameters[param.Key] = param;
            }
        }
    }

    public static EffectInstance CreateFromDefinition(EffectDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var states = definition.Parameters.Select(p => new EffectParameterState(
            p.Key,
            p.DefaultValue,
            p.DefaultColorHex));

        return new EffectInstance(
            Guid.NewGuid(),
            definition.TypeId,
            definition.DisplayName,
            isEnabled: true,
            parameters: states);
    }

    public EffectParameterState? GetParameter(string key)
        => _parameters.TryGetValue(key, out var state) ? state : null;

    public EffectParameterState GetOrCreateParameter(string key, double defaultValue = 0.0, string? defaultColorHex = null)
    {
        if (!_parameters.TryGetValue(key, out var state))
        {
            state = new EffectParameterState(key, defaultValue, defaultColorHex);
            _parameters[key] = state;
        }

        return state;
    }

    public double EvaluateNumeric(string key, long frame, double fallback = 0.0)
        => _parameters.TryGetValue(key, out var state) ? state.Evaluate(frame) : fallback;

    public string GetColorHex(string key, string fallback = "#FFFFFF")
        => _parameters.TryGetValue(key, out var state) && !string.IsNullOrWhiteSpace(state.ColorHex)
            ? state.ColorHex!
            : fallback;

    public bool HasAnyAnimatedParameters
        => _parameters.Values.Any(p => p.IsAnimated);

    public EffectInstance Clone(bool newId = true)
        => new(
            newId ? Guid.NewGuid() : EffectId,
            EffectTypeId,
            DisplayName,
            IsEnabled,
            _parameters.Values.Select(p => p.Clone(preserveKeyframeIds: !newId)))
        {
            IsExpanded = IsExpanded
        };
}
