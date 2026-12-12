namespace MotionStudio.Domain;

/// <summary>
/// Supported aspect ratio presets for non-destructive image/video layer cropping.
/// </summary>
public enum CropAspectPreset
{
    Original = 0,
    Free = 1,
    Square1x1 = 2,
    Landscape16x9 = 3,
    Portrait9x16 = 4,
    Classic4x3 = 5,
    Wide16x10 = 6
}

/// <summary>
/// Normalized non-destructive crop region in layer UV space [0.0 .. 1.0].
/// </summary>
public sealed record CropRect(
    double Left = 0.0,
    double Top = 0.0,
    double Right = 1.0,
    double Bottom = 1.0)
{
    public const double MinNormalizedSpan = 0.02;

    public static CropRect Full { get; } = new(0.0, 0.0, 1.0, 1.0);

    public double Width => Math.Max(0.0, Right - Left);
    public double Height => Math.Max(0.0, Bottom - Top);

    public bool IsCropped =>
        Left > 0.0005 ||
        Top > 0.0005 ||
        Right < 0.9995 ||
        Bottom < 0.9995;

    public CropRect Validate()
    {
        var left = double.IsFinite(Left) ? Math.Clamp(Left, 0.0, 1.0 - MinNormalizedSpan) : 0.0;
        var top = double.IsFinite(Top) ? Math.Clamp(Top, 0.0, 1.0 - MinNormalizedSpan) : 0.0;
        var right = double.IsFinite(Right) ? Math.Clamp(Right, left + MinNormalizedSpan, 1.0) : 1.0;
        var bottom = double.IsFinite(Bottom) ? Math.Clamp(Bottom, top + MinNormalizedSpan, 1.0) : 1.0;

        return new CropRect(
            Math.Round(left, 6),
            Math.Round(top, 6),
            Math.Round(right, 6),
            Math.Round(bottom, 6));
    }

    public static double? GetTargetAspectRatio(CropAspectPreset preset) => preset switch
    {
        CropAspectPreset.Square1x1 => 1.0,
        CropAspectPreset.Landscape16x9 => 16.0 / 9.0,
        CropAspectPreset.Portrait9x16 => 9.0 / 16.0,
        CropAspectPreset.Classic4x3 => 4.0 / 3.0,
        CropAspectPreset.Wide16x10 => 16.0 / 10.0,
        _ => null
    };

    /// <summary>
    /// Calculates a centered normalized CropRect that fits the requested target aspect ratio
    /// inside a source media frame of dimensions (sourceWidth x sourceHeight).
    /// </summary>
    public static CropRect CalculateForPreset(CropAspectPreset preset, double sourceWidth, double sourceHeight)
    {
        if (preset == CropAspectPreset.Original)
        {
            return Full;
        }

        var targetAspect = GetTargetAspectRatio(preset);
        if (!targetAspect.HasValue)
        {
            return Full;
        }

        return CalculateForAspectRatio(sourceWidth, sourceHeight, targetAspect.Value);
    }

    public static CropRect CalculateForAspectRatio(double sourceWidth, double sourceHeight, double targetAspectRatio)
    {
        if (!double.IsFinite(sourceWidth) || sourceWidth <= 0.0 ||
            !double.IsFinite(sourceHeight) || sourceHeight <= 0.0 ||
            !double.IsFinite(targetAspectRatio) || targetAspectRatio <= 0.0)
        {
            return Full;
        }

        var sourceAspect = sourceWidth / sourceHeight;
        if (Math.Abs(sourceAspect - targetAspectRatio) < 0.0005)
        {
            return Full;
        }

        if (sourceAspect > targetAspectRatio)
        {
            // Source is wider than target -> crop horizontally (left & right)
            var normalizedWidth = Math.Clamp(targetAspectRatio / sourceAspect, MinNormalizedSpan, 1.0);
            var insetX = (1.0 - normalizedWidth) * 0.5;
            return new CropRect(insetX, 0.0, 1.0 - insetX, 1.0).Validate();
        }
        else
        {
            // Source is taller than target -> crop vertically (top & bottom)
            var normalizedHeight = Math.Clamp(sourceAspect / targetAspectRatio, MinNormalizedSpan, 1.0);
            var insetY = (1.0 - normalizedHeight) * 0.5;
            return new CropRect(0.0, insetY, 1.0, 1.0 - insetY).Validate();
        }
    }
}
