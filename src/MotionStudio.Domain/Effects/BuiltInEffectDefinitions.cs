namespace MotionStudio.Domain.Effects;

/// <summary>
/// Built-in GPU effect definitions for Motion Studio Phase 8.
/// </summary>
public static class BuiltInEffectDefinitions
{
    public static IReadOnlyList<EffectDefinition> All { get; } =
    [
        // 1. Gaussian Blur
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.GaussianBlur,
            DisplayName: "Gaussian Blur",
            Category: "Blur & Sharpen",
            Description: "Separable two-pass horizontal and vertical smooth blur",
            BackendTag: "GPU",
            Parameters:
            [
                new("radius", "Blur Radius", EffectParameterKind.Float, DefaultValue: 16.0, MinValue: 0.0, MaxValue: 150.0, Step: 0.5, Unit: "px"),
                new("horizontal", "Horizontal", EffectParameterKind.Float, DefaultValue: 100.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("vertical", "Vertical", EffectParameterKind.Float, DefaultValue: 100.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("quality", "Quality", EffectParameterKind.Enum, DefaultValue: 1.0, MinValue: 0.0, MaxValue: 2.0, Step: 1.0, UseSlider: false, IsAnimatable: false, EnumOptions: ["Low", "Medium", "High"])
            ]),

        // 2. Sharpen
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.Sharpen,
            DisplayName: "Sharpen",
            Category: "Blur & Sharpen",
            Description: "Unsharp-mask local edge contrast enhancement",
            BackendTag: "GPU",
            Parameters:
            [
                new("amount", "Amount", EffectParameterKind.Float, DefaultValue: 80.0, MinValue: 0.0, MaxValue: 300.0, Step: 1.0, Unit: "%"),
                new("radius", "Radius", EffectParameterKind.Float, DefaultValue: 1.5, MinValue: 0.5, MaxValue: 10.0, Step: 0.1, Unit: "px")
            ]),

        // 3. Color Correction
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.ColorCorrection,
            DisplayName: "Color Correction",
            Category: "Color Correction",
            Description: "Brightness, contrast, saturation, hue, gamma, temperature & tint",
            BackendTag: "GPU",
            Parameters:
            [
                new("brightness", "Brightness", EffectParameterKind.Float, DefaultValue: 0.0, MinValue: -100.0, MaxValue: 100.0, Step: 1.0),
                new("contrast", "Contrast", EffectParameterKind.Float, DefaultValue: 0.0, MinValue: -100.0, MaxValue: 100.0, Step: 1.0),
                new("saturation", "Saturation", EffectParameterKind.Float, DefaultValue: 0.0, MinValue: -100.0, MaxValue: 100.0, Step: 1.0),
                new("hue", "Hue", EffectParameterKind.Float, DefaultValue: 0.0, MinValue: -180.0, MaxValue: 180.0, Step: 1.0, Unit: "°"),
                new("gamma", "Gamma", EffectParameterKind.Float, DefaultValue: 1.0, MinValue: 0.1, MaxValue: 4.0, Step: 0.05),
                new("temperature", "Temperature", EffectParameterKind.Float, DefaultValue: 0.0, MinValue: -100.0, MaxValue: 100.0, Step: 1.0),
                new("tint", "Tint", EffectParameterKind.Float, DefaultValue: 0.0, MinValue: -100.0, MaxValue: 100.0, Step: 1.0)
            ]),

        // 4. Grayscale
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.Grayscale,
            DisplayName: "Grayscale",
            Category: "Color Correction",
            Description: "Rec.709 luminance desaturation",
            BackendTag: "GPU",
            Parameters:
            [
                new("amount", "Intensity", EffectParameterKind.Float, DefaultValue: 100.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%")
            ]),

        // 5. Invert
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.Invert,
            DisplayName: "Invert",
            Category: "Color Correction",
            Description: "RGB channel inversion preserving alpha",
            BackendTag: "GPU",
            Parameters:
            [
                new("amount", "Blend", EffectParameterKind.Float, DefaultValue: 100.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%")
            ]),

