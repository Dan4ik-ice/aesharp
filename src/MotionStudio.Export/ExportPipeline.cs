using System.Diagnostics;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Media;
using MotionStudio.Rendering;

namespace MotionStudio.Export;

/// <summary>
/// Frame-accurate offline export pipeline supporting MP4 (H.264 / H.265 + muxed AAC audio),
/// PNG Sequence (RGB or RGBA with alpha transparency), and WAV (uncompressed 16-bit PCM).
/// Uses isolated GPU rendering and media decode contexts per job so live viewport state
/// is never mutated and all unmanaged resources are deterministically released on completion,
/// cancellation, or failure.
/// </summary>
public sealed class ExportPipeline : IExportPipeline
{
    private readonly Func<IRenderEngine> _renderEngineFactory;
    private readonly Func<IMediaFrameDecoder> _frameDecoderFactory;
    private readonly string? _preferredFFmpegExecutablePath;
    private readonly IMediaDiagnosticsLogger? _logger;
    private bool _disposed;

    public ExportPipeline(
        Func<IRenderEngine>? renderEngineFactory = null,
        Func<IMediaFrameDecoder>? frameDecoderFactory = null,
        string? preferredFFmpegExecutablePath = null,
        IMediaDiagnosticsLogger? logger = null)
    {
        _logger = logger ?? MediaDiagnosticsLogger.Shared;
        _preferredFFmpegExecutablePath = preferredFFmpegExecutablePath;
        _renderEngineFactory = renderEngineFactory ?? (() => new D3D11RenderEngine());
        _frameDecoderFactory = frameDecoderFactory ?? (() => new MediaFrameDecoder(new FFmpegLocator(), _logger));
    }

