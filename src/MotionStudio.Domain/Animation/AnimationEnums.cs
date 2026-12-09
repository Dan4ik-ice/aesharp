namespace MotionStudio.Domain.Animation;

public enum KeyframeInterpolation
{
    Linear,
    EaseIn,
    EaseOut,
    EaseInOut,
    Bezier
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
