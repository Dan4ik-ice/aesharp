using MotionStudio.Domain;
using MotionStudio.Domain.Media;

namespace MotionStudio.Core;

public enum ExportFormat
{
    Mp4 = 0,
    PngSequence = 1,
    Wav = 2
}

public enum ExportVideoCodec
{
    H264 = 0,
    H265 = 1
}

public enum ExportRateControlMode
{
    Crf = 0,
    BitrateMbps = 1
}

public enum ExportAudioChannels
{
    Mono = 1,
    Stereo = 2
}

public enum RenderJobState
{
    Queued = 0,
    Rendering = 1,
    Completed = 2,
    Canceled = 3,
    Failed = 4
}

public enum RenderJobPriority
{
    Low = 0,
    Normal = 1,
    High = 2
}

public sealed record ExportValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public static readonly ExportValidationResult Valid = new(true, []);

    public string Summary => Errors.Count == 0
        ? string.Empty
        : string.Join(" ", Errors);
}

/// <summary>
/// Engine-agnostic export configuration covering MP4 (H.264/H.265 + AAC),
/// PNG Sequence (RGB or RGBA with alpha transparency), and WAV (uncompressed PCM).
/// </summary>
public sealed record ExportSettings
{
    public string OutputPath { get; init; } = string.Empty;
    public ExportFormat Format { get; init; } = ExportFormat.Mp4;

    // Video settings
    public bool MatchCompositionResolution { get; init; } = true;
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public double FrameRate { get; init; } = 30.0;
    public ExportVideoCodec VideoCodec { get; init; } = ExportVideoCodec.H264;
    public ExportRateControlMode RateControlMode { get; init; } = ExportRateControlMode.Crf;
    public int Crf { get; init; } = 20;
    public double VideoBitrateMbps { get; init; } = 12.0;
    public bool IncludeAlpha { get; init; }

    // Audio settings
    public bool EnableAudio { get; init; } = true;
    public int AudioSampleRate { get; init; } = 48000;
    public int AudioBitrateKbps { get; init; } = 192;
    public ExportAudioChannels AudioChannels { get; init; } = ExportAudioChannels.Stereo;

    public string VideoCodecEncoderName => VideoCodec switch
    {
        ExportVideoCodec.H265 => "libx265",
        _ => "libx264"
    };

    public static ExportSettings CreateDefaultForComposition(
        Composition composition,
        string outputDirectory,
        ExportFormat format = ExportFormat.Mp4)
    {
        ArgumentNullException.ThrowIfNull(composition);
        var safeName = SanitizeFileStem(composition.Name);
        var baseDir = string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "MotionStudioExports")
            : outputDirectory.Trim();

        var outputPath = format switch
        {
            ExportFormat.Mp4 => Path.Combine(baseDir, $"{safeName}.mp4"),
            ExportFormat.Wav => Path.Combine(baseDir, $"{safeName}.wav"),
            ExportFormat.PngSequence => Path.Combine(baseDir, $"{safeName}_frames"),
            _ => Path.Combine(baseDir, $"{safeName}.mp4")
        };

        var evenW = Math.Clamp((composition.Width + 1) & ~1, 16, 4096);
        var evenH = Math.Clamp((composition.Height + 1) & ~1, 16, 4096);

