using MotionStudio.Core;
using MotionStudio.Domain;

namespace MotionStudio.Application.Commands;

internal sealed class AddLayerCommand(
    Composition composition,
    Layer layer,
    int insertIndex,
    Action<Guid?> onApplied) : IUndoableCommand
{
    public string Description => $"Add {layer.Name}";

    public void Execute()
    {
        composition.InsertLayer(insertIndex, layer);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        composition.RemoveLayer(layer.LayerId);
        onApplied(null);
    }
}

internal sealed class RemoveLayerCommand(
    Composition composition,
    Layer layer,
    int originalIndex,
    Action<Guid?> onApplied) : IUndoableCommand
{
    public string Description => $"Remove {layer.Name}";

    public void Execute()
    {
        composition.RemoveLayer(layer.LayerId);
        onApplied(null);
    }

    public void Undo()
    {
        composition.InsertLayer(originalIndex, layer);
        onApplied(layer.LayerId);
    }
}

internal sealed class RenameLayerCommand(
    Layer layer,
    string newName,
    Action<Guid?> onApplied) : IUndoableCommand
{
    private readonly string _oldName = layer.Name;
    private readonly string _validatedNewName = DomainValidation.RequireNonEmptyName(newName, nameof(newName));

    public string Description => $"Rename {layer.Name}";

    public void Execute()
    {
        layer.Rename(_validatedNewName);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.Rename(_oldName);
        onApplied(layer.LayerId);
    }
}

internal sealed class ReorderLayerCommand(
    Composition composition,
    Guid layerId,
    int oldIndex,
    int newIndex,
    Action<Guid?> onApplied) : IUndoableCommand
{
    public string Description => "Reorder Layer";

    public void Execute()
    {
        composition.MoveLayer(layerId, newIndex);
        onApplied(layerId);
    }

    public void Undo()
    {
        composition.MoveLayer(layerId, oldIndex);
        onApplied(layerId);
    }
}

internal sealed class SetLayerVisibilityCommand(
    Layer layer,
    bool newVisibility,
    Action<Guid?> onApplied) : IUndoableCommand
{
    private readonly bool _oldVisibility = layer.IsVisible;

    public string Description => newVisibility ? $"Show {layer.Name}" : $"Hide {layer.Name}";

    public void Execute()
    {
        layer.IsVisible = newVisibility;
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.IsVisible = _oldVisibility;
        onApplied(layer.LayerId);
    }
}

internal sealed class SetLayerLockCommand(
    Layer layer,
    bool newLockState,
    Action<Guid?> onApplied) : IUndoableCommand
{
    private readonly bool _oldLockState = layer.IsLocked;

    public string Description => newLockState ? $"Lock {layer.Name}" : $"Unlock {layer.Name}";

    public void Execute()
    {
        layer.IsLocked = newLockState;
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.IsLocked = _oldLockState;
        onApplied(layer.LayerId);
    }
}

internal sealed class SetLayerOpacityCommand(
    Layer layer,
    double newOpacity,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private readonly double _oldOpacity = layer.Opacity;
    private double _targetOpacity = DomainValidation.ValidateOpacity(newOpacity);

    public string Description => $"Change Opacity ({layer.Name})";
    public string MergeKey => $"opacity:{layer.LayerId}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        layer.SetOpacity(_targetOpacity);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.SetOpacity(_oldOpacity);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not SetLayerOpacityCommand other)
        {
            return false;
        }

        _targetOpacity = other._targetOpacity;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}

internal sealed class UpdateLayerTransformCommand(
    Layer layer,
    Transform newTransform,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private readonly Transform _oldTransform = layer.Transform with { };
    private Transform _targetTransform = newTransform.Validate();

    public string Description => $"Transform {layer.Name}";
    public string MergeKey => $"transform:{layer.LayerId}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        layer.SetTransform(_targetTransform);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.SetTransform(_oldTransform);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not UpdateLayerTransformCommand other)
        {
            return false;
        }

        _targetTransform = other._targetTransform;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}

internal sealed class SetLayerTextCommand(
    Layer layer,
    string newText,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private readonly string _oldText = layer.TextContent ?? string.Empty;
    private string _targetText = newText ?? string.Empty;

    public string Description => $"Edit Text ({layer.Name})";
    public string MergeKey => $"text:{layer.LayerId}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        layer.SetTextContent(_targetText);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.SetTextContent(_oldText);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not SetLayerTextCommand other)
        {
            return false;
        }

        _targetText = other._targetText;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}

