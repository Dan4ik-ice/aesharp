using System.Collections.Concurrent;
using MotionStudio.Core;
using MotionStudio.Domain;
using SkiaSharp;

namespace MotionStudio.Rendering;

/// <summary>
/// Exact auto-measured pixel layout for a rich Text layer:
/// - <see cref="ContentWidth"/> and <see cref="ContentHeight"/> match the visible text + stroke + background box
///   used by the Viewport's selection bounding box (before Transform.Scale).
/// - <see cref="TextureWidth"/> and <see cref="TextureHeight"/> expand symmetrically by <see cref="PadX"/> / <see cref="PadY"/>
///   so outer Glow and Shadow effects radiate naturally without ever clipping or shrinking glyphs.
/// </summary>
public readonly record struct TextMeasuredLayout(
    int ContentWidth,
    int ContentHeight,
    int TextureWidth,
    int TextureHeight,
    int PadX,
    int PadY);

/// <summary>
/// Avalonia-independent 2D rich text rasterizer powered by SkiaSharp that produces
/// premultiplied BGRA8888 bitmaps for upload into cached Direct3D 11 GPU textures
/// and offline Export Engine rendering. Disposes all unmanaged SkiaSharp handles deterministically.
/// </summary>
public static class D3D11TextRasterizer
{
    public const int MaxTextureWidth = 4096;
    public const int MaxTextureHeight = 4096;
    public const int MinContentWidth = 48;
    public const int MinContentHeight = 24;

    private readonly record struct LayoutCacheKey(string Text, TextStyle Style);
    private static readonly ConcurrentDictionary<LayoutCacheKey, TextMeasuredLayout> LayoutCache = new();

    private readonly record struct MeasuredBlock(
        float MaxAdvanceWidth,
        float LeftOverhang,
        float RightOverhang,
        float VisualWidth,
        float TopOverhang,
        float BottomOverhang,
        float VisualHeight,
        float LineAdvance,
        float Ascent,
        float Descent,
        float[] LineWidths);

    /// <summary>
    /// Computes symmetric outer pixel padding around a text layer's content box so Glow,
    /// Shadow, Stroke, and Background Pill effects bleed outward cleanly without ever
    /// shrinking or shifting the rendered glyphs.
    /// </summary>
    public static (int PadX, int PadY) ComputePadding(TextStyle? textStyle)
    {
        var style = (textStyle ?? TextStyle.Default).Validate();

        var glowPad = style.GlowEnabled && style.GlowRadius > 0.05 && style.GlowIntensity > 0.05
            ? Math.Ceiling(style.GlowRadius * 1.75)
            : 0.0;
        var shadowPadX = style.ShadowEnabled && style.ShadowOpacity > 0.05
            ? Math.Ceiling(Math.Abs(style.ShadowOffsetX) + (style.ShadowBlurRadius * 1.5))
            : 0.0;
        var shadowPadY = style.ShadowEnabled && style.ShadowOpacity > 0.05
            ? Math.Ceiling(Math.Abs(style.ShadowOffsetY) + (style.ShadowBlurRadius * 1.5))
            : 0.0;
        var strokePad = style.StrokeEnabled && style.StrokeThickness > 0.05
            ? Math.Ceiling(style.StrokeThickness * 1.5)
            : 0.0;
        var bgPadX = style.BackgroundEnabled && style.BackgroundOpacity > 0.05
            ? Math.Ceiling(style.BackgroundPaddingX)
            : 0.0;
        var bgPadY = style.BackgroundEnabled && style.BackgroundOpacity > 0.05
            ? Math.Ceiling(style.BackgroundPaddingY)
            : 0.0;

        var padX = Math.Clamp((int)Math.Ceiling(Math.Max(bgPadX, Math.Max(glowPad, shadowPadX)) + strokePad + 8.0), 8, 320);
        var padY = Math.Clamp((int)Math.Ceiling(Math.Max(bgPadY, Math.Max(glowPad, shadowPadY)) + strokePad + 8.0), 8, 320);
        return (padX, padY);
    }

