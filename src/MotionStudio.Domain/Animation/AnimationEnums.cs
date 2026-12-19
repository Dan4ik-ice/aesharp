namespace MotionStudio.Domain.Animation;

public enum KeyframeInterpolation
{
    Linear,
    EaseIn,
    EaseOut,
    EaseInOut,
    Bezier,
    Hold
}

public enum TangentMode
{
    Unified = 0,
    Broken = 1
}

public enum AnimatedPropertyType
{
    PositionX,
    PositionY,
    ScaleX,
    ScaleY,
    Rotation,
    Opacity
}