        return new ExportSettings
        {
            OutputPath = outputPath,
            Format = format,
            MatchCompositionResolution = true,
            Width = format == ExportFormat.Mp4 ? evenW : Math.Clamp(composition.Width, 16, 4096),
            Height = format == ExportFormat.Mp4 ? evenH : Math.Clamp(composition.Height, 16, 4096),
            FrameRate = Math.Clamp(composition.FrameRate, 1.0, 240.0),
            VideoCodec = ExportVideoCodec.H264,
            RateControlMode = ExportRateControlMode.Crf,
            Crf = 20,
            VideoBitrateMbps = 12.0,
            IncludeAlpha = false,
            EnableAudio = format != ExportFormat.PngSequence,
            AudioSampleRate = 48000,
            AudioBitrateKbps = 192,
            AudioChannels = ExportAudioChannels.Stereo
        };
    }

    public (int Width, int Height) ResolveTargetDimensions(Composition composition)
    {
        ArgumentNullException.ThrowIfNull(composition);
        var rawW = MatchCompositionResolution ? composition.Width : Width;
        var rawH = MatchCompositionResolution ? composition.Height : Height;
        var clampedW = Math.Clamp(rawW, 16, 4096);
        var clampedH = Math.Clamp(rawH, 16, 4096);

        if (Format == ExportFormat.Mp4)
        {
            // YUV420p H.264/H.265 requires even pixel dimensions
            clampedW = Math.Clamp((clampedW + 1) & ~1, 16, 4096);
            clampedH = Math.Clamp((clampedH + 1) & ~1, 16, 4096);
        }

        return (clampedW, clampedH);
    }

    public (string TargetDirectory, string FilePrefix) ResolvePngSequenceTarget(string fallbackStem = "frame")
    {
        var trimmed = OutputPath.Trim();
        if (trimmed.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(trimmed);
            var stem = Path.GetFileNameWithoutExtension(trimmed);
            return (
                string.IsNullOrWhiteSpace(dir) ? Directory.GetCurrentDirectory() : dir,
                SanitizeFileStem(string.IsNullOrWhiteSpace(stem) ? fallbackStem : stem));
        }

        return (trimmed, SanitizeFileStem(fallbackStem));
    }

    public ExportValidationResult Validate(Composition? composition = null)
    {
        var errors = new List<string>();

        if (!Enum.IsDefined(Format))
        {
            errors.Add("Unsupported export format.");
        }

        if (string.IsNullOrWhiteSpace(OutputPath))
        {
            errors.Add("Output path is required.");
        }
        else
        {
            var trimmed = OutputPath.Trim();
            if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                errors.Add("Output path contains invalid characters.");
            }
            else
            {
                try
                {
                    _ = Path.GetFullPath(trimmed);
                }
                catch
                {
                    errors.Add("Output path is not a valid file system path.");
                }

                if (Format == ExportFormat.Mp4 &&
                    !trimmed.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("MP4 export output path must end with '.mp4'.");
                }
                else if (Format == ExportFormat.Wav &&
                         !trimmed.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("WAV export output path must end with '.wav'.");
                }
            }
        }

        if (Format is ExportFormat.Mp4 or ExportFormat.PngSequence)
        {
            var checkW = MatchCompositionResolution && composition is not null ? composition.Width : Width;
            var checkH = MatchCompositionResolution && composition is not null ? composition.Height : Height;

            if (checkW < 16 || checkW > 4096 || checkH < 16 || checkH > 4096)
            {
                errors.Add("Video resolution must be between 16×16 and 4096×4096.");
            }
            else if (Format == ExportFormat.Mp4 && !MatchCompositionResolution && ((Width & 1) != 0 || (Height & 1) != 0))
            {
                errors.Add("Custom MP4 resolution width and height must be even numbers for YUV 4:2:0 encoding.");
            }

            if (!double.IsFinite(FrameRate) || FrameRate < 1.0 || FrameRate > 240.0)
            {
                errors.Add("Frame rate must be between 1 and 240 fps.");
            }
        }

        if (Format == ExportFormat.Mp4)
        {
            if (!Enum.IsDefined(VideoCodec))
            {
                errors.Add("Unsupported video codec.");
            }

            if (!Enum.IsDefined(RateControlMode))
            {
                errors.Add("Unsupported rate control mode.");
            }
            else if (RateControlMode == ExportRateControlMode.Crf)
            {
                if (Crf < 0 || Crf > 51)
                {
                    errors.Add("CRF quality value must be between 0 and 51.");
                }
            }
            else if (RateControlMode == ExportRateControlMode.BitrateMbps)
            {
                if (!double.IsFinite(VideoBitrateMbps) || VideoBitrateMbps < 0.2 || VideoBitrateMbps > 250.0)
                {
                    errors.Add("Video bitrate must be between 0.2 and 250 Mbps.");
                }
            }
        }

        var requiresAudioValidation = Format == ExportFormat.Wav || (Format == ExportFormat.Mp4 && EnableAudio);
        if (requiresAudioValidation)
        {
            if (AudioSampleRate is not (44100 or 48000))
            {
                errors.Add("Audio sample rate must be 44100 Hz or 48000 Hz.");
            }

            if (!Enum.IsDefined(AudioChannels))
            {
                errors.Add("Audio channels must be Mono or Stereo.");
            }

            if (Format == ExportFormat.Mp4 && (AudioBitrateKbps < 64 || AudioBitrateKbps > 512))
            {
                errors.Add("Audio bitrate for MP4/AAC must be between 64 and 512 kbps.");
            }
        }

        return errors.Count == 0
            ? ExportValidationResult.Valid
            : new ExportValidationResult(false, errors);
    }

    public static string SanitizeFileStem(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Composition";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim()
            .Select(ch => Array.IndexOf(invalid, ch) >= 0 ? '_' : ch)
            .ToArray();
        var cleaned = new string(chars).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "Composition" : cleaned;
    }
}