    /// <summary>
    /// Computes symmetric outer padding specifically for effects that extend beyond the
    /// nominal text/background-box selection frame (Glow and Drop Shadow).
    /// </summary>
    private static (int PadX, int PadY) ComputeOuterEffectPadding(TextStyle style)
    {
        var glowPad = style.GlowEnabled && style.GlowRadius > 0.05 && style.GlowIntensity > 0.05
            ? Math.Ceiling(style.GlowRadius * 1.75)
            : 0.0;
        var shadowPadX = style.ShadowEnabled && style.ShadowOpacity > 0.05
            ? Math.Ceiling(Math.Abs(style.ShadowOffsetX) + (style.ShadowBlurRadius * 1.5))
            : 0.0;
        var shadowPadY = style.ShadowEnabled && style.ShadowOpacity > 0.05
            ? Math.Ceiling(Math.Abs(style.ShadowOffsetY) + (style.ShadowBlurRadius * 1.5))
            : 0.0;

        var padX = Math.Clamp((int)Math.Ceiling(Math.Max(glowPad, shadowPadX) + 6.0), 6, 320);
        var padY = Math.Clamp((int)Math.Ceiling(Math.Max(glowPad, shadowPadY) + 6.0), 6, 320);
        return (padX, padY);
    }

    /// <summary>
    /// Dynamically measures the full visual glyph bounds of all text lines (including FontSize, Bold,
    /// Italic slant overhang, LetterSpacing, LineHeight, Stroke thickness, Background Box padding,
    /// Shadow offset/blur, and Glow radius) so text is never clipped and selection bounds fit accurately.
    /// </summary>
    public static TextMeasuredLayout MeasureTextLayout(string? text, TextStyle? textStyle)
    {
        var normalizedText = string.IsNullOrEmpty(text) ? " " : text;
        var style = (textStyle ?? TextStyle.Default).Validate();
        var cacheKey = new LayoutCacheKey(normalizedText, style);

        if (LayoutCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        if (LayoutCache.Count > 512)
        {
            LayoutCache.Clear();
        }

        var lines = SplitLines(normalizedText);
        var effectiveFontSize = (float)Math.Clamp(style.FontSize, 8.0, 400.0);
        var effectiveTracking = (float)style.LetterSpacing;
        var lineHeightMult = (float)Math.Clamp(style.LineHeight, 0.6, 3.0);

        using var typefaceHandle = ResolveTypeface(style, out var typeface);
        using var measurePaint = CreateMeasurePaint(typeface, effectiveFontSize);
        var block = MeasureBlockVisual(measurePaint, lines, effectiveTracking, lineHeightMult, style.IsItalic);

        var strokeExtra = style.StrokeEnabled && style.StrokeThickness > 0.05
            ? Math.Ceiling(style.StrokeThickness * 2.2)
            : 0.0;
        var bgPadX = style.BackgroundEnabled && style.BackgroundOpacity > 0.05
            ? Math.Ceiling(style.BackgroundPaddingX)
            : 0.0;
        var bgPadY = style.BackgroundEnabled && style.BackgroundOpacity > 0.05
            ? Math.Ceiling(style.BackgroundPaddingY)
            : 0.0;

        // Content box matches the exact visual text + stroke + optional caption box + clean breathing margin
        var contentMarginX = Math.Max(12.0, bgPadX * 2.0) + (strokeExtra * 2.0);
        var contentMarginY = Math.Max(8.0, bgPadY * 2.0) + (strokeExtra * 2.0);

        var contentW = Math.Clamp((int)Math.Ceiling(block.VisualWidth + contentMarginX), MinContentWidth, MaxTextureWidth);
        var contentH = Math.Clamp((int)Math.Ceiling(block.VisualHeight + contentMarginY), MinContentHeight, MaxTextureHeight);

        var (outerPadX, outerPadY) = ComputeOuterEffectPadding(style);
        var effectivePadX = Math.Min(outerPadX, Math.Max(0, (MaxTextureWidth - contentW) / 2));
        var effectivePadY = Math.Min(outerPadY, Math.Max(0, (MaxTextureHeight - contentH) / 2));

        var texW = Math.Clamp(contentW + (effectivePadX * 2), 64, MaxTextureWidth);
        var texH = Math.Clamp(contentH + (effectivePadY * 2), 32, MaxTextureHeight);

        var result = new TextMeasuredLayout(contentW, contentH, texW, texH, effectivePadX, effectivePadY);
        LayoutCache[cacheKey] = result;
        return result;
    }

    /// <summary>
    /// Computes the exact symmetrically expanded raster texture &amp; GPU quad dimensions
    /// for a text layer with the given nominal content box and style.
    /// </summary>
    public static (int TextureWidth, int TextureHeight, int PadX, int PadY) ComputeExpandedDimensions(
        int baseWidth,
        int baseHeight,
        TextStyle? textStyle)
    {
        var contentW = Math.Clamp(baseWidth, MinContentWidth, MaxTextureWidth);
        var contentH = Math.Clamp(baseHeight, MinContentHeight, MaxTextureHeight);
        var (padX, padY) = ComputePadding(textStyle);

        // Keep symmetric padding clamped so total texture stays within D3D11 limits
        var effectivePadX = Math.Min(padX, Math.Max(0, (MaxTextureWidth - contentW) / 2));
        var effectivePadY = Math.Min(padY, Math.Max(0, (MaxTextureHeight - contentH) / 2));

        var texW = Math.Clamp(contentW + (effectivePadX * 2), 64, MaxTextureWidth);
        var texH = Math.Clamp(contentH + (effectivePadY * 2), 32, MaxTextureHeight);
        return (texW, texH, effectivePadX, effectivePadY);
    }

    public static DecodedFrameData? Rasterize(
        string text,
        int width,
        int height,
        RenderColorRgba accentColor,
        TextStyle? textStyle = null)
    {
        var texW = Math.Clamp(width, 64, MaxTextureWidth);
        var texH = Math.Clamp(height, 32, MaxTextureHeight);
        var style = (textStyle ?? TextStyle.Default).Validate();

        try
        {
            var info = new SKImageInfo(texW, texH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);

            var rawText = string.IsNullOrEmpty(text) ? " " : text;
            var lines = SplitLines(rawText);

            using var typefaceHandle = ResolveTypeface(style, out var typeface);

            // Always render glyphs at exact 1:1 style.FontSize — never shrink text to fit glow/shadow/stroke padding!
            var effectiveFontSize = (float)Math.Clamp(style.FontSize, 8.0, 400.0);
            var effectiveTracking = (float)style.LetterSpacing;
            var lineHeightMult = (float)Math.Clamp(style.LineHeight, 0.6, 3.0);

            using var measurePaint = CreateMeasurePaint(typeface, effectiveFontSize);
            var block = MeasureBlockVisual(measurePaint, lines, effectiveTracking, lineHeightMult, style.IsItalic);

            // Center the full visual glyph block symmetrically inside the texture so glyphs align 1:1
            // with the centered selection bounding box and never clip italic overhangs or strokes.
            var visualLeft = (texW - block.VisualWidth) * 0.5f;
            var visualTop = (texH - block.VisualHeight) * 0.5f;
            var textOriginLeft = visualLeft + block.LeftOverhang;
            var blockTop = visualTop + block.TopOverhang;

            var textBounds = new SKRect(
                visualLeft,
                visualTop,
                visualLeft + block.VisualWidth,
                visualTop + block.VisualHeight);

            // 1. Background Box / Caption Pill (when enabled)
            if (style.BackgroundEnabled && style.BackgroundOpacity > 0.1)
            {
                var bgPadX = (float)style.BackgroundPaddingX;
                var bgPadY = (float)style.BackgroundPaddingY;
                var cornerR = (float)style.BackgroundCornerRadius;
                var bgRect = new SKRect(
                    Math.Max(2f, textBounds.Left - bgPadX),
                    Math.Max(2f, textBounds.Top - bgPadY),
                    Math.Min(texW - 2f, textBounds.Right + bgPadX),
                    Math.Min(texH - 2f, textBounds.Bottom + bgPadY));

                var bgAlpha = (byte)Math.Clamp((int)Math.Round((style.BackgroundOpacity / 100.0) * 255.0), 0, 255);
                var bgColor = ParseSkColor(style.BackgroundColorHex, SKColors.Black, bgAlpha);

                using var bgPaint = new SKPaint
                {
                    Color = bgColor,
                    Style = SKPaintStyle.Fill,
                    IsAntialias = true
                };
                canvas.DrawRoundRect(bgRect, cornerR, cornerR, bgPaint);
            }

            // Compute per-line baselines and horizontal start X aligned cleanly inside the measured text block
            var linePositions = new (string Line, float X, float BaselineY)[lines.Length];
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var lineW = block.LineWidths[i];
                var lineX = style.Alignment switch
                {
                    TextHorizontalAlignment.Left => textOriginLeft,
                    TextHorizontalAlignment.Right => textOriginLeft + (block.MaxAdvanceWidth - lineW),
                    _ => textOriginLeft + ((block.MaxAdvanceWidth - lineW) * 0.5f)
                };
                var baselineY = blockTop + (i * block.LineAdvance) - block.Ascent;
                linePositions[i] = (line, lineX, baselineY);
            }

            // 2. Text Glow (blurred halo behind text, radiating cleanly into symmetric padding)
            if (style.GlowEnabled && style.GlowRadius > 0.1 && style.GlowIntensity > 0.1)
            {
                var glowSigma = Math.Max(0.5f, (float)style.GlowRadius * 0.5f);
                var intensityNorm = (float)Math.Clamp(style.GlowIntensity / 100.0, 0.0, 2.0);
                var pass1Alpha = (byte)Math.Clamp((int)Math.Round(Math.Min(1.0f, intensityNorm) * 235f), 0, 255);
                var glowColor = ParseSkColor(style.GlowColorHex, new SKColor(67, 137, 216, 255), pass1Alpha);

                using var glowFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, glowSigma);
                using var glowPaint = new SKPaint
                {
                    Typeface = typeface,
                    TextSize = effectiveFontSize,
                    Color = glowColor,
                    Style = SKPaintStyle.Fill,
                    MaskFilter = glowFilter,
                    IsAntialias = true,
                    SubpixelText = true
                };

                DrawLines(canvas, glowPaint, linePositions, effectiveTracking, 0f, 0f);

                if (intensityNorm > 1.0f)
                {
                    var pass2Alpha = (byte)Math.Clamp((int)Math.Round((intensityNorm - 1.0f) * 200f), 0, 255);
                    glowPaint.Color = glowColor.WithAlpha(pass2Alpha);
                    DrawLines(canvas, glowPaint, linePositions, effectiveTracking, 0f, 0f);
                }
            }

            // 3. Text Shadow (offset + optional blur)
            if (style.ShadowEnabled && style.ShadowOpacity > 0.1)
            {
                var shadowAlpha = (byte)Math.Clamp((int)Math.Round((style.ShadowOpacity / 100.0) * 255.0), 0, 255);
                var shadowColor = ParseSkColor(style.ShadowColorHex, SKColors.Black, shadowAlpha);
                var offX = (float)style.ShadowOffsetX;
                var offY = (float)style.ShadowOffsetY;
                var blurSigma = (float)style.ShadowBlurRadius * 0.5f;

                using var shadowFilter = blurSigma > 0.25f
                    ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, blurSigma)
                    : null;
                using var shadowPaint = new SKPaint
                {
                    Typeface = typeface,
                    TextSize = effectiveFontSize,
                    Color = shadowColor,
                    Style = SKPaintStyle.Fill,
                    MaskFilter = shadowFilter,
                    IsAntialias = true,
                    SubpixelText = true
                };

                DrawLines(canvas, shadowPaint, linePositions, effectiveTracking, offX, offY);
            }

