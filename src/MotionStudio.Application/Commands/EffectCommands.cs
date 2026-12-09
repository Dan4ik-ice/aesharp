using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;

namespace MotionStudio.Application.Commands;

internal sealed class AddEffectCommand(
    Layer layer,
    EffectInstance effect,
    Action<Guid?> onApplied) : IUndoableCommand
{
    public string Description => $"Add Effect ({effect.DisplayName})";

    public void Execute()
    {
        if (layer.FindEffect(effect.EffectId) is null)
        {
            layer.AddEffect(effect);
        }
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.RemoveEffect(effect.EffectId);
        onApplied(layer.LayerId);
    }
}

internal sealed class RemoveEffectCommand(
    Layer layer,
    EffectInstance effect,
    int originalIndex,
    Action<Guid?> onApplied) : IUndoableCommand
{
    public string Description => $"Remove Effect ({effect.DisplayName})";

    public void Execute()
    {
        layer.RemoveEffect(effect.EffectId);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        if (layer.FindEffect(effect.EffectId) is null)
        {
            layer.AddEffect(effect, Math.Clamp(originalIndex, 0, layer.Effects.Count));
        }
        onApplied(layer.LayerId);
    }
}

internal sealed class ReorderEffectCommand(
    Layer layer,
    Guid effectId,
    string effectName,
    int oldIndex,
    int newIndex,
    Action<Guid?> onApplied) : IUndoableCommand
{
    public string Description => $"Reorder Effect ({effectName})";

    public void Execute()
    {
        layer.MoveEffect(effectId, newIndex);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.MoveEffect(effectId, oldIndex);
        onApplied(layer.LayerId);
    }
}

internal sealed class SetEffectEnabledCommand(
    Layer layer,
    EffectInstance effect,
    bool oldValue,
    bool newValue,
    Action<Guid?> onApplied) : IUndoableCommand
{
    public string Description => $"{(newValue ? "Enable" : "Disable")} Effect ({effect.DisplayName})";

    public void Execute()
    {
        effect.IsEnabled = newValue;
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        effect.IsEnabled = oldValue;
        onApplied(layer.LayerId);
    }
}

internal sealed class SetEffectParameterValueCommand(
    Layer layer,
    EffectInstance effect,
    string parameterKey,
    double oldValue,
    double newValue,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private double _targetValue = newValue;

    public string Description => $"Edit {effect.DisplayName} ({parameterKey})";
    public string MergeKey => $"fx-param:{effect.EffectId}:{parameterKey}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        effect.GetOrCreateParameter(parameterKey, oldValue).SetBaseValue(_targetValue);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        effect.GetOrCreateParameter(parameterKey, oldValue).SetBaseValue(oldValue);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not SetEffectParameterValueCommand other)
        {
            return false;
        }

        _targetValue = other._targetValue;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}

internal sealed class SetEffectParameterColorCommand(
    Layer layer,
    EffectInstance effect,
    string parameterKey,
    string oldColorHex,
    string newColorHex,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private string _targetColorHex = newColorHex;

    public string Description => $"Edit {effect.DisplayName} Color";
    public string MergeKey => $"fx-color:{effect.EffectId}:{parameterKey}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        effect.GetOrCreateParameter(parameterKey, 0.0, oldColorHex).SetColorHex(_targetColorHex);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        effect.GetOrCreateParameter(parameterKey, 0.0, oldColorHex).SetColorHex(oldColorHex);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not SetEffectParameterColorCommand other)
        {
            return false;
        }

        _targetColorHex = other._targetColorHex;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}

internal sealed class AddOrUpdateEffectKeyframeCommand(
    Layer layer,
    EffectInstance effect,
    string parameterKey,
    long frame,
    double newValue,
    KeyframeInterpolation interpolation,
    Action<Guid?> onApplied) : IUndoableCommand
{
    private readonly EffectParameterState _parameter = effect.GetOrCreateParameter(parameterKey);
    private Keyframe? _createdKeyframe;
    private Keyframe? _previousSnapshot;

    public string Description => $"Keyframe {effect.DisplayName}.{parameterKey} @ {frame}";

    public void Execute()
    {
        var existing = _parameter.FindKeyframeAtFrame(frame);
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
            _parameter.InsertKeyframe(_createdKeyframe);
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
            _parameter.RemoveKeyframe(_createdKeyframe.KeyframeId);
        }

        onApplied(layer.LayerId);
    }
}

internal sealed class RemoveEffectKeyframeCommand(
    Layer layer,
    EffectInstance effect,
    string parameterKey,
    Keyframe keyframe,
    Action<Guid?> onApplied) : IUndoableCommand
{
    private readonly EffectParameterState _parameter = effect.GetOrCreateParameter(parameterKey);

    public string Description => $"Delete Keyframe ({effect.DisplayName}.{parameterKey})";

    public void Execute()
    {
        _parameter.RemoveKeyframe(keyframe.KeyframeId);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        _parameter.InsertKeyframe(keyframe);
        onApplied(layer.LayerId);
    }
}

internal sealed class MoveEffectKeyframeCommand(
    Layer layer,
    EffectInstance effect,
    string parameterKey,
    Guid keyframeId,
    long oldFrame,
    long newFrame,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private readonly EffectParameterState _parameter = effect.GetOrCreateParameter(parameterKey);
    private long _targetFrame = newFrame;

    public string Description => $"Move Keyframe ({effect.DisplayName}.{parameterKey})";
    public string MergeKey => $"fx-kf-move:{keyframeId}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        _parameter.MoveKeyframe(keyframeId, _targetFrame);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        _parameter.MoveKeyframe(keyframeId, oldFrame);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not MoveEffectKeyframeCommand other)
        {
            return false;
        }

        _targetFrame = other._targetFrame;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}

internal sealed class UpdateEffectKeyframeValueCommand(
    Layer layer,
    EffectInstance effect,
    string parameterKey,
    Guid keyframeId,
    double oldValue,
    double newValue,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private readonly EffectParameterState _parameter = effect.GetOrCreateParameter(parameterKey);
    private double _targetValue = newValue;

    public string Description => $"Edit Keyframe ({effect.DisplayName}.{parameterKey})";
    public string MergeKey => $"fx-kf-val:{keyframeId}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        _parameter.FindKeyframe(keyframeId)?.SetValue(_targetValue);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        _parameter.FindKeyframe(keyframeId)?.SetValue(oldValue);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not UpdateEffectKeyframeValueCommand other)
        {
            return false;
        }

        _targetValue = other._targetValue;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}
