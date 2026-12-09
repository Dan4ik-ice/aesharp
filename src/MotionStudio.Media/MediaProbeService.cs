using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MotionStudio.Core;
using MotionStudio.Domain.Media;
using SkiaSharp;

namespace MotionStudio.Media;

public sealed class MediaProbeService : IMediaProbe
{
    private readonly FFmpegLocator _locator;
    private readonly IMediaDiagnosticsLogger _logger;

    public bool IsFFmpegAvailable => FFmpegNativeRuntime.IsAvailable || _locator.IsAvailable;

    public MediaProbeService(FFmpegLocator locator, IMediaDiagnosticsLogger? logger = null)
    {
        _locator = locator;
        _logger = logger ?? MediaDiagnosticsLogger.Shared;
    }

    public async Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            _logger.LogWarning("MediaProbe", $"Probe failed — file does not exist: '{filePath}'.");
            return MediaProbeResult.Fail(MediaType.Image, "File does not exist.");
        }

        if (!SupportedMediaFormats.TryResolveMediaType(filePath, out var mediaType))
        {
            var ext = Path.GetExtension(filePath);
            _logger.LogWarning("MediaProbe", $"Probe rejected unsupported format '{ext}' for '{filePath}'.");
            return MediaProbeResult.Fail(MediaType.Image, $"Unsupported media format '{ext}'.");
        }

        try
        {
            return mediaType switch
            {
                MediaType.Image => await ProbeImageAsync(filePath, cancellationToken).ConfigureAwait(false),
                MediaType.Audio => await ProbeAudioAsync(filePath, cancellationToken).ConfigureAwait(false),
                MediaType.Video => await ProbeVideoAsync(filePath, cancellationToken).ConfigureAwait(false),
                _ => MediaProbeResult.Fail(mediaType, "Unsupported media type.")
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError("MediaProbe", $"Unhandled exception probing '{filePath}' ({mediaType}).", ex);
            return MediaProbeResult.Fail(mediaType, $"Failed to read media metadata: {ex.Message}");
        }
    }

    private async Task<MediaProbeResult> ProbeImageAsync(string filePath, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var codec = SKCodec.Create(stream);
            if (codec is not null && codec.Info.Width > 0 && codec.Info.Height > 0)
            {
                _logger.LogInfo("MediaProbe", $"Probed image '{Path.GetFileName(filePath)}' via SkiaSharp: {codec.Info.Width}x{codec.Info.Height}.");
                return new MediaProbeResult(true, MediaType.Image, Width: codec.Info.Width, Height: codec.Info.Height);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MediaProbeResult.Fail(MediaType.Image, $"Cannot read image file: {ex.Message}");
        }
        catch
        {
            // Fall through to FFprobe / TIFF header check
        }

        if (FFmpegNativeRuntime.IsAvailable)
        {
            var nativeProbe = await Task.Run(() => FFmpegMediaBackend.Probe(filePath, MediaType.Image, _logger), cancellationToken).ConfigureAwait(false);
            if (nativeProbe.IsSuccess)
            {
                return nativeProbe;
            }
        }

        if (string.Equals(Path.GetExtension(filePath), ".tif", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetExtension(filePath), ".tiff", StringComparison.OrdinalIgnoreCase))
        {
            if (_locator.IsAvailable)
            {
                var probe = await RunFFprobeAsync(filePath, MediaType.Image, cancellationToken).ConfigureAwait(false);
                if (probe.IsSuccess)
                {
                    return probe;
                }
            }

            if (TryReadBasicTiffDimensions(filePath, out var tiffW, out var tiffH))
            {
                return new MediaProbeResult(true, MediaType.Image, Width: tiffW, Height: tiffH);
            }
        }

        return MediaProbeResult.Fail(MediaType.Image, "Corrupted or unreadable image file.");
    }

    private async Task<MediaProbeResult> ProbeAudioAsync(string filePath, CancellationToken cancellationToken)
    {
        if (FFmpegNativeRuntime.IsAvailable)
        {
            var nativeProbe = await Task.Run(() => FFmpegMediaBackend.Probe(filePath, MediaType.Audio, _logger), cancellationToken).ConfigureAwait(false);
            if (nativeProbe.IsSuccess)
            {
                return nativeProbe;
            }

            if (!string.Equals(Path.GetExtension(filePath), ".wav", StringComparison.OrdinalIgnoreCase))
            {
                return nativeProbe;
            }
        }

        if (string.Equals(Path.GetExtension(filePath), ".wav", StringComparison.OrdinalIgnoreCase))
        {
            if (TryProbeWavHeader(filePath, out var sampleRate, out var channels, out var duration))
            {
                return new MediaProbeResult(
                    true,
                    MediaType.Audio,
                    Duration: duration,
                    AudioSampleRate: sampleRate,
                    AudioChannels: channels,
                    AudioCodec: "pcm");
            }
        }

        if (_locator.IsAvailable)
        {
            return await RunFFprobeAsync(filePath, MediaType.Audio, cancellationToken).ConfigureAwait(false);
        }

        return MediaProbeResult.Fail(
            MediaType.Audio,
            "Corrupted audio file or FFmpeg decoder unavailable.");
    }

    private async Task<MediaProbeResult> ProbeVideoAsync(string filePath, CancellationToken cancellationToken)
    {
        if (FFmpegNativeRuntime.IsAvailable)
        {
            return await Task.Run(() => FFmpegMediaBackend.Probe(filePath, MediaType.Video, _logger), cancellationToken).ConfigureAwait(false);
        }

        if (!_locator.IsAvailable)
        {
            return MediaProbeResult.Fail(
                MediaType.Video,
                "FFmpeg runtime was not found. Ensure native FFmpeg libraries are present in the application output.");
        }

        return await RunFFprobeAsync(filePath, MediaType.Video, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MediaProbeResult> RunFFprobeAsync(
        string filePath,
        MediaType expectedType,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_locator.FFprobePath))
        {
            return MediaProbeResult.Fail(expectedType, "ffprobe.exe is unavailable.");
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _locator.FFprobePath,
                Arguments = $"-v quiet -print_format json -show_format -show_streams \"{filePath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            }
        };

        try
        {
            if (!process.Start())
            {
                return MediaProbeResult.Fail(expectedType, "Failed to start ffprobe.");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            var outputTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var json = await outputTask.ConfigureAwait(false);

            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
            {
                return MediaProbeResult.Fail(expectedType, "Corrupted media file or unsupported codec.");
            }

            return ParseFFprobeJson(json, expectedType);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            return MediaProbeResult.Fail(expectedType, "Media probe cancelled or timed out.");
        }
        catch (Exception ex)
        {
            TryKillProcess(process);
            return MediaProbeResult.Fail(expectedType, $"Media probe failed: {ex.Message}");
        }
    }

    private static MediaProbeResult ParseFFprobeJson(string json, MediaType expectedType)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            TimeSpan? formatDuration = null;
            if (root.TryGetProperty("format", out var formatEl) &&
                formatEl.TryGetProperty("duration", out var durProp) &&
                double.TryParse(durProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var durSec) &&
                durSec > 0)
            {
                formatDuration = TimeSpan.FromSeconds(durSec);
            }

            int? width = null;
            int? height = null;
            double? frameRate = null;
            int? sampleRate = null;
            int? channels = null;
            bool hasVideoStream = false;
            bool hasAudioStream = false;

            if (root.TryGetProperty("streams", out var streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streamsEl.EnumerateArray())
                {
                    var codecType = stream.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
                    if (codecType == "video" && !hasVideoStream)
                    {
                        hasVideoStream = true;
                        if (stream.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var w)) width = w;
                        if (stream.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var h)) height = h;

                        var rateStr = stream.TryGetProperty("avg_frame_rate", out var afr) ? afr.GetString() : null;
                        if (string.IsNullOrEmpty(rateStr) || rateStr == "0/0")
                        {
                            rateStr = stream.TryGetProperty("r_frame_rate", out var rfr) ? rfr.GetString() : null;
                        }
                        frameRate = ParseRational(rateStr);

                        if (formatDuration is null &&
                            stream.TryGetProperty("duration", out var sdEl) &&
                            double.TryParse(sdEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) &&
                            sd > 0)
                        {
                            formatDuration = TimeSpan.FromSeconds(sd);
                        }
                    }
                    else if (codecType == "audio" && !hasAudioStream)
                    {
                        hasAudioStream = true;
                        if (stream.TryGetProperty("sample_rate", out var srEl) &&
                            int.TryParse(srEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sr))
                        {
                            sampleRate = sr;
                        }

                        if (stream.TryGetProperty("channels", out var chEl) && chEl.TryGetInt32(out var ch))
                        {
                            channels = ch;
                        }

                        if (formatDuration is null &&
                            stream.TryGetProperty("duration", out var sdEl) &&
                            double.TryParse(sdEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) &&
                            sd > 0)
                        {
                            formatDuration = TimeSpan.FromSeconds(sd);
                        }
                    }
                }
            }

            if (expectedType == MediaType.Video && (!hasVideoStream || !width.HasValue || !height.HasValue || width <= 0 || height <= 0))
            {
                return MediaProbeResult.Fail(MediaType.Video, "No valid video stream found.");
            }

            if (expectedType == MediaType.Audio && !hasAudioStream)
            {
                return MediaProbeResult.Fail(MediaType.Audio, "No valid audio stream found.");
            }

            if (expectedType == MediaType.Image && (!hasVideoStream || !width.HasValue || !height.HasValue))
            {
                return MediaProbeResult.Fail(MediaType.Image, "No valid image dimensions found.");
            }

            return new MediaProbeResult(
                true,
                expectedType,
                width,
                height,
                frameRate,
                expectedType == MediaType.Image ? null : formatDuration,
                sampleRate,
                channels);
        }
        catch (Exception ex)
        {
            return MediaProbeResult.Fail(expectedType, $"Failed to parse media metadata: {ex.Message}");
        }
    }

    private static double? ParseRational(string? rational)
    {
        if (string.IsNullOrWhiteSpace(rational))
        {
            return null;
        }

        var parts = rational.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0 && num > 0)
        {
            return Math.Round(num / den, 3);
        }

        return double.TryParse(rational, NumberStyles.Float, CultureInfo.InvariantCulture, out var direct) && direct > 0
            ? direct
            : null;
    }

    public static bool TryProbeWavHeader(string filePath, out int sampleRate, out int channels, out TimeSpan duration)
    {
        sampleRate = 0;
        channels = 0;
        duration = TimeSpan.Zero;

        try
        {
            using var fs = File.OpenRead(filePath);
            using var br = new BinaryReader(fs);
            if (fs.Length < 44)
            {
                return false;
            }

            var riff = Encoding.ASCII.GetString(br.ReadBytes(4));
            _ = br.ReadInt32();
            var wave = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (riff != "RIFF" || wave != "WAVE")
            {
                return false;
            }

            int byteRate = 0;
            long dataSize = 0;
            bool foundFmt = false;

            while (fs.Position + 8 <= fs.Length)
            {
                var chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
                var chunkSize = br.ReadUInt32();
                if (chunkId == "fmt " && chunkSize >= 16 && fs.Position + chunkSize <= fs.Length)
                {
                    _ = br.ReadUInt16(); // format tag
                    channels = br.ReadUInt16();
                    sampleRate = br.ReadInt32();
                    byteRate = br.ReadInt32();
                    _ = br.ReadUInt16(); // block align
                    _ = br.ReadUInt16(); // bits per sample
                    if (chunkSize > 16)
                    {
                        fs.Seek(chunkSize - 16, SeekOrigin.Current);
                    }
                    foundFmt = true;
                }
                else if (chunkId == "data")
                {
                    dataSize = chunkSize;
                    break;
                }
                else
                {
                    var skip = chunkSize + (chunkSize % 2);
                    if (fs.Position + skip > fs.Length)
                    {
                        break;
                    }
                    fs.Seek(skip, SeekOrigin.Current);
                }
            }

            if (!foundFmt || sampleRate <= 0 || channels <= 0 || byteRate <= 0)
            {
                return false;
            }

            duration = TimeSpan.FromSeconds((double)dataSize / byteRate);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadBasicTiffDimensions(string filePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            using var fs = File.OpenRead(filePath);
            using var br = new BinaryReader(fs);
            if (fs.Length < 16)
            {
                return false;
            }

            var b0 = br.ReadByte();
            var b1 = br.ReadByte();
            bool littleEndian = b0 == 'I' && b1 == 'I';
            bool bigEndian = b0 == 'M' && b1 == 'M';
            if (!littleEndian && !bigEndian)
            {
                return false;
            }

            ushort ReadU16() => littleEndian ? br.ReadUInt16() : (ushort)((br.ReadByte() << 8) | br.ReadByte());
            uint ReadU32() => littleEndian
                ? br.ReadUInt32()
                : (uint)((br.ReadByte() << 24) | (br.ReadByte() << 16) | (br.ReadByte() << 8) | br.ReadByte());

            if (ReadU16() != 42)
            {
                return false;
            }

            var ifdOffset = ReadU32();
            if (ifdOffset + 2 > fs.Length)
            {
                return false;
            }

            fs.Position = ifdOffset;
            var entryCount = ReadU16();
            for (var i = 0; i < entryCount && fs.Position + 12 <= fs.Length; i++)
            {
                var tag = ReadU16();
                var type = ReadU16();
                _ = ReadU32(); // count
                var rawVal = ReadU32();
                int val = type == 3 && !littleEndian ? (int)(rawVal >> 16) : (int)rawVal;
                if (tag == 256) width = val;
                if (tag == 257) height = val;
            }

            return width > 0 && height > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }
}
