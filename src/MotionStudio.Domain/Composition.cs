namespace MotionStudio.Domain;

/// <summary>
/// Represents a motion graphics composition containing an ordered stack of layers.
/// </summary>
public sealed class Composition
{
    private readonly List<Layer> _layers = [];

    public Guid CompositionId { get; }
    public string Name { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public double FrameRate { get; private set; }
    public TimeSpan Duration { get; private set; }
    public IReadOnlyList<Layer> Layers => _layers;

    public Composition(
        Guid compositionId,
        string name,
        int width = 1920,
        int height = 1080,
        double frameRate = 29.97,
        TimeSpan? duration = null,
        IEnumerable<Layer>? layers = null)
    {
        if (compositionId == Guid.Empty)
        {
            throw new DomainValidationException("CompositionId cannot be empty.", nameof(compositionId));
        }

        CompositionId = compositionId;
        Name = DomainValidation.RequireNonEmptyName(name, nameof(name));
        Width = DomainValidation.ValidateDimension(width, nameof(width));
        Height = DomainValidation.ValidateDimension(height, nameof(height));
        FrameRate = DomainValidation.ValidateFrameRate(frameRate);
        Duration = DomainValidation.ValidatePositiveDuration(duration ?? TimeSpan.FromSeconds(10), nameof(duration));

        if (layers is not null)
        {
            foreach (var layer in layers)
            {
                ArgumentNullException.ThrowIfNull(layer);
                _layers.Add(layer);
            }
        }
    }

    public void Rename(string name)
        => Name = DomainValidation.RequireNonEmptyName(name, nameof(name));

    public void UpdateSettings(string name, int width, int height, double frameRate, TimeSpan duration)
    {
        Name = DomainValidation.RequireNonEmptyName(name, nameof(name));
        Width = DomainValidation.ValidateDimension(width, nameof(width));
        Height = DomainValidation.ValidateDimension(height, nameof(height));
        FrameRate = DomainValidation.ValidateFrameRate(frameRate);
        Duration = DomainValidation.ValidatePositiveDuration(duration, nameof(duration));
    }

    public Layer? FindLayer(Guid layerId)
        => _layers.FirstOrDefault(l => l.LayerId == layerId);

    public int IndexOfLayer(Guid layerId)
        => _layers.FindIndex(l => l.LayerId == layerId);

    public void InsertLayer(int index, Layer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (_layers.Any(l => l.LayerId == layer.LayerId))
        {
            throw new DomainValidationException($"Layer {layer.LayerId} already exists in composition.", nameof(layer));
        }

        var clampedIndex = Math.Clamp(index, 0, _layers.Count);
        _layers.Insert(clampedIndex, layer);
    }

    public bool RemoveLayer(Guid layerId)
    {
        var idx = IndexOfLayer(layerId);
        if (idx < 0)
        {
            return false;
        }

        _layers.RemoveAt(idx);
        return true;
    }

    public bool MoveLayer(Guid layerId, int targetIndex)
    {
        var currentIndex = IndexOfLayer(layerId);
        if (currentIndex < 0)
        {
            return false;
        }

        var clampedTarget = Math.Clamp(targetIndex, 0, _layers.Count - 1);
        if (currentIndex == clampedTarget)
        {
            return false;
        }

        var layer = _layers[currentIndex];
        _layers.RemoveAt(currentIndex);
        _layers.Insert(clampedTarget, layer);
        return true;
    }
}
