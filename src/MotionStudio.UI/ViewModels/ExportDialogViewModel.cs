using System.Collections.ObjectModel;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed partial class ExportDialogViewModel : ObservableObject, IDisposable
{
    private readonly IProjectSessionService _session;
    private readonly IRenderQueueService _renderQueue;
    private readonly IFileDialogService _fileDialog;
    private readonly IStudioStatusService _statusService;
    private bool _suppressAutoPathSync;
    private bool _disposed;

    public Window? DialogOwner { get; set; }

    public ObservableCollection<Composition> AvailableCompositions { get; } = [];
    public ObservableCollection<RenderQueueJobItemViewModel> Jobs { get; } = [];

    public IReadOnlyList<int> AudioBitrateChoices { get; } = [128, 192, 256, 320];
    public IReadOnlyList<RenderJobPriority> PriorityChoices { get; } =
        [RenderJobPriority.High, RenderJobPriority.Normal, RenderJobPriority.Low];

    [ObservableProperty]
    private Composition? _selectedComposition;

    [ObservableProperty]
    private ExportFormat _selectedFormat = ExportFormat.Mp4;

    [ObservableProperty]
    private string _outputPath = string.Empty;

    [ObservableProperty]
    private bool _matchCompositionResolution = true;

    [ObservableProperty]
    private int _exportWidth = 1920;

    [ObservableProperty]
    private int _exportHeight = 1080;

    [ObservableProperty]
    private double _exportFrameRate = 30.0;

    [ObservableProperty]
    private ExportVideoCodec _selectedVideoCodec = ExportVideoCodec.H264;

    [ObservableProperty]
    private ExportRateControlMode _selectedRateControl = ExportRateControlMode.Crf;

    [ObservableProperty]
    private int _crfValue = 20;

    [ObservableProperty]
    private double _videoBitrateMbps = 12.0;

    [ObservableProperty]
    private bool _includeAlpha;

    [ObservableProperty]
    private bool _enableAudio = true;

    [ObservableProperty]
    private int _audioSampleRate = 48000;

    [ObservableProperty]
    private int _audioBitrateKbps = 192;

    [ObservableProperty]
    private ExportAudioChannels _audioChannels = ExportAudioChannels.Stereo;

    [ObservableProperty]
    private RenderJobPriority _newJobPriority = RenderJobPriority.Normal;

    [ObservableProperty]
    private string _validationErrorMessage = string.Empty;

    // Computed UI Visibility & State Flags
    public bool IsMp4Format => SelectedFormat == ExportFormat.Mp4;
    public bool IsPngSequenceFormat => SelectedFormat == ExportFormat.PngSequence;
    public bool IsWavFormat => SelectedFormat == ExportFormat.Wav;
    public bool IsVideoSettingsVisible => SelectedFormat is ExportFormat.Mp4 or ExportFormat.PngSequence;
    public bool IsAudioSettingsVisible => SelectedFormat is ExportFormat.Mp4 or ExportFormat.Wav;
    public bool IsCustomResolutionEnabled => !MatchCompositionResolution;

    public bool IsH264Selected => SelectedVideoCodec == ExportVideoCodec.H264;
    public bool IsH265Selected => SelectedVideoCodec == ExportVideoCodec.H265;
    public bool IsCrfMode => SelectedRateControl == ExportRateControlMode.Crf;
    public bool IsBitrateMode => SelectedRateControl == ExportRateControlMode.BitrateMbps;

    public bool AreAudioParametersEnabled => IsWavFormat || (IsMp4Format && EnableAudio);
    public bool Is48kHz => AudioSampleRate == 48000;
    public bool Is441kHz => AudioSampleRate == 44100;
    public bool IsStereo => AudioChannels == ExportAudioChannels.Stereo;
    public bool IsMono => AudioChannels == ExportAudioChannels.Mono;

    public string OutputPathLabel => IsPngSequenceFormat ? "Output Folder" : "Output File";
    public string CrfQualityHint => CrfValue switch
    {
        <= 16 => "Studio Master (Visually Lossless)",
        <= 22 => "High Quality (Recommended)",
        <= 28 => "Balanced Size & Quality",
        _ => "Compact Draft Size"
    };

    public string SelectedCompositionSummary => SelectedComposition is null
        ? "No active composition"
        : $"{SelectedComposition.Width} × {SelectedComposition.Height} · {SelectedComposition.FrameRate:0.##} fps · {SelectedComposition.Duration.TotalSeconds:0.#}s ({RenderQueueJob.ComputeExpectedTotalFrames(SelectedComposition, BuildExportSettings())} {(IsWavFormat ? "samples" : "frames")})";

    public bool HasValidationError => !string.IsNullOrWhiteSpace(ValidationErrorMessage);
    public bool CanEnqueueJob => SelectedComposition is not null && !HasValidationError;

    public bool IsQueueEmpty => Jobs.Count == 0;
    public bool IsQueueRunning => _renderQueue.IsProcessing;
    public bool CanStartQueue => !IsQueueRunning && Jobs.Any(j => j.State == RenderJobState.Queued);
    public bool CanCancelActive => IsQueueRunning && _renderQueue.ActiveJob is not null;
    public bool HasFinishedJobs => Jobs.Any(j => j.State is RenderJobState.Completed or RenderJobState.Canceled or RenderJobState.Failed);

    public string QueueSummaryText
    {
        get
        {
            if (Jobs.Count == 0)
            {
                return "0 jobs";
            }

            var parts = new List<string>();
            var rendering = Jobs.Count(j => j.State == RenderJobState.Rendering);
            var queued = Jobs.Count(j => j.State == RenderJobState.Queued);
            var completed = Jobs.Count(j => j.State == RenderJobState.Completed);
            var failed = Jobs.Count(j => j.State == RenderJobState.Failed);
            var canceled = Jobs.Count(j => j.State == RenderJobState.Canceled);

            if (rendering > 0) parts.Add($"{rendering} rendering");
            if (queued > 0) parts.Add($"{queued} queued");
            if (completed > 0) parts.Add($"{completed} completed");
            if (failed > 0) parts.Add($"{failed} failed");
            if (canceled > 0) parts.Add($"{canceled} canceled");

            return string.Join(" · ", parts);
        }
    }

    public ExportDialogViewModel(
        IProjectSessionService session,
        IRenderQueueService renderQueue,
        IFileDialogService fileDialog,
        IStudioStatusService statusService)
    {
        _session = session;
        _renderQueue = renderQueue;
        _fileDialog = fileDialog;
        _statusService = statusService;

        _session.ProjectStateChanged += OnSessionChanged;
        _session.ActiveCompositionChanged += OnSessionChanged;
        _renderQueue.QueueChanged += OnRenderQueueChanged;
        _renderQueue.JobProgressChanged += OnRenderJobProgressChanged;

        RefreshCompositionsFromSession();
        SyncJobsFromService();
    }

    public void RefreshCompositionsFromSession()
    {
        var comps = _session.CurrentProject.Compositions;
        var active = _session.ActiveComposition;

        AvailableCompositions.Clear();
        foreach (var comp in comps)
        {
            AvailableCompositions.Add(comp);
        }

        SelectedComposition = active ?? AvailableCompositions.FirstOrDefault();
    }

    partial void OnSelectedCompositionChanged(Composition? value)
    {
        if (value is null)
        {
            ValidateCurrentSettings();
            OnPropertyChanged(nameof(SelectedCompositionSummary));
            return;
        }

        _suppressAutoPathSync = true;
        try
        {
            if (MatchCompositionResolution)
            {
                SyncResolutionFromComposition(value);
            }
            ExportFrameRate = Math.Round(Math.Clamp(value.FrameRate, 1.0, 240.0), 2);
            OutputPath = BuildSuggestedOutputPath(value, SelectedFormat, OutputPath);
        }
        finally
        {
            _suppressAutoPathSync = false;
        }

        ValidateCurrentSettings();
        OnPropertyChanged(nameof(SelectedCompositionSummary));
    }

    partial void OnSelectedFormatChanged(ExportFormat value)
    {
        if (value == ExportFormat.Wav)
        {
            EnableAudio = true;
        }

        if (!_suppressAutoPathSync && SelectedComposition is not null)
        {
            if (MatchCompositionResolution)
            {
                SyncResolutionFromComposition(SelectedComposition);
            }
            OutputPath = BuildSuggestedOutputPath(SelectedComposition, value, OutputPath);
        }

        NotifyFormatDependentProperties();
        ValidateCurrentSettings();
    }

    partial void OnOutputPathChanged(string value) => ValidateCurrentSettings();

    partial void OnMatchCompositionResolutionChanged(bool value)
    {
        if (value && SelectedComposition is not null)
        {
            SyncResolutionFromComposition(SelectedComposition);
        }

        OnPropertyChanged(nameof(IsCustomResolutionEnabled));
        ValidateCurrentSettings();
    }

    partial void OnExportWidthChanged(int value) => ValidateCurrentSettings();
    partial void OnExportHeightChanged(int value) => ValidateCurrentSettings();

    partial void OnExportFrameRateChanged(double value)
    {
        OnPropertyChanged(nameof(SelectedCompositionSummary));
        ValidateCurrentSettings();
    }

    partial void OnSelectedVideoCodecChanged(ExportVideoCodec value)
    {
        OnPropertyChanged(nameof(IsH264Selected));
        OnPropertyChanged(nameof(IsH265Selected));
        ValidateCurrentSettings();
    }

    partial void OnSelectedRateControlChanged(ExportRateControlMode value)
    {
        OnPropertyChanged(nameof(IsCrfMode));
        OnPropertyChanged(nameof(IsBitrateMode));
        ValidateCurrentSettings();
    }

    partial void OnCrfValueChanged(int value)
    {
        OnPropertyChanged(nameof(CrfQualityHint));
        ValidateCurrentSettings();
    }

    partial void OnVideoBitrateMbpsChanged(double value) => ValidateCurrentSettings();
    partial void OnIncludeAlphaChanged(bool value) => ValidateCurrentSettings();

    partial void OnEnableAudioChanged(bool value)
    {
        OnPropertyChanged(nameof(AreAudioParametersEnabled));
        ValidateCurrentSettings();
    }

    partial void OnAudioSampleRateChanged(int value)
    {
        OnPropertyChanged(nameof(Is48kHz));
        OnPropertyChanged(nameof(Is441kHz));
        OnPropertyChanged(nameof(SelectedCompositionSummary));
        ValidateCurrentSettings();
    }

    partial void OnAudioBitrateKbpsChanged(int value) => ValidateCurrentSettings();

    partial void OnAudioChannelsChanged(ExportAudioChannels value)
    {
        OnPropertyChanged(nameof(IsStereo));
        OnPropertyChanged(nameof(IsMono));
        ValidateCurrentSettings();
    }

    public ExportSettings BuildExportSettings()
        => new()
        {
            OutputPath = OutputPath?.Trim() ?? string.Empty,
            Format = SelectedFormat,
            MatchCompositionResolution = MatchCompositionResolution,
            Width = ExportWidth,
            Height = ExportHeight,
            FrameRate = ExportFrameRate,
            VideoCodec = SelectedVideoCodec,
            RateControlMode = SelectedRateControl,
            Crf = CrfValue,
            VideoBitrateMbps = VideoBitrateMbps,
            IncludeAlpha = IncludeAlpha,
            EnableAudio = SelectedFormat == ExportFormat.Wav || (SelectedFormat == ExportFormat.Mp4 && EnableAudio),
            AudioSampleRate = AudioSampleRate,
            AudioBitrateKbps = AudioBitrateKbps,
            AudioChannels = AudioChannels
        };

    [RelayCommand]
    private void SelectFormat(ExportFormat format) => SelectedFormat = format;

    [RelayCommand]
    private void SelectVideoCodec(ExportVideoCodec codec) => SelectedVideoCodec = codec;

    [RelayCommand]
    private void SelectRateControl(ExportRateControlMode mode) => SelectedRateControl = mode;

    [RelayCommand]
    private void SelectSampleRate(string? sampleRate)
        => AudioSampleRate = string.Equals(sampleRate?.Trim(), "44100", StringComparison.Ordinal) ? 44100 : 48000;

    [RelayCommand]
    private void SelectAudioChannels(ExportAudioChannels channels) => AudioChannels = channels;

    [RelayCommand]
    private void ApplyResolutionPreset(string preset)
    {
        switch (preset)
        {
            case "Match":
                MatchCompositionResolution = true;
                break;
            case "1080p":
                MatchCompositionResolution = false;
                ExportWidth = 1920;
                ExportHeight = 1080;
                break;
            case "4K":
                MatchCompositionResolution = false;
                ExportWidth = 3840;
                ExportHeight = 2160;
                break;
            case "720p":
                MatchCompositionResolution = false;
                ExportWidth = 1280;
                ExportHeight = 720;
                break;
            case "Vertical":
                MatchCompositionResolution = false;
                ExportWidth = 1080;
                ExportHeight = 1920;
                break;
        }
    }

    [RelayCommand]
    private async Task BrowseOutputAsync()
    {
        var compName = ExportSettings.SanitizeFileStem(SelectedComposition?.Name);
        if (IsPngSequenceFormat)
        {
            var chosenFolder = await _fileDialog.ShowExportFolderPickerDialogAsync("Select PNG Sequence Output Folder", DialogOwner);
            if (!string.IsNullOrWhiteSpace(chosenFolder))
            {
                OutputPath = chosenFolder;
            }
            return;
        }

        var ext = IsWavFormat ? "wav" : "mp4";
        var chosenFile = await _fileDialog.ShowExportSaveFileDialogAsync($"{compName}.{ext}", SelectedFormat, DialogOwner);
        if (!string.IsNullOrWhiteSpace(chosenFile))
        {
            OutputPath = chosenFile;
        }
    }

    [RelayCommand]
    private void AddToQueue()
    {
        if (!TryEnqueueConfiguredJob(out var job) || job is null)
        {
            return;
        }

        _statusService.SetStatus($"Added '{job.CompositionName}' ({job.Settings.Format}) to Render Queue");
    }

    [RelayCommand]
    private async Task ExportNowAsync()
    {
        if (!TryEnqueueConfiguredJob(out var job) || job is null)
        {
            return;
        }

        _statusService.SetStatus($"Rendering '{job.CompositionName}' -> {job.Settings.OutputPath}...");
        await _renderQueue.StartQueueAsync();
    }

    public RenderQueueJob? EnqueueActiveCompositionWithDefaults()
    {
        RefreshCompositionsFromSession();
        var comp = _session.ActiveComposition ?? SelectedComposition;
        if (comp is null)
        {
            return null;
        }

        var defaultDir = GetDefaultExportDirectory();
        var settings = ExportSettings.CreateDefaultForComposition(comp, defaultDir, ExportFormat.Mp4);
        var job = _renderQueue.EnqueueJob(_session.CurrentProject, comp, settings, RenderJobPriority.Normal);
        _statusService.SetStatus($"Added '{comp.Name}' to Render Queue");
        return job;
    }

    [RelayCommand]
    private async Task StartQueueAsync()
    {
        if (!CanStartQueue)
        {
            return;
        }

        _statusService.SetStatus("Render Queue started");
        await _renderQueue.StartQueueAsync();
    }

    [RelayCommand]
    private void CancelActiveJob()
    {
        if (_renderQueue.CancelActiveJob())
        {
            _statusService.SetStatus("Canceling active render job...");
        }
    }

    [RelayCommand]
    private void CancelJob(RenderQueueJobItemViewModel? item)
    {
        if (item is not null && _renderQueue.CancelJob(item.JobId))
        {
            _statusService.SetStatus($"Canceled render job '{item.CompositionName}'");
        }
    }

    [RelayCommand]
    private void RetryJob(RenderQueueJobItemViewModel? item)
    {
        if (item is not null && _renderQueue.RetryJob(item.JobId))
        {
            _statusService.SetStatus($"Re-queued '{item.CompositionName}' for export");
        }
    }

    [RelayCommand]
    private void RemoveJob(RenderQueueJobItemViewModel? item)
    {
        if (item is not null && _renderQueue.RemoveJob(item.JobId))
        {
            _statusService.SetStatus($"Removed '{item.CompositionName}' from Render Queue");
        }
    }

    [RelayCommand]
    private void MoveJobUp(RenderQueueJobItemViewModel? item)
    {
        if (item is not null)
        {
            _renderQueue.MoveJobUp(item.JobId);
        }
    }

    [RelayCommand]
    private void MoveJobDown(RenderQueueJobItemViewModel? item)
    {
        if (item is not null)
        {
            _renderQueue.MoveJobDown(item.JobId);
        }
    }

    [RelayCommand]
    private void CycleJobPriority(RenderQueueJobItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var next = item.Priority switch
        {
            RenderJobPriority.Normal => RenderJobPriority.High,
            RenderJobPriority.High => RenderJobPriority.Low,
            _ => RenderJobPriority.Normal
        };

        _renderQueue.SetJobPriority(item.JobId, next);
    }

    [RelayCommand]
    private void ClearFinishedJobs()
    {
        _renderQueue.ClearFinishedJobs();
        _statusService.SetStatus("Cleared completed, canceled, and failed render jobs");
    }

    private bool TryEnqueueConfiguredJob(out RenderQueueJob? job)
    {
        job = null;
        if (SelectedComposition is null)
        {
            ValidationErrorMessage = "No composition selected to export.";
            NotifyValidationState();
            return false;
        }

        var settings = BuildExportSettings();
        var validation = settings.Validate(SelectedComposition);
        if (!validation.IsValid)
        {
            ValidationErrorMessage = validation.Summary;
            NotifyValidationState();
            return false;
        }

        ValidationErrorMessage = string.Empty;
        NotifyValidationState();

        job = _renderQueue.EnqueueJob(_session.CurrentProject, SelectedComposition, settings, NewJobPriority);
        return true;
    }

    private void ValidateCurrentSettings()
    {
        if (SelectedComposition is null)
        {
            ValidationErrorMessage = "Select a composition to export.";
            NotifyValidationState();
            return;
        }

        var validation = BuildExportSettings().Validate(SelectedComposition);
        ValidationErrorMessage = validation.IsValid ? string.Empty : validation.Summary;
        NotifyValidationState();
    }

    private void NotifyValidationState()
    {
        OnPropertyChanged(nameof(HasValidationError));
        OnPropertyChanged(nameof(CanEnqueueJob));
    }

    private void NotifyFormatDependentProperties()
    {
        OnPropertyChanged(nameof(IsMp4Format));
        OnPropertyChanged(nameof(IsPngSequenceFormat));
        OnPropertyChanged(nameof(IsWavFormat));
        OnPropertyChanged(nameof(IsVideoSettingsVisible));
        OnPropertyChanged(nameof(IsAudioSettingsVisible));
        OnPropertyChanged(nameof(AreAudioParametersEnabled));
        OnPropertyChanged(nameof(OutputPathLabel));
        OnPropertyChanged(nameof(SelectedCompositionSummary));
    }

    private void SyncResolutionFromComposition(Composition comp)
    {
        if (SelectedFormat == ExportFormat.Mp4)
        {
            ExportWidth = Math.Clamp((comp.Width + 1) & ~1, 16, 4096);
            ExportHeight = Math.Clamp((comp.Height + 1) & ~1, 16, 4096);
        }
        else
        {
            ExportWidth = Math.Clamp(comp.Width, 16, 4096);
            ExportHeight = Math.Clamp(comp.Height, 16, 4096);
        }
    }

    private string BuildSuggestedOutputPath(Composition comp, ExportFormat format, string? currentPath)
    {
        string baseDir;
        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            var trimmed = currentPath.Trim();
            baseDir = Path.HasExtension(trimmed)
                ? (Path.GetDirectoryName(trimmed) ?? GetDefaultExportDirectory())
                : (Path.GetDirectoryName(trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? GetDefaultExportDirectory());
        }
        else
        {
            baseDir = GetDefaultExportDirectory();
        }

        var stem = ExportSettings.SanitizeFileStem(comp.Name);
        return format switch
        {
            ExportFormat.Mp4 => Path.Combine(baseDir, $"{stem}.mp4"),
            ExportFormat.Wav => Path.Combine(baseDir, $"{stem}.wav"),
            ExportFormat.PngSequence => Path.Combine(baseDir, $"{stem}_frames"),
            _ => Path.Combine(baseDir, $"{stem}.mp4")
        };
    }

    private string GetDefaultExportDirectory()
    {
        var projPath = _session.CurrentProject.FilePath;
        if (!string.IsNullOrWhiteSpace(projPath))
        {
            var projDir = Path.GetDirectoryName(projPath);
            if (!string.IsNullOrWhiteSpace(projDir))
            {
                return Path.Combine(projDir, "Exports");
            }
        }

        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (!string.IsNullOrWhiteSpace(videos))
        {
            return Path.Combine(videos, "MotionStudioExports");
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "Exports");
    }

    private void OnSessionChanged(object? sender, EventArgs e)
        => UiThread.Run(RefreshCompositionsFromSession);

    private void OnRenderQueueChanged(object? sender, EventArgs e)
        => UiThread.Run(SyncJobsFromService);

    private void OnRenderJobProgressChanged(object? sender, RenderJobProgress e)
    {
        UiThread.Run(() =>
        {
            var item = Jobs.FirstOrDefault(j => j.JobId == e.JobId);
            item?.SyncFromJob();
            NotifyQueueActionProperties();
        });
    }

    private void SyncJobsFromService()
    {
        var snapshot = _renderQueue.Jobs;
        var existingById = Jobs.ToDictionary(j => j.JobId);

        // Remove items no longer in service
        var desiredIds = snapshot.Select(j => j.JobId).ToHashSet();
        for (var i = Jobs.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(Jobs[i].JobId))
            {
                Jobs.RemoveAt(i);
            }
        }

        // Insert / move / update in exact service order
        for (var targetIdx = 0; targetIdx < snapshot.Count; targetIdx++)
        {
            var job = snapshot[targetIdx];
            if (existingById.TryGetValue(job.JobId, out var existing))
            {
                var currentIdx = Jobs.IndexOf(existing);
                if (currentIdx >= 0 && currentIdx != targetIdx)
                {
                    Jobs.Move(currentIdx, targetIdx);
                }
                existing.SyncFromJob();
            }
            else
            {
                var created = new RenderQueueJobItemViewModel(job);
                if (targetIdx <= Jobs.Count)
                {
                    Jobs.Insert(targetIdx, created);
                }
                else
                {
                    Jobs.Add(created);
                }
            }
        }

        NotifyQueueActionProperties();
    }

    private void NotifyQueueActionProperties()
    {
        OnPropertyChanged(nameof(IsQueueEmpty));
        OnPropertyChanged(nameof(IsQueueRunning));
        OnPropertyChanged(nameof(CanStartQueue));
        OnPropertyChanged(nameof(CanCancelActive));
        OnPropertyChanged(nameof(HasFinishedJobs));
        OnPropertyChanged(nameof(QueueSummaryText));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.ProjectStateChanged -= OnSessionChanged;
        _session.ActiveCompositionChanged -= OnSessionChanged;
        _renderQueue.QueueChanged -= OnRenderQueueChanged;
        _renderQueue.JobProgressChanged -= OnRenderJobProgressChanged;
    }
}
