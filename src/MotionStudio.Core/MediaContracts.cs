using MotionStudio.Domain;
using MotionStudio.Domain.Media;

namespace MotionStudio.Core;

public sealed record MediaProbeResult(
    bool IsSuccess,
    MediaType MediaType,
    int? Width = null,
    int? Height = null,
    double? FrameRate = null,
    TimeSpan? Duration = null,
    int? AudioSampleRate = null,
    int? AudioChannels = null,
    string? ErrorMessage = null,
    string? VideoCodec = null,
    string? AudioCodec = null)
{
    public static MediaProbeResult Fail(MediaType mediaType, string errorMessage)
        => new(false, mediaType, ErrorMessage: errorMessage);
}

public sealed record DecodedFrameData(int Width, int Height, byte[] BgraPixels);

public sealed record MediaImportOutcome(
    bool IsSuccess,
    bool IsDuplicate,
    MediaAsset? Asset,
    string? ErrorMessage = null);

public interface IMediaDiagnosticsLogger
{
    string LogFilePath { get; }
    void LogInfo(string category, string message);
    void LogWarning(string category, string message);
    void LogError(string category, string message, Exception? exception = null);
    IReadOnlyList<string> GetRecentEntries(int maxCount = 100);
}

public interface IMediaProbe
{
    bool IsFFmpegAvailable { get; }
    Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken cancellationToken = default);
}

public interface IMediaMetadataStore
{
    Task<MediaAsset?> TryGetCachedAsync(string filePath, CancellationToken cancellationToken = default);
    Task SaveAsync(MediaAsset asset, CancellationToken cancellationToken = default);
    Task RemoveAsync(Guid assetId, CancellationToken cancellationToken = default);
}

public interface IMediaFrameDecoder : IDisposable
{
    event EventHandler<Guid>? FrameDecoded;
    DecodedFrameData? TryGetCachedFrame(
        MediaAsset asset,
        long compositionFrame,
        double compositionFps,
        double layerStartSeconds = 0.0);
    void RequestPrefetch(
        MediaAsset asset,
        long compositionFrame,
        double compositionFps,
        int maxWidth = 960,
        int maxHeight = 540,
        double layerStartSeconds = 0.0,
        int prefetchFramesAhead = 8);
    Task<DecodedFrameData?> DecodeFrameAsync(
        MediaAsset asset,
        long compositionFrame,
        double compositionFps,
        int maxWidth = 960,
        int maxHeight = 540,
        double layerStartSeconds = 0.0,
        CancellationToken cancellationToken = default);
    void EvictAsset(Guid assetId);
    void ClearCache();
}

public interface IMediaImportService
{
    Task<MediaImportOutcome> ImportAsync(
        Project project,
        string filePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MediaImportOutcome>> ImportManyAsync(
        Project project,
        IEnumerable<string> filePaths,
        IProgress<(int Completed, int Total, string CurrentFile)>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IAudioPlaybackEngine : IDisposable
{
    bool IsAvailable { get; }
    void ConfigureComposition(Composition? composition, Project project);
    void Play(double currentTimeSeconds);
    void Pause();
    void Stop();
    void Seek(double timeSeconds);
}
