namespace MotionStudio.Domain.Animation;

/// <summary>
/// Normalized cubic Bezier control point in [0..1] time (X) and value (Y) space.
/// </summary>
public sealed record BezierHandle(double X, double Y)
{
    public static BezierHandle DefaultOut => new(0.42, 0.0);
    public static BezierHandle DefaultIn => new(0.58, 1.0);

    public BezierHandle Validate()
    {
        DomainValidation.RequireFinite(X, nameof(X));
        DomainValidation.RequireFinite(Y, nameof(Y));
        return this with { X = Math.Clamp(X, 0.0, 1.0) };
    }
}
