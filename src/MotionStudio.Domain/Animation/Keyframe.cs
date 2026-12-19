namespace MotionStudio.Domain.Animation;

/// <summary>
/// Represents a single keyframe on an animated property, positioned by integer frame index,
/// with explicit incoming and outgoing cubic Bezier tangent handles and tangent continuity mode.
/// </summary>
public sealed class Keyframe
{
    public Guid KeyframeId { get; }
    public long Frame { get; private set; }
    public double Value { get; private set; }
    public KeyframeInterpolation Interpolation { get; set; }
    public BezierHandle? InHandle { get; private set; }
    public BezierHandle? OutHandle { get; private set; }
    public TangentMode TangentMode { get; set; }

    public BezierHandle EffectiveInHandle
        => InHandle ?? BezierHandle.GetDefaultHandles(Interpolation).InHandle;

    public BezierHandle EffectiveOutHandle
        => OutHandle ?? BezierHandle.GetDefaultHandles(Interpolation).OutHandle;

    public Keyframe(
        Guid keyframeId,
        long frame,
        double value,
        KeyframeInterpolation interpolation = KeyframeInterpolation.Linear,
        BezierHandle? inHandle = null,
        BezierHandle? outHandle = null,
        TangentMode tangentMode = TangentMode.Unified)
    {
        if (keyframeId == Guid.Empty)
        {
            throw new DomainValidationException("KeyframeId cannot be empty.", nameof(keyframeId));
        }

        if (frame < 0)
        {
            throw new DomainValidationException("Keyframe frame cannot be negative.", nameof(frame));
        }

        KeyframeId = keyframeId;
        Frame = frame;
        Value = DomainValidation.RequireFinite(value, nameof(value));
        Interpolation = interpolation;
        TangentMode = Enum.IsDefined(tangentMode) ? tangentMode : TangentMode.Unified;

        var (defaultIn, defaultOut) = BezierHandle.GetDefaultHandles(interpolation);
        InHandle = (inHandle ?? defaultIn).Validate();
        OutHandle = (outHandle ?? defaultOut).Validate();
    }

    public void SetFrame(long frame)
    {
        if (frame < 0)
        {
            throw new DomainValidationException("Keyframe frame cannot be negative.", nameof(frame));
        }

        Frame = frame;
    }

    public void SetValue(double value)
        => Value = DomainValidation.RequireFinite(value, nameof(value));

    public void SetHandles(BezierHandle? inHandle, BezierHandle? outHandle, TangentMode? tangentMode = null)
    {
        var (defaultIn, defaultOut) = BezierHandle.GetDefaultHandles(Interpolation);
        InHandle = (inHandle ?? InHandle ?? defaultIn).Validate();
        OutHandle = (outHandle ?? OutHandle ?? defaultOut).Validate();
        if (tangentMode.HasValue && Enum.IsDefined(tangentMode.Value))
        {
            TangentMode = tangentMode.Value;
        }
    }

    public Keyframe Clone(Guid? newId = null)
        => new(
            newId ?? Guid.NewGuid(),
            Frame,
            Value,
            Interpolation,
            InHandle is null ? null : InHandle with { },
            OutHandle is null ? null : OutHandle with { },
            TangentMode);
}
