using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;

namespace MotionStudio.Application.Commands;

internal sealed class AddOrUpdateKeyframeCommand(
    Layer layer,
    AnimatedPropertyType propertyType,
    long frame,
    double newValue,
    KeyframeInterpolation interpolation,
    Action<Guid?> onApplied) : IUndoableCommand
{
    private readonly AnimatedProperty _property = layer.GetOrCreateAnimatedProperty(propertyType);
    private Keyframe? _createdKeyframe;
    private Keyframe? _previousSnapshot;

    public string Description => $"Keyframe {propertyType} @ {frame}";

    public void Execute()
    {
        var existing = _property.FindKeyframeAtFrame(frame);
        if (existing is not null)
        {
            _previousSnapshot ??= existing.Clone(existing.KeyframeId);
            existing.SetValue(newValue);
            existing.Interpolation = interpolation;
            _createdKeyframe = existing;
        }
        else
        {
            _createdKeyframe ??= new Keyframe(Guid.NewGuid(), frame, newValue, interpolation);
            _property.InsertKeyframe(_createdKeyframe);
        }

        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        if (_previousSnapshot is not null && _createdKeyframe is not null)
        {
            _createdKeyframe.SetValue(_previousSnapshot.Value);
            _createdKeyframe.Interpolation = _previousSnapshot.Interpolation;
            _createdKeyframe.SetHandles(_previousSnapshot.InHandle, _previousSnapshot.OutHandle);
        }
        else if (_createdKeyframe is not null)
        {
            _property.RemoveKeyframe(_createdKeyframe.KeyframeId);
        }

        onApplied(layer.LayerId);
    }
}

internal sealed class RemoveKeyframeCommand(
    Layer layer,
    AnimatedPropertyType propertyType,
    Keyframe keyframe,
    Action<Guid?> onApplied) : IUndoableCommand
{
    private readonly AnimatedProperty _property = layer.GetOrCreateAnimatedProperty(propertyType);

    public string Description => $"Delete Keyframe ({propertyType})";

    public void Execute()
    {
        _property.RemoveKeyframe(keyframe.KeyframeId);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        _property.InsertKeyframe(keyframe);
        onApplied(layer.LayerId);
    }
}

internal sealed class MoveKeyframeCommand(
    Layer layer,
    AnimatedPropertyType propertyType,
    Guid keyframeId,
    long oldFrame,
    long newFrame,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private readonly AnimatedProperty _property = layer.GetOrCreateAnimatedProperty(propertyType);
    private long _targetFrame = newFrame;

    public string Description => $"Move Keyframe ({propertyType})";
    public string MergeKey => $"kf-move:{keyframeId}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        _property.MoveKeyframe(keyframeId, _targetFrame);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        _property.MoveKeyframe(keyframeId, oldFrame);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not MoveKeyframeCommand other)
        {
            return false;
        }

        _targetFrame = other._targetFrame;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}

internal sealed class UpdateKeyframeValueCommand(
    Layer layer,
    AnimatedPropertyType propertyType,
    Guid keyframeId,
    double oldValue,
    double newValue,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private readonly AnimatedProperty _property = layer.GetOrCreateAnimatedProperty(propertyType);
    private double _targetValue = newValue;

    public string Description => $"Edit Keyframe ({propertyType})";
    public string MergeKey => $"kf-val:{keyframeId}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        _property.FindKeyframe(keyframeId)?.SetValue(_targetValue);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        _property.FindKeyframe(keyframeId)?.SetValue(oldValue);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not UpdateKeyframeValueCommand other)
        {
            return false;
        }

        _targetValue = other._targetValue;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}

internal sealed class UpdateKeyframeInterpolationCommand(
    Layer layer,
    AnimatedPropertyType propertyType,
    Guid keyframeId,
    KeyframeInterpolation newInterpolation,
    BezierHandle? newInHandle,
    BezierHandle? newOutHandle,
    Action<Guid?> onApplied) : IUndoableCommand
{
    private readonly AnimatedProperty _property = layer.GetOrCreateAnimatedProperty(propertyType);
    private KeyframeInterpolation _oldInterpolation;
    private BezierHandle? _oldInHandle;
    private BezierHandle? _oldOutHandle;
    private bool _captured;

    public string Description => $"Interpolation ({newInterpolation})";

    public void Execute()
    {
        var kf = _property.FindKeyframe(keyframeId);
        if (kf is null)
        {
            return;
        }

        if (!_captured)
        {
            _oldInterpolation = kf.Interpolation;
            _oldInHandle = kf.InHandle is null ? null : kf.InHandle with { };
            _oldOutHandle = kf.OutHandle is null ? null : kf.OutHandle with { };
            _captured = true;
        }

        kf.Interpolation = newInterpolation;
        kf.SetHandles(newInHandle, newOutHandle);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        var kf = _property.FindKeyframe(keyframeId);
        if (kf is null)
        {
            return;
        }

        kf.Interpolation = _oldInterpolation;
        kf.SetHandles(_oldInHandle, _oldOutHandle);
        onApplied(layer.LayerId);
    }
}

internal sealed class PasteKeyframesCommand(
    Layer targetLayer,
    IReadOnlyList<(AnimatedPropertyType PropertyType, Keyframe Keyframe)> pastedItems,
    Action<Guid?> onApplied) : IUndoableCommand
{
    public string Description => $"Paste {pastedItems.Count} Keyframe(s)";

    public void Execute()
    {
        foreach (var (propType, kf) in pastedItems)
        {
            var prop = targetLayer.GetOrCreateAnimatedProperty(propType);
            if (!prop.HasDuplicateAtFrame(kf.Frame))
            {
                prop.InsertKeyframe(kf);
            }
        }

        onApplied(targetLayer.LayerId);
    }

    public void Undo()
    {
        foreach (var (propType, kf) in pastedItems)
        {
            targetLayer.GetAnimatedProperty(propType)?.RemoveKeyframe(kf.KeyframeId);
        }

        onApplied(targetLayer.LayerId);
    }
}
