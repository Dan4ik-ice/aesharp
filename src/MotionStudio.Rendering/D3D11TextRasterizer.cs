using MotionStudio.Core;
using SkiaSharp;

namespace MotionStudio.Rendering;

/// <summary>
/// Avalonia-independent 2D text rasterizer that produces premultiplied BGRA8888 bitmaps
/// for upload into cached Direct3D 11 GPU textures.
/// </summary>
internal static class D3D11TextRasterizer
{
    public static DecodedFrameData? Rasterize(
        string text,
        int width,
        int height,
        RenderColorRgba accentColor)
    {
        var texW = Math.Clamp(width, 64, 2048);
        var texH = Math.Clamp(height, 32, 1024);

        try
        {
            var info = new SKImageInfo(texW, texH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);

            var displayText = string.IsNullOrEmpty(text) ? " " : text;

            // Subtle semi-transparent text plate border matching the studio preview aesthetic
            using var bgPaint = new SKPaint
            {
                Color = new SKColor(15, 23, 42, 42),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(2, 2, texW - 2, texH - 2), 6, 6), bgPaint);

            var fontSize = Math.Clamp(texH * 0.44f, 18f, 96f);
            using var typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
                                 ?? SKTypeface.Default;

            using var textPaint = new SKPaint
            {
                Color = SKColors.White,
                TextSize = fontSize,
                Typeface = typeface,
                IsAntialias = true,
                SubpixelText = true,
                TextAlign = SKTextAlign.Center
            };

            // Fit text horizontally within the layer box if long
            var maxTextWidth = texW * 0.88f;
            var measuredWidth = textPaint.MeasureText(displayText);
            if (measuredWidth > maxTextWidth && measuredWidth > 1f)
            {
                textPaint.TextSize = Math.Max(14f, fontSize * (maxTextWidth / measuredWidth));
            }

            var metrics = textPaint.FontMetrics;
            var baselineY = (texH * 0.5f) - ((metrics.Ascent + metrics.Descent) * 0.5f);
            var centerX = texW * 0.5f;

            // Soft drop shadow for legibility over any background
            using var shadowPaint = textPaint.Clone();
            shadowPaint.Color = new SKColor(0, 0, 0, 150);
            canvas.DrawText(displayText, centerX + 2f, baselineY + 2f, shadowPaint);
            canvas.DrawText(displayText, centerX, baselineY, textPaint);

            canvas.Flush();

            var bytes = bitmap.Bytes;
            return new DecodedFrameData(texW, texH, bytes);
        }
        catch
        {
            return null;
        }
    }
}
