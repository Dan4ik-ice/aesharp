using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;

namespace MotionStudio.Domain;

/// <summary>
/// Represents a single layer inside a composition timeline.
/// </summary>
public sealed class Layer
{
    private readonly Dictionary<AnimatedPropertyType, AnimatedProperty> _animatedProperties = [];
    private readonly List<EffectInstance> _effects = [];

    public Guid LayerId { get; }
    public string Name { get; private set; }
    public LayerType LayerType { get; }
    public bool IsVisible { get; set; }
    public bool IsLocked { get; set; }
    public double Opacity { get; private set; }
    public BlendMode BlendMode { get; set; }
    public Transform Transform { get; private set; }
    public TimeSpan StartTime { get; private set; }
    public TimeSpan Duration { get; private set; }

    /// <summary>
    /// Optional link to a project asset/media item (prepared for Phase 6 media integration).
    /// </summary>
    public Guid? SourceItemId { get; set; }

    /// <summary>
    /// Reference to an imported MediaAsset (keeps media data separated from layers).
    /// </summary>
    public Guid? MediaAssetId { get; set; }

    public string LabelColorHex { get; set; }
    public string? TextContent { get; private set; }
    public TextStyle TextStyle { get; private set; }
    public CropRect Crop { get; private set; }
    public CropAspectPreset CropAspectPreset { get; private set; }
    public IReadOnlyDictionary<AnimatedPropertyType, AnimatedProperty> AnimatedProperties => _animatedProperties;
    public IReadOnlyList<EffectInstance> Effects => _effects;

    public Layer(
        Guid layerId,
        string name,
        LayerType layerType,
        Transform? transform = null,
        TimeSpan? startTime = null,
        TimeSpan? duration = null,
        double opacity = 100.0,
        BlendMode blendMode = BlendMode.Normal,
        bool isVisible = true,
        bool isLocked = false,
        Guid? sourceItemId = null,
        string? labelColorHex = null,
        IEnumerable<AnimatedProperty>? animatedProperties = null,
        string? textContent = null,
        Guid? mediaAssetId = null,
        IEnumerable<EffectInstance>? effects = null,
        CropRect? crop = null,
        CropAspectPreset cropAspectPreset = CropAspectPreset.Original,
        TextStyle? textStyle = null)
    {
        if (layerId == Guid.Empty)
        {
            throw new DomainValidationException("LayerId cannot be empty.", nameof(layerId));
        }

        LayerId = layerId;
        Name = DomainValidation.RequireNonEmptyName(name, nameof(name));
        LayerType = layerType;
        Transform = (transform ?? Transform.CreateDefault()).Validate();
        StartTime = DomainValidation.ValidateNonNegativeTime(startTime ?? TimeSpan.Zero, nameof(startTime));
        Duration = DomainValidation.ValidatePositiveDuration(duration ?? TimeSpan.FromSeconds(10), nameof(duration));
        Opacity = DomainValidation.ValidateOpacity(opacity);
        BlendMode = blendMode;
        IsVisible = isVisible;
        IsLocked = isLocked;
        SourceItemId = sourceItemId;
        MediaAssetId = mediaAssetId;
        LabelColorHex = string.IsNullOrWhiteSpace(labelColorHex)
            ? GetDefaultLabelColor(layerType)
            : labelColorHex;
        TextContent = layerType == LayerType.Text
            ? textContent ?? Name
            : textContent;
        TextStyle = (textStyle ?? TextStyle.Default).Validate();
        Crop = (crop ?? CropRect.Full).Validate();
        CropAspectPreset = cropAspectPreset;

        if (animatedProperties is not null)
        {
            foreach (var prop in animatedProperties)
            {
                ArgumentNullException.ThrowIfNull(prop);
                _animatedProperties[prop.PropertyType] = prop;
            }
        }

        if (effects is not null)
        {
            foreach (var effect in effects)
            {
                ArgumentNullException.ThrowIfNull(effect);
                _effects.Add(effect);
            }
        }
    }

    public EffectInstance? FindEffect(Guid effectId)
        => _effects.FirstOrDefault(e => e.EffectId == effectId);

    public int IndexOfEffect(Guid effectId)
        => _effects.FindIndex(e => e.EffectId == effectId);

