namespace MotionStudio.Domain;

public enum TextHorizontalAlignment
{
    Left = 0,
    Center = 1,
    Right = 2
}

/// <summary>
/// Immutable typography and text-effect styling configuration for Text layers.
/// Completely independent of UI, SkiaSharp, and DirectX types.
/// </summary>
public sealed record TextStyle
{
    public const string DefaultFontFamily = "Segoe UI";

    // Typography
    public string FontFamily { get; init; } = DefaultFontFamily;
    public double FontSize { get; init; } = 56.0;
    public bool IsBold { get; init; } = true;
    public bool IsItalic { get; init; }
    public TextHorizontalAlignment Alignment { get; init; } = TextHorizontalAlignment.Center;
    public double LetterSpacing { get; init; } = 0.0;
    public double LineHeight { get; init; } = 1.2;
    public string TextColorHex { get; init; } = "#FFFFFF";

    // Stroke / Outline
    public bool StrokeEnabled { get; init; }
    public string StrokeColorHex { get; init; } = "#000000";
    public double StrokeThickness { get; init; } = 4.0;

    // Text Shadow
    public bool ShadowEnabled { get; init; } = true;
    public string ShadowColorHex { get; init; } = "#000000";
    public double ShadowOpacity { get; init; } = 60.0;
    public double ShadowBlurRadius { get; init; } = 4.0;
    public double ShadowOffsetX { get; init; } = 2.0;
    public double ShadowOffsetY { get; init; } = 2.0;

    // Text Glow
    public bool GlowEnabled { get; init; }
    public string GlowColorHex { get; init; } = "#4389D8";
    public double GlowRadius { get; init; } = 14.0;
    public double GlowIntensity { get; init; } = 85.0;

    // Background Box / Caption Pill
    public bool BackgroundEnabled { get; init; }
    public string BackgroundColorHex { get; init; } = "#15171A";
    public double BackgroundOpacity { get; init; } = 82.0;
    public double BackgroundPaddingX { get; init; } = 24.0;
    public double BackgroundPaddingY { get; init; } = 12.0;
    public double BackgroundCornerRadius { get; init; } = 12.0;

    // Gradient Fill
    public bool GradientEnabled { get; init; }
    public string GradientStartColorHex { get; init; } = "#FFFFFF";
    public string GradientEndColorHex { get; init; } = "#4389D8";
    public double GradientAngle { get; init; } = 90.0;

    public static TextStyle Default { get; } = new();

    public TextStyle Validate()
    {
        return this with
        {
            FontFamily = string.IsNullOrWhiteSpace(FontFamily) ? DefaultFontFamily : FontFamily.Trim(),
            FontSize = ClampFinite(FontSize, 8.0, 400.0, 56.0),
            Alignment = Enum.IsDefined(Alignment) ? Alignment : TextHorizontalAlignment.Center,
            LetterSpacing = ClampFinite(LetterSpacing, -20.0, 120.0, 0.0),
            LineHeight = ClampFinite(LineHeight, 0.6, 3.0, 1.2),
            TextColorHex = NormalizeHex(TextColorHex, "#FFFFFF"),

            StrokeColorHex = NormalizeHex(StrokeColorHex, "#000000"),
            StrokeThickness = ClampFinite(StrokeThickness, 0.0, 40.0, 4.0),

            ShadowColorHex = NormalizeHex(ShadowColorHex, "#000000"),
            ShadowOpacity = ClampFinite(ShadowOpacity, 0.0, 100.0, 60.0),
            ShadowBlurRadius = ClampFinite(ShadowBlurRadius, 0.0, 64.0, 4.0),
            ShadowOffsetX = ClampFinite(ShadowOffsetX, -120.0, 120.0, 2.0),
            ShadowOffsetY = ClampFinite(ShadowOffsetY, -120.0, 120.0, 2.0),

            GlowColorHex = NormalizeHex(GlowColorHex, "#4389D8"),
            GlowRadius = ClampFinite(GlowRadius, 0.0, 64.0, 14.0),
            GlowIntensity = ClampFinite(GlowIntensity, 0.0, 200.0, 85.0),

            BackgroundColorHex = NormalizeHex(BackgroundColorHex, "#15171A"),
            BackgroundOpacity = ClampFinite(BackgroundOpacity, 0.0, 100.0, 82.0),
            BackgroundPaddingX = ClampFinite(BackgroundPaddingX, 0.0, 160.0, 24.0),
            BackgroundPaddingY = ClampFinite(BackgroundPaddingY, 0.0, 120.0, 12.0),
            BackgroundCornerRadius = ClampFinite(BackgroundCornerRadius, 0.0, 80.0, 12.0),

            GradientStartColorHex = NormalizeHex(GradientStartColorHex, "#FFFFFF"),
            GradientEndColorHex = NormalizeHex(GradientEndColorHex, "#4389D8"),
            GradientAngle = ClampFinite(GradientAngle, -360.0, 360.0, 90.0)
        };
    }

    private static double ClampFinite(double value, double min, double max, double fallback)
        => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    public static string NormalizeHex(string? hex, string fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        var trimmed = hex.Trim();
        if (!trimmed.StartsWith('#'))
        {
            trimmed = "#" + trimmed;
        }

        if (trimmed.Length is 7 or 9)
        {
            for (var i = 1; i < trimmed.Length; i++)
            {
                if (!Uri.IsHexDigit(trimmed[i]))
                {
                    return fallback;
                }
            }

            return trimmed.ToUpperInvariant();
        }

        return fallback;
    }
}