        // 6. Glow
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.Glow,
            DisplayName: "Glow",
            Category: "Stylize",
            Description: "Thresholded multi-pass optical bloom with tint & blend mode",
            BackendTag: "GPU",
            Parameters:
            [
                new("intensity", "Intensity", EffectParameterKind.Float, DefaultValue: 120.0, MinValue: 0.0, MaxValue: 400.0, Step: 1.0, Unit: "%"),
                new("threshold", "Threshold", EffectParameterKind.Float, DefaultValue: 45.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("radius", "Radius", EffectParameterKind.Float, DefaultValue: 28.0, MinValue: 0.0, MaxValue: 150.0, Step: 0.5, Unit: "px"),
                new("color", "Color", EffectParameterKind.Color, DefaultValue: 0.0, UseSlider: false, IsAnimatable: false, DefaultColorHex: "#66B2FF"),
                new("blend_mode", "Blend Mode", EffectParameterKind.Enum, DefaultValue: 0.0, MinValue: 0.0, MaxValue: 2.0, Step: 1.0, UseSlider: false, IsAnimatable: false, EnumOptions: ["Add", "Screen", "Normal"])
            ]),

        // 7. Vignette
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.Vignette,
            DisplayName: "Vignette",
            Category: "Stylize",
            Description: "Smooth radial edge darkening",
            BackendTag: "GPU",
            Parameters:
            [
                new("amount", "Amount", EffectParameterKind.Float, DefaultValue: 55.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("midpoint", "Midpoint", EffectParameterKind.Float, DefaultValue: 50.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("feather", "Feather", EffectParameterKind.Float, DefaultValue: 45.0, MinValue: 1.0, MaxValue: 100.0, Step: 1.0, Unit: "%")
            ]),

        // 8. Drop Shadow
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.DropShadow,
            DisplayName: "Drop Shadow",
            Category: "Perspective & Shadow",
            Description: "Directional alpha shadow with adjustable distance, angle & softness",
            BackendTag: "GPU",
            Parameters:
            [
                new("opacity", "Opacity", EffectParameterKind.Float, DefaultValue: 75.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("angle", "Angle", EffectParameterKind.Float, DefaultValue: 135.0, MinValue: -360.0, MaxValue: 360.0, Step: 1.0, Unit: "°"),
                new("distance", "Distance", EffectParameterKind.Float, DefaultValue: 18.0, MinValue: 0.0, MaxValue: 300.0, Step: 0.5, Unit: "px"),
                new("softness", "Softness", EffectParameterKind.Float, DefaultValue: 16.0, MinValue: 0.0, MaxValue: 120.0, Step: 0.5, Unit: "px"),
                new("color", "Shadow Color", EffectParameterKind.Color, DefaultValue: 0.0, UseSlider: false, IsAnimatable: false, DefaultColorHex: "#000000")
            ]),

        // 9. Chromatic Aberration (RGB Split)
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.ChromaticAberration,
            DisplayName: "Chromatic Aberration",
            Category: "Stylize",
            Description: "Directional optical RGB channel split with independent red/blue offsets",
            BackendTag: "GPU",
            Parameters:
            [
                new("intensity", "Intensity", EffectParameterKind.Float, DefaultValue: 12.0, MinValue: 0.0, MaxValue: 100.0, Step: 0.5, Unit: "px"),
                new("angle", "Angle", EffectParameterKind.Float, DefaultValue: 0.0, MinValue: -360.0, MaxValue: 360.0, Step: 1.0, Unit: "°"),
                new("red_offset", "Red Offset", EffectParameterKind.Float, DefaultValue: 100.0, MinValue: -200.0, MaxValue: 200.0, Step: 1.0, Unit: "%"),
                new("blue_offset", "Blue Offset", EffectParameterKind.Float, DefaultValue: -100.0, MinValue: -200.0, MaxValue: 200.0, Step: 1.0, Unit: "%")
            ]),

        // 10. Glitch / Digital Distortion
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.Glitch,
            DisplayName: "Glitch Distortion",
            Category: "Distortion",
            Description: "Digital block displacement, RGB channel shift, and scanline interference",
            BackendTag: "GPU",
            Parameters:
            [
                new("intensity", "Intensity", EffectParameterKind.Float, DefaultValue: 45.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("block_size", "Block Size", EffectParameterKind.Float, DefaultValue: 24.0, MinValue: 4.0, MaxValue: 128.0, Step: 1.0, Unit: "px"),
                new("rgb_shift", "RGB Shift", EffectParameterKind.Float, DefaultValue: 14.0, MinValue: 0.0, MaxValue: 80.0, Step: 0.5, Unit: "px"),
                new("scanline_strength", "Scanlines", EffectParameterKind.Float, DefaultValue: 30.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("speed", "Speed / Seed", EffectParameterKind.Float, DefaultValue: 12.0, MinValue: 0.0, MaxValue: 100.0, Step: 0.5)
            ]),

        // 11. Directional (Motion) Blur
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.DirectionalBlur,
            DisplayName: "Directional Blur",
            Category: "Blur & Motion",
            Description: "Linear directional motion blur along any angle",
            BackendTag: "GPU",
            Parameters:
            [
                new("angle", "Angle", EffectParameterKind.Float, DefaultValue: 0.0, MinValue: -360.0, MaxValue: 360.0, Step: 1.0, Unit: "°"),
                new("strength", "Strength", EffectParameterKind.Float, DefaultValue: 24.0, MinValue: 0.0, MaxValue: 200.0, Step: 0.5, Unit: "px")
            ]),