    public void AddEffect(EffectInstance effect, int? index = null)
    {
        ArgumentNullException.ThrowIfNull(effect);
        if (_effects.Any(e => e.EffectId == effect.EffectId))
        {
            throw new DomainValidationException("Duplicate EffectId on layer.", nameof(effect));
        }

        if (index.HasValue && index.Value >= 0 && index.Value <= _effects.Count)
        {
            _effects.Insert(index.Value, effect);
        }
        else
        {
            _effects.Add(effect);
        }
    }

    public bool RemoveEffect(Guid effectId)
    {
        var idx = IndexOfEffect(effectId);
        if (idx < 0)
        {
            return false;
        }

        _effects.RemoveAt(idx);
        return true;
    }

    public bool MoveEffect(Guid effectId, int targetIndex)
    {
        var currentIndex = IndexOfEffect(effectId);
        if (currentIndex < 0)
        {
            return false;
        }

        var clamped = Math.Clamp(targetIndex, 0, _effects.Count - 1);
        if (currentIndex == clamped)
        {
            return false;
        }

        var item = _effects[currentIndex];
        _effects.RemoveAt(currentIndex);
        _effects.Insert(clamped, item);
        return true;
    }

    public AnimatedProperty? GetAnimatedProperty(AnimatedPropertyType propertyType)
        => _animatedProperties.TryGetValue(propertyType, out var prop) ? prop : null;

    public AnimatedProperty GetOrCreateAnimatedProperty(AnimatedPropertyType propertyType)
    {
        if (!_animatedProperties.TryGetValue(propertyType, out var prop))
        {
            prop = new AnimatedProperty(propertyType);
            _animatedProperties[propertyType] = prop;
        }

        return prop;
    }

    public double GetBasePropertyValue(AnimatedPropertyType propertyType) => propertyType switch
    {
        AnimatedPropertyType.PositionX => Transform.PositionX,
        AnimatedPropertyType.PositionY => Transform.PositionY,
        AnimatedPropertyType.ScaleX => Transform.ScaleX,
        AnimatedPropertyType.ScaleY => Transform.ScaleY,
        AnimatedPropertyType.Rotation => Transform.Rotation,
        AnimatedPropertyType.Opacity => Opacity,
        _ => 0.0
    };

    public void Rename(string name)
        => Name = DomainValidation.RequireNonEmptyName(name, nameof(name));

    public void SetTextContent(string text)
        => TextContent = text ?? string.Empty;

    public void SetTextStyle(TextStyle textStyle)
    {
        ArgumentNullException.ThrowIfNull(textStyle);
        TextStyle = textStyle.Validate();
    }

    public void SetOpacity(double opacity)
        => Opacity = DomainValidation.ValidateOpacity(opacity);

    public void SetTransform(Transform transform)
    {
        ArgumentNullException.ThrowIfNull(transform);
        Transform = transform.Validate();
    }

    public void SetCrop(CropRect crop, CropAspectPreset? aspectPreset = null)
    {
        ArgumentNullException.ThrowIfNull(crop);
        Crop = crop.Validate();
        if (aspectPreset.HasValue)
        {
            CropAspectPreset = aspectPreset.Value;
        }
    }

    public void SetTiming(TimeSpan startTime, TimeSpan duration)
    {
        StartTime = DomainValidation.ValidateNonNegativeTime(startTime, nameof(startTime));
        Duration = DomainValidation.ValidatePositiveDuration(duration, nameof(duration));
    }

    public Layer Duplicate(string? newName = null)
        => new(
            Guid.NewGuid(),
            newName ?? $"{Name} Copy",
            LayerType,
            Transform with { },
            StartTime,
            Duration,
            Opacity,
            BlendMode,
            IsVisible,
            IsLocked,
            SourceItemId,
            LabelColorHex,
            _animatedProperties.Values.Select(p => p.Clone()),
            TextContent,
            MediaAssetId,
            _effects.Select(e => e.Clone(newId: true)),
            Crop with { },
            CropAspectPreset,
            TextStyle with { });

    public static string GetDefaultLabelColor(LayerType layerType) => layerType switch
    {
        LayerType.Text => "#3D8BFF",
        LayerType.Shape => "#E5A93B",
        LayerType.Video => "#3BB273",
        LayerType.Image => "#14B8A6",
        LayerType.Solid => "#64748B",
        LayerType.Audio => "#A855F7",
        LayerType.Effect => "#8B6CE8",
        _ => "#3D8BFF"
    };
}
