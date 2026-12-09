namespace MotionStudio.Domain.Animation;

/// <summary>
/// Ordered collection of keyframes for a single animatable layer property.
/// </summary>
public sealed class AnimatedProperty
{
    private readonly List<Keyframe> _keyframes = [];

    public AnimatedPropertyType PropertyType { get; }
    public IReadOnlyList<Keyframe> Keyframes => _keyframes;
    public bool IsAnimated => _keyframes.Count > 0;

    public AnimatedProperty(AnimatedPropertyType propertyType, IEnumerable<Keyframe>? keyframes = null)
    {
        PropertyType = propertyType;
        if (keyframes is not null)
        {
            foreach (var kf in keyframes)
            {
                ArgumentNullException.ThrowIfNull(kf);
                _keyframes.Add(kf);
            }
            SortKeyframes();
        }
    }

    public Keyframe? FindKeyframe(Guid keyframeId)
        => _keyframes.FirstOrDefault(k => k.KeyframeId == keyframeId);

    public Keyframe? FindKeyframeAtFrame(long frame)
        => _keyframes.FirstOrDefault(k => k.Frame == frame);

    public bool HasDuplicateAtFrame(long frame, Guid? excludeKeyframeId = null)
        => _keyframes.Any(k => k.Frame == frame && k.KeyframeId != excludeKeyframeId);

    public Keyframe AddOrUpdateKeyframe(
        long frame,
        double value,
        KeyframeInterpolation interpolation = KeyframeInterpolation.Linear,
        BezierHandle? inHandle = null,
        BezierHandle? outHandle = null)
    {
        var existing = FindKeyframeAtFrame(frame);
        if (existing is not null)
        {
            existing.SetValue(value);
            existing.Interpolation = interpolation;
            if (inHandle is not null || outHandle is not null)
            {
                existing.SetHandles(inHandle ?? existing.InHandle, outHandle ?? existing.OutHandle);
            }
            return existing;
        }

        var created = new Keyframe(Guid.NewGuid(), frame, value, interpolation, inHandle, outHandle);
        _keyframes.Add(created);
        SortKeyframes();
        return created;
    }

    public void InsertKeyframe(Keyframe keyframe)
    {
        ArgumentNullException.ThrowIfNull(keyframe);
        if (_keyframes.Any(k => k.KeyframeId == keyframe.KeyframeId))
        {
            throw new DomainValidationException("Duplicate KeyframeId.", nameof(keyframe));
        }

        _keyframes.Add(keyframe);
        SortKeyframes();
    }

    public bool RemoveKeyframe(Guid keyframeId)
    {
        var idx = _keyframes.FindIndex(k => k.KeyframeId == keyframeId);
        if (idx < 0)
        {
            return false;
        }

        _keyframes.RemoveAt(idx);
        return true;
    }

    public bool MoveKeyframe(Guid keyframeId, long newFrame)
    {
        var kf = FindKeyframe(keyframeId);
        if (kf is null || newFrame < 0 || kf.Frame == newFrame)
        {
            return false;
        }

        if (HasDuplicateAtFrame(newFrame, keyframeId))
        {
            return false;
        }

        kf.SetFrame(newFrame);
        SortKeyframes();
        return true;
    }

    public void SortKeyframes()
        => _keyframes.Sort((a, b) => a.Frame.CompareTo(b.Frame));

    public long? GetPreviousKeyframeFrame(long currentFrame)
    {
        for (var i = _keyframes.Count - 1; i >= 0; i--)
        {
            if (_keyframes[i].Frame < currentFrame)
            {
                return _keyframes[i].Frame;
            }
        }

        return null;
    }

    public long? GetNextKeyframeFrame(long currentFrame)
    {
        for (var i = 0; i < _keyframes.Count; i++)
        {
            if (_keyframes[i].Frame > currentFrame)
            {
                return _keyframes[i].Frame;
            }
        }

        return null;
    }

    public AnimatedProperty Clone()
        => new(PropertyType, _keyframes.Select(k => k.Clone()));
}
