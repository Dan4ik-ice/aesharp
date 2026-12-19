using CommunityToolkit.Mvvm.ComponentModel;
using MotionStudio.Core;

namespace MotionStudio.UI.Models;

public sealed partial class RenderQueueJobItemViewModel : ObservableObject
{
    public RenderQueueJob Job { get; }
    public Guid JobId => Job.JobId;
    public string CompositionName => Job.CompositionName;
    public string OutputPath => Job.Settings.OutputPath;

    public string OutputDisplayName
    {
        get
        {
            var trimmed = Job.Settings.OutputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var leaf = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(leaf) ? Job.Settings.OutputPath : leaf;
        }
    }

    public string FormatBadgeText => Job.Settings.Format switch
    {
        ExportFormat.Mp4 => Job.Settings.VideoCodec == ExportVideoCodec.H265 ? "MP4 · H.265" : "MP4 · H.264",
        ExportFormat.PngSequence => Job.Settings.IncludeAlpha ? "PNG · RGBA" : "PNG · RGB",
        ExportFormat.Wav => "WAV · PCM",
        _ => Job.Settings.Format.ToString()
    };

    public string SpecSummaryText
    {
        get
        {
            var s = Job.Settings;
            var comp = Job.CompositionSnapshot;
            if (s.Format == ExportFormat.Wav)
            {
                var ch = s.AudioChannels == ExportAudioChannels.Mono ? "Mono" : "Stereo";
                return $"{s.AudioSampleRate / 1000.0:0.#} kHz · 16-bit {ch} · {comp.Duration.TotalSeconds:0.#}s";
            }

            var (w, h) = s.ResolveTargetDimensions(comp);
            if (s.Format == ExportFormat.PngSequence)
            {
                var alpha = s.IncludeAlpha ? "Alpha On" : "Opaque";
                return $"{w}×{h} · {s.FrameRate:0.##} fps · {alpha}";
            }

            var quality = s.RateControlMode == ExportRateControlMode.Crf
                ? $"CRF {s.Crf}"
                : $"{s.VideoBitrateMbps:0.#} Mbps";
            var audio = s.EnableAudio
                ? $"{s.AudioSampleRate / 1000.0:0.#} kHz AAC"
                : "No Audio";
            return $"{w}×{h} · {s.FrameRate:0.##} fps · {quality} · {audio}";
        }
    }

    [ObservableProperty]
    private RenderJobPriority _priority;

    [ObservableProperty]
    private RenderJobState _state;

    [ObservableProperty]
    private double _percentage;

    [ObservableProperty]
    private long _currentFrame;

    [ObservableProperty]
    private long _totalFrames;

    [ObservableProperty]
    private string _stageMessage = "Queued";

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string _timingText = "Waiting";

    public string StateLabel => State switch
    {
        RenderJobState.Queued => "Queued",
        RenderJobState.Rendering => "Rendering",
        RenderJobState.Completed => "Completed",
        RenderJobState.Canceled => "Canceled",
        RenderJobState.Failed => "Failed",
        _ => State.ToString()
    };

    public string PriorityLabel => Priority switch
    {
        RenderJobPriority.High => "High",
        RenderJobPriority.Low => "Low",
        _ => "Normal"
    };

    public bool IsHighPriority => Priority == RenderJobPriority.High;
    public bool IsQueued => State == RenderJobState.Queued;
    public bool IsRendering => State == RenderJobState.Rendering;
    public bool IsCompleted => State == RenderJobState.Completed;
    public bool IsCanceled => State == RenderJobState.Canceled;
    public bool IsFailed => State == RenderJobState.Failed;
    public bool HasError => IsFailed && !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool CanCancel => State is RenderJobState.Rendering or RenderJobState.Queued;
    public bool CanRetry => State is RenderJobState.Failed or RenderJobState.Canceled;
    public bool CanRemove => State != RenderJobState.Rendering;

    public string PercentageText => $"{Percentage:0.0}%";

    public string FrameCounterText => Job.Settings.Format == ExportFormat.Wav
        ? $"{FormatSampleCount(CurrentFrame)} / {FormatSampleCount(TotalFrames)} samples"
        : $"Frame {CurrentFrame} / {TotalFrames}";

    public RenderQueueJobItemViewModel(RenderQueueJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        Job = job;
        SyncFromJob();
    }

    public void SyncFromJob()
    {
        Priority = Job.Priority;
        State = Job.State;
        Percentage = Job.Percentage;
        CurrentFrame = Job.CurrentFrame;
        TotalFrames = Job.TotalFrames;
        StageMessage = Job.StageMessage;
        ErrorMessage = Job.ErrorMessage;
        TimingText = FormatTiming(Job);

        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(PriorityLabel));
        OnPropertyChanged(nameof(IsHighPriority));
        OnPropertyChanged(nameof(IsQueued));
        OnPropertyChanged(nameof(IsRendering));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsCanceled));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(PercentageText));
        OnPropertyChanged(nameof(FrameCounterText));
    }

    private static string FormatTiming(RenderQueueJob job)
    {
        var elapsed = FormatClock(job.Elapsed);
        return job.State switch
        {
            RenderJobState.Queued => "Queued",
            RenderJobState.Rendering => job.EstimatedRemaining.HasValue
                ? $"Elapsed {elapsed} · ETA {FormatClock(job.EstimatedRemaining.Value)}"
                : $"Elapsed {elapsed} · Calculating ETA...",
            RenderJobState.Completed => $"Done in {elapsed}",
            RenderJobState.Canceled => $"Canceled at {elapsed}",
            RenderJobState.Failed => $"Failed at {elapsed}",
            _ => elapsed
        };
    }

    private static string FormatClock(TimeSpan span)
    {
        if (span.TotalHours >= 1.0)
        {
            return $"{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}";
        }

        return $"{span.Minutes:D2}:{span.Seconds:D2}";
    }

    private static string FormatSampleCount(long samples)
    {
        if (samples >= 1_000_000)
        {
            return $"{samples / 1_000_000.0:0.00}M";
        }
        if (samples >= 1_000)
        {
            return $"{samples / 1_000.0:0.0}k";
        }
        return samples.ToString();
    }
}
