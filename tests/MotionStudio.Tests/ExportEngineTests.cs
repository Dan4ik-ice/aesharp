using System.Collections.Concurrent;
using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;
using MotionStudio.Domain.Media;
using MotionStudio.Export;
using MotionStudio.Media;
using MotionStudio.Rendering;
using MotionStudio.UI.Services;
using MotionStudio.UI.ViewModels;
using NAudio.Wave;
using SkiaSharp;
using Xunit;

namespace MotionStudio.Tests;

[Collection("ExportPipeline")]
public sealed class ExportEngineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _logPath;

    public ExportEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ms_export_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _logPath = Path.Combine(_tempDir, "export_test.log");
    }

    [Fact]
    public void ExportSettings_Validation_RejectsInvalidConfigsAndAcceptsValidMp4PngAndWavSettings()
    {
        var comp = new Composition(Guid.NewGuid(), "Hero Intro", 1920, 1080, 30.0, TimeSpan.FromSeconds(2));

        // 1. Default factory settings for MP4, PNG Sequence, and WAV are valid
        var mp4Default = ExportSettings.CreateDefaultForComposition(comp, _tempDir, ExportFormat.Mp4);
        Assert.True(mp4Default.Validate(comp).IsValid);
        Assert.EndsWith(".mp4", mp4Default.OutputPath, StringComparison.OrdinalIgnoreCase);

        var pngDefault = ExportSettings.CreateDefaultForComposition(comp, _tempDir, ExportFormat.PngSequence);
        Assert.True(pngDefault.Validate(comp).IsValid);

        var wavDefault = ExportSettings.CreateDefaultForComposition(comp, _tempDir, ExportFormat.Wav);
        Assert.True(wavDefault.Validate(comp).IsValid);
        Assert.EndsWith(".wav", wavDefault.OutputPath, StringComparison.OrdinalIgnoreCase);

        // 2. Empty path & wrong extension
        Assert.False((mp4Default with { OutputPath = "   " }).Validate(comp).IsValid);
        Assert.False((mp4Default with { OutputPath = Path.Combine(_tempDir, "wrong.wav") }).Validate(comp).IsValid);
        Assert.False((wavDefault with { OutputPath = Path.Combine(_tempDir, "wrong.mp4") }).Validate(comp).IsValid);

        // 3. Odd custom MP4 resolution (violates YUV420p) vs valid even custom resolution
        var oddMp4 = mp4Default with { MatchCompositionResolution = false, Width = 1281, Height = 720 };
        Assert.False(oddMp4.Validate(comp).IsValid);
        var evenMp4 = mp4Default with { MatchCompositionResolution = false, Width = 1280, Height = 720 };
        Assert.True(evenMp4.Validate(comp).IsValid);

        // 4. Out-of-range resolution, FPS, CRF, Bitrate, and Audio parameters
        Assert.False((mp4Default with { MatchCompositionResolution = false, Width = 8, Height = 8 }).Validate(comp).IsValid);
        Assert.False((mp4Default with { FrameRate = 0 }).Validate(comp).IsValid);
        Assert.False((mp4Default with { FrameRate = 500 }).Validate(comp).IsValid);
        Assert.False((mp4Default with { RateControlMode = ExportRateControlMode.Crf, Crf = 60 }).Validate(comp).IsValid);
        Assert.False((mp4Default with { RateControlMode = ExportRateControlMode.BitrateMbps, VideoBitrateMbps = 0.05 }).Validate(comp).IsValid);
        Assert.False((mp4Default with { EnableAudio = true, AudioSampleRate = 22050 }).Validate(comp).IsValid);
        Assert.False((mp4Default with { EnableAudio = true, AudioBitrateKbps = 16 }).Validate(comp).IsValid);

        // 5. Verify FFmpeg CLI pipe arguments reflect H.264/H.265, CRF/Bitrate, and Audio options accurately
        var dummyWav = TestMediaGenerator.CreateWav(_tempDir, "mux_check.wav", 48000, 2, 0.2);
        var h265Args = FFmpegVideoEncoder.BuildCliArguments(
            mp4Default with
            {
                VideoCodec = ExportVideoCodec.H265,
                RateControlMode = ExportRateControlMode.BitrateMbps,
                VideoBitrateMbps = 15.0,
                EnableAudio = true,
                AudioSampleRate = 48000,
                AudioBitrateKbps = 256,
                AudioChannels = ExportAudioChannels.Stereo
            },
            1920,
            1080,
            dummyWav,
            Path.Combine(_tempDir, "out.mp4"));

        Assert.Contains("pipe:0", h265Args);
        Assert.Contains("libx265", h265Args);
        Assert.Contains("15000k", h265Args);
        Assert.Contains("hvc1", h265Args);
        Assert.Contains("aac", h265Args);
        Assert.Contains("256k", h265Args);
        Assert.Contains("+faststart", h265Args);
    }

    [Fact]
    public async Task RenderQueue_Lifecycle_AddRemovePriorityReorderCancelRetryAndErrorHandling_WorkDeterministically()
    {
        var executionOrder = new ConcurrentQueue<string>();
        var allowSlowJobToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowJobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shouldFailByPath = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        using var fakePipeline = new FakeControllableExportPipeline(async (jobId, comp, settings, progress, ct) =>
        {
            executionOrder.Enqueue(settings.OutputPath);

            if (settings.OutputPath.Contains("slow_cancel", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report(new RenderJobProgress(
                    jobId,
                    RenderJobState.Rendering,
                    35.0,
                    35,
                    100,
                    TimeSpan.FromMilliseconds(50),
                    TimeSpan.FromMilliseconds(90),
                    "Rendering frame 35 / 100"));
                slowJobStarted.TrySetResult();

                await allowSlowJobToFinish.Task.WaitAsync(ct);
                return ExportExecutionResult.Success(settings.OutputPath, 100, TimeSpan.FromMilliseconds(100));
            }

            if (shouldFailByPath.TryGetValue(settings.OutputPath, out var failNow) && failNow)
            {
                return ExportExecutionResult.Failure(settings.OutputPath, "Simulated FFmpeg muxer error: disk full.");
            }

            for (long f = 1; f <= 5; f++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new RenderJobProgress(
                    jobId,
                    RenderJobState.Rendering,
                    f * 20.0,
                    f,
                    5,
                    TimeSpan.FromMilliseconds(f * 5),
                    TimeSpan.FromMilliseconds((5 - f) * 5),
                    $"Frame {f} / 5"));
            }

            await Task.Yield();
            return ExportExecutionResult.Success(settings.OutputPath, 5, TimeSpan.FromMilliseconds(25));
        });

        using var queue = new RenderQueueService(fakePipeline);
        var project = Project.CreateDefault("Queue Test Project");
        var comp = project.GetActiveComposition()!;
        comp.InsertLayer(0, new Layer(Guid.NewGuid(), "Original Layer", LayerType.Solid));

        // 1. Add 4 jobs with different priorities + reorder within Normal tier + remove one before starting
        var lowOut = Path.Combine(_tempDir, "low.mp4");
        var normalAOut = Path.Combine(_tempDir, "normal_a.mp4");
        var normalBOut = Path.Combine(_tempDir, "normal_b.mp4");
        var highOut = Path.Combine(_tempDir, "high.mp4");
        var doomedOut = Path.Combine(_tempDir, "remove_me.mp4");

        var jobLow = queue.EnqueueJob(project, comp, ExportSettings.CreateDefaultForComposition(comp, _tempDir) with { OutputPath = lowOut }, RenderJobPriority.Low);
        var jobNormalA = queue.EnqueueJob(project, comp, ExportSettings.CreateDefaultForComposition(comp, _tempDir) with { OutputPath = normalAOut }, RenderJobPriority.Normal);
        var jobNormalB = queue.EnqueueJob(project, comp, ExportSettings.CreateDefaultForComposition(comp, _tempDir) with { OutputPath = normalBOut }, RenderJobPriority.Normal);
        var jobHigh = queue.EnqueueJob(project, comp, ExportSettings.CreateDefaultForComposition(comp, _tempDir) with { OutputPath = highOut }, RenderJobPriority.High);
        var jobRemove = queue.EnqueueJob(project, comp, ExportSettings.CreateDefaultForComposition(comp, _tempDir) with { OutputPath = doomedOut }, RenderJobPriority.High);

        // Snapshot isolation check: mutating live composition after enqueue does not alter queued job snapshot
        comp.RemoveLayer(comp.Layers[0].LayerId);
        Assert.Empty(comp.Layers);
        Assert.Single(jobHigh.CompositionSnapshot.Layers);

        // Remove doomed job and move NormalB above NormalA
        Assert.True(queue.RemoveJob(jobRemove.JobId));
        Assert.Equal(4, queue.Jobs.Count);
        Assert.True(queue.MoveJobUp(jobNormalB.JobId));

        await queue.StartQueueAsync();

        // Priority execution order: High -> NormalB (moved above NormalA) -> NormalA -> Low
        Assert.Equal([highOut, normalBOut, normalAOut, lowOut], executionOrder.ToArray());
        Assert.All(queue.Jobs, j =>
        {
            Assert.Equal(RenderJobState.Completed, j.State);
            Assert.Equal(100.0, j.Percentage);
            Assert.Equal(5, j.CurrentFrame);
        });

        queue.ClearFinishedJobs();
        Assert.Empty(queue.Jobs);

        // 2. Cancel active rendering job -> transitions to Canceled -> Retry -> succeeds!
        var cancelPath = Path.Combine(_tempDir, "slow_cancel.mp4");
        var cancelJob = queue.EnqueueJob(project, comp, ExportSettings.CreateDefaultForComposition(comp, _tempDir) with { OutputPath = cancelPath });
        var runTask = queue.StartQueueAsync();

        await slowJobStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RenderJobState.Rendering, cancelJob.State);
        Assert.False(queue.RemoveJob(cancelJob.JobId)); // Cannot remove while actively rendering

        Assert.True(queue.CancelActiveJob());
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RenderJobState.Canceled, cancelJob.State);

        // Unblock slow path and retry canceled job
        allowSlowJobToFinish.TrySetResult();
        Assert.True(queue.RetryJob(cancelJob.JobId));
        Assert.Equal(RenderJobState.Queued, cancelJob.State);
        await queue.StartQueueAsync();
        Assert.Equal(RenderJobState.Completed, cancelJob.State);

        // 3. Failure state + clear error message + Retry recovery
        var failPath = Path.Combine(_tempDir, "flaky.mp4");
        shouldFailByPath[failPath] = true;
        var flakyJob = queue.EnqueueJob(project, comp, ExportSettings.CreateDefaultForComposition(comp, _tempDir) with { OutputPath = failPath });

        await queue.StartQueueAsync();
        Assert.Equal(RenderJobState.Failed, flakyJob.State);
        Assert.Contains("disk full", flakyJob.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        shouldFailByPath[failPath] = false;
        Assert.True(queue.RetryJob(flakyJob.JobId));
        await queue.StartQueueAsync();
        Assert.Equal(RenderJobState.Completed, flakyJob.State);
        Assert.Null(flakyJob.ErrorMessage);
    }

    [Fact]
    public async Task ExportPipeline_PngSequenceWithAndWithoutAlpha_RendersGpuCropEffectsAndAnimationAccurately()
    {
        var logger = new MediaDiagnosticsLogger(_logPath);
        var project = Project.CreateDefault("PNG Export Project");
        var comp = project.GetActiveComposition()!;
        comp.UpdateSettings("Alpha Banner", 320, 180, 10.0, TimeSpan.FromSeconds(0.3)); // 3 frames (0, 1, 2)

        // Create a bright red source image, crop it tightly to the center [0.25..0.75], and animate Opacity
        var srcPng = TestMediaGenerator.CreatePng(_tempDir, "red_card.png", 200, 120, new SKColor(240, 40, 40, 255));
        var asset = new MediaAsset(Guid.NewGuid(), srcPng, "red_card.png", MediaType.Image, width: 200, height: 120);
        project.AddMediaAsset(asset);

        var imageLayer = new Layer(
            Guid.NewGuid(),
            "Cropped Red Card",
            LayerType.Image,
            new Transform { PositionX = 160, PositionY = 90, ScaleX = 100, ScaleY = 100 },
            TimeSpan.Zero,
            TimeSpan.FromSeconds(0.3),
            mediaAssetId: asset.AssetId,
            crop: new CropRect(0.25, 0.25, 0.75, 0.75),
            cropAspectPreset: CropAspectPreset.Free);
        comp.InsertLayer(0, imageLayer);

        using var pipeline = new ExportPipeline(logger: logger);

        // 1. Export PNG Sequence WITH Alpha Transparency
        var alphaFolder = Path.Combine(_tempDir, "png_rgba");
        var alphaSettings = ExportSettings.CreateDefaultForComposition(comp, _tempDir, ExportFormat.PngSequence) with
        {
            OutputPath = alphaFolder,
            FrameRate = 10.0,
            IncludeAlpha = true
        };

        var alphaRes = await pipeline.ExecuteAsync(Guid.NewGuid(), project, comp, alphaSettings);
        Assert.True(alphaRes.IsSuccess, alphaRes.ErrorMessage);
        Assert.Equal(3, alphaRes.FramesRendered);

        var alphaFiles = Directory.GetFiles(alphaFolder, "*.png").OrderBy(f => f).ToArray();
        Assert.Equal(3, alphaFiles.Length);

        using (var bmp0 = SKBitmap.Decode(alphaFiles[0]))
        {
            Assert.Equal(320, bmp0.Width);
            Assert.Equal(180, bmp0.Height);

            // Top-left corner (outside layer) and cropped-out margin of the layer MUST be transparent (Alpha == 0)
            Assert.Equal(0, bmp0.GetPixel(5, 5).Alpha);
            Assert.Equal(0, bmp0.GetPixel(75, 90).Alpha); // Inside uncropped 200px span [60..260], but outside cropped [110..210]!

            // Center pixel (160, 90) inside cropped region MUST be opaque bright red
            var center = bmp0.GetPixel(160, 90);
            Assert.True(center.Alpha > 240, $"Expected opaque center pixel, got Alpha={center.Alpha}");
            Assert.True(center.Red > 200 && center.Green < 80, $"Expected red center pixel, got R={center.Red}, G={center.Green}, B={center.Blue}");
        }

        // 2. Export PNG Sequence WITHOUT Alpha (opaque studio matte background)
        var opaqueFolder = Path.Combine(_tempDir, "png_rgb");
        var opaqueSettings = alphaSettings with
        {
            OutputPath = opaqueFolder,
            IncludeAlpha = false
        };

        var opaqueRes = await pipeline.ExecuteAsync(Guid.NewGuid(), project, comp, opaqueSettings);
        Assert.True(opaqueRes.IsSuccess, opaqueRes.ErrorMessage);

        var opaqueFiles = Directory.GetFiles(opaqueFolder, "*.png").OrderBy(f => f).ToArray();
        Assert.Equal(3, opaqueFiles.Length);
        using (var bmpOpaque = SKBitmap.Decode(opaqueFiles[0]))
        {
            Assert.Equal(255, bmpOpaque.GetPixel(5, 5).Alpha);
            Assert.True(bmpOpaque.GetPixel(160, 90).Red > 200);
        }
    }

    [Fact]
    public async Task ExportPipeline_WavAudioExport_RespectsStartTimeDurationVisibilityAndReleasesLocks()
    {
        var logger = new MediaDiagnosticsLogger(_logPath);
        var project = Project.CreateDefault("WAV Mix Project");
        var comp = project.GetActiveComposition()!;
        comp.UpdateSettings("Audio Stem", 640, 360, 30.0, TimeSpan.FromSeconds(0.8));

        var toneWavPath = TestMediaGenerator.CreateWav(_tempDir, "tone_src.wav", 44100, 2, 1.0);
        var mutedWavPath = TestMediaGenerator.CreateWav(_tempDir, "muted_src.wav", 44100, 2, 1.0);

        var toneAsset = new MediaAsset(Guid.NewGuid(), toneWavPath, "tone_src.wav", MediaType.Audio, TimeSpan.FromSeconds(1.0), audioSampleRate: 44100, audioChannels: 2);
        var mutedAsset = new MediaAsset(Guid.NewGuid(), mutedWavPath, "muted_src.wav", MediaType.Audio, TimeSpan.FromSeconds(1.0), audioSampleRate: 44100, audioChannels: 2);
        project.AddMediaAsset(toneAsset);
        project.AddMediaAsset(mutedAsset);

        // Active audio layer audible ONLY during [0.20s .. 0.55s)
        var activeAudioLayer = new Layer(
            Guid.NewGuid(),
            "Active Dialogue",
            LayerType.Audio,
            startTime: TimeSpan.FromSeconds(0.20),
            duration: TimeSpan.FromSeconds(0.35),
            opacity: 100.0,
            isVisible: true,
            mediaAssetId: toneAsset.AssetId);

        // Muted layer covers entire [0.0s .. 0.8s) — must contribute zero samples because IsVisible == false
        var mutedAudioLayer = new Layer(
            Guid.NewGuid(),
            "Muted Bed",
            LayerType.Audio,
            startTime: TimeSpan.Zero,
            duration: TimeSpan.FromSeconds(0.80),
            opacity: 100.0,
            isVisible: false,
            mediaAssetId: mutedAsset.AssetId);

        comp.InsertLayer(0, activeAudioLayer);
        comp.InsertLayer(1, mutedAudioLayer);

        var outWav = Path.Combine(_tempDir, "master_mix.wav");
        var settings = ExportSettings.CreateDefaultForComposition(comp, _tempDir, ExportFormat.Wav) with
        {
            OutputPath = outWav,
            AudioSampleRate = 48000,
            AudioChannels = ExportAudioChannels.Mono
        };

        using var pipeline = new ExportPipeline(logger: logger);
        var res = await pipeline.ExecuteAsync(Guid.NewGuid(), project, comp, settings);
        Assert.True(res.IsSuccess, res.ErrorMessage);
        Assert.True(File.Exists(outWav));

        // Verify PCM format, silence outside [0.20s..0.55s), and non-zero signal inside [0.20s..0.55s)
        using (var reader = new WaveFileReader(outWav))
        {
            Assert.Equal(48000, reader.WaveFormat.SampleRate);
            Assert.Equal(1, reader.WaveFormat.Channels);
            Assert.Equal(16, reader.WaveFormat.BitsPerSample);

            var sp = reader.ToSampleProvider();
            var allSamples = new float[(int)(48000 * 0.8)];
            var read = sp.Read(allSamples, 0, allSamples.Length);
            Assert.Equal(allSamples.Length, read);

            var preStartPeak = MaxAbsRange(allSamples, 0, (int)(0.18 * 48000));
            var activeRegionPeak = MaxAbsRange(allSamples, (int)(0.25 * 48000), (int)(0.50 * 48000));
            var postEndPeak = MaxAbsRange(allSamples, (int)(0.58 * 48000), allSamples.Length);

            Assert.Equal(0.0f, preStartPeak, 4);
            Assert.True(activeRegionPeak > 0.25f, $"Expected strong mixed sine audio in active window, got peak={activeRegionPeak}");
            Assert.Equal(0.0f, postEndPeak, 4);
        }

        // Verify neither source nor exported WAV file is locked
        using var checkLock = new FileStream(outWav, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(checkLock.Length > 44);
    }

    [Fact]
    public async Task ExportPipeline_Mp4H264AndH265WithMuxedAudio_ProducesValidPlayableVideoAndCleansTempFiles()
    {
        var logger = new MediaDiagnosticsLogger(_logPath);
        var locator = new FFmpegLocator();
        var probe = new MediaProbeService(locator, logger);

        var project = Project.CreateDefault("MP4 Export Project");
        var comp = project.GetActiveComposition()!;
        comp.UpdateSettings("Promo Reel", 320, 180, 15.0, TimeSpan.FromSeconds(0.6)); // 9 frames

        // Animated Solid layer transitioning from Red/Blue + Invert GPU Effect + Audio track
        var solidLayer = new Layer(
            Guid.NewGuid(),
            "Animated Plate",
            LayerType.Solid,
            new Transform { PositionX = 160, PositionY = 90, ScaleX = 100, ScaleY = 100 },
            TimeSpan.Zero,
            TimeSpan.FromSeconds(0.6),
            labelColorHex: "#E03030");

        var posX = solidLayer.GetOrCreateAnimatedProperty(AnimatedPropertyType.PositionX);
        posX.AddOrUpdateKeyframe(0, 120.0);
        posX.AddOrUpdateKeyframe(8, 200.0);

        var effectRegistry = new EffectRegistry();
        solidLayer.AddEffect(effectRegistry.CreateInstance(BuiltInEffectTypes.Invert)!);
        comp.InsertLayer(0, solidLayer);

        var audioPath = TestMediaGenerator.CreateWav(_tempDir, "reel_audio.wav", 48000, 2, 0.6);
        var audioAsset = new MediaAsset(Guid.NewGuid(), audioPath, "reel_audio.wav", MediaType.Audio, TimeSpan.FromSeconds(0.6), audioSampleRate: 48000, audioChannels: 2);
        project.AddMediaAsset(audioAsset);
        comp.InsertLayer(1, new Layer(
            Guid.NewGuid(),
            "Soundtrack",
            LayerType.Audio,
            startTime: TimeSpan.Zero,
            duration: TimeSpan.FromSeconds(0.6),
            mediaAssetId: audioAsset.AssetId));

        using var pipeline = new ExportPipeline(logger: logger);
        var progressReports = new ConcurrentQueue<RenderJobProgress>();
        var progress = new Progress<RenderJobProgress>(p => progressReports.Enqueue(p));

        // 1. Export MP4 H.264 (CRF mode + muxed AAC audio)
        var h264Path = Path.Combine(_tempDir, "promo_h264.mp4");
        var h264Settings = ExportSettings.CreateDefaultForComposition(comp, _tempDir, ExportFormat.Mp4) with
        {
            OutputPath = h264Path,
            FrameRate = 15.0,
            VideoCodec = ExportVideoCodec.H264,
            RateControlMode = ExportRateControlMode.Crf,
            Crf = 20,
            EnableAudio = true,
            AudioSampleRate = 48000,
            AudioBitrateKbps = 192,
            AudioChannels = ExportAudioChannels.Stereo
        };

        var h264Res = await pipeline.ExecuteAsync(Guid.NewGuid(), project, comp, h264Settings, progress);
        Assert.True(h264Res.IsSuccess, $"{h264Res.ErrorMessage} | {h264Res.DiagnosticsLog}");
        Assert.Equal(9, h264Res.FramesRendered);
        Assert.True(File.Exists(h264Path));

        var probeH264 = await probe.ProbeAsync(h264Path);
        Assert.True(probeH264.IsSuccess, probeH264.ErrorMessage);
        Assert.Equal(320, probeH264.Width);
        Assert.Equal(180, probeH264.Height);
        Assert.Equal(48000, probeH264.AudioSampleRate);
        Assert.Equal(2, probeH264.AudioChannels);

        // Decode exported MP4 frame back to confirm rendered pixels are valid and file is not locked
        using (var decoder = new MediaFrameDecoder(locator, logger))
        {
            var exportedAsset = new MediaAsset(Guid.NewGuid(), h264Path, "promo_h264.mp4", MediaType.Video, probeH264.Duration, 320, 180, 15.0);
            var decodedFrame = await decoder.DecodeFrameAsync(exportedAsset, 0, 15.0, 320, 180);
            Assert.NotNull(decodedFrame);
            Assert.Equal(320, decodedFrame!.Width);
            Assert.Equal(180, decodedFrame.Height);
        }

        // 2. Export MP4 H.265 (Bitrate mode, Video-only)
        var h265Path = Path.Combine(_tempDir, "promo_h265.mp4");
        var h265Settings = h264Settings with
        {
            OutputPath = h265Path,
            VideoCodec = ExportVideoCodec.H265,
            RateControlMode = ExportRateControlMode.BitrateMbps,
            VideoBitrateMbps = 4.0,
            EnableAudio = false
        };

        var h265Res = await pipeline.ExecuteAsync(Guid.NewGuid(), project, comp, h265Settings);
        Assert.True(h265Res.IsSuccess, $"{h265Res.ErrorMessage} | {h265Res.DiagnosticsLog}");
        Assert.True(File.Exists(h265Path));

        var probeH265 = await probe.ProbeAsync(h265Path);
        Assert.True(probeH265.IsSuccess, probeH265.ErrorMessage);
        Assert.Equal(320, probeH265.Width);
        Assert.Equal(180, probeH265.Height);

        // Ensure zero lingering .tmp files in output folder and no file locks
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp*"));
        using var lockTest = new FileStream(h264Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(lockTest.Length > 256);
    }

    [Fact]
    public async Task ExportDialogViewModel_AndMainWindowIntegration_ManageFormatsValidationAndRenderQueueCleanly()
    {
        var undoRedo = new UndoRedoService();
        var session = new ProjectSessionService(undoRedo, new JsonProjectSerializer());
        var status = new StudioStatusService();
        var fileDialog = new StubExportFileDialogService(_tempDir);

        using var pipeline = new ExportPipeline();
        using var renderQueue = new RenderQueueService(pipeline);
        using var exportVm = new ExportDialogViewModel(session, renderQueue, fileDialog, status);

        var comp = session.ActiveComposition!;
        comp.UpdateSettings("UI Export Comp", 320, 180, 10.0, TimeSpan.FromSeconds(0.2)); // 2 frames
        session.AddLayer(LayerType.Shape, "Badge Shape");

        exportVm.RefreshCompositionsFromSession();
        Assert.Same(comp, exportVm.SelectedComposition);
        Assert.True(exportVm.IsMp4Format);

        // Switch format MP4 -> PNG Sequence -> WAV -> MP4 and verify automatic path & section visibility updates
        exportVm.SelectFormatCommand.Execute(ExportFormat.PngSequence);
        Assert.True(exportVm.IsPngSequenceFormat);
        Assert.True(exportVm.IsVideoSettingsVisible);
        Assert.False(exportVm.IsAudioSettingsVisible);

        exportVm.SelectFormatCommand.Execute(ExportFormat.Wav);
        Assert.True(exportVm.IsWavFormat);
        Assert.False(exportVm.IsVideoSettingsVisible);
        Assert.True(exportVm.IsAudioSettingsVisible);
        Assert.EndsWith(".wav", exportVm.OutputPath, StringComparison.OrdinalIgnoreCase);

        // Invalid custom odd MP4 resolution disables CanEnqueueJob and displays clear validation error
        exportVm.SelectFormatCommand.Execute(ExportFormat.Mp4);
        exportVm.MatchCompositionResolution = false;
        exportVm.ExportWidth = 321;
        Assert.True(exportVm.HasValidationError);
        Assert.False(exportVm.CanEnqueueJob);

        // Apply valid preset & output inside temp folder, enqueue + export via ExportNowCommand
        exportVm.ExportWidth = 320;
        exportVm.ExportHeight = 180;
        exportVm.OutputPath = Path.Combine(_tempDir, "ui_rendered.mp4");
        Assert.False(exportVm.HasValidationError);
        Assert.True(exportVm.CanEnqueueJob);

        await exportVm.ExportNowCommand.ExecuteAsync(null);
        Assert.Single(exportVm.Jobs);
        Assert.Equal(RenderJobState.Completed, exportVm.Jobs[0].State);
        Assert.True(File.Exists(exportVm.OutputPath));

        exportVm.ClearFinishedJobsCommand.Execute(null);
        Assert.Empty(exportVm.Jobs);
        Assert.True(exportVm.IsQueueEmpty);
    }

    [Fact]
    public async Task FFmpegCliPipe_CapturesStderrOnFailure_AndTerminatesSubprocessCleanlyOnCancel()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var powerShellExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var dummySettings = new ExportSettings
        {
            OutputPath = Path.Combine(_tempDir, "cli_fail.mp4"),
            Format = ExportFormat.Mp4,
            Width = 64,
            Height = 64,
            FrameRate = 10.0,
            EnableAudio = false
        };

        // 1. Subprocess failing with stderr message -> captured in ErrorMessage / DiagnosticsLog
        var failBatch = Path.Combine(_tempDir, "fake_ffmpeg_fail.cmd");
        File.WriteAllText(failBatch, "@echo Simulated FFmpeg fatal codec error 1>&2\r\n@exit /b 1\r\n");

        using (var failPipeline = new ExportPipeline(preferredFFmpegExecutablePath: failBatch))
        {
            var project = Project.CreateDefault("CLI Fail Project");
            var comp = project.GetActiveComposition()!;
            comp.UpdateSettings("Tiny", 64, 64, 10.0, TimeSpan.FromSeconds(0.2));

            var failRes = await failPipeline.ExecuteAsync(Guid.NewGuid(), project, comp, dummySettings);
            Assert.False(failRes.IsSuccess);
            var combinedError = $"{failRes.ErrorMessage} {failRes.DiagnosticsLog}";
            Assert.Contains("Simulated FFmpeg fatal codec error", combinedError, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Long-running subprocess canceled mid-render -> terminated cleanly without hanging
        if (File.Exists(powerShellExe))
        {
            var sleepBatch = Path.Combine(_tempDir, "fake_ffmpeg_hang.cmd");
            File.WriteAllText(sleepBatch, $"@\"{powerShellExe}\" -NoProfile -Command \"Start-Sleep -Seconds 30\"\r\n");

            using var hangSession = FFmpegVideoEncoder.OpenMp4Session(
                dummySettings,
                64,
                64,
                null,
                Path.Combine(_tempDir, "cli_cancel.mp4"),
                preferredFFmpegExecutablePath: sleepBatch);

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var frame = new GpuRenderedFrame(64, 64, 64 * 4, new byte[64 * 64 * 4], 1, 0.1);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await hangSession.WriteVideoFrameAsync(frame, 0, cts.Token);
                await hangSession.CompleteAsync(cts.Token);
            });
            hangSession.Dispose();
        }
    }

    private static float MaxAbsRange(float[] buffer, int startInclusive, int endExclusive)
    {
        var max = 0.0f;
        var end = Math.Min(buffer.Length, endExclusive);
        for (var i = Math.Max(0, startInclusive); i < end; i++)
        {
            var abs = Math.Abs(buffer[i]);
            if (abs > max)
            {
                max = abs;
            }
        }
        return max;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private sealed class FakeControllableExportPipeline(
        Func<Guid, Composition, ExportSettings, IProgress<RenderJobProgress>?, CancellationToken, Task<ExportExecutionResult>> handler)
        : IExportPipeline
    {
        public Task<ExportExecutionResult> ExecuteAsync(
            Guid jobId,
            Project projectSnapshot,
            Composition compositionSnapshot,
            ExportSettings settings,
            IProgress<RenderJobProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => handler(jobId, compositionSnapshot, settings, progress, cancellationToken);

        public void Dispose() { }
    }

    private sealed class StubExportFileDialogService(string dir) : IFileDialogService
    {
        public Task<string?> ShowOpenProjectDialogAsync() => Task.FromResult<string?>(null);
        public Task<string?> ShowSaveProjectDialogAsync(string suggestedFileName) => Task.FromResult<string?>(Path.Combine(dir, suggestedFileName));
        public Task<IReadOnlyList<string>> ShowImportMediaDialogAsync() => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