    public async Task<ExportExecutionResult> ExecuteAsync(
        Guid jobId,
        Project projectSnapshot,
        Composition compositionSnapshot,
        ExportSettings settings,
        IProgress<RenderJobProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(projectSnapshot);
        ArgumentNullException.ThrowIfNull(compositionSnapshot);
        ArgumentNullException.ThrowIfNull(settings);

        var validation = settings.Validate(compositionSnapshot);
        if (!validation.IsValid)
        {
            return ExportExecutionResult.Failure(settings.OutputPath, validation.Summary);
        }

        return await Task.Run(async () =>
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                return settings.Format switch
                {
                    ExportFormat.Wav => await ExecuteWavExportAsync(
                        jobId,
                        projectSnapshot,
                        compositionSnapshot,
                        settings,
                        stopwatch,
                        progress,
                        cancellationToken).ConfigureAwait(false),

                    ExportFormat.PngSequence => await ExecutePngSequenceExportAsync(
                        jobId,
                        projectSnapshot,
                        compositionSnapshot,
                        settings,
                        stopwatch,
                        progress,
                        cancellationToken).ConfigureAwait(false),

                    ExportFormat.Mp4 => await ExecuteMp4ExportAsync(
                        jobId,
                        projectSnapshot,
                        compositionSnapshot,
                        settings,
                        stopwatch,
                        progress,
                        cancellationToken).ConfigureAwait(false),

                    _ => ExportExecutionResult.Failure(settings.OutputPath, $"Unsupported export format: {settings.Format}")
                };
            }
            catch (OperationCanceledException)
            {
                stopwatch.Stop();
                _logger?.LogInfo("ExportPipeline", $"Export job {jobId} canceled after {stopwatch.Elapsed.TotalSeconds:0.##}s.");
                return ExportExecutionResult.Canceled(settings.OutputPath, 0, stopwatch.Elapsed);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _logger?.LogError("ExportPipeline", $"Export job {jobId} failed.", ex);
                return ExportExecutionResult.Failure(settings.OutputPath, ex.Message, 0, stopwatch.Elapsed);
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<ExportExecutionResult> ExecuteWavExportAsync(
        Guid jobId,
        Project project,
        Composition composition,
        ExportSettings settings,
        Stopwatch stopwatch,
        IProgress<RenderJobProgress>? progress,
        CancellationToken cancellationToken)
    {
        var finalOutputPath = Path.GetFullPath(settings.OutputPath.Trim());
        var outDir = Path.GetDirectoryName(finalOutputPath);
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var tempWavPath = Path.Combine(
            outDir ?? Path.GetTempPath(),
            $".ms_export_{Guid.NewGuid():N}.tmp.wav");

        long lastWrittenSamples = 0;
        try
        {
            var totalExpectedSamples = RenderQueueJob.ComputeExpectedTotalFrames(composition, settings);
            ReportProgress(progress, jobId, 0, totalExpectedSamples, stopwatch.Elapsed, "Mixing audio tracks...");

            var writtenSamples = await OfflineAudioMixer.RenderCompositionWavAsync(
                project,
                composition,
                tempWavPath,
                settings.AudioSampleRate,
                settings.AudioChannels,
                onSampleProgress: (written, total) =>
                {
                    lastWrittenSamples = written;
                    ReportProgress(
                        progress,
                        jobId,
                        written,
                        total,
                        stopwatch.Elapsed,
                        "Writing PCM WAV audio...");
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempWavPath, finalOutputPath, overwrite: true);
            stopwatch.Stop();

            ReportProgress(progress, jobId, writtenSamples, writtenSamples, stopwatch.Elapsed, "Completed");
            return ExportExecutionResult.Success(finalOutputPath, writtenSamples, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return ExportExecutionResult.Canceled(finalOutputPath, lastWrittenSamples, stopwatch.Elapsed);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExportExecutionResult.Failure(finalOutputPath, ex.Message, lastWrittenSamples, stopwatch.Elapsed);
        }
        finally
        {
            TryDeleteTempFile(tempWavPath);
        }
    }

    private async Task<ExportExecutionResult> ExecutePngSequenceExportAsync(
        Guid jobId,
        Project project,
        Composition composition,
        ExportSettings settings,
        Stopwatch stopwatch,
        IProgress<RenderJobProgress>? progress,
        CancellationToken cancellationToken)
    {
        var (targetDirRaw, filePrefix) = settings.ResolvePngSequenceTarget(composition.Name);
        var targetDir = Path.GetFullPath(targetDirRaw);
        Directory.CreateDirectory(targetDir);

        var (targetW, targetH) = settings.ResolveTargetDimensions(composition);
        var totalFrames = RenderQueueJob.ComputeExpectedTotalFrames(composition, settings);
        long renderedCount = 0;

        using var offlineRenderer = _renderEngineFactory();
        using var offlineDecoder = _frameDecoderFactory();
        var gpuAvailable = offlineRenderer.EnsureInitialized();
        if (gpuAvailable)
        {
            offlineRenderer.Resize(targetW, targetH);
        }

        try
        {
            ReportProgress(progress, jobId, 0, totalFrames, stopwatch.Elapsed, "Preparing PNG sequence...");

            for (long frame = 0; frame < totalFrames; frame++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var scene = await CompositionExportSceneBuilder.BuildSceneAtFrameAsync(
                    project,
                    composition,
                    settings,
                    frame,
                    targetW,
                    targetH,
                    offlineDecoder,
                    cancellationToken).ConfigureAwait(false);

                var rendered = gpuAvailable
                    ? offlineRenderer.RenderFrame(scene) ?? CompositionExportSceneBuilder.RenderSoftwareFallbackFrame(scene)
                    : CompositionExportSceneBuilder.RenderSoftwareFallbackFrame(scene);

                var frameFilePath = PngSequenceWriter.FormatFrameFilePath(targetDir, filePrefix, frame);
                PngSequenceWriter.WriteFramePng(rendered, frameFilePath, settings.IncludeAlpha);

                renderedCount = frame + 1;
                ReportProgress(
                    progress,
                    jobId,
                    renderedCount,
                    totalFrames,
                    stopwatch.Elapsed,
                    $"Encoding PNG frame {renderedCount} / {totalFrames}");
            }

            stopwatch.Stop();
            return ExportExecutionResult.Success(targetDir, renderedCount, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return ExportExecutionResult.Canceled(targetDir, renderedCount, stopwatch.Elapsed);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExportExecutionResult.Failure(targetDir, ex.Message, renderedCount, stopwatch.Elapsed);
        }
        finally
        {
            offlineRenderer.ClearTextureCache();
            offlineDecoder.ClearCache();
        }
    }

    private async Task<ExportExecutionResult> ExecuteMp4ExportAsync(
        Guid jobId,
        Project project,
        Composition composition,
        ExportSettings settings,
        Stopwatch stopwatch,
        IProgress<RenderJobProgress>? progress,
        CancellationToken cancellationToken)
    {
        var finalOutputPath = Path.GetFullPath(settings.OutputPath.Trim());
        var outDir = Path.GetDirectoryName(finalOutputPath);
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var tempId = Guid.NewGuid().ToString("N");
        var tempAudioWavPath = Path.Combine(Path.GetTempPath(), $"ms_audio_mix_{tempId}.wav");
        var tempMp4Path = Path.Combine(
            outDir ?? Path.GetTempPath(),
            $".ms_video_{tempId}.tmp.mp4");

        var (targetW, targetH) = settings.ResolveTargetDimensions(composition);
        var totalFrames = RenderQueueJob.ComputeExpectedTotalFrames(composition, settings);
        long renderedCount = 0;
        string? diagnostics = null;

        using var offlineRenderer = _renderEngineFactory();
        using var offlineDecoder = _frameDecoderFactory();
        var gpuAvailable = offlineRenderer.EnsureInitialized();
        if (gpuAvailable)
        {
            offlineRenderer.Resize(targetW, targetH);
        }

        IFFmpegMp4EncodingSession? muxSession = null;
        try
        {
            string? muxAudioPath = null;
            if (settings.EnableAudio && OfflineAudioMixer.HasAudibleLayers(project, composition))
            {
                ReportProgress(progress, jobId, 0, totalFrames, stopwatch.Elapsed, "Mixing audio tracks...");
                await OfflineAudioMixer.RenderCompositionWavAsync(
                    project,
                    composition,
                    tempAudioWavPath,
                    settings.AudioSampleRate,
                    settings.AudioChannels,
                    onSampleProgress: null,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                muxAudioPath = tempAudioWavPath;
            }

            cancellationToken.ThrowIfCancellationRequested();

            muxSession = FFmpegVideoEncoder.OpenMp4Session(
                settings,
                targetW,
                targetH,
                muxAudioPath,
                tempMp4Path,
                _preferredFFmpegExecutablePath,
                _logger);

            for (long frame = 0; frame < totalFrames; frame++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var scene = await CompositionExportSceneBuilder.BuildSceneAtFrameAsync(
                    project,
                    composition,
                    settings,
                    frame,
                    targetW,
                    targetH,
                    offlineDecoder,
                    cancellationToken).ConfigureAwait(false);

                var rendered = gpuAvailable
                    ? offlineRenderer.RenderFrame(scene) ?? CompositionExportSceneBuilder.RenderSoftwareFallbackFrame(scene)
                    : CompositionExportSceneBuilder.RenderSoftwareFallbackFrame(scene);

                await muxSession.WriteVideoFrameAsync(rendered, frame, cancellationToken).ConfigureAwait(false);

                renderedCount = frame + 1;
                ReportProgress(
                    progress,
                    jobId,
                    renderedCount,
                    totalFrames,
                    stopwatch.Elapsed,
                    $"Rendering frame {renderedCount} / {totalFrames}");
            }

            ReportProgress(progress, jobId, totalFrames, totalFrames, stopwatch.Elapsed, "Finalizing MP4 container...");
            await muxSession.CompleteAsync(cancellationToken).ConfigureAwait(false);
            diagnostics = muxSession.GetDiagnosticsOutput();
            muxSession.Dispose();
            muxSession = null;

            File.Move(tempMp4Path, finalOutputPath, overwrite: true);
            stopwatch.Stop();

            return ExportExecutionResult.Success(finalOutputPath, renderedCount, stopwatch.Elapsed, diagnostics);
        }
        catch (OperationCanceledException)
        {
            muxSession?.Abort();
            diagnostics = muxSession?.GetDiagnosticsOutput();
            muxSession?.Dispose();
            muxSession = null;
            stopwatch.Stop();
            return ExportExecutionResult.Canceled(finalOutputPath, renderedCount, stopwatch.Elapsed, diagnostics);
        }
        catch (Exception ex)
        {
            muxSession?.Abort();
            diagnostics = muxSession?.GetDiagnosticsOutput();
            muxSession?.Dispose();
            muxSession = null;
            stopwatch.Stop();
            _logger?.LogError("ExportPipeline", $"MP4 export failed: {ex.Message} | {diagnostics}", ex);
            return ExportExecutionResult.Failure(finalOutputPath, ex.Message, renderedCount, stopwatch.Elapsed, diagnostics);
        }
        finally
        {
            muxSession?.Dispose();
            offlineRenderer.ClearTextureCache();
            offlineDecoder.ClearCache();
            TryDeleteTempFile(tempAudioWavPath);
            TryDeleteTempFile(tempMp4Path);
        }
    }

    private static void ReportProgress(
        IProgress<RenderJobProgress>? progress,
        Guid jobId,
        long currentFrame,
        long totalFrames,
        TimeSpan elapsed,
        string stageMessage)
    {
        if (progress is null)
        {
            return;
        }

        var safeTotal = Math.Max(1L, totalFrames);
        var clampedCurrent = Math.Clamp(currentFrame, 0L, safeTotal);
        var pct = Math.Clamp((clampedCurrent * 100.0) / safeTotal, 0.0, 100.0);

        TimeSpan? eta = null;
        if (clampedCurrent > 0 && clampedCurrent < safeTotal && elapsed.TotalSeconds >= 0.05)
        {
            var ratePerSec = clampedCurrent / elapsed.TotalSeconds;
            if (ratePerSec > 0.001)
            {
                var remainingSec = (safeTotal - clampedCurrent) / ratePerSec;
                eta = TimeSpan.FromSeconds(Math.Clamp(remainingSec, 0.0, 86400.0));
            }
        }
        else if (clampedCurrent >= safeTotal)
        {
            eta = TimeSpan.Zero;
        }

        progress.Report(new RenderJobProgress(
            JobId: jobId,
            State: RenderJobState.Rendering,
            Percentage: pct,
            CurrentFrame: clampedCurrent,
            TotalFrames: safeTotal,
            Elapsed: elapsed,
            EstimatedRemaining: eta,
            StageMessage: stageMessage));
    }

    private static void TryDeleteTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        FFmpegProcessRegistry.KillAllActiveProcesses();
    }
}