            // 4. Outer Stroke / Outline (drawn behind fill so glyphs remain razor-sharp)
            if (style.StrokeEnabled && style.StrokeThickness > 0.05)
            {
                var strokeColor = ParseSkColor(style.StrokeColorHex, SKColors.Black);
                using var strokePaint = new SKPaint
                {
                    Typeface = typeface,
                    TextSize = effectiveFontSize,
                    Color = strokeColor,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = Math.Max(1f, (float)(style.StrokeThickness * 2.0)),
                    StrokeJoin = SKStrokeJoin.Round,
                    StrokeCap = SKStrokeCap.Round,
                    IsAntialias = true,
                    SubpixelText = true
                };

                DrawLines(canvas, strokePaint, linePositions, effectiveTracking, 0f, 0f);
            }

            // 5. Primary Text Fill (Solid Color or Linear Gradient)
            SKShader? gradientShader = null;
            try
            {
                using var fillPaint = new SKPaint
                {
                    Typeface = typeface,
                    TextSize = effectiveFontSize,
                    Color = ParseSkColor(style.TextColorHex, SKColors.White),
                    Style = SKPaintStyle.Fill,
                    IsAntialias = true,
                    SubpixelText = true
                };

                if (style.GradientEnabled)
                {
                    var startCol = ParseSkColor(style.GradientStartColorHex, SKColors.White);
                    var endCol = ParseSkColor(style.GradientEndColorHex, new SKColor(67, 137, 216, 255));
                    var angleRad = style.GradientAngle * (Math.PI / 180.0);
                    var cx = textBounds.MidX;
                    var cy = textBounds.MidY;
                    var glyphHeight = Math.Max(1f, block.Descent - block.Ascent);
                    var halfDiag = Math.Max(16f, (float)double.Hypot(textBounds.Width, Math.Max(glyphHeight, textBounds.Height)) * 0.5f);
                    var dx = (float)(Math.Cos(angleRad) * halfDiag);
                    var dy = (float)(Math.Sin(angleRad) * halfDiag);

                    gradientShader = SKShader.CreateLinearGradient(
                        new SKPoint(cx - dx, cy - dy),
                        new SKPoint(cx + dx, cy + dy),
                        [startCol, endCol],
                        SKShaderTileMode.Clamp);
                    fillPaint.Shader = gradientShader;
                }

                DrawLines(canvas, fillPaint, linePositions, effectiveTracking, 0f, 0f);
            }
            finally
            {
                gradientShader?.Dispose();
            }