public sealed record RenderJobProgress(
    Guid JobId,
    RenderJobState State,
    double Percentage,
    long CurrentFrame,
    long TotalFrames,
    TimeSpan Elapsed,
    TimeSpan? EstimatedRemaining,
    string StageMessage,
    string? ErrorMessage = null);

public sealed record ExportExecutionResult(
    bool IsSuccess,
    bool IsCanceled,
    string OutputPath,
    long FramesRendered,
    TimeSpan Elapsed,
    string? ErrorMessage = null,
    string? DiagnosticsLog = null)
{
    public static ExportExecutionResult Success(string outputPath, long framesRendered, TimeSpan elapsed, string? diagnostics = null)
        => new(true, false, outputPath, framesRendered, elapsed, null, diagnostics);

    public static ExportExecutionResult Canceled(string outputPath, long framesRendered, TimeSpan elapsed, string? diagnostics = null)
        => new(false, true, outputPath, framesRendered, elapsed, "Export canceled by user.", diagnostics);

    public static ExportExecutionResult Failure(string outputPath, string errorMessage, long framesRendered = 0, TimeSpan elapsed = default, string? diagnostics = null)
        => new(false, false, outputPath, framesRendered, elapsed, errorMessage, diagnostics);
}

/// <summary>
/// Thread-safe representation of a Render Queue job holding an isolated snapshot
/// of the target composition and referenced media assets at enqueue time.
/// </summary>
public sealed class RenderQueueJob
{
    private readonly object _sync = new();
    private RenderJobPriority _priority;
    private RenderJobState _state;
    private double _percentage;
    private long _currentFrame;
    private long _totalFrames;
    private TimeSpan _elapsed;
    private TimeSpan? _estimatedRemaining;
    private string _stageMessage = "Queued";
    private string? _errorMessage;
    private string? _diagnosticsLog;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _completedAt;

    public Guid JobId { get; }
    public Guid CompositionId { get; }
    public string CompositionName { get; }
    public Project ProjectSnapshot { get; }
    public Composition CompositionSnapshot { get; }
    public ExportSettings Settings { get; }
    public DateTimeOffset CreatedAt { get; }

    public RenderJobPriority Priority
    {
        get { lock (_sync) { return _priority; } }
        set { lock (_sync) { _priority = value; } }
    }

    public RenderJobState State
    {
        get { lock (_sync) { return _state; } }
    }

    public double Percentage
    {
        get { lock (_sync) { return _percentage; } }
    }

    public long CurrentFrame
    {
        get { lock (_sync) { return _currentFrame; } }
    }

    public long TotalFrames
    {
        get { lock (_sync) { return _totalFrames; } }
    }

    public TimeSpan Elapsed
    {
        get { lock (_sync) { return _elapsed; } }
    }

    public TimeSpan? EstimatedRemaining
    {
        get { lock (_sync) { return _estimatedRemaining; } }
    }

