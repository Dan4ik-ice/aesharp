using System.Diagnostics;
using System.Globalization;
using System.Text;
using MotionStudio.Core;
using MotionStudio.Domain.Media;
using SkiaSharp;

namespace MotionStudio.Media;

public sealed class ThumbnailAndWaveformGenerator
{
    private const int ThumbWidth = 128;
    private const int ThumbHeight = 72;
    private const int WaveformBucketCount = 128;

    private readonly FFmpegLocator _locator;
    private readonly string _thumbnailsDir;
    private readonly IMediaDiagnosticsLogger _logger;

    public ThumbnailAndWaveformGenerator(
        FFmpegLocator locator,
        string? thumbnailsDirectory = null,
        IMediaDiagnosticsLogger? logger = null)
    {
        _locator = locator;
        _logger = logger ?? MediaDiagnosticsLogger.Shared;
        _thumbnailsDir = thumbnailsDirectory ?? MediaCachePaths.GetThumbnailsDirectory();
        Directory.CreateDirectory(_thumbnailsDir);
    }

    public async Task<string?> GenerateImageThumbnailAsync(
        Guid assetId,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var outputPath = Path.Combine(_thumbnailsDir, $"{assetId:N}.png");
        try
        {
            var skThumb = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var original = SKBitmap.Decode(fs);
                if (original is null || original.Width <= 0 || original.Height <= 0)
                {
                    return null;
                }

                return SaveScaledBitmapAsPng(original, outputPath, _logger);
            }, cancellationToken).ConfigureAwait(false);

            if (skThumb is not null)
            {
                return skThumb;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to FFmpeg decoder (e.g. TIFF compression variants)
        }

        if (FFmpegNativeRuntime.IsAvailable)
        {
            var ok = await Task.Run(
                () => FFmpegMediaBackend.RenderThumbnailPng(filePath, 0.0, ThumbWidth, ThumbHeight, outputPath, _logger),
                cancellationToken).ConfigureAwait(false);
            if (ok && File.Exists(outputPath))
            {
                return outputPath;
            }
        }

        if (_locator.IsAvailable)
        {
            return await RunFFmpegThumbnailAsync(filePath, outputPath, 0.0, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    public async Task<string?> GenerateVideoThumbnailAsync(
        Guid assetId,
        string filePath,
        TimeSpan? duration,
        CancellationToken cancellationToken = default)
    {
        var seekSec = duration.HasValue && duration.Value.TotalSeconds > 0.3
            ? Math.Min(1.0, duration.Value.TotalSeconds * 0.15)
            : 0.0;

        var outputPath = Path.Combine(_thumbnailsDir, $"{assetId:N}.png");

        if (FFmpegNativeRuntime.IsAvailable)
        {
            var ok = await Task.Run(
                () => FFmpegMediaBackend.RenderThumbnailPng(filePath, seekSec, ThumbWidth, ThumbHeight, outputPath, _logger),
                cancellationToken).ConfigureAwait(false);
            if (ok && File.Exists(outputPath))
            {
                return outputPath;
            }
        }

        if (!_locator.IsAvailable)
        {
            return null;
        }

        return await RunFFmpegThumbnailAsync(filePath, outputPath, seekSec, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(string? ThumbnailPath, float[]? Peaks)> GenerateAudioWaveformAsync(
        Guid assetId,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        float[]? peaks = null;

        if (FFmpegNativeRuntime.IsAvailable)
        {
            peaks = await Task.Run(
                () => FFmpegMediaBackend.ExtractAudioPeaks(filePath, WaveformBucketCount, _logger),
                cancellationToken).ConfigureAwait(false);
        }

        if ((peaks is null || peaks.Length == 0) &&
            string.Equals(Path.GetExtension(filePath), ".wav", StringComparison.OrdinalIgnoreCase))
        {
            peaks = await Task.Run(() => ExtractWavPeaks(filePath), cancellationToken).ConfigureAwait(false);
        }
        else if ((peaks is null || peaks.Length == 0) && _locator.IsAvailable)
        {
            peaks = await ExtractAudioPeaksViaFFmpegAsync(filePath, cancellationToken).ConfigureAwait(false);
        }

        if (peaks is null || peaks.Length == 0)
        {
            return (null, null);
        }

        var outputPath = Path.Combine(_thumbnailsDir, $"{assetId:N}.png");
        var thumb = await Task.Run(() => RenderWaveformThumbnail(peaks, outputPath, _logger), cancellationToken).ConfigureAwait(false);
        return (thumb, peaks);
    }

    private async Task<string?> RunFFmpegThumbnailAsync(
        string filePath,
        string outputPath,
        double seekSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_locator.FFmpegPath))
        {
            return null;
        }

        var ss = seekSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _locator.FFmpegPath,
                Arguments = $"-y -ss {ss} -i \"{filePath}\" -frames:v 1 -vf \"scale={ThumbWidth}:{ThumbHeight}:force_original_aspect_ratio=decrease\" \"{outputPath}\"",
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            if (!process.Start())
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return process.ExitCode == 0 && File.Exists(outputPath) ? outputPath : null;
        }
        catch
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch { }
            return null;
        }
    }