            canvas.Flush();

            var bytes = bitmap.Bytes;
            return new DecodedFrameData(texW, texH, bytes);
        }
        catch
        {
            return null;
        }
    }

    private static string[] SplitLines(string rawText)
    {
        var lines = rawText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return lines.Length == 0 ? [" "] : lines;
    }

    private static IDisposable? ResolveTypeface(TextStyle style, out SKTypeface typeface)
    {
        var weight = style.IsBold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal;
        var slant = style.IsItalic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright;
        var requested = SKTypeface.FromFamilyName(style.FontFamily, weight, SKFontStyleWidth.Normal, slant);
        if (requested is not null)
        {
            typeface = requested;
            return requested;
        }

        var fallback = SKTypeface.FromFamilyName(TextStyle.DefaultFontFamily, weight, SKFontStyleWidth.Normal, slant);
        if (fallback is not null)
        {
            typeface = fallback;
            return fallback;
        }

        typeface = SKTypeface.Default;
        return null;
    }

    private static SKPaint CreateMeasurePaint(SKTypeface typeface, float fontSize) => new()
    {
        Typeface = typeface,
        TextSize = fontSize,
        IsAntialias = true,
        SubpixelText = true,
        TextAlign = SKTextAlign.Left
    };

    private static MeasuredBlock MeasureBlockVisual(
        SKPaint paint,
        string[] lines,
        float tracking,
        float lineHeightMult,
        bool isItalic)
    {
        var metrics = paint.FontMetrics;
        var glyphHeight = Math.Max(1f, metrics.Descent - metrics.Ascent);
        var lineAdvance = Math.Max(paint.TextSize * 0.85f, paint.TextSize * lineHeightMult);

        var lineWidths = new float[lines.Length];
        float maxAdvance = 1f;
        float maxLeftOverhang = 0f;
        float maxRightOverhang = 0f;
        float topOverhang = 0f;
        float bottomOverhang = 0f;

        for (var i = 0; i < lines.Length; i++)
        {
            var (advance, leftOverhang, rightOverhang, topExtra, bottomExtra) =
                MeasureLineVisualBounds(paint, lines[i], tracking, metrics);

            lineWidths[i] = advance;
            if (advance > maxAdvance)
            {
                maxAdvance = advance;
            }
            if (leftOverhang > maxLeftOverhang)
            {
                maxLeftOverhang = leftOverhang;
            }
            if (rightOverhang > maxRightOverhang)
            {
                maxRightOverhang = rightOverhang;
            }
            if (i == 0 && topExtra > topOverhang)
            {
                topOverhang = topExtra;
            }
            if (i == lines.Length - 1 && bottomExtra > bottomOverhang)
            {
                bottomOverhang = bottomExtra;
            }
        }

        // Extra horizontal safety margin for synthetic/slanted italic overhang
        if (isItalic)
        {
            maxRightOverhang = Math.Max(maxRightOverhang, paint.TextSize * 0.14f);
            maxLeftOverhang = Math.Max(maxLeftOverhang, paint.TextSize * 0.04f);
        }

        var nominalHeight = lines.Length == 1
            ? glyphHeight
            : ((lines.Length - 1) * lineAdvance) + glyphHeight;

        var visualWidth = Math.Max(1f, maxAdvance + maxLeftOverhang + maxRightOverhang);
        var visualHeight = Math.Max(1f, nominalHeight + topOverhang + bottomOverhang);

        return new MeasuredBlock(
            maxAdvance,
            maxLeftOverhang,
            maxRightOverhang,
            visualWidth,
            topOverhang,
            bottomOverhang,
            visualHeight,
            lineAdvance,
            metrics.Ascent,
            metrics.Descent,
            lineWidths);
    }

    private static (float Advance, float LeftOverhang, float RightOverhang, float TopExtra, float BottomExtra)
        MeasureLineVisualBounds(SKPaint paint, string line, float tracking, SKFontMetrics metrics)
    {
        if (string.IsNullOrEmpty(line))
        {
            return (0f, 0f, 0f, 0f, 0f);
        }

        if (Math.Abs(tracking) < 0.05f || line.Length <= 1)
        {
            var bounds = SKRect.Empty;
            var advance = paint.MeasureText(line, ref bounds);
            var leftOverhang = bounds.IsEmpty ? 0f : Math.Max(0f, -bounds.Left);
            var rightOverhang = bounds.IsEmpty ? 0f : Math.Max(0f, bounds.Right - advance);
            var topExtra = bounds.IsEmpty ? 0f : Math.Max(0f, metrics.Ascent - bounds.Top);
            var bottomExtra = bounds.IsEmpty ? 0f : Math.Max(0f, bounds.Bottom - metrics.Descent);
            return (Math.Max(0f, advance), leftOverhang, rightOverhang, topExtra, bottomExtra);
        }

        float cursorX = 0f;
        float minLeft = 0f;
        float maxRight = 0f;
        float topExtraMax = 0f;
        float bottomExtraMax = 0f;

        for (var i = 0; i < line.Length; i++)
        {
            var glyphBounds = SKRect.Empty;
            var adv = paint.MeasureText(line.AsSpan(i, 1), ref glyphBounds);
            if (!glyphBounds.IsEmpty)
            {
                var gLeft = cursorX + glyphBounds.Left;
                var gRight = cursorX + glyphBounds.Right;
                if (gLeft < minLeft)
                {
                    minLeft = gLeft;
                }
                if (gRight > maxRight)
                {
                    maxRight = gRight;
                }
                var tExtra = Math.Max(0f, metrics.Ascent - glyphBounds.Top);
                var bExtra = Math.Max(0f, glyphBounds.Bottom - metrics.Descent);
                if (tExtra > topExtraMax)
                {
                    topExtraMax = tExtra;
                }
                if (bExtra > bottomExtraMax)
                {
                    bottomExtraMax = bExtra;
                }
            }

            cursorX += adv;
            if (cursorX > maxRight)
            {
                maxRight = cursorX;
            }
            if (i < line.Length - 1)
            {
                cursorX += tracking;
            }
        }

        var totalAdvance = Math.Max(0f, cursorX);
        var leftOver = Math.Max(0f, -minLeft);
        var rightOver = Math.Max(0f, maxRight - totalAdvance);
        return (totalAdvance, leftOver, rightOver, topExtraMax, bottomExtraMax);
    }

    private static void DrawLines(
        SKCanvas canvas,
        SKPaint paint,
        (string Line, float X, float BaselineY)[] linePositions,
        float tracking,
        float offsetX,
        float offsetY)
    {
        for (var i = 0; i < linePositions.Length; i++)
        {
            var (line, x, baselineY) = linePositions[i];
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            var drawX = x + offsetX;
            var drawY = baselineY + offsetY;

            if (Math.Abs(tracking) < 0.05f || line.Length <= 1)
            {
                canvas.DrawText(line, drawX, drawY, paint);
            }
            else
            {
                var cursorX = drawX;
                for (var c = 0; c < line.Length; c++)
                {
                    var ch = line.Substring(c, 1);
                    canvas.DrawText(ch, cursorX, drawY, paint);
                    cursorX += paint.MeasureText(ch) + tracking;
                }
            }
        }
    }

    private static SKColor ParseSkColor(string? hex, SKColor fallback, byte? overrideAlpha = null)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return overrideAlpha.HasValue ? fallback.WithAlpha(overrideAlpha.Value) : fallback;
        }

        if (SKColor.TryParse(hex.Trim(), out var parsed))
        {
            return overrideAlpha.HasValue ? parsed.WithAlpha(overrideAlpha.Value) : parsed;
        }

        return overrideAlpha.HasValue ? fallback.WithAlpha(overrideAlpha.Value) : fallback;
    }
}
