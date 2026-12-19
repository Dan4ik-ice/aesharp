using System.Diagnostics;
using MotionStudio.Core;
using MotionStudio.Domain;

namespace MotionStudio.Export;

/// <summary>
/// Manages queued composition export jobs with priority ordering (High / Normal / Low),
/// manual reordering (Move Up / Move Down), background execution, live progress notifications,
/// cancellation, retry, and clean shutdown disposal.
/// </summary>
public sealed class RenderQueueService : IRenderQueueService
{
    private readonly IExportPipeline _pipeline;
    private readonly IMediaDiagnosticsLogger? _logger;
    private readonly object _sync = new();
    private readonly List<RenderQueueJob> _jobs = [];

    private CancellationTokenSource? _activeJobCts;
    private RenderQueueJob? _activeJob;
    private Task? _processingLoopTask;
    private bool _isProcessing;
    private bool _disposed;

    public IReadOnlyList<RenderQueueJob> Jobs
    {
        get
        {
            lock (_sync)
            {
                return [.. _jobs];
            }
        }
    }

    public bool IsProcessing
    {
        get
        {
            lock (_sync)
            {
                return _isProcessing;
            }
        }
    }

    public RenderQueueJob? ActiveJob
    {
        get
        {
            lock (_sync)
            {
                return _activeJob;
            }
        }
    }

    public event EventHandler? QueueChanged;
    public event EventHandler<RenderJobProgress>? JobProgressChanged;

    public RenderQueueService(IExportPipeline pipeline, IMediaDiagnosticsLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        _pipeline = pipeline;
        _logger = logger;
    }

    public RenderQueueJob EnqueueJob(
        Project project,
        Composition composition,
        ExportSettings settings,
        RenderJobPriority priority = RenderJobPriority.Normal)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(settings);

        var job = new RenderQueueJob(Guid.NewGuid(), project, composition, settings, priority);
        lock (_sync)
        {
            _jobs.Add(job);
        }