    private async Task<float[]?> ExtractAudioPeaksViaFFmpegAsync(string filePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_locator.FFmpegPath))
        {
            return null;
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _locator.FFmpegPath,
                Arguments = $"-v quiet -i \"{filePath}\" -vn -ac 1 -ar 4000 -f f32le pipe:1",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            if (!process.Start())
            {
                return null;
            }

            using var ms = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            var raw = ms.ToArray();
            var sampleCount = raw.Length / sizeof(float);
            if (sampleCount == 0)
            {
                return null;
            }

            var samples = new float[sampleCount];
            Buffer.BlockCopy(raw, 0, samples, 0, sampleCount * sizeof(float));
            return DownsamplePeaks(samples);
        }
        catch
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch { }
            return null;
        }
    }

    private static float[]? ExtractWavPeaks(string filePath)
    {
        try
        {
            using var fs = File.OpenRead(filePath);
            using var br = new BinaryReader(fs);
            if (fs.Length < 44) return null;

            var riff = Encoding.ASCII.GetString(br.ReadBytes(4));
            _ = br.ReadInt32();
            var wave = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (riff != "RIFF" || wave != "WAVE") return null;

            ushort formatTag = 1;
            ushort bitsPerSample = 16;
            long dataStart = 0;
            uint dataSize = 0;

            while (fs.Position + 8 <= fs.Length)
            {
                var id = Encoding.ASCII.GetString(br.ReadBytes(4));
                var size = br.ReadUInt32();
                if (id == "fmt " && size >= 16)
                {
                    formatTag = br.ReadUInt16();
                    _ = br.ReadUInt16();
                    _ = br.ReadInt32();
                    _ = br.ReadInt32();
                    _ = br.ReadUInt16();
                    bitsPerSample = br.ReadUInt16();
                    if (size > 16) fs.Seek(size - 16, SeekOrigin.Current);
                }
                else if (id == "data")
                {
                    dataStart = fs.Position;
                    dataSize = size;
                    break;
                }
                else
                {
                    var skip = size + (size % 2);
                    if (fs.Position + skip > fs.Length) break;
                    fs.Seek(skip, SeekOrigin.Current);
                }
            }

            if (dataSize == 0 || dataStart == 0) return null;

            fs.Position = dataStart;
            var bytesToRead = (int)Math.Min(dataSize, fs.Length - dataStart);
            var buffer = br.ReadBytes(bytesToRead);

            if (bitsPerSample == 16)
            {
                var count = buffer.Length / 2;
                var samples = new float[count];
                for (var i = 0; i < count; i++)
                {
                    var s = BitConverter.ToInt16(buffer, i * 2);
                    samples[i] = Math.Abs(s / 32768f);
                }
                return DownsamplePeaks(samples);
            }

            if (bitsPerSample == 32 && formatTag == 3)
            {
                var count = buffer.Length / 4;
                var samples = new float[count];
                for (var i = 0; i < count; i++)
                {
                    samples[i] = Math.Abs(BitConverter.ToSingle(buffer, i * 4));
                }
                return DownsamplePeaks(samples);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static float[] DownsamplePeaks(float[] samples)
    {
        var peaks = new float[WaveformBucketCount];
        if (samples.Length == 0) return peaks;

        var step = Math.Max(1.0, (double)samples.Length / WaveformBucketCount);
        for (var b = 0; b < WaveformBucketCount; b++)
        {
            var start = (int)(b * step);
            var end = Math.Min(samples.Length, (int)((b + 1) * step));
            float max = 0f;
            for (var i = start; i < end; i++)
            {
                var abs = Math.Abs(samples[i]);
                if (abs > max) max = abs;
            }
            peaks[b] = Math.Clamp(max, 0f, 1f);
        }

        return peaks;
    }

    private static string? SaveScaledBitmapAsPng(SKBitmap source, string outputPath, IMediaDiagnosticsLogger logger)
    {
        try
        {
            var scale = Math.Min((float)ThumbWidth / source.Width, (float)ThumbHeight / source.Height);
            var targetW = Math.Max(1, (int)Math.Round(source.Width * scale));
            var targetH = Math.Max(1, (int)Math.Round(source.Height * scale));

            using var resized = source.Resize(new SKImageInfo(targetW, targetH), SKFilterQuality.Medium);
            if (resized is null) return null;

            using var image = SKImage.FromBitmap(resized);
            using var data = image?.Encode(SKEncodedImageFormat.Png, 90);
            if (data is null) return null;

            using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            data.SaveTo(fs);
            logger.LogInfo("Thumbnail", $"Saved image thumbnail '{outputPath}' ({targetW}x{targetH}).");
            return outputPath;
        }
        catch (Exception ex)
        {
            logger.LogError("Thumbnail", $"Failed to write image thumbnail '{outputPath}'.", ex);
            return null;
        }
    }

    private static string? RenderWaveformThumbnail(float[] peaks, string outputPath, IMediaDiagnosticsLogger logger)
    {
        try
        {
            using var surface = SKSurface.Create(new SKImageInfo(ThumbWidth, ThumbHeight));
            if (surface is null) return null;

            var canvas = surface.Canvas;
            canvas.Clear(new SKColor(0x16, 0x16, 0x1C));

            using var paint = new SKPaint
            {
                Color = new SKColor(0xA8, 0x55, 0xF7),
                StrokeWidth = 1f,
                IsAntialias = false
            };

            var midY = ThumbHeight / 2f;
            var barW = (float)ThumbWidth / peaks.Length;
            for (var i = 0; i < peaks.Length; i++)
            {
                var h = Math.Max(2f, peaks[i] * (ThumbHeight - 10f));
                var x = i * barW;
                canvas.DrawLine(x, midY - (h / 2f), x, midY + (h / 2f), paint);
            }

            using var img = surface.Snapshot();
            using var data = img?.Encode(SKEncodedImageFormat.Png, 90);
            if (data is null) return null;

            using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            data.SaveTo(fs);
            logger.LogInfo("Thumbnail", $"Saved audio waveform thumbnail '{outputPath}'.");
            return outputPath;
        }
        catch (Exception ex)
        {
            logger.LogError("Thumbnail", $"Failed to write waveform thumbnail '{outputPath}'.", ex);
            return null;
        }
    }
}