    public string StageMessage
    {
        get { lock (_sync) { return _stageMessage; } }
    }

    public string? ErrorMessage
    {
        get { lock (_sync) { return _errorMessage; } }
    }

    public string? DiagnosticsLog
    {
        get { lock (_sync) { return _diagnosticsLog; } }
    }

    public DateTimeOffset? StartedAt
    {
        get { lock (_sync) { return _startedAt; } }
    }

    public DateTimeOffset? CompletedAt
    {
        get { lock (_sync) { return _completedAt; } }
    }

    public RenderQueueJob(
        Guid jobId,
        Project project,
        Composition composition,
        ExportSettings settings,
        RenderJobPriority priority = RenderJobPriority.Normal)
    {
        if (jobId == Guid.Empty)
        {
            throw new ArgumentException("JobId cannot be empty.", nameof(jobId));
        }

        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(settings);

        JobId = jobId;
        CompositionId = composition.CompositionId;
        CompositionName = composition.Name;
        Settings = settings;
        _priority = priority;
        _state = RenderJobState.Queued;
        _totalFrames = ComputeExpectedTotalFrames(composition, settings);
        CreatedAt = DateTimeOffset.UtcNow;

        (ProjectSnapshot, CompositionSnapshot) = CreateIsolatedSnapshot(project, composition);
    }

    public static long ComputeExpectedTotalFrames(Composition composition, ExportSettings settings)
    {
        if (settings.Format == ExportFormat.Wav)
        {
            var sr = settings.AudioSampleRate > 0 ? settings.AudioSampleRate : 48000;
            return Math.Max(1L, (long)Math.Round(composition.Duration.TotalSeconds * sr));
        }

        var fps = settings.FrameRate > 0 && double.IsFinite(settings.FrameRate)
            ? settings.FrameRate
            : composition.FrameRate;
        return Math.Max(1L, (long)Math.Round(composition.Duration.TotalSeconds * fps));
    }

    public void MarkRendering(string stageMessage = "Initializing export...")
    {
        lock (_sync)
        {
            _state = RenderJobState.Rendering;
            _percentage = 0.0;
            _currentFrame = 0;
            _elapsed = TimeSpan.Zero;
            _estimatedRemaining = null;
            _stageMessage = stageMessage;
            _errorMessage = null;
            _diagnosticsLog = null;
            _startedAt = DateTimeOffset.UtcNow;
            _completedAt = null;
        }
    }

    public void UpdateProgress(RenderJobProgress progress)
    {
        lock (_sync)
        {
            _percentage = Math.Clamp(progress.Percentage, 0.0, 100.0);
            _currentFrame = Math.Max(0L, progress.CurrentFrame);
            if (progress.TotalFrames > 0)
            {
                _totalFrames = progress.TotalFrames;
            }
            _elapsed = progress.Elapsed;
            _estimatedRemaining = progress.EstimatedRemaining;
            if (!string.IsNullOrWhiteSpace(progress.StageMessage))
            {
                _stageMessage = progress.StageMessage;
            }
        }
    }

    public void MarkCompleted(long framesRendered, TimeSpan elapsed, string? diagnostics = null)
    {
        lock (_sync)
        {
            _state = RenderJobState.Completed;
            _percentage = 100.0;
            if (framesRendered > 0)
            {
                _currentFrame = framesRendered;
                _totalFrames = Math.Max(_totalFrames, framesRendered);
            }
            else
            {
                _currentFrame = _totalFrames;
            }
            _elapsed = elapsed;
            _estimatedRemaining = TimeSpan.Zero;
            _stageMessage = "Completed";
            _errorMessage = null;
            _diagnosticsLog = diagnostics;
            _completedAt = DateTimeOffset.UtcNow;
        }
    }

    public void MarkCanceled(TimeSpan elapsed, string? diagnostics = null)
    {
        lock (_sync)
        {
            _state = RenderJobState.Canceled;
            _elapsed = elapsed;
            _estimatedRemaining = null;
            _stageMessage = "Canceled";
            _errorMessage = "Export canceled by user.";
            _diagnosticsLog = diagnostics;
            _completedAt = DateTimeOffset.UtcNow;
        }
    }

