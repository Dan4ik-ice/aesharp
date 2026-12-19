namespace MotionStudio.Domain.Effects;

public enum EffectParameterKind
{
    Float = 0,
    Enum = 1,
    Color = 2
}

public enum BlurQuality
{
    Low = 0,
    Medium = 1,
    High = 2
}

public enum GlowBlendMode
{
    Add = 0,
    Screen = 1,
    Normal = 2
}

public static class BuiltInEffectTypes
{
    public const string GaussianBlur = "gaussian_blur";
    public const string Glow = "glow";
    public const string DropShadow = "drop_shadow";
    public const string ColorCorrection = "color_correction";
    public const string Grayscale = "grayscale";
    public const string Invert = "invert";
    public const string Vignette = "vignette";
    public const string Sharpen = "sharpen";

    // Popular AE & CapCut GPU visual effects
    public const string ChromaticAberration = "chromatic_aberration";
    public const string Glitch = "glitch";
    public const string DirectionalBlur = "directional_blur";
    public const string RadialBlur = "radial_blur";
    public const string VhsRetro = "vhs_retro";
    public const string FilmGrain = "film_grain";
    public const string Pixelate = "pixelate";
    public const string CameraShake = "camera_shake";
}
