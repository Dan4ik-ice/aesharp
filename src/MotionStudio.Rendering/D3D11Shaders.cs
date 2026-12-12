using System.Runtime.InteropServices;

namespace MotionStudio.Rendering;

/// <summary>
/// HLSL Shader Model 5.0 sources and 16-byte aligned GPU constant buffer structs
/// for Motion Studio's Direct3D 11 2D composition pipeline.
/// </summary>
internal static class D3D11Shaders
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct QuadVertex
    {
        public float X;
        public float Y;
        public float U;
        public float V;

        public QuadVertex(float x, float y, float u, float v)
        {
            X = x;
            Y = y;
            U = u;
            V = v;
        }
    }

    /// <summary>
    /// Constant buffer for background pass (checkerboard or neutral matte). Must be multiple of 16 bytes (32 bytes).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 16)]
    internal struct BackgroundConstants
    {
        public float TargetWidth;
        public float TargetHeight;
        public float ShowCheckerboard;
        public float CheckerSizePx;

        public float ColorA_R;
        public float ColorA_G;
        public float ColorA_B;
        public float ColorA_A;

        public float ColorB_R;
        public float ColorB_G;
        public float ColorB_B;
        public float ColorB_A;
    }

    /// <summary>
    /// Constant buffer for each layer quad draw call. Strictly 16-byte aligned (96 bytes total).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 16)]
    internal struct LayerConstants
    {
        public float CompWidth;
        public float CompHeight;
        public float PositionX;
        public float PositionY;

        public float LayerWidth;
        public float LayerHeight;
        public float ScaleX;
        public float ScaleY;

        public float RotationRadians;
        public float AnchorOffsetX;
        public float AnchorOffsetY;
        public float Opacity;

        public float FillR;
        public float FillG;
        public float FillB;
        public float FillA;

        // Mode: 0 = Solid/Shape, 1 = Textured (Image/Video/Text), 2 = Missing Media Placeholder
        public float LayerMode;
        public float CornerRadiusPx;
        public float ChannelMode;
        public float Reserved;

        // Normalized non-destructive crop rect (left, top, right, bottom) in UV [0..1]
        public float CropLeft;
        public float CropTop;
        public float CropRight;
        public float CropBottom;
    }

    internal const string BackgroundHlsl = """
cbuffer BackgroundParams : register(b0)
{
    float2 TargetSize;
    float ShowCheckerboard;
    float CheckerSizePx;
    float4 ColorA;
    float4 ColorB;
};

struct VsInput
{
    float2 Pos : POSITION;
    float2 Uv  : TEXCOORD0;
};

struct PsInput
{
    float4 Position : SV_POSITION;
    float2 Uv       : TEXCOORD0;
};

PsInput VsMain(VsInput input)
{
    PsInput output;
    output.Position = float4(input.Pos.x * 2.0f, -input.Pos.y * 2.0f, 0.0f, 1.0f);
    output.Uv = input.Uv;
    return output;
}

float4 PsMain(PsInput input) : SV_TARGET
{
    if (ShowCheckerboard > 0.5f)
    {
        float2 px = input.Uv * TargetSize;
        float2 cell = floor(px / max(2.0f, CheckerSizePx));
        float parity = fmod(cell.x + cell.y, 2.0f);
        float4 col = (parity < 0.5f) ? ColorA : ColorB;
        return float4(col.rgb * col.a, col.a);
    }

    return float4(ColorB.rgb * ColorB.a, ColorB.a);
}
""";

    internal const string LayerHlsl = """
cbuffer LayerParams : register(b0)
{
    float2 CompSize;
    float2 PositionComp;
    float2 LayerSize;
    float2 ScaleFactor;
    float  RotationRadians;
    float2 AnchorOffset;
    float  Opacity;
    float4 FillColor;
    float  LayerMode;
    float  CornerRadiusPx;
    float  ChannelMode;
    float  Reserved;
    float4 CropRect;
};

Texture2D LayerTexture : register(t0);
SamplerState LinearSampler : register(s0);

struct VsInput
{
    float2 Pos : POSITION;
    float2 Uv  : TEXCOORD0;
};

struct PsInput
{
    float4 Position : SV_POSITION;
    float2 Uv       : TEXCOORD0;
};

PsInput VsMain(VsInput input)
{
    PsInput output;

    // Local coordinates in composition pixels relative to pivot (+X right, +Y down)
    float2 localPx = input.Pos * LayerSize - AnchorOffset;
    float2 scaledPx = localPx * ScaleFactor;

    float c = cos(RotationRadians);
    float s = sin(RotationRadians);
    float2 rotatedPx = float2(
        scaledPx.x * c - scaledPx.y * s,
        scaledPx.x * s + scaledPx.y * c);

    float2 compPos = rotatedPx + PositionComp;

    float ndcX = (compPos.x / max(1.0f, CompSize.x)) * 2.0f - 1.0f;
    float ndcY = 1.0f - (compPos.y / max(1.0f, CompSize.y)) * 2.0f;

    output.Position = float4(ndcX, ndcY, 0.0f, 1.0f);
    output.Uv = input.Uv;
    return output;
}

float RoundedBoxAlpha(float2 uv, float2 sizePx, float radiusPx)
{
    if (radiusPx <= 0.5f)
    {
        return 1.0f;
    }

    float2 halfSize = max(float2(1.0f, 1.0f), sizePx * 0.5f);
    float r = min(radiusPx, min(halfSize.x, halfSize.y));
    float2 p = abs((uv - 0.5f) * sizePx) - (halfSize - float2(r, r));
    float dist = length(max(p, 0.0f)) + min(max(p.x, p.y), 0.0f) - r;
    return saturate(0.5f - dist);
}

float4 ApplyChannelView(float4 premul)
{
    if (ChannelMode < 0.5f)
    {
        return premul;
    }

    float a = saturate(premul.a);
    float3 straight = (a > 0.0001f) ? (premul.rgb / a) : float3(0.0f, 0.0f, 0.0f);

    if (ChannelMode < 1.5f)
    {
        // Alpha channel visualized as grayscale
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

float4 PsMain(PsInput input) : SV_TARGET
{
    if (input.Uv.x < CropRect.x || input.Uv.x > CropRect.z ||
        input.Uv.y < CropRect.y || input.Uv.y > CropRect.w)
    {
        discard;
    }

    float op = saturate(Opacity);
    if (op <= 0.0001f)
    {
        discard;
    }

    float4 color;

    if (LayerMode > 1.5f)
    {
        // Missing media placeholder pattern (dark crimson with subtle diagonal stripes)
        float2 px = input.Uv * max(float2(16.0f, 16.0f), LayerSize);
        float stripe = fmod(floor((px.x + px.y) / 14.0f), 2.0f);
        float3 baseRgb = lerp(float3(0.35f, 0.11f, 0.14f), float3(0.55f, 0.16f, 0.20f), stripe);
        float a = op;
        color = float4(baseRgb * a, a);
    }
    else if (LayerMode > 0.5f)
    {
        // Textured layer (Image, Video, Text): texture is premultiplied BGRA8888
        float4 sampled = LayerTexture.Sample(LinearSampler, input.Uv);
        color = sampled * op;
    }
    else
    {
        // Solid or Shape layer
        float mask = RoundedBoxAlpha(input.Uv, LayerSize * abs(ScaleFactor), CornerRadiusPx);
        float a = saturate(FillColor.a) * op * mask;
        color = float4(FillColor.rgb * a, a);
    }

    return ApplyChannelView(color);
}
""";
}
