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
    {
        for (var i = 0; i < _keyframes.Count; i++)
        {
            if (_keyframes[i].KeyframeId == keyframeId)
            {
                return _keyframes[i];
            }
        }

        return null;
    }

    public Keyframe? FindKeyframeAtFrame(long frame)
    {
        var low = 0;
        var high = _keyframes.Count - 1;
        while (low <= high)
        {
            var mid = low + ((high - low) >> 1);
            var midFrame = _keyframes[mid].Frame;
            if (midFrame == frame)
            {
                return _keyframes[mid];
            }

            if (midFrame < frame)
            {
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return null;
    }

    public bool HasDuplicateAtFrame(long frame, Guid? excludeKeyframeId = null)
    {
        var existing = FindKeyframeAtFrame(frame);
        if (existing is null)
        {
            return false;
        }

        if (!excludeKeyframeId.HasValue || existing.KeyframeId != excludeKeyframeId.Value)
        {
            return true;
        }

        for (var i = 0; i < _keyframes.Count; i++)
        {
            var kf = _keyframes[i];
            if (kf.Frame == frame && kf.KeyframeId != excludeKeyframeId.Value)
            {
                return true;
            }
        }

        return false;
    }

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
