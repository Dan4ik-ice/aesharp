namespace MotionStudio.Domain.Media;

/// <summary>
/// Domain entity representing an imported media file stored independently from timeline layers.
/// </summary>
public sealed class MediaAsset
{
    public Guid AssetId { get; }
    public string FilePath { get; private set; }
    public string FileName { get; private set; }
    public MediaType MediaType { get; }
    public TimeSpan? Duration { get; private set; }
    public int? Width { get; private set; }
    public int? Height { get; private set; }
    public double? FrameRate { get; private set; }
    public int? AudioSampleRate { get; private set; }
    public int? AudioChannels { get; private set; }
    public string? ThumbnailPath { get; private set; }
    public MediaImportStatus Status { get; private set; }
    public string? ErrorMessage { get; private set; }
    public float[]? WaveformPeaks { get; private set; }
    public string? VideoCodec { get; private set; }
    public string? AudioCodec { get; private set; }

    public MediaAsset(
        Guid assetId,
        string filePath,
        string fileName,
        MediaType mediaType,
        TimeSpan? duration = null,
        int? width = null,
        int? height = null,
        double? frameRate = null,
        int? audioSampleRate = null,
        int? audioChannels = null,
        string? thumbnailPath = null,
        MediaImportStatus status = MediaImportStatus.Ready,
        string? errorMessage = null,
        float[]? waveformPeaks = null,
        string? videoCodec = null,
        string? audioCodec = null)
    {
        if (assetId == Guid.Empty)
        {
            throw new DomainValidationException("AssetId cannot be empty.", nameof(assetId));
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new DomainValidationException("FilePath cannot be empty.", nameof(filePath));
        }

        AssetId = assetId;
        FilePath = filePath;
        FileName = DomainValidation.RequireNonEmptyName(fileName, nameof(fileName));
        MediaType = mediaType;
        Duration = duration;
        Width = width;
        Height = height;
        FrameRate = frameRate;
        AudioSampleRate = audioSampleRate;
        AudioChannels = audioChannels;
        ThumbnailPath = thumbnailPath;
        Status = status;
        ErrorMessage = errorMessage;
        WaveformPeaks = waveformPeaks is null ? null : (float[])waveformPeaks.Clone();
        VideoCodec = string.IsNullOrWhiteSpace(videoCodec) ? null : videoCodec.Trim();
        AudioCodec = string.IsNullOrWhiteSpace(audioCodec) ? null : audioCodec.Trim();
    }

    public void Rename(string newName)
        => FileName = DomainValidation.RequireNonEmptyName(newName, nameof(newName));

    public void SetMetadata(
        TimeSpan? duration,
        int? width,
        int? height,
        double? frameRate,
        int? audioSampleRate,
        int? audioChannels,
        string? thumbnailPath,
        float[]? waveformPeaks = null,
        string? videoCodec = null,
        string? audioCodec = null)
    {
        Duration = duration;
        Width = width;
        Height = height;
        FrameRate = frameRate;
        AudioSampleRate = audioSampleRate;
        AudioChannels = audioChannels;
        ThumbnailPath = thumbnailPath;
        WaveformPeaks = waveformPeaks is null ? null : (float[])waveformPeaks.Clone();
        VideoCodec = string.IsNullOrWhiteSpace(videoCodec) ? null : videoCodec.Trim();
        AudioCodec = string.IsNullOrWhiteSpace(audioCodec) ? null : audioCodec.Trim();
        Status = MediaImportStatus.Ready;
        ErrorMessage = null;
    }

    public void SetThumbnailPath(string? thumbnailPath)
        => ThumbnailPath = thumbnailPath;

    public void SetWaveformPeaks(float[]? peaks)
        => WaveformPeaks = peaks is null ? null : (float[])peaks.Clone();

    public void MarkMissing()
    {
        Status = MediaImportStatus.Missing;
        ErrorMessage = "Source file is missing on disk.";
    }

    public void MarkReady()
    {
        Status = MediaImportStatus.Ready;
        ErrorMessage = null;
    }

    public void MarkError(string error)
    {
        Status = MediaImportStatus.Error;
        ErrorMessage = error;
    }

    public void UpdateFilePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new DomainValidationException("FilePath cannot be empty.", nameof(filePath));
        }

        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
    }

    public string FormatDetails() => MediaType switch
    {
        MediaType.Image => Width.HasValue && Height.HasValue
            ? $"{Width}×{Height} · Image"
            : "Image",
        MediaType.Video => $"{(Width.HasValue && Height.HasValue ? $"{Width}×{Height}" : "Video")}" +
                           $"{(FrameRate.HasValue ? $" · {FrameRate:0.##} fps" : string.Empty)}" +
                           $"{(!string.IsNullOrWhiteSpace(VideoCodec) ? $" · {VideoCodec.ToUpperInvariant()}" : string.Empty)}" +
                           $"{(Duration.HasValue ? $" · {FormatDurationCompact(Duration.Value)}" : string.Empty)}",
        MediaType.Audio => $"{(AudioSampleRate.HasValue ? $"{AudioSampleRate / 1000.0:0.#} kHz" : "Audio")}" +
                           $"{(AudioChannels.HasValue ? $" · {AudioChannels}ch" : string.Empty)}" +
                           $"{(!string.IsNullOrWhiteSpace(AudioCodec) ? $" · {AudioCodec.ToUpperInvariant()}" : string.Empty)}" +
                           $"{(Duration.HasValue ? $" · {FormatDurationCompact(Duration.Value)}" : string.Empty)}",
        _ => MediaType.ToString()
    };

    private static string FormatDurationCompact(TimeSpan duration)
        => duration.TotalSeconds < 1.0
            ? $"{duration.TotalSeconds:0.##}s"
            : $"{duration:hh\\:mm\\:ss}";
}