internal sealed class UpdateLayerCropCommand(
    Layer layer,
    CropRect newCrop,
    CropAspectPreset newAspectPreset,
    Action<Guid?> onApplied) : IUndoableCommand
{
    private readonly CropRect _oldCrop = layer.Crop with { };
    private readonly CropAspectPreset _oldPreset = layer.CropAspectPreset;
    private readonly CropRect _targetCrop = newCrop.Validate();

    public string Description => _targetCrop.IsCropped
        ? $"Crop {layer.Name}"
        : $"Reset Crop ({layer.Name})";

    public void Execute()
    {
        layer.SetCrop(_targetCrop, newAspectPreset);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.SetCrop(_oldCrop, _oldPreset);
        onApplied(layer.LayerId);
    }
}

internal sealed class UpdateLayerTextStyleCommand(
    Layer layer,
    TextStyle newStyle,
    string description,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private readonly TextStyle _oldStyle = layer.TextStyle with { };
    private TextStyle _targetStyle = newStyle.Validate();

    public string Description => string.IsNullOrWhiteSpace(description)
        ? $"Update Text Style ({layer.Name})"
        : description;
    public string MergeKey => $"text-style:{layer.LayerId}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        layer.SetTextStyle(_targetStyle);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.SetTextStyle(_oldStyle);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not UpdateLayerTextStyleCommand other)
        {
            return false;
        }

        _targetStyle = other._targetStyle;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}

internal sealed class UpdateLayerTimingCommand(
    Layer layer,
    TimeSpan newStartTime,
    TimeSpan newDuration,
    Action<Guid?> onApplied) : IMergeableUndoableCommand
{
    private readonly TimeSpan _oldStart = layer.StartTime;
    private readonly TimeSpan _oldDuration = layer.Duration;
    private TimeSpan _targetStart = DomainValidation.ValidateNonNegativeTime(newStartTime, nameof(newStartTime));
    private TimeSpan _targetDuration = DomainValidation.ValidatePositiveDuration(newDuration, nameof(newDuration));

    public string Description => $"Adjust Timing ({layer.Name})";
    public string MergeKey => $"timing:{layer.LayerId}";
    public DateTimeOffset TimestampUtc { get; private set; } = DateTimeOffset.UtcNow;

    public void Execute()
    {
        layer.SetTiming(_targetStart, _targetDuration);
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        layer.SetTiming(_oldStart, _oldDuration);
        onApplied(layer.LayerId);
    }

    public bool TryMerge(IMergeableUndoableCommand next)
    {
        if (next is not UpdateLayerTimingCommand other)
        {
            return false;
        }

        _targetStart = other._targetStart;
        _targetDuration = other._targetDuration;
        TimestampUtc = other.TimestampUtc;
        return true;
    }
}

internal sealed class MoveAndReorderLayerCommand(
    Composition composition,
    Layer layer,
    int oldIndex,
    int targetIndex,
    TimeSpan oldStart,
    TimeSpan oldDuration,
    TimeSpan newStart,
    TimeSpan newDuration,
    Action<Guid?> onApplied) : IUndoableCommand
{
    public string Description => $"Move & Reorder {layer.Name}";

    public void Execute()
    {
        layer.SetTiming(newStart, newDuration);
        if (oldIndex != targetIndex)
        {
            composition.MoveLayer(layer.LayerId, targetIndex);
        }
        onApplied(layer.LayerId);
    }

    public void Undo()
    {
        if (oldIndex != targetIndex)
        {
            composition.MoveLayer(layer.LayerId, oldIndex);
        }
        layer.SetTiming(oldStart, oldDuration);
        onApplied(layer.LayerId);
    }
}

internal sealed class SplitLayerCommand(
    Composition composition,
    Layer originalLayer,
    Layer rightSegmentLayer,
    int insertIndex,
    TimeSpan originalStart,
    TimeSpan originalDuration,
    TimeSpan leftDuration,
    Action<Guid?> onApplied) : IUndoableCommand
{
    public string Description => $"Split {originalLayer.Name}";

    public void Execute()
    {
        originalLayer.SetTiming(originalStart, leftDuration);
        composition.InsertLayer(insertIndex, rightSegmentLayer);
        onApplied(rightSegmentLayer.LayerId);
    }

    public void Undo()
    {
        composition.RemoveLayer(rightSegmentLayer.LayerId);
        originalLayer.SetTiming(originalStart, originalDuration);
        onApplied(originalLayer.LayerId);
    }
}