        _logger?.LogInfo("RenderQueue", $"Enqueued job {job.JobId} ('{composition.Name}' -> {settings.Format}, Priority={priority}).");
        RaiseQueueChanged();
        return job;
    }

    public bool RemoveJob(Guid jobId)
    {
        lock (_sync)
        {
            var idx = _jobs.FindIndex(j => j.JobId == jobId);
            if (idx < 0)
            {
                return false;
            }

            if (_jobs[idx].State == RenderJobState.Rendering)
            {
                return false;
            }

            _jobs.RemoveAt(idx);
        }

        RaiseQueueChanged();
        return true;
    }

    public bool MoveJobUp(Guid jobId)
    {
        lock (_sync)
        {
            var idx = _jobs.FindIndex(j => j.JobId == jobId);
            if (idx <= 0)
            {
                return false;
            }

            (_jobs[idx - 1], _jobs[idx]) = (_jobs[idx], _jobs[idx - 1]);
        }

        RaiseQueueChanged();
        return true;
    }

    public bool MoveJobDown(Guid jobId)
    {
        lock (_sync)
        {
            var idx = _jobs.FindIndex(j => j.JobId == jobId);
            if (idx < 0 || idx >= _jobs.Count - 1)
            {
                return false;
            }

            (_jobs[idx + 1], _jobs[idx]) = (_jobs[idx], _jobs[idx + 1]);
        }

        RaiseQueueChanged();
        return true;
    }

    public bool SetJobPriority(Guid jobId, RenderJobPriority priority)
    {
        if (!Enum.IsDefined(priority))
        {
            return false;
        }

        lock (_sync)
        {
            var job = _jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job is null)
            {
                return false;
            }

            job.Priority = priority;
        }

        RaiseQueueChanged();
        return true;
    }

    public Task StartQueueAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            if (_isProcessing && _processingLoopTask is not null)
            {
                return _processingLoopTask;
            }

            if (SelectNextQueuedJobLocked() is null)
            {
                return Task.CompletedTask;
            }

            _isProcessing = true;
            _processingLoopTask = Task.Run(ProcessQueueLoopAsync);
            return _processingLoopTask;
        }
    }

    public bool CancelActiveJob()
    {
        CancellationTokenSource? ctsToCancel;
        lock (_sync)
        {
            if (_activeJob is null || _activeJobCts is null)
            {
                return false;
            }

            ctsToCancel = _activeJobCts;
        }

        try
        {
            ctsToCancel.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public bool CancelJob(Guid jobId)
    {
        CancellationTokenSource? activeCts = null;
        var canceledQueued = false;

        lock (_sync)
        {
            if (_activeJob?.JobId == jobId && _activeJobCts is not null)
            {
                activeCts = _activeJobCts;
            }
            else
            {
                var job = _jobs.FirstOrDefault(j => j.JobId == jobId);
                if (job is { State: RenderJobState.Queued })
                {
                    job.MarkCanceled(TimeSpan.Zero);
                    canceledQueued = true;
                }
            }
        }

        if (activeCts is not null)
        {
            try
            {
                activeCts.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        if (canceledQueued)
        {
            RaiseQueueChanged();
            return true;
        }

        return false;
    }

    public bool RetryJob(Guid jobId)
    {
        lock (_sync)
        {
            var job = _jobs.FirstOrDefault(j => j.JobId == jobId);
            if (job is null || job.State is not (RenderJobState.Failed or RenderJobState.Canceled))
            {
                return false;
            }

            job.ResetToQueued();
        }

        RaiseQueueChanged();
        return true;
    }

    public void ClearFinishedJobs()
    {
        var removedAny = false;
        lock (_sync)
        {
            removedAny = _jobs.RemoveAll(j =>
                j.State is RenderJobState.Completed or RenderJobState.Canceled or RenderJobState.Failed) > 0;
        }

        if (removedAny)
        {
            RaiseQueueChanged();
        }
    }

    private async Task ProcessQueueLoopAsync()
    {
        try
        {
            while (true)
            {
                RenderQueueJob? nextJob;
                CancellationTokenSource jobCts;

                lock (_sync)
                {
                    if (_disposed)
                    {
                        break;
                    }

                    nextJob = SelectNextQueuedJobLocked();
                    if (nextJob is null)
                    {
                        break;
                    }

                    jobCts = new CancellationTokenSource();
                    _activeJob = nextJob;
                    _activeJobCts = jobCts;
                    nextJob.MarkRendering("Starting render...");
                }

                RaiseQueueChanged();

                var sw = Stopwatch.StartNew();
                var progressAdapter = new SynchronousProgress<RenderJobProgress>(p =>
                {
                    nextJob.UpdateProgress(p);
                    JobProgressChanged?.Invoke(this, p);
                });

                ExportExecutionResult result;
                try
                {
                    result = await _pipeline.ExecuteAsync(
                        nextJob.JobId,
                        nextJob.ProjectSnapshot,
                        nextJob.CompositionSnapshot,
                        nextJob.Settings,
                        progressAdapter,
                        jobCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    sw.Stop();
                    result = ExportExecutionResult.Canceled(nextJob.Settings.OutputPath, nextJob.CurrentFrame, sw.Elapsed);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    result = ExportExecutionResult.Failure(nextJob.Settings.OutputPath, ex.Message, nextJob.CurrentFrame, sw.Elapsed);
                }

                if (result.IsSuccess)
                {
                    nextJob.MarkCompleted(result.FramesRendered, result.Elapsed, result.DiagnosticsLog);
                    _logger?.LogInfo("RenderQueue", $"Completed job {nextJob.JobId} -> '{result.OutputPath}' ({result.FramesRendered} frames in {result.Elapsed.TotalSeconds:0.##}s).");
                }
                else if (result.IsCanceled || jobCts.IsCancellationRequested)
                {
                    nextJob.MarkCanceled(result.Elapsed, result.DiagnosticsLog);
                    _logger?.LogInfo("RenderQueue", $"Canceled job {nextJob.JobId}.");
                }
                else
                {
                    nextJob.MarkFailed(result.ErrorMessage ?? "Export failed.", result.Elapsed, result.DiagnosticsLog);
                    _logger?.LogError("RenderQueue", $"Job {nextJob.JobId} failed: {result.ErrorMessage}");
                }

                JobProgressChanged?.Invoke(this, new RenderJobProgress(
                    JobId: nextJob.JobId,
                    State: nextJob.State,
                    Percentage: nextJob.Percentage,
                    CurrentFrame: nextJob.CurrentFrame,
                    TotalFrames: nextJob.TotalFrames,
                    Elapsed: nextJob.Elapsed,
                    EstimatedRemaining: nextJob.EstimatedRemaining,
                    StageMessage: nextJob.StageMessage,
                    ErrorMessage: nextJob.ErrorMessage));

                lock (_sync)
                {
                    _activeJob = null;
                    _activeJobCts = null;
                }
                jobCts.Dispose();

                RaiseQueueChanged();
            }
        }
        finally
        {
            lock (_sync)
            {
                _activeJob = null;
                _activeJobCts = null;
                _isProcessing = false;
                _processingLoopTask = null;
            }

            RaiseQueueChanged();
        }
    }

    /// <summary>
    /// Picks the highest-priority Queued job while preserving FIFO / manual Move Up / Move Down order
    /// within the same priority tier (Enumerable.OrderByDescending is stable).
    /// </summary>
    private RenderQueueJob? SelectNextQueuedJobLocked()
        => _jobs
            .Where(j => j.State == RenderJobState.Queued)
            .OrderByDescending(j => (int)j.Priority)
            .FirstOrDefault();

    private void RaiseQueueChanged()
        => QueueChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        Task? runningTask;
        CancellationTokenSource? activeCts;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            activeCts = _activeJobCts;
            runningTask = _processingLoopTask;
        }

        try
        {
            activeCts?.Cancel();
        }
        catch
        {
            // Ignore if already disposed
        }

        if (runningTask is not null)
        {
            try
            {
                runningTask.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Ignore cancellation/timeout during shutdown
            }
        }

        _pipeline.Dispose();
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
