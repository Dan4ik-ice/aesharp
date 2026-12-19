namespace MotionStudio.Domain.Animation;

/// <summary>
/// Normalized cubic Bezier control point in [0..1] time (X) and normalized value (Y) space.
/// </summary>
public sealed record BezierHandle(double X, double Y)
{
    public const double MinY = -4.0;
    public const double MaxY = 5.0;

    public static BezierHandle DefaultOut => new(0.42, 0.0);
    public static BezierHandle DefaultIn => new(0.58, 1.0);

    public static BezierHandle LinearOut => new(0.33, 0.33);
    public static BezierHandle LinearIn => new(0.67, 0.67);

    public static BezierHandle EasyEaseOut => new(0.33, 0.0);
    public static BezierHandle EasyEaseIn => new(0.67, 1.0);

    public static BezierHandle EaseInOutHandle => new(0.42, 0.0);
    public static BezierHandle EaseInInHandle => new(1.0, 1.0);

    public static BezierHandle EaseOutOutHandle => new(0.0, 0.0);
    public static BezierHandle EaseOutInHandle => new(0.58, 1.0);

    public static (BezierHandle InHandle, BezierHandle OutHandle) GetDefaultHandles(KeyframeInterpolation interpolation)
        => interpolation switch
        {
            KeyframeInterpolation.Linear => (LinearIn, LinearOut),
            KeyframeInterpolation.EaseIn => (EaseInInHandle, EaseInOutHandle),
            KeyframeInterpolation.EaseOut => (EaseOutInHandle, EaseOutOutHandle),
            KeyframeInterpolation.EaseInOut => (EasyEaseIn, EasyEaseOut),
            KeyframeInterpolation.Hold => (LinearIn, LinearOut),
            _ => (DefaultIn, DefaultOut)
        };

    public BezierHandle Validate()
    {
        DomainValidation.RequireFinite(X, nameof(X));
        DomainValidation.RequireFinite(Y, nameof(Y));
        return this with
        {
            X = Math.Clamp(X, 0.0, 1.0),
            Y = Math.Clamp(Y, MinY, MaxY)
        };
    }
}
