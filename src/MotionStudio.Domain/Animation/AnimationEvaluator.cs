namespace MotionStudio.Domain.Animation;

/// <summary>
/// Deterministic, UI-independent evaluator for animated layer properties supporting
/// Linear, EaseIn, EaseOut, EaseInOut, Hold, and accurate cubic Bezier curves.
/// </summary>
public static class AnimationEvaluator
{
    public static double Evaluate(AnimatedProperty? property, long frame, double defaultValue)
        => EvaluateKeyframes(property?.Keyframes, (double)frame, defaultValue);

    public static double Evaluate(AnimatedProperty? property, double frame, double defaultValue)
        => EvaluateKeyframes(property?.Keyframes, frame, defaultValue);

    public static double EvaluateKeyframes(IReadOnlyList<Keyframe>? keyframes, long frame, double defaultValue)
        => EvaluateKeyframes(keyframes, (double)frame, defaultValue);

    public static double EvaluateKeyframes(IReadOnlyList<Keyframe>? keyframes, double frame, double defaultValue)
    {
        if (keyframes is null || keyframes.Count == 0 || !double.IsFinite(frame))
        {
            return defaultValue;
        }

        if (keyframes.Count == 1 || frame <= keyframes[0].Frame)
        {
            return keyframes[0].Value;
        }

        if (frame >= keyframes[^1].Frame)
        {
            return keyframes[^1].Value;
        }

        // O(log K) binary search for the bracketing keyframe interval [k1, k2] where k1.Frame <= frame <= k2.Frame
        var low = 0;
        var high = keyframes.Count - 1;
        while (low + 1 < high)
        {
            var mid = low + ((high - low) >> 1);
            if (keyframes[mid].Frame <= frame)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        var k1 = keyframes[low];
        var k2 = keyframes[low + 1];

        if (k1.Frame == k2.Frame || frame >= k2.Frame)
        {
            return k2.Value;
        }

        if (frame <= k1.Frame || k1.Interpolation == KeyframeInterpolation.Hold)
        {
            return k1.Value;
        }

        var span = (double)(k2.Frame - k1.Frame);
        if (span <= 0.0)
        {
            return k2.Value;
        }

        var t = (frame - k1.Frame) / span;
        var easedT = ApplyInterpolation(t, k1, k2);
        return k1.Value + ((k2.Value - k1.Value) * easedT);
    }

    public static double EvaluateAtTime(AnimatedProperty? property, double timeSeconds, double frameRate, double defaultValue)
    {
        var frame = Math.Max(0.0, timeSeconds) * Math.Max(1.0, frameRate);
        return Evaluate(property, frame, defaultValue);
    }

    public static (Transform Transform, double Opacity) EvaluateLayerState(Layer layer, long frame)
    {
        ArgumentNullException.ThrowIfNull(layer);

        var posX = Evaluate(layer.GetAnimatedProperty(AnimatedPropertyType.PositionX), frame, layer.Transform.PositionX);
        var posY = Evaluate(layer.GetAnimatedProperty(AnimatedPropertyType.PositionY), frame, layer.Transform.PositionY);
        var scaleX = Evaluate(layer.GetAnimatedProperty(AnimatedPropertyType.ScaleX), frame, layer.Transform.ScaleX);
        var scaleY = Evaluate(layer.GetAnimatedProperty(AnimatedPropertyType.ScaleY), frame, layer.Transform.ScaleY);
        var rotation = Evaluate(layer.GetAnimatedProperty(AnimatedPropertyType.Rotation), frame, layer.Transform.Rotation);
        var opacity = DomainValidation.ValidateOpacity(
            Math.Clamp(Evaluate(layer.GetAnimatedProperty(AnimatedPropertyType.Opacity), frame, layer.Opacity), 0.0, 100.0));

        var transform = layer.Transform with
        {
            PositionX = posX,
            PositionY = posY,
            ScaleX = scaleX,
            ScaleY = scaleY,
            Rotation = rotation
        };

        return (transform, opacity);
    }

    /// <summary>
    /// Solves the 1D cubic Bezier easing curve B(u) = (x(u), y(u)) with endpoints (0,0) and (1,1)
    /// and control points p1=(x1,y1), p2=(x2,y2) for y at a given normalized time targetX in [0,1].
    /// Uses a guarded hybrid Newton-Raphson + bisection root-finder to prevent division-by-zero
    /// and oscillation even at degenerate or vertical tangent slopes.
    /// </summary>
    public static double SolveCubicBezier(double targetX, BezierHandle p1, BezierHandle p2)
    {
        if (!double.IsFinite(targetX) || targetX <= 0.0)
        {
            return 0.0;
        }

        if (targetX >= 1.0)
        {
            return 1.0;
        }

        var x1 = double.IsFinite(p1.X) ? Math.Clamp(p1.X, 0.0, 1.0) : 0.42;
        var y1 = double.IsFinite(p1.Y) ? Math.Clamp(p1.Y, BezierHandle.MinY, BezierHandle.MaxY) : 0.0;
        var x2 = double.IsFinite(p2.X) ? Math.Clamp(p2.X, 0.0, 1.0) : 0.58;
        var y2 = double.IsFinite(p2.Y) ? Math.Clamp(p2.Y, BezierHandle.MinY, BezierHandle.MaxY) : 1.0;

        // Exact identity short-circuit when control points lie on the diagonal
        if (Math.Abs(x1 - y1) < 1e-9 && Math.Abs(x2 - y2) < 1e-9)
        {
            return targetX;
        }

        // Polynomial coefficients for x(u) = ((ax * u + bx) * u + cx) * u
        var cx = 3.0 * x1;
        var bx = 3.0 * (x2 - x1) - cx;
        var ax = 1.0 - cx - bx;

        // Polynomial coefficients for y(u) = ((ay * u + by) * u + cy) * u
        var cy = 3.0 * y1;
        var by = 3.0 * (y2 - y1) - cy;
        var ay = 1.0 - cy - by;

        const double epsilon = 1e-7;
        var low = 0.0;
        var high = 1.0;
        var u = targetX;

        // Phase 1: Hybrid Newton-Raphson constrained strictly inside [low, high]
        for (var i = 0; i < 8; i++)
        {
            var x = (((ax * u) + bx) * u + cx) * u;
            var error = x - targetX;
            if (Math.Abs(error) < epsilon)
            {
                return (((ay * u) + by) * u + cy) * u;
            }

            if (error < 0.0)
            {
                low = u;
            }
            else
            {
                high = u;
            }

            var dx = ((3.0 * ax * u) + (2.0 * bx)) * u + cx;
            if (Math.Abs(dx) > 1e-9)
            {
                var candidate = u - (error / dx);
                if (candidate > low && candidate < high)
                {
                    u = candidate;
                    continue;
                }
            }

            u = 0.5 * (low + high);
        }

        // Phase 2: Guaranteed bisection refinement on the narrowed bracket [low, high]
        for (var i = 0; i < 32; i++)
        {
            var x = (((ax * u) + bx) * u + cx) * u;
            var error = x - targetX;
            if (Math.Abs(error) < epsilon || (high - low) < 1e-9)
            {
                break;
            }

            if (error < 0.0)
            {
                low = u;
            }
            else
            {
                high = u;
            }

            u = 0.5 * (low + high);
        }

        return (((ay * u) + by) * u + cy) * u;
    }

    private static double ApplyInterpolation(double t, Keyframe k1, Keyframe k2)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return k1.Interpolation switch
        {
            KeyframeInterpolation.Linear => t,
            KeyframeInterpolation.Hold => 0.0,
            KeyframeInterpolation.EaseIn => t * t * t,
            KeyframeInterpolation.EaseOut => 1.0 - Math.Pow(1.0 - t, 3.0),
            KeyframeInterpolation.EaseInOut => t < 0.5
                ? 4.0 * t * t * t
                : 1.0 - (Math.Pow((-2.0 * t) + 2.0, 3.0) / 2.0),
            KeyframeInterpolation.Bezier => SolveCubicBezier(
                t,
                k1.OutHandle ?? BezierHandle.DefaultOut,
                k2.InHandle ?? BezierHandle.DefaultIn),
            _ => t
        };
    }
}