        // 12. Radial / Zoom Blur
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.RadialBlur,
            DisplayName: "Radial Zoom Blur",
            Category: "Blur & Motion",
            Description: "Optical radial zoom blur emanating from an adjustable center point",
            BackendTag: "GPU",
            Parameters:
            [
                new("strength", "Strength", EffectParameterKind.Float, DefaultValue: 25.0, MinValue: 0.0, MaxValue: 100.0, Step: 0.5, Unit: "%"),
                new("center_x", "Center X", EffectParameterKind.Float, DefaultValue: 50.0, MinValue: 0.0, MaxValue: 100.0, Step: 0.5, Unit: "%"),
                new("center_y", "Center Y", EffectParameterKind.Float, DefaultValue: 50.0, MinValue: 0.0, MaxValue: 100.0, Step: 0.5, Unit: "%")
            ]),

        // 13. VHS / Retro CRT
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.VhsRetro,
            DisplayName: "VHS / Retro CRT",
            Category: "Retro",
            Description: "Analog CRT scanlines, tape noise, chroma bleed, and tracking jitter",
            BackendTag: "GPU",
            Parameters:
            [
                new("scanlines", "Scanlines", EffectParameterKind.Float, DefaultValue: 45.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("noise", "Noise / Grain", EffectParameterKind.Float, DefaultValue: 25.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("color_bleed", "Color Bleed", EffectParameterKind.Float, DefaultValue: 40.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("tracking_jitter", "Tracking Jitter", EffectParameterKind.Float, DefaultValue: 20.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%")
            ]),

        // 14. Film Grain
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.FilmGrain,
            DisplayName: "Film Grain",
            Category: "Retro",
            Description: "Organic photographic film grain with adjustable size and frame animation",
            BackendTag: "GPU",
            Parameters:
            [
                new("amount", "Amount", EffectParameterKind.Float, DefaultValue: 28.0, MinValue: 0.0, MaxValue: 100.0, Step: 1.0, Unit: "%"),
                new("size", "Grain Size", EffectParameterKind.Float, DefaultValue: 1.5, MinValue: 0.5, MaxValue: 8.0, Step: 0.1, Unit: "px"),
                new("animated", "Animated", EffectParameterKind.Enum, DefaultValue: 1.0, MinValue: 0.0, MaxValue: 1.0, Step: 1.0, UseSlider: false, IsAnimatable: false, EnumOptions: ["Off", "On"])
            ]),

        // 15. Pixelate / Mosaic
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.Pixelate,
            DisplayName: "Pixelate / Mosaic",
            Category: "Distortion",
            Description: "Crisp square pixel mosaic quantization",
            BackendTag: "GPU",
            Parameters:
            [
                new("block_size", "Block Size", EffectParameterKind.Float, DefaultValue: 12.0, MinValue: 1.0, MaxValue: 128.0, Step: 1.0, Unit: "px")
            ]),

        // 16. Camera Shake (UV Wiggle)
        new EffectDefinition(
            TypeId: BuiltInEffectTypes.CameraShake,
            DisplayName: "Camera Shake",
            Category: "Distortion",
            Description: "Handheld UV wiggle with mirrored edges to prevent black border tearing",
            BackendTag: "GPU",
            Parameters:
            [
                new("amplitude_x", "Amplitude X", EffectParameterKind.Float, DefaultValue: 20.0, MinValue: 0.0, MaxValue: 200.0, Step: 0.5, Unit: "px"),
                new("amplitude_y", "Amplitude Y", EffectParameterKind.Float, DefaultValue: 14.0, MinValue: 0.0, MaxValue: 200.0, Step: 0.5, Unit: "px"),
                new("frequency", "Frequency", EffectParameterKind.Float, DefaultValue: 15.0, MinValue: 0.0, MaxValue: 100.0, Step: 0.5),
                new("rotation_shake", "Rotation Shake", EffectParameterKind.Float, DefaultValue: 2.5, MinValue: 0.0, MaxValue: 45.0, Step: 0.1, Unit: "°")
            ])
    ];
}
