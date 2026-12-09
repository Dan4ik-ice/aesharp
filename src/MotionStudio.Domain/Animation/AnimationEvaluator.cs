namespace MotionStudio.Domain.Animation;

/// <summary>
/// Deterministic, UI-independent evaluator for animated layer properties.
/// </summary>
public static class AnimationEvaluator
{
    public static double Evaluate(AnimatedProperty? property, long frame, double defaultValue)
        => EvaluateKeyframes(property?.Keyframes, frame, defaultValue);

    public static double EvaluateKeyframes(IReadOnlyList<Keyframe>? keyframes, long frame, double defaultValue)
    {
        if (keyframes is null || keyframes.Count == 0)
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

        for (var i = 0; i < keyframes.Count - 1; i++)
        {
            var k1 = keyframes[i];
            var k2 = keyframes[i + 1];

            if (frame < k1.Frame || frame > k2.Frame)
            {
                continue;
            }

            if (k1.Frame == k2.Frame || frame == k2.Frame)
            {
                return k2.Value;
            }

            if (frame == k1.Frame)
            {
                return k1.Value;
            }

            var t = (double)(frame - k1.Frame) / (k2.Frame - k1.Frame);
            var easedT = ApplyInterpolation(t, k1, k2);
            return k1.Value + ((k2.Value - k1.Value) * easedT);
        }

        return keyframes[^1].Value;
    }

    public static double EvaluateAtTime(AnimatedProperty? property, double timeSeconds, double frameRate, double defaultValue)
    {
        var frame = (long)Math.Round(Math.Max(0.0, timeSeconds) * Math.Max(1.0, frameRate));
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
            Evaluate(layer.GetAnimatedProperty(AnimatedPropertyType.Opacity), frame, layer.Opacity));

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

    private static double ApplyInterpolation(double t, Keyframe k1, Keyframe k2)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return k1.Interpolation switch
        {
            KeyframeInterpolation.Linear => t,
            KeyframeInterpolation.EaseIn => t * t * t,
            KeyframeInterpolation.EaseOut => 1.0 - Math.Pow(1.0 - t, 3.0),
            KeyframeInterpolation.EaseInOut => t < 0.5
                ? 4.0 * t * t * t
                : 1.0 - (Math.Pow((-2.0 * t) + 2.0, 3.0) / 2.0),
            KeyframeInterpolation.Bezier => EvaluateCubicBezier(
                t,
                k1.OutHandle ?? BezierHandle.DefaultOut,
                k2.InHandle ?? BezierHandle.DefaultIn),
            _ => t
        };
    }

    private static double EvaluateCubicBezier(double targetX, BezierHandle p1, BezierHandle p2)
    {
        var low = 0.0;
        var high = 1.0;
        var u = targetX;

        for (var i = 0; i < 20; i++)
        {
            var x = SampleBezierComponent(u, p1.X, p2.X);
            if (Math.Abs(x - targetX) < 1e-6)
            {
                break;
            }

            if (x < targetX)
            {
                low = u;
            }
            else
            {
                high = u;
            }

            u = (low + high) * 0.5;
        }

        return SampleBezierComponent(u, p1.Y, p2.Y);
    }

    private static double SampleBezierComponent(double u, double c1, double c2)
    {
        var inv = 1.0 - u;
        return (3.0 * inv * inv * u * c1) + (3.0 * inv * u * u * c2) + (u * u * u);
    }
}
