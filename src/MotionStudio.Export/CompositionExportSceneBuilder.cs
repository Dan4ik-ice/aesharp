using System.Runtime.InteropServices;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Media;
using SkiaSharp;

namespace MotionStudio.Export;

/// <summary>
/// Evaluates a composition at an exact offline export frame using the existing Animation Engine,
/// Effect parameter curves, CropRect, and Media Frame Decoder to produce a RenderSceneSnapshot
/// for the Direct3D 11 GPU renderer.
/// </summary>
public static class CompositionExportSceneBuilder
{
    public static async Task<RenderSceneSnapshot> BuildSceneAtFrameAsync(
        Project project,
        Composition composition,
        ExportSettings settings,
        long exportFrame,
        int targetWidth,
        int targetHeight,
        IMediaFrameDecoder? frameDecoder,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(settings);

        var exportFps = Math.Clamp(settings.FrameRate, 1.0, 240.0);
        var timeSeconds = Math.Max(0.0, exportFrame / exportFps);
        var compFrame = (long)Math.Round(timeSeconds * Math.Max(1.0, composition.FrameRate));

        var layerCommands = new List<RenderLayerCommand>(composition.Layers.Count);

        Dictionary<Guid, MediaAsset>? mediaAssetLookup = null;
        if (project.MediaAssets.Count > 8)
        {
            mediaAssetLookup = new Dictionary<Guid, MediaAsset>(project.MediaAssets.Count);
            for (var m = 0; m < project.MediaAssets.Count; m++)
            {
                var ma = project.MediaAssets[m];
                mediaAssetLookup[ma.AssetId] = ma;
            }
        }

        // Iterate bottom-to-top (last layer in stack drawn first, index 0 drawn on top)
        for (var i = composition.Layers.Count - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var layer = composition.Layers[i];
            if (!layer.IsVisible || layer.LayerType == LayerType.Audio)
            {
                continue;
            }

            var layerStartSec = layer.StartTime.TotalSeconds;
            var layerEndSec = (layer.StartTime + layer.Duration).TotalSeconds;
            if (timeSeconds + 1e-6 < layerStartSec || timeSeconds >= layerEndSec - 1e-6)
            {
                continue;
            }

            var (evalTransform, evalOpacity) = AnimationEvaluator.EvaluateLayerState(layer, compFrame);
            var opacityNormalized = Math.Clamp(evalOpacity / 100.0, 0.0, 1.0);
            if (opacityNormalized <= 0.0001)
            {
                continue;
            }

            var asset = layer.MediaAssetId.HasValue
                ? (mediaAssetLookup is not null
                    ? mediaAssetLookup.GetValueOrDefault(layer.MediaAssetId.Value)
                    : project.FindMediaAsset(layer.MediaAssetId.Value))
                : null;
            var isMissingMedia = asset is not null &&
                                 (asset.Status == MediaImportStatus.Missing || !File.Exists(asset.FilePath));

            DecodedFrameData? pixelFrame = null;
            if (asset is not null &&
                !isMissingMedia &&
                frameDecoder is not null &&
                layer.LayerType is LayerType.Image or LayerType.Video)
            {
                var decodeMaxW = Math.Clamp(Math.Max(targetWidth, asset.Width ?? targetWidth), 64, 4096);
                var decodeMaxH = Math.Clamp(Math.Max(targetHeight, asset.Height ?? targetHeight), 64, 4096);

                pixelFrame = await frameDecoder.DecodeFrameAsync(
                    asset,
                    exportFrame,
                    exportFps,
                    decodeMaxW,
                    decodeMaxH,
                    layerStartSec,
                    cancellationToken).ConfigureAwait(false);
            }

            var (baseCompW, baseCompH) = asset is { Width: > 0, Height: > 0 }
                ? ((double)asset.Width.Value, (double)asset.Height.Value)
                : GetBaseDimensions(layer.LayerType);

            List<RenderEffectCommand>? evaluatedEffects = null;
            if (layer.Effects.Count > 0)
            {
                for (var fxIdx = 0; fxIdx < layer.Effects.Count; fxIdx++)
                {
                    var fx = layer.Effects[fxIdx];
                    if (!fx.IsEnabled)
                    {
                        continue;
                    }

                    evaluatedEffects ??= new List<RenderEffectCommand>(layer.Effects.Count);
                    var nums = new Dictionary<string, double>(fx.Parameters.Count, StringComparer.OrdinalIgnoreCase);
                    var cols = new Dictionary<string, RenderColorRgba>(StringComparer.OrdinalIgnoreCase);
                    foreach (var param in fx.Parameters.Values)
                    {
                        nums[param.Key] = param.Evaluate(compFrame);
                        if (!string.IsNullOrWhiteSpace(param.ColorHex))
                        {
                            cols[param.Key] = RenderColorRgba.FromHex(param.ColorHex);
                        }
                    }

                    evaluatedEffects.Add(new RenderEffectCommand(fx.EffectTypeId, nums, cols));
                }
            }

            var displayText = layer.LayerType == LayerType.Text
                ? (layer.TextContent ?? layer.Name)
                : null;
            if (layer.LayerType == LayerType.Text)
            {
                var measured = MotionStudio.Rendering.D3D11TextRasterizer.MeasureTextLayout(displayText, layer.TextStyle);
                baseCompW = measured.ContentWidth;
                baseCompH = measured.ContentHeight;
            }
            var crop = layer.Crop;

            layerCommands.Add(new RenderLayerCommand(
                LayerId: layer.LayerId,
                LayerType: layer.LayerType,
                PositionX: evalTransform.PositionX,
                PositionY: evalTransform.PositionY,
                ScaleX: evalTransform.ScaleX,
                ScaleY: evalTransform.ScaleY,
                RotationDegrees: evalTransform.Rotation,
                AnchorPointX: evalTransform.AnchorPointX,
                AnchorPointY: evalTransform.AnchorPointY,
                OpacityNormalized: opacityNormalized,
                BaseWidth: baseCompW,
                BaseHeight: baseCompH,
                FillColor: RenderColorRgba.FromHex(layer.LabelColorHex),
                TextContent: displayText,
                PixelFrame: pixelFrame,
                TextureKeyId: asset?.AssetId ?? layer.LayerId,
                IsMissingMedia: isMissingMedia,
                CornerRadiusPx: layer.LayerType == LayerType.Shape ? 16.0 : 0.0,
                Effects: evaluatedEffects,
                CropLeft: crop.Left,
                CropTop: crop.Top,
                CropRight: crop.Right,
                CropBottom: crop.Bottom,
                TextStyle: layer.LayerType == LayerType.Text ? layer.TextStyle : null));
        }

        var transparentBackground = settings.Format == ExportFormat.PngSequence && settings.IncludeAlpha;

        return new RenderSceneSnapshot(
            CompositionWidth: composition.Width,
            CompositionHeight: composition.Height,
            TargetWidth: targetWidth,
            TargetHeight: targetHeight,
            ShowCheckerboard: false,
            Channel: RenderColorChannel.Rgb,
            Layers: layerCommands,
            FrameNumber: exportFrame,
            TransparentBackground: transparentBackground);
    }