    public void MarkFailed(string errorMessage, TimeSpan elapsed, string? diagnostics = null)
    {
        lock (_sync)
        {
            _state = RenderJobState.Failed;
            _elapsed = elapsed;
            _estimatedRemaining = null;
            _stageMessage = "Failed";
            _errorMessage = string.IsNullOrWhiteSpace(errorMessage) ? "Export failed." : errorMessage;
            _diagnosticsLog = diagnostics;
            _completedAt = DateTimeOffset.UtcNow;
        }
    }

    public void ResetToQueued()
    {
        lock (_sync)
        {
            _state = RenderJobState.Queued;
            _percentage = 0.0;
            _currentFrame = 0;
            _elapsed = TimeSpan.Zero;
            _estimatedRemaining = null;
            _stageMessage = "Queued";
            _errorMessage = null;
            _diagnosticsLog = null;
            _startedAt = null;
            _completedAt = null;
        }
    }

    private static (Project ProjectCopy, Composition CompCopy) CreateIsolatedSnapshot(Project project, Composition composition)
    {
        var clonedLayers = composition.Layers
            .Select(CloneLayerPreservingIds)
            .ToList();

        var compCopy = new Composition(
            composition.CompositionId,
            composition.Name,
            composition.Width,
            composition.Height,
            composition.FrameRate,
            composition.Duration,
            clonedLayers);

        var clonedAssets = project.MediaAssets
            .Select(a => new MediaAsset(
                a.AssetId,
                a.FilePath,
                a.FileName,
                a.MediaType,
                a.Duration,
                a.Width,
                a.Height,
                a.FrameRate,
                a.AudioSampleRate,
                a.AudioChannels,
                a.ThumbnailPath,
                a.Status,
                a.ErrorMessage,
                a.WaveformPeaks,
                a.VideoCodec,
                a.AudioCodec))
            .ToList();

        var projectCopy = new Project(
            project.ProjectId,
            project.Name,
            project.FilePath,
            [compCopy],
            [],
            compCopy.CompositionId,
            project.CreatedAt,
            project.ModifiedAt,
            clonedAssets);

        return (projectCopy, compCopy);
    }

    private static Layer CloneLayerPreservingIds(Layer src)
        => new(
            src.LayerId,
            src.Name,
            src.LayerType,
            src.Transform with { },
            src.StartTime,
            src.Duration,
            src.Opacity,
            src.BlendMode,
            src.IsVisible,
            src.IsLocked,
            src.SourceItemId,
            src.LabelColorHex,
            src.AnimatedProperties.Values.Select(p => p.Clone()),
            src.TextContent,
            src.MediaAssetId,
            src.Effects.Select(e => e.Clone(newId: false)),
            src.Crop with { },
            src.CropAspectPreset,
            src.TextStyle with { });
}

public interface IExportPipeline : IDisposable
{
    Task<ExportExecutionResult> ExecuteAsync(
        Guid jobId,
        Project projectSnapshot,
        Composition compositionSnapshot,
        ExportSettings settings,
        IProgress<RenderJobProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IRenderQueueService : IDisposable
{
    IReadOnlyList<RenderQueueJob> Jobs { get; }
    bool IsProcessing { get; }
    RenderQueueJob? ActiveJob { get; }

    event EventHandler? QueueChanged;
    event EventHandler<RenderJobProgress>? JobProgressChanged;

    RenderQueueJob EnqueueJob(
        Project project,
        Composition composition,
        ExportSettings settings,
        RenderJobPriority priority = RenderJobPriority.Normal);

    bool RemoveJob(Guid jobId);
    bool MoveJobUp(Guid jobId);
    bool MoveJobDown(Guid jobId);
    bool SetJobPriority(Guid jobId, RenderJobPriority priority);

    Task StartQueueAsync();
    bool CancelActiveJob();
    bool CancelJob(Guid jobId);
    bool RetryJob(Guid jobId);
    void ClearFinishedJobs();
}
