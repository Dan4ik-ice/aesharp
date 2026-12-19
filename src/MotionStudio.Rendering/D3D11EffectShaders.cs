using System.Runtime.InteropServices;

namespace MotionStudio.Rendering;

/// <summary>
/// HLSL Shader Model 5.0 pixel shaders and 16-byte aligned constant buffer layout
/// for Motion Studio's non-destructive GPU effect chain.
/// </summary>
internal static class D3D11EffectShaders
{
    /// <summary>
    /// 80-byte (5 x float4) constant buffer shared across all GPU effect passes.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 16)]
    internal struct EffectConstants
    {
        public float TexelWidth;
        public float TexelHeight;
        public float DirectionX;
        public float DirectionY;

        public float Param0X;
        public float Param0Y;
        public float Param0Z;
        public float Param0W;

        public float Param1X;
        public float Param1Y;
        public float Param1Z;
        public float Param1W;

        public float ColorR;
        public float ColorG;
        public float ColorB;
        public float ColorA;

        public float SubMode;
        public float Quality;
        public float Opacity;
        public float ChannelMode;
    }

    internal const string HlslSource = """
cbuffer EffectParams : register(b0)
{
    float2 TexelSize;
    float2 Direction;
    float4 Param0;
    float4 Param1;
    float4 EffectColor;
    float  SubMode;
    float  Quality;
    float  Opacity;
    float  ChannelMode;
};

Texture2D InputTex0 : register(t0);
Texture2D InputTex1 : register(t1);
SamplerState LinearSampler : register(s0);

struct PsInput
{
    float4 Position : SV_POSITION;
    float2 Uv       : TEXCOORD0;
};

float3 SafeUnpremultiply(float4 premul)
{
    return (premul.a > 0.0001f) ? saturate(premul.rgb / premul.a) : float3(0.0f, 0.0f, 0.0f);
}

// 1. Separable Gaussian Blur (Horizontal or Vertical pass on premultiplied RGBA)
float4 PsSeparableBlur(PsInput input) : SV_TARGET
{
    float radiusPx = Param0.x;
    if (radiusPx <= 0.05f)
    {
        return InputTex0.Sample(LinearSampler, input.Uv);
    }

    int halfTaps = (Quality > 1.5f) ? 16 : ((Quality > 0.5f) ? 8 : 4);
    float stepPx = max(0.5f, radiusPx / (float)halfTaps);
    float2 stepUv = Direction * TexelSize * stepPx;

    float4 accum = float4(0.0f, 0.0f, 0.0f, 0.0f);
    float weightSum = 0.0f;

    [unroll]
    for (int i = -16; i <= 16; ++i)
    {
        if (abs(i) <= halfTaps)
        {
            float norm = (float)i / (float)halfTaps;
            float w = exp(-2.25f * norm * norm);
            float2 sampleUv = input.Uv + stepUv * (float)i;
            // Outside composition bounds is transparent (0,0,0,0) so blur fades naturally at canvas edges
            float4 s = (sampleUv.x < 0.0f || sampleUv.x > 1.0f || sampleUv.y < 0.0f || sampleUv.y > 1.0f)
                ? float4(0.0f, 0.0f, 0.0f, 0.0f)
                : InputTex0.SampleLevel(LinearSampler, sampleUv, 0.0f);
            accum += s * w;
            weightSum += w;
        }
    }

    return (weightSum > 0.0001f) ? (accum / weightSum) : float4(0.0f, 0.0f, 0.0f, 0.0f);
}

// 2a. Glow bright-pass threshold extraction
float4 PsGlowExtract(PsInput input) : SV_TARGET
{
    float4 src = InputTex0.Sample(LinearSampler, input.Uv);
    if (src.a <= 0.0001f)
    {
        return float4(0.0f, 0.0f, 0.0f, 0.0f);
    }

    float3 rgb = SafeUnpremultiply(src);
    float luma = dot(rgb, float3(0.2126f, 0.7152f, 0.0722f));
    float peak = max(luma, max(rgb.r, max(rgb.g, rgb.b)));
    float threshold = saturate(Param0.x);
    float knee = max(0.04f, 1.0f - threshold);
    float factor = saturate((peak - threshold) / knee);
    float outA = src.a * factor;
    return float4(rgb * outA, outA);
}

// 2b. Glow composite (InputTex0 = original layer, InputTex1 = blurred bright pass)
float4 PsGlowComposite(PsInput input) : SV_TARGET
{
    float4 orig = InputTex0.Sample(LinearSampler, input.Uv);
    float4 bloom = InputTex1.Sample(LinearSampler, input.Uv);

    float intensity = max(0.0f, Param0.x);
    float bloomStrength = max(bloom.a, max(bloom.r, max(bloom.g, bloom.b)));
    float3 glowRgb = EffectColor.rgb * (bloom.rgb * 0.35f + bloomStrength * 0.65f) * intensity;
    float glowA = saturate(bloomStrength * min(1.5f, intensity));

    float3 outRgb;
    if (SubMode < 0.5f)
    {
        // Add
        outRgb = saturate(orig.rgb + glowRgb);
    }
    else if (SubMode < 1.5f)
    {
        // Screen
        outRgb = 1.0f - ((1.0f - saturate(orig.rgb)) * (1.0f - saturate(glowRgb)));
    }
    else
    {
        // Normal halo + soft tint
        outRgb = saturate(orig.rgb + glowRgb * (1.0f - orig.a * 0.45f));
    }

    float outA = saturate(orig.a + glowA * (1.0f - orig.a));
    outA = max(outA, max(outRgb.r, max(outRgb.g, outRgb.b)));
    return float4(outRgb, outA);
}

// 3a. Drop Shadow offset alpha extraction
float4 PsDropShadowExtract(PsInput input) : SV_TARGET
{
    float2 shiftedUv = input.Uv - Direction;
    if (shiftedUv.x < 0.0f || shiftedUv.x > 1.0f || shiftedUv.y < 0.0f || shiftedUv.y > 1.0f)
    {
        return float4(0.0f, 0.0f, 0.0f, 0.0f);
    }

    float shiftedA = InputTex0.Sample(LinearSampler, shiftedUv).a;
    float a = saturate(shiftedA * saturate(EffectColor.a));
    return float4(EffectColor.rgb * a, a);
}

// 3b. Drop Shadow Porter-Duff Foreground OVER Shadow composite
float4 PsDropShadowComposite(PsInput input) : SV_TARGET
{
    float4 fg = InputTex0.Sample(LinearSampler, input.Uv);
    float4 shadow = InputTex1.Sample(LinearSampler, input.Uv);
    return saturate(fg + shadow * (1.0f - saturate(fg.a)));
}

// 4. Color Correction (Brightness, Contrast, Saturation, Hue, Gamma, Temperature, Tint)
float4 PsColorCorrection(PsInput input) : SV_TARGET
{
    float4 src = InputTex0.Sample(LinearSampler, input.Uv);
    float a = saturate(src.a);
    if (a <= 0.0001f)
    {
        return float4(0.0f, 0.0f, 0.0f, 0.0f);
    }

    float3 rgb = SafeUnpremultiply(src);

    float brightness = Param0.x;   // -1..+1
    float contrast   = Param0.y;   // -1..+1
    float saturation = Param0.z;   // -1..+1
    float hueRad     = Param0.w;   // radians
    float gamma      = max(0.1f, Param1.x);
    float temp       = Param1.y;   // -1..+1
    float tint       = Param1.z;   // -1..+1

    // Temperature (warm/cool) & Tint (green/magenta)
    rgb.r += temp * 0.18f - tint * 0.05f;
    rgb.g += tint * 0.15f;
    rgb.b -= temp * 0.18f + tint * 0.05f;

    // Brightness
    rgb += brightness * 0.5f;

    // Contrast around 0.5 pivot
    float cFactor = (contrast >= 0.0f) ? (1.0f + contrast * 2.0f) : (1.0f + contrast * 0.85f);
    rgb = (rgb - 0.5f) * cFactor + 0.5f;

    // Hue rotation around neutral gray diagonal (Rodrigues formula)
    if (abs(hueRad) > 0.0001f)
    {
        float3 axis = float3(0.57735027f, 0.57735027f, 0.57735027f);
        float cosA = cos(hueRad);
        float sinA = sin(hueRad);
        rgb = rgb * cosA + cross(axis, rgb) * sinA + axis * dot(axis, rgb) * (1.0f - cosA);
    }

    // Saturation (Rec.709 luminance)
    float luma = dot(rgb, float3(0.2126f, 0.7152f, 0.0722f));
    rgb = lerp(float3(luma, luma, luma), rgb, max(0.0f, 1.0f + saturation));

    // Gamma
    rgb = pow(max(rgb, 0.0f), 1.0f / gamma);
    rgb = saturate(rgb);

    return float4(rgb * a, a);
}

// 5. Basic Effects: SubMode 0 = Grayscale, 1 = Invert, 2 = Vignette, 3 = Sharpen
float4 PsBasicEffect(PsInput input) : SV_TARGET
{
    float4 src = InputTex0.Sample(LinearSampler, input.Uv);
    float a = saturate(src.a);
    if (a <= 0.0001f)
    {
        return float4(0.0f, 0.0f, 0.0f, 0.0f);
    }

    float3 rgb = SafeUnpremultiply(src);

    if (SubMode < 0.5f)
    {
        // Grayscale
        float amount = saturate(Param0.x);
        float luma = dot(rgb, float3(0.2126f, 0.7152f, 0.0722f));
        rgb = lerp(rgb, float3(luma, luma, luma), amount);
    }
    else if (SubMode < 1.5f)
    {
        // Invert
        float amount = saturate(Param0.x);
        rgb = lerp(rgb, 1.0f - rgb, amount);
    }
    else if (SubMode < 2.5f)
    {
        // Vignette
        float amount   = saturate(Param0.x);
        float midpoint = saturate(Param0.y);
        float feather  = max(0.02f, saturate(Param0.z));
        float dist = length((input.Uv - 0.5f) * 2.0f) * 0.70710678f;
        float edge0 = saturate(midpoint - feather * 0.5f);
        float edge1 = min(1.25f, edge0 + feather);
        float vig = smoothstep(edge0, edge1, dist);
        rgb *= (1.0f - saturate(vig * amount));
    }
    else
    {
        // Sharpen (unsharp mask 8-neighbor kernel across full premultiplied RGBA so both RGB edges and soft alpha edges sharpen)
        float amount = max(0.0f, Param0.x);
        float2 stepUv = TexelSize * max(0.5f, Param0.y);

        float4 n0 = InputTex0.Sample(LinearSampler, saturate(input.Uv + float2(-stepUv.x, 0.0f)));
        float4 n1 = InputTex0.Sample(LinearSampler, saturate(input.Uv + float2( stepUv.x, 0.0f)));
        float4 n2 = InputTex0.Sample(LinearSampler, saturate(input.Uv + float2(0.0f, -stepUv.y)));
        float4 n3 = InputTex0.Sample(LinearSampler, saturate(input.Uv + float2(0.0f,  stepUv.y)));
        float4 d0 = InputTex0.Sample(LinearSampler, saturate(input.Uv + float2(-stepUv.x, -stepUv.y)));
        float4 d1 = InputTex0.Sample(LinearSampler, saturate(input.Uv + float2( stepUv.x, -stepUv.y)));
        float4 d2 = InputTex0.Sample(LinearSampler, saturate(input.Uv + float2(-stepUv.x,  stepUv.y)));
        float4 d3 = InputTex0.Sample(LinearSampler, saturate(input.Uv + float2( stepUv.x,  stepUv.y)));

        float4 neighborAvg = ((n0 + n1 + n2 + n3) * 0.15f) + ((d0 + d1 + d2 + d3) * 0.10f);
        float4 sharpened = saturate(src + (src - neighborAvg) * amount);
        sharpened.a = max(sharpened.a, max(sharpened.r, max(sharpened.g, sharpened.b)));
        return sharpened;
    }

    return float4(saturate(rgb) * a, a);
}

// 6. Final processed layer presentation onto main composition RTV (applies layer Opacity & Channel View)
float4 PsFinalEffectPresent(PsInput input) : SV_TARGET
{
    float op = saturate(Opacity);
    if (op <= 0.0001f)
    {
        discard;
    }

    float4 premul = InputTex0.Sample(LinearSampler, input.Uv) * op;
    if (ChannelMode < 0.5f)
    {
        return premul;
    }

    float a = saturate(premul.a);
    float3 straight = (a > 0.0001f) ? saturate(premul.rgb / a) : float3(0.0f, 0.0f, 0.0f);
    if (ChannelMode < 1.5f)
    {
        return float4(a, a, a, a);
    }
    if (ChannelMode < 2.5f)
    {
        return float4(straight.r * a, 0.0f, 0.0f, a);
    }
    if (ChannelMode < 3.5f)
    {
        return float4(0.0f, straight.g * a, 0.0f, a);
    }
    return float4(0.0f, 0.0f, straight.b * a, a);
}

float Hash21(float2 p)
{
    p = frac(p * float2(123.34f, 456.21f));
    p += dot(p, p + 45.32f);
    return frac(p.x * p.y);
}

float2 MirrorUv(float2 uv)
{
    float2 t = abs(fmod(uv, 2.0f));
    return saturate(float2(
        (t.x > 1.0f) ? (2.0f - t.x) : t.x,
        (t.y > 1.0f) ? (2.0f - t.y) : t.y));
}

// 7. Stylize & Distortion Effects:
//    SubMode 0 = Chromatic Aberration (RGB Split)
//    SubMode 1 = Glitch / Digital Distortion
//    SubMode 2 = Pixelate / Mosaic
//    SubMode 3 = Camera Shake (UV Wiggle with mirrored edges)
float4 PsStylizeDistortEffect(PsInput input) : SV_TARGET
{
    if (SubMode < 0.5f)
    {
        // Chromatic Aberration (RGB Split)
        float intensityPx = max(0.0f, Param0.x);
        float redScale = Param0.y;
        float blueScale = Param0.z;
        float2 axisUv = Direction * TexelSize * intensityPx;

        float4 sR = InputTex0.Sample(LinearSampler, saturate(input.Uv + axisUv * redScale));
        float4 sG = InputTex0.Sample(LinearSampler, input.Uv);
        float4 sB = InputTex0.Sample(LinearSampler, saturate(input.Uv + axisUv * blueScale));

        float3 rgbR = SafeUnpremultiply(sR);
        float3 rgbG = SafeUnpremultiply(sG);
        float3 rgbB = SafeUnpremultiply(sB);

        float outA = saturate(max(sG.a, max(sR.a, sB.a)));
        if (outA <= 0.0001f)
        {
            return float4(0.0f, 0.0f, 0.0f, 0.0f);
        }

        float3 outRgb = float3(rgbR.r * sR.a, rgbG.g * sG.a, rgbB.b * sB.a);
        outA = max(outA, max(outRgb.r, max(outRgb.g, outRgb.b)));
        return float4(saturate(outRgb), saturate(outA));
    }
    else if (SubMode < 1.5f)
    {
        // Glitch / Digital Distortion
        float intensity = saturate(Param0.x);
        float blockPx = max(4.0f, Param0.y);
        float rgbShiftPx = max(0.0f, Param0.z);
        float scanStrength = saturate(Param0.w);
        float seed = Param1.x;

        float2 pxCoord = input.Uv / max(TexelSize, float2(1e-5f, 1e-5f));
        float rowIndex = floor(pxCoord.y / blockPx);
        float colIndex = floor(pxCoord.x / (blockPx * 2.0f));

        float rowRand = Hash21(float2(rowIndex, floor(seed * 4.0f) + 1.7f));
        float blockRand = Hash21(float2(colIndex + rowIndex * 13.0f, floor(seed * 6.0f) + 5.3f));

        // Displace slices that cross the intensity threshold
        float trigger = step(1.0f - (intensity * 0.72f), rowRand);
        float blockTrigger = step(1.0f - (intensity * 0.45f), blockRand);
        float displaceX = ((rowRand - 0.5f) * 2.0f * trigger + (blockRand - 0.5f) * blockTrigger) * intensity * 0.14f;

        float2 glitchUv = float2(MirrorUv(float2(input.Uv.x + displaceX, input.Uv.y)).x, input.Uv.y);
        float shiftUv = rgbShiftPx * TexelSize.x * (0.35f + 0.65f * max(trigger, intensity));

        float4 sR = InputTex0.Sample(LinearSampler, saturate(glitchUv + float2(shiftUv, 0.0f)));
        float4 sG = InputTex0.Sample(LinearSampler, glitchUv);
        float4 sB = InputTex0.Sample(LinearSampler, saturate(glitchUv - float2(shiftUv, 0.0f)));

        float outA = saturate(max(sG.a, max(sR.a, sB.a)));
        if (outA <= 0.0001f)
        {
            return float4(0.0f, 0.0f, 0.0f, 0.0f);
        }

        float3 outRgb = float3(sR.r, sG.g, sB.b);

        // Scanline interference
        if (scanStrength > 0.001f)
        {
            float scanWave = 0.5f + 0.5f * sin(pxCoord.y * 3.14159265f);
            outRgb *= (1.0f - scanStrength * 0.45f * scanWave);
        }

        return float4(saturate(outRgb), outA);
    }
    else if (SubMode < 2.5f)
    {
        // Pixelate / Mosaic
        float blockPx = max(1.0f, Param0.x);
        float2 cellUv = max(TexelSize * blockPx, float2(1e-5f, 1e-5f));
        float2 snappedUv = saturate((floor(input.Uv / cellUv) + 0.5f) * cellUv);
        return InputTex0.Sample(LinearSampler, snappedUv);
    }
    else
    {
        // Camera Shake (UV Wiggle with mirrored edges to prevent black tearing)
        float ampXPx = max(0.0f, Param0.x);
        float ampYPx = max(0.0f, Param0.y);
        float freq = max(0.0f, Param0.z);
        float rotAmpRad = Param0.w;
        float t = Param1.x;

        float phase = t * max(0.5f, freq * 0.65f);
        float wX = sin(phase * 1.0f + 0.7f) * 0.55f + sin(phase * 2.37f + 1.9f) * 0.30f + cos(phase * 4.13f + 0.4f) * 0.15f;
        float wY = cos(phase * 1.13f + 1.2f) * 0.55f + sin(phase * 2.71f + 0.5f) * 0.30f + sin(phase * 3.89f + 2.4f) * 0.15f;
        float wR = sin(phase * 0.89f + 2.1f) * 0.65f + cos(phase * 2.19f + 0.8f) * 0.35f;

        float2 offsetUv = float2(wX * ampXPx * TexelSize.x, wY * ampYPx * TexelSize.y);
        float angle = wR * rotAmpRad;
        float cosA = cos(angle);
        float sinA = sin(angle);

        // Rotate around viewport center preserving pixel aspect ratio
        float aspect = (TexelSize.y > 1e-6f) ? (TexelSize.x / TexelSize.y) : 1.0f;
        float2 centered = input.Uv - 0.5f;
        centered.y *= aspect;
        float2 rotated = float2(
            centered.x * cosA - centered.y * sinA,
            centered.x * sinA + centered.y * cosA);
        rotated.y /= max(1e-5f, aspect);

        float2 shakenUv = MirrorUv(rotated + 0.5f + offsetUv);
        return InputTex0.Sample(LinearSampler, shakenUv);
    }
}

// 8. Motion Blur & Retro Effects:
//    SubMode 0 = Directional (Motion) Blur
//    SubMode 1 = Radial / Zoom Blur
//    SubMode 2 = VHS / Retro CRT
//    SubMode 3 = Film Grain
float4 PsMotionRetroEffect(PsInput input) : SV_TARGET
{
    if (SubMode < 0.5f)
    {
        // Directional (Motion) Blur
        float strengthPx = max(0.0f, Param0.x);
        if (strengthPx <= 0.05f)
        {
            return InputTex0.Sample(LinearSampler, input.Uv);
        }

        const int halfTaps = 8;
        float stepPx = max(0.5f, strengthPx / (float)halfTaps);
        float2 stepUv = Direction * TexelSize * stepPx;

        float4 accum = float4(0.0f, 0.0f, 0.0f, 0.0f);
        float weightSum = 0.0f;

        [unroll]
        for (int i = -8; i <= 8; ++i)
        {
            float norm = abs((float)i) / (float)halfTaps;
            float w = 1.0f - (0.55f * norm);
            float2 sampleUv = input.Uv + stepUv * (float)i;
            float4 s = (sampleUv.x < 0.0f || sampleUv.x > 1.0f || sampleUv.y < 0.0f || sampleUv.y > 1.0f)
                ? float4(0.0f, 0.0f, 0.0f, 0.0f)
                : InputTex0.SampleLevel(LinearSampler, sampleUv, 0.0f);
            accum += s * w;
            weightSum += w;
        }

        return (weightSum > 0.0001f) ? (accum / weightSum) : float4(0.0f, 0.0f, 0.0f, 0.0f);
    }
    else if (SubMode < 1.5f)
    {
        // Radial / Zoom Blur
        float strength = saturate(Param0.x);
        if (strength <= 0.001f)
        {
            return InputTex0.Sample(LinearSampler, input.Uv);
        }

        float2 center = float2(saturate(Param0.y), saturate(Param0.z));
        float2 toCenter = center - input.Uv;
        float2 delta = toCenter * (strength * 0.35f);

        float4 accum = float4(0.0f, 0.0f, 0.0f, 0.0f);
        float weightSum = 0.0f;

        [unroll]
        for (int i = 0; i < 16; ++i)
        {
            float fracT = (float)i / 15.0f;
            float w = 1.0f - (fracT * 0.45f);
            float2 sampleUv = saturate(input.Uv + delta * fracT);
            accum += InputTex0.SampleLevel(LinearSampler, sampleUv, 0.0f) * w;
            weightSum += w;
        }

        return (weightSum > 0.0001f) ? (accum / weightSum) : float4(0.0f, 0.0f, 0.0f, 0.0f);
    }
    else if (SubMode < 2.5f)
    {
        // VHS / Retro CRT
        float scanlines = saturate(Param0.x);
        float noiseAmt = saturate(Param0.y);
        float colorBleed = saturate(Param0.z);
        float jitter = saturate(Param0.w);
        float seed = Param1.x;

        float2 pxCoord = input.Uv / max(TexelSize, float2(1e-5f, 1e-5f));

        // Tracking wave + periodic horizontal VHS tear band
        float bandPos = frac(seed * 0.07f);
        float bandMask = smoothstep(0.09f, 0.0f, abs(input.Uv.y - bandPos));
        float lineNoise = (Hash21(float2(floor(pxCoord.y * 0.5f), floor(seed * 15.0f))) - 0.5f) * 2.0f;
        float trackOffset = (sin(input.Uv.y * 28.0f + seed * 3.0f) * 0.0035f + lineNoise * bandMask * 0.03f) * jitter;

        float2 vhsUv = float2(MirrorUv(float2(input.Uv.x + trackOffset, input.Uv.y)).x, input.Uv.y);

        // Chroma color bleed (horizontal smear on R & B channels)
        float bleedUv = colorBleed * 10.0f * TexelSize.x;
        float4 sC = InputTex0.Sample(LinearSampler, vhsUv);
        float4 sR = InputTex0.Sample(LinearSampler, saturate(vhsUv + float2(bleedUv, 0.0f)));
        float4 sB = InputTex0.Sample(LinearSampler, saturate(vhsUv - float2(bleedUv, 0.0f)));

        float outA = saturate(max(sC.a, max(sR.a, sB.a)));
        if (outA <= 0.0001f)
        {
            return float4(0.0f, 0.0f, 0.0f, 0.0f);
        }

        float3 rgb = float3(
            lerp(SafeUnpremultiply(sC).r, SafeUnpremultiply(sR).r, colorBleed * 0.85f),
            SafeUnpremultiply(sC).g,
            lerp(SafeUnpremultiply(sC).b, SafeUnpremultiply(sB).b, colorBleed * 0.85f));

        // Subtle warm analog tape tone + scanlines
        float scan = 0.5f + 0.5f * sin(pxCoord.y * 3.14159265f);
        rgb *= (1.0f - scanlines * 0.42f * scan);

        // Tape static grain
        if (noiseAmt > 0.001f)
        {
            float grain = (Hash21(floor(pxCoord * 0.5f) + float2(seed * 37.0f, seed * 19.0f)) - 0.5f) * 2.0f;
            rgb += grain * noiseAmt * 0.24f;
        }

        // Subtle bright tracking line highlight
        rgb += bandMask * jitter * 0.08f;
        return float4(saturate(rgb) * outA, outA);
    }
    else
    {
        // Film Grain
        float amount = saturate(Param0.x);
        float grainSize = max(0.5f, Param0.y);
        float seed = Param1.x;

        float4 src = InputTex0.Sample(LinearSampler, input.Uv);
        float a = saturate(src.a);
        if (a <= 0.0001f || amount <= 0.001f)
        {
            return src;
        }

        float3 rgb = SafeUnpremultiply(src);
        float2 pxCoord = input.Uv / max(TexelSize, float2(1e-5f, 1e-5f));
        float2 cell = floor(pxCoord / grainSize);

        float n = (Hash21(cell + float2(seed * 17.31f, seed * 53.17f)) - 0.5f) * 2.0f;
        float luma = dot(rgb, float3(0.2126f, 0.7152f, 0.0722f));
        // Photographic midtone weighting
        float response = 0.45f + 0.55f * (1.0f - abs(luma * 2.0f - 1.0f));
        rgb = saturate(rgb + n * amount * 0.34f * response);
        return float4(rgb * a, a);
    }
}
""";
}
