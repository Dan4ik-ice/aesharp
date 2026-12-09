namespace MotionStudio.Domain;

/// <summary>
/// Immutable 2D spatial transform for a composition layer.
/// </summary>
public sealed record Transform
{
    public double PositionX { get; init; }
    public double PositionY { get; init; }
    public double ScaleX { get; init; } = 100.0;
    public double ScaleY { get; init; } = 100.0;
    public double Rotation { get; init; }
    public double AnchorPointX { get; init; }
    public double AnchorPointY { get; init; }

    public static Transform CreateDefault(double compWidth = 1920.0, double compHeight = 1080.0)
        => new()
        {
            PositionX = compWidth / 2.0,
            PositionY = compHeight / 2.0,
            ScaleX = 100.0,
            ScaleY = 100.0,
            Rotation = 0.0,
            AnchorPointX = 0.0,
            AnchorPointY = 0.0
        };

    public Transform Validate()
    {
        DomainValidation.RequireFinite(PositionX, nameof(PositionX));
        DomainValidation.RequireFinite(PositionY, nameof(PositionY));
        DomainValidation.RequireFinite(ScaleX, nameof(ScaleX));
        DomainValidation.RequireFinite(ScaleY, nameof(ScaleY));
        DomainValidation.RequireFinite(Rotation, nameof(Rotation));
        DomainValidation.RequireFinite(AnchorPointX, nameof(AnchorPointX));
        DomainValidation.RequireFinite(AnchorPointY, nameof(AnchorPointY));

        if (ScaleX < -10000.0 || ScaleX > 10000.0 || ScaleY < -10000.0 || ScaleY > 10000.0)
        {
            throw new DomainValidationException("Scale must be within [-10000, 10000] percent.", nameof(ScaleX));
        }

        return this;
    }
}
