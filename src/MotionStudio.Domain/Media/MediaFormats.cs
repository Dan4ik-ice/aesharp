namespace MotionStudio.Domain.Media;

public enum MediaType
{
    Image,
    Video,
    Audio
}

public enum MediaImportStatus
{
    Importing,
    Ready,
    Missing,
    Error
}

public static class SupportedMediaFormats
{
    public static readonly IReadOnlySet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"
    };

    public static readonly IReadOnlySet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".avi", ".mkv", ".webm"
    };

    public static readonly IReadOnlySet<string> AudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".aac", ".flac", ".ogg"
    };

    public static bool TryResolveMediaType(string? filePath, out MediaType mediaType)
    {
        mediaType = default;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext))
        {
            return false;
        }

        if (ImageExtensions.Contains(ext))
        {
            mediaType = MediaType.Image;
            return true;
        }

        if (VideoExtensions.Contains(ext))
        {
            mediaType = MediaType.Video;
            return true;
        }

        if (AudioExtensions.Contains(ext))
        {
            mediaType = MediaType.Audio;
            return true;
        }

        return false;
    }

    public static bool IsSupportedExtension(string? filePath) => TryResolveMediaType(filePath, out _);
}
