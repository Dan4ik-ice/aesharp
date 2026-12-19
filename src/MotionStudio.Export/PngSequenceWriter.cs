using System.Runtime.InteropServices;
using MotionStudio.Core;
using SkiaSharp;

namespace MotionStudio.Export;

/// <summary>
/// Writes GPU-rendered BGRA8888 frames to a numbered PNG file sequence,
/// preserving full premultiplied RGBA alpha transparency when enabled.
/// </summary>
public static class PngSequenceWriter
{
    public static string FormatFrameFilePath(string targetDirectory, string filePrefix, long frameIndex)
        => Path.Combine(targetDirectory, $"{filePrefix}_{frameIndex:D5}.png");

    public static void WriteFramePng(
        GpuRenderedFrame frame,
        string outputFilePath,
        bool includeAlpha)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);

        var byteLength = frame.Width * frame.Height * 4;
        if (frame.Width <= 0 || frame.Height <= 0 || frame.BgraPixels.Length < byteLength)
        {
            throw new InvalidOperationException("Invalid GPU frame buffer dimensions for PNG encoding.");
        }

        var alphaType = includeAlpha ? SKAlphaType.Premul : SKAlphaType.Opaque;
        var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, alphaType);

        using var bitmap = new SKBitmap(info);
        if (includeAlpha)
        {
            Marshal.Copy(frame.BgraPixels, 0, bitmap.GetPixels(), byteLength);
        }
        else
        {
            // Force opaque alpha channel (255) when alpha export is disabled
            var opaqueCopy = new byte[byteLength];
            Buffer.BlockCopy(frame.BgraPixels, 0, opaqueCopy, 0, byteLength);
            for (var i = 3; i < byteLength; i += 4)
            {
                opaqueCopy[i] = 255;
            }
            Marshal.Copy(opaqueCopy, 0, bitmap.GetPixels(), byteLength);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        if (encoded is null)
        {
            throw new InvalidOperationException($"Failed to encode PNG frame '{outputFilePath}'.");
        }

        var dir = Path.GetDirectoryName(outputFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var fs = new FileStream(outputFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        encoded.SaveTo(fs);
    }
}