    /// <summary>
    /// Software SkiaSharp fallback renderer used only if Direct3D 11 / WARP is completely unavailable.
    /// </summary>
    public static GpuRenderedFrame RenderSoftwareFallbackFrame(RenderSceneSnapshot scene)
    {
        var w = Math.Clamp(scene.TargetWidth, 16, 4096);
        var h = Math.Clamp(scene.TargetHeight, 16, 4096);
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;

        if (scene.TransparentBackground)
        {
            canvas.Clear(SKColors.Transparent);
        }
        else
        {
            canvas.Clear(new SKColor(24, 27, 31, 255));
        }

        var scaleRatioX = (float)w / Math.Max(1, scene.CompositionWidth);
        var scaleRatioY = (float)h / Math.Max(1, scene.CompositionHeight);

        foreach (var layer in scene.Layers)
        {
            if (layer.OpacityNormalized <= 0.0001 || layer.LayerType is LayerType.Audio or LayerType.Effect)
            {
                continue;
            }

            canvas.Save();
            canvas.Scale(scaleRatioX, scaleRatioY);
            canvas.Translate((float)layer.PositionX, (float)layer.PositionY);
            canvas.RotateDegrees((float)layer.RotationDegrees);
            canvas.Scale((float)(layer.ScaleX / 100.0), (float)(layer.ScaleY / 100.0));
            canvas.Translate((float)(-layer.AnchorPointX), (float)(-layer.AnchorPointY));

            var lw = (float)Math.Max(1.0, layer.BaseWidth);
            var lh = (float)Math.Max(1.0, layer.BaseHeight);
            var fullRect = new SKRect(-lw * 0.5f, -lh * 0.5f, lw * 0.5f, lh * 0.5f);
            var isCropped = layer.CropLeft > 0.0001 || layer.CropTop > 0.0001 || layer.CropRight < 0.9999 || layer.CropBottom < 0.9999;
            if (isCropped)
            {
                var cropRect = new SKRect(
                    fullRect.Left + (float)Math.Clamp(layer.CropLeft, 0.0, 1.0) * lw,
                    fullRect.Top + (float)Math.Clamp(layer.CropTop, 0.0, 1.0) * lh,
                    fullRect.Left + (float)Math.Clamp(layer.CropRight, 0.0, 1.0) * lw,
                    fullRect.Top + (float)Math.Clamp(layer.CropBottom, 0.0, 1.0) * lh);
                canvas.ClipRect(cropRect);
            }

            var alphaByte = (byte)Math.Clamp((int)Math.Round(layer.OpacityNormalized * 255.0), 0, 255);
            if (layer.LayerType == LayerType.Text)
            {
                var layout = MotionStudio.Rendering.D3D11TextRasterizer.MeasureTextLayout(
                    layer.TextContent ?? string.Empty,
                    layer.TextStyle);
                var rasterized = MotionStudio.Rendering.D3D11TextRasterizer.Rasterize(
                    layer.TextContent ?? string.Empty,
                    layout.TextureWidth,
                    layout.TextureHeight,
                    layer.FillColor,
                    layer.TextStyle);
                if (rasterized is not null)
                {
                    var expandedRect = new SKRect(
                        -layout.TextureWidth * 0.5f,
                        -layout.TextureHeight * 0.5f,
                        layout.TextureWidth * 0.5f,
                        layout.TextureHeight * 0.5f);
                    using var bmp = new SKBitmap(new SKImageInfo(rasterized.Width, rasterized.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
                    Marshal.Copy(rasterized.BgraPixels, 0, bmp.GetPixels(), rasterized.Width * rasterized.Height * 4);
                    using var paint = new SKPaint { Color = new SKColor(255, 255, 255, alphaByte), FilterQuality = SKFilterQuality.Medium, IsAntialias = true };
                    canvas.DrawBitmap(bmp, expandedRect, paint);
                }
            }
            else if (layer.PixelFrame is { Width: > 0, Height: > 0 } pf &&
                pf.BgraPixels.Length >= pf.Width * pf.Height * 4)
            {
                using var bmp = new SKBitmap(new SKImageInfo(pf.Width, pf.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
                Marshal.Copy(pf.BgraPixels, 0, bmp.GetPixels(), pf.Width * pf.Height * 4);
                using var paint = new SKPaint { Color = new SKColor(255, 255, 255, alphaByte), FilterQuality = SKFilterQuality.Medium, IsAntialias = true };
                canvas.DrawBitmap(bmp, fullRect, paint);
            }
            else
            {
                var fillColor = new SKColor(
                    (byte)Math.Clamp((int)(layer.FillColor.R * 255f), 0, 255),
                    (byte)Math.Clamp((int)(layer.FillColor.G * 255f), 0, 255),
                    (byte)Math.Clamp((int)(layer.FillColor.B * 255f), 0, 255),
                    (byte)Math.Clamp((int)(layer.FillColor.A * alphaByte), 0, 255));

                using var fillPaint = new SKPaint { Color = fillColor, IsAntialias = true, Style = SKPaintStyle.Fill };
                if (layer.CornerRadiusPx > 0.1)
                {
                    canvas.DrawRoundRect(fullRect, (float)layer.CornerRadiusPx, (float)layer.CornerRadiusPx, fillPaint);
                }
                else
                {
                    canvas.DrawRect(fullRect, fillPaint);
                }

                if (layer.LayerType == LayerType.Text && !string.IsNullOrWhiteSpace(layer.TextContent))
                {
                    using var textPaint = new SKPaint
                    {
                        Color = new SKColor(255, 255, 255, alphaByte),
                        TextSize = Math.Clamp(lh * 0.36f, 12f, 96f),
                        IsAntialias = true,
                        TextAlign = SKTextAlign.Center
                    };
                    canvas.DrawText(layer.TextContent, 0f, textPaint.TextSize * 0.35f, textPaint);
                }
            }

            canvas.Restore();
        }

        var pixels = new byte[w * h * 4];
        using var pixmap = surface.PeekPixels();
        Marshal.Copy(pixmap.GetPixels(), pixels, 0, pixels.Length);

        return new GpuRenderedFrame(
            Width: w,
            Height: h,
            StrideBytes: w * 4,
            BgraPixels: pixels,
            RenderSequence: scene.FrameNumber,
            RenderTimeMs: 0.0);
    }

    private static (double Width, double Height) GetBaseDimensions(LayerType layerType) => layerType switch
    {
        LayerType.Text => (760.0, 220.0),
        LayerType.Shape => (260.0, 260.0),
        LayerType.Solid => (480.0, 270.0),
        _ => (400.0, 225.0)
    };
}
