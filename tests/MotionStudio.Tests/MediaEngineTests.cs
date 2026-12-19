using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input;
using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Media;
using MotionStudio.Media;
using MotionStudio.UI.Models;
using MotionStudio.UI.Services;
using MotionStudio.UI.ViewModels;
using SkiaSharp;
using Xunit;

namespace MotionStudio.Tests;

public sealed class MediaEngineTests : IDisposable
{
    private sealed class RecordingAudioPlaybackEngine : IAudioPlaybackEngine
    {
        public bool IsAvailable => true;
        public int ConfigureCalls { get; private set; }
        public int PlayCalls { get; private set; }
        public int PauseCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int SeekCalls { get; private set; }
        public double LastPlayTimeSeconds { get; private set; }
        public double LastSeekTimeSeconds { get; private set; }

        public void ConfigureComposition(Composition? composition, Project project) => ConfigureCalls++;
        public void Play(double currentTimeSeconds)
        {
            PlayCalls++;
            LastPlayTimeSeconds = currentTimeSeconds;
        }
        public void Pause() => PauseCalls++;
        public void Stop() => StopCalls++;
        public void Seek(double timeSeconds)
        {
            SeekCalls++;
            LastSeekTimeSeconds = timeSeconds;
        }
        public void Dispose() { }
    }

    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _thumbsDir;
    private readonly string _logPath;

    public MediaEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ms_media_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "index.db");
        _thumbsDir = Path.Combine(_tempDir, "thumbs");
        _logPath = Path.Combine(_tempDir, "media_test.log");
    }

    private (
        ProjectSessionService Session,
        UndoRedoService UndoRedo,
        MediaImportService ImportService,
        MediaFrameDecoder FrameDecoder,
        SqliteMediaMetadataStore Store,
        RecordingAudioPlaybackEngine AudioSpy) CreateMediaEnvironment(MediaDiagnosticsLogger? customLogger = null)
    {
        var logger = customLogger ?? new MediaDiagnosticsLogger(_logPath);
        var locator = new FFmpegLocator(null, null);
        var probe = new MediaProbeService(locator, logger);
        var store = new SqliteMediaMetadataStore(_dbPath);
        var thumbs = new ThumbnailAndWaveformGenerator(locator, _thumbsDir, logger);
        var importService = new MediaImportService(probe, store, thumbs, logger);
        var frameDecoder = new MediaFrameDecoder(locator, logger);
        var undoRedo = new UndoRedoService();
        var audioSpy = new RecordingAudioPlaybackEngine();
        var session = new ProjectSessionService(
            undoRedo,
            new JsonProjectSerializer(),
            importService,
            frameDecoder,
            audioSpy,
            logger);

        return (session, undoRedo, importService, frameDecoder, store, audioSpy);
    }

    [Fact]
    public async Task ImageImport_SupportsPngJpgBmpAndTiffWithThumbnailsPreviewLayersAndPersistence()
    {
        var (session, _, _, frameDecoder, store, _) = CreateMediaEnvironment();
        using var _ = frameDecoder;

        var pngPath = TestMediaGenerator.CreatePng(_tempDir, "hero.png", 320, 180, SKColors.CornflowerBlue);
        var jpgPath = TestMediaGenerator.CreateJpeg(_tempDir, "photo.jpg", 400, 250, SKColors.OrangeRed);
        var bmpPath = TestMediaGenerator.CreateBmp(_tempDir, "texture.bmp", 128, 96, 40, 200, 80);
        var tiffPath = TestMediaGenerator.CreateTiff(_tempDir, "plate.tiff", 200, 120, 220, 50, 180);

        var outcomes = await session.ImportMediaAsync([pngPath, jpgPath, bmpPath, tiffPath]);

        Assert.Equal(4, outcomes.Count);
        Assert.All(outcomes, o => Assert.True(o.IsSuccess, o.ErrorMessage));
        Assert.Equal(4, session.CurrentProject.MediaAssets.Count);

        foreach (var (path, expectedW, expectedH) in new[]
                 {
                     (pngPath, 320, 180),
                     (jpgPath, 400, 250),
                     (bmpPath, 128, 96),
                     (tiffPath, 200, 120)
                 })
        {
            var asset = session.CurrentProject.FindMediaAssetByPath(path)!;
            Assert.Equal(MediaType.Image, asset.MediaType);
            Assert.Equal(expectedW, asset.Width);
            Assert.Equal(expectedH, asset.Height);
            Assert.Equal(MediaImportStatus.Ready, asset.Status);
            Assert.NotNull(asset.ThumbnailPath);
            Assert.True(File.Exists(asset.ThumbnailPath), $"Missing thumbnail for {path}");

            var decoded = await frameDecoder.DecodeFrameAsync(asset, 0, 30.0);
            Assert.NotNull(decoded);
            Assert.Equal(expectedW, decoded!.Width);
            Assert.Equal(expectedH, decoded.Height);

            var cachedDb = await store.TryGetCachedAsync(path);
            Assert.NotNull(cachedDb);
            Assert.Equal(expectedW, cachedDb!.Width);
        }

        // Verify TIFF layer creation + save/load persistence
        var tiffAsset = session.CurrentProject.FindMediaAssetByPath(tiffPath)!;
        var tiffLayer = session.AddMediaLayer(tiffAsset.AssetId, 640, 360)!;
        Assert.Equal(LayerType.Image, tiffLayer.LayerType);

        var projectPath = Path.Combine(_tempDir, "images_roundtrip.motionstudio");
        Assert.True((await session.SaveProjectAsAsync(projectPath)).IsSuccess);

        var (reopenSession, _, _, reopenDecoder, _, _) = CreateMediaEnvironment();
        using var _2 = reopenDecoder;
        Assert.True((await reopenSession.OpenProjectAsync(projectPath)).IsSuccess);
        Assert.Equal(4, reopenSession.CurrentProject.MediaAssets.Count);
        Assert.NotNull(reopenSession.ActiveComposition!.FindLayer(tiffLayer.LayerId));
    }

    [Theory]
    [InlineData("clip.mp4")]
    [InlineData("clip.mov")]
    [InlineData("clip.avi")]
    [InlineData("clip.mkv")]
    [InlineData("clip.webm")]
    public async Task VideoImport_ExtractsMetadataCodecThumbnailsAndDecodesFramesAcrossAllSupportedContainers(string fileName)
    {
        var (session, _, _, frameDecoder, _, _) = CreateMediaEnvironment();
        using var _ = frameDecoder;

        var videoPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, fileName, 160, 96, fps: 24, totalFrames: 24);
        var outcomes = await session.ImportMediaAsync([videoPath]);

        Assert.Single(outcomes);
        Assert.True(outcomes[0].IsSuccess, outcomes[0].ErrorMessage);

        var asset = outcomes[0].Asset!;
        Assert.Equal(MediaType.Video, asset.MediaType);
        Assert.Equal(160, asset.Width);
        Assert.Equal(96, asset.Height);
        Assert.NotNull(asset.FrameRate);
        Assert.InRange(asset.FrameRate!.Value, 23.5, 24.5);
        Assert.NotNull(asset.Duration);
        Assert.InRange(asset.Duration!.Value.TotalSeconds, 0.85, 1.25);
        Assert.False(string.IsNullOrWhiteSpace(asset.VideoCodec));
        Assert.NotNull(asset.ThumbnailPath);
        Assert.True(File.Exists(asset.ThumbnailPath));

        // Decode start frame (Red) and end frame (Blue)
        var startFrame = await frameDecoder.DecodeFrameAsync(asset, compositionFrame: 0, compositionFps: 24.0);
        var endFrame = await frameDecoder.DecodeFrameAsync(asset, compositionFrame: 20, compositionFps: 24.0);

        Assert.NotNull(startFrame);
        Assert.NotNull(endFrame);

        var (r0, g0, b0) = SampleCenterRgb(startFrame!);
        var (rEnd, gEnd, bEnd) = SampleCenterRgb(endFrame!);

        Assert.True(r0 > 150 && r0 > g0 + 60 && r0 > b0 + 60, $"Expected Red start frame in {fileName}, got RGB({r0},{g0},{b0})");
        Assert.True(bEnd > 150 && bEnd > rEnd + 60 && bEnd > gEnd + 60, $"Expected Blue end frame in {fileName}, got RGB({rEnd},{gEnd},{bEnd})");
    }

    [Fact]
    public async Task VideoPlaybackAndSeeking_SyncWithCompositionPlayheadFreezeOnPauseResetOnStopAndHandleFrameRateConversion()
    {
        var (session, _, _, frameDecoder, _, audioSpy) = CreateMediaEnvironment();
        using var _ = frameDecoder;

        // 24 fps source video (24 frames = 1.0s: 0..7 Red, 8..15 Green, 16..23 Blue) inside a 60 fps composition!
        var comp = session.CreateComposition("60fps Comp", 1280, 720, frameRate: 60.0, duration: TimeSpan.FromSeconds(2.0));
        var videoPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "sync24.mp4", 240, 136, fps: 24, totalFrames: 24);
        await session.ImportMediaAsync([videoPath]);
        var asset = session.CurrentProject.FindMediaAssetByPath(videoPath)!;

        using var playback = new PlaybackService(audioSpy);
        playback.Configure(comp.FrameRate, comp.Duration);
        var status = new StudioStatusService();
        var viewer = new CompositionViewerViewModel(session, playback, status, frameDecoder);

        var videoLayer = session.AddMediaLayer(asset.AssetId, 640, 360)!;
        Assert.Equal(LayerType.Video, videoLayer.LayerType);

        // Pre-warm frame 0 (0.00s -> source frame 0 = Red)
        var frame0 = await frameDecoder.DecodeFrameAsync(asset, 0, 60.0);
        Assert.NotNull(frame0);
        var decodesAfterFirst = frameDecoder.TotalDecodeOperations;
        Assert.Equal(1, decodesAfterFirst);

        // Composition frame 1 at 60fps (0.0167s) still maps to source 24fps frame 0 -> MUST hit cache with ZERO new decodes!
        var frame1SameSource = await frameDecoder.DecodeFrameAsync(asset, 1, 60.0);
        Assert.Same(frame0, frame1SameSource);
        Assert.Equal(1, frameDecoder.TotalDecodeOperations);

        // Seek composition playhead to middle (frame 30 @ 60fps = 0.50s -> source frame 12 = Green)
        await frameDecoder.DecodeFrameAsync(asset, 30, 60.0);
        playback.SeekToFrame(30);
        var midResolved = viewer.GetResolvedFrameForLayer(videoLayer.LayerId);
        Assert.NotNull(midResolved);
        var (rMid, gMid, bMid) = SampleCenterRgb(midResolved!);
        Assert.True(gMid > 140 && gMid > rMid + 50 && gMid > bMid + 50, $"Expected Green at 0.5s, got RGB({rMid},{gMid},{bMid})");

        // Play, then Pause -> frame freezes at current playhead frame
        playback.Play();
        Assert.True(playback.IsPlaying);
        Assert.Equal(1, audioSpy.PlayCalls);

        playback.Pause();
        Assert.False(playback.IsPlaying);
        Assert.Equal(1, audioSpy.PauseCalls);
        var pausedFrameIdx = playback.CurrentFrame;
        var frozenData = viewer.GetResolvedFrameForLayer(videoLayer.LayerId);
        Assert.Same(frozenData, viewer.GetResolvedFrameForLayer(videoLayer.LayerId));
        Assert.Equal(pausedFrameIdx, playback.CurrentFrame);

        // Seek to 0.85s (frame 51 @ 60fps -> source frame 20 = Blue)
        await frameDecoder.DecodeFrameAsync(asset, 51, 60.0);
        playback.SeekToFrame(51);
        var endResolved = viewer.GetResolvedFrameForLayer(videoLayer.LayerId);
        Assert.NotNull(endResolved);
        var (rBlue, gBlue, bBlue) = SampleCenterRgb(endResolved!);
        Assert.True(bBlue > 150 && bBlue > rBlue + 60, $"Expected Blue at 0.85s, got RGB({rBlue},{gBlue},{bBlue})");

        // Stop -> resets playhead to frame 0 and restores Red start frame
        playback.Stop();
        Assert.Equal(0L, playback.CurrentFrame);
        var resetResolved = viewer.GetResolvedFrameForLayer(videoLayer.LayerId);
        Assert.NotNull(resetResolved);
        var (rReset, gReset, bReset) = SampleCenterRgb(resetResolved!);
        Assert.True(rReset > 150 && rReset > bReset + 60, $"Expected Red after Stop reset, got RGB({rReset},{gReset},{bReset})");
    }

    [Theory]
    [InlineData("tone.wav")]
    [InlineData("tone.mp3")]
    [InlineData("tone.aac")]
    [InlineData("tone.flac")]
    [InlineData("tone.ogg")]
    public async Task AudioImport_ExtractsMetadataWaveformsTimelineLayersAndStreamsPcmAcrossAllFormats(string fileName)
    {
        var (session, _, _, frameDecoder, _, audioSpy) = CreateMediaEnvironment();
        using var _ = frameDecoder;

        var audioPath = fileName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
            ? TestMediaGenerator.CreateWav(_tempDir, fileName, 44100, 2, 1.2)
            : TestMediaGenerator.CreateEncodedAudio(_tempDir, fileName, 44100, 2, 1.2);

        var outcomes = await session.ImportMediaAsync([audioPath]);
        Assert.Single(outcomes);
        Assert.True(outcomes[0].IsSuccess, outcomes[0].ErrorMessage);

        var asset = outcomes[0].Asset!;
        Assert.Equal(MediaType.Audio, asset.MediaType);
        Assert.NotNull(asset.AudioSampleRate);
        Assert.True(asset.AudioSampleRate >= 44100);
        Assert.Equal(2, asset.AudioChannels);
        Assert.NotNull(asset.Duration);
        Assert.InRange(asset.Duration!.Value.TotalSeconds, 0.9, 1.5);
        Assert.False(string.IsNullOrWhiteSpace(asset.AudioCodec));
        Assert.NotNull(asset.WaveformPeaks);
        Assert.Equal(128, asset.WaveformPeaks!.Length);
        Assert.Contains(asset.WaveformPeaks, p => p > 0.05f);
        Assert.NotNull(asset.ThumbnailPath);
        Assert.True(File.Exists(asset.ThumbnailPath));

        // Verify in-process FFmpegAudioWaveStream decodes and seeks cleanly
        using (var stream = FFmpegAudioWaveStream.TryOpen(audioPath))
        {
            Assert.NotNull(stream);
            var buffer = new byte[4096];
            var bytesRead = stream!.Read(buffer, 0, buffer.Length);
            Assert.True(bytesRead > 0);
            stream.CurrentTime = TimeSpan.FromSeconds(0.4);
            var afterSeekRead = stream.Read(buffer, 0, buffer.Length);
            Assert.True(afterSeekRead > 0);
        }

        // Verify Timeline drop & waveform rendering
        using var playback = new PlaybackService(audioSpy);
        var status = new StudioStatusService();
        var graph = new GraphEditorViewModel(session, playback, status);
        var timeline = new TimelinePanelViewModel(session, playback, status, graph);

        var audioFolder = session.CurrentProject.ProjectItems.First(i => i.Name == "Audio");
        var projItem = audioFolder.Children.First(c => c.MediaAssetId == asset.AssetId);
        var droppedLayer = timeline.DropProjectItemByIdToTimeline(projItem.ItemId);

        Assert.NotNull(droppedLayer);
        Assert.Equal(LayerType.Audio, droppedLayer!.LayerType);
        var trackRow = timeline.Layers.First(l => l.LayerId == droppedLayer.LayerId);
        Assert.True(trackRow.HasWaveform);
    }

    [Fact]
    public async Task MediaImport_DetectsDuplicatesUnsupportedAndCorruptedFilesAndReleasesNativeHandles()
    {
        var (session, _, _, frameDecoder, _, _) = CreateMediaEnvironment();
        using var _ = frameDecoder;

        var imgPath = TestMediaGenerator.CreatePng(_tempDir, "logo.png", 64, 64, SKColors.Teal);
        var unsupportedPath = Path.Combine(_tempDir, "notes.txt");
        await File.WriteAllTextAsync(unsupportedPath, "not media");
        var corruptImgPath = Path.Combine(_tempDir, "corrupt.png");
        await File.WriteAllBytesAsync(corruptImgPath, [1, 2, 3, 4, 5]);
        var corruptVideoPath = Path.Combine(_tempDir, "corrupt.mp4");
        await File.WriteAllBytesAsync(corruptVideoPath, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0xFF, 0xEE]);

        var first = await session.ImportMediaAsync([imgPath, unsupportedPath, corruptImgPath, corruptVideoPath]);
        Assert.True(first[0].IsSuccess);
        Assert.False(first[1].IsSuccess);
        Assert.Contains("Unsupported", first[1].ErrorMessage);
        Assert.False(first[2].IsSuccess);
        Assert.False(first[3].IsSuccess);

        // Native FFmpeg must have closed file handles on corrupt video so File.Delete succeeds immediately
        File.Delete(corruptVideoPath);
        Assert.False(File.Exists(corruptVideoPath));

        // Duplicate import detection
        var duplicate = await session.ImportMediaAsync([imgPath]);
        Assert.Single(duplicate);
        Assert.False(duplicate[0].IsSuccess);
        Assert.True(duplicate[0].IsDuplicate);
        Assert.Single(session.CurrentProject.MediaAssets);
    }

    [Fact]
    public async Task MediaAssets_SerializeRestoreCodecsAndDetectMissingFilesAcrossPanels()
    {
        var (session, _, _, frameDecoder, _, _) = CreateMediaEnvironment();
        using var _ = frameDecoder;

        var videoPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "scene.mp4", 320, 180, 30, 15);
        var audioPath = TestMediaGenerator.CreateEncodedAudio(_tempDir, "music.flac", 44100, 2, 1.0);
        await session.ImportMediaAsync([videoPath, audioPath]);

        var videoAsset = session.CurrentProject.FindMediaAssetByPath(videoPath)!;
        var audioAsset = session.CurrentProject.FindMediaAssetByPath(audioPath)!;

        var videoLayer = session.AddMediaLayer(videoAsset.AssetId, 500, 300)!;
        var audioLayer = session.AddMediaLayer(audioAsset.AssetId)!;

        var projectFile = Path.Combine(_tempDir, "media_project.motionstudio");
        Assert.True((await session.SaveProjectAsAsync(projectFile)).IsSuccess);

        // Evict native decoder session and delete video file on disk to test missing-media detection on reopen
        frameDecoder.EvictAsset(videoAsset.AssetId);
        File.Delete(videoPath);

        var (reopenSession, _, _, reopenDecoder, _, _) = CreateMediaEnvironment();
        using var _2 = reopenDecoder;

        Assert.True((await reopenSession.OpenProjectAsync(projectFile)).IsSuccess);

        var restoredVideo = reopenSession.CurrentProject.FindMediaAsset(videoAsset.AssetId)!;
        var restoredAudio = reopenSession.CurrentProject.FindMediaAsset(audioAsset.AssetId)!;

        Assert.Equal(MediaImportStatus.Missing, restoredVideo.Status);
        Assert.Equal(videoAsset.VideoCodec, restoredVideo.VideoCodec);
        Assert.Equal(MediaImportStatus.Ready, restoredAudio.Status);
        Assert.Equal(audioAsset.AudioCodec, restoredAudio.AudioCodec);
        Assert.Equal(videoAsset.AssetId, reopenSession.ActiveComposition!.FindLayer(videoLayer.LayerId)!.MediaAssetId);
        Assert.Equal(audioAsset.AssetId, reopenSession.ActiveComposition!.FindLayer(audioLayer.LayerId)!.MediaAssetId);

        using var playback = new PlaybackService();
        var status = new StudioStatusService();
        var viewer = new CompositionViewerViewModel(reopenSession, playback, status, reopenDecoder);
        var graph = new GraphEditorViewModel(reopenSession, playback, status);
        var timeline = new TimelinePanelViewModel(reopenSession, playback, status, graph);

        Assert.True(viewer.ViewportLayers.First(v => v.LayerId == videoLayer.LayerId).IsMissingMedia);
        Assert.True(timeline.Layers.First(l => l.LayerId == videoLayer.LayerId).IsMissingMedia);
    }

    [Fact]
    public async Task DragAndDropLifecycle_PreservesVisualInstancesStopsOnReleaseSurvivesUpwardDragAndCoalescesUndo()
    {
        var (session, undoRedo, _, frameDecoder, _, audioSpy) = CreateMediaEnvironment();
        using var _ = frameDecoder;
        using var playback = new PlaybackService(audioSpy);
        var status = new StudioStatusService();
        var viewer = new CompositionViewerViewModel(session, playback, status, frameDecoder);
        var graph = new GraphEditorViewModel(session, playback, status);
        var timeline = new TimelinePanelViewModel(session, playback, status, graph);

        var comp = session.CreateComposition("Drag Test Comp", 1920, 1080, 30.0, TimeSpan.FromSeconds(5));
        var imgPath = TestMediaGenerator.CreatePng(_tempDir, "badge.png", 200, 100, SKColors.Gold);
        var videoPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "bg.mp4", 320, 180, 24, 12);

        // 1. Direct file drop onto Composition Viewer creates positioned layers
        var surfaceSize = new Size(480, 270);
        var dropped = await viewer.DropFilesAtSurfacePointAsync([imgPath, videoPath], new Point(240, 135), surfaceSize);
        Assert.Equal(2, dropped.Count);

        var layer = dropped[0];
        Assert.Equal(960.0, layer.Transform.PositionX, 1);
        Assert.Equal(540.0, layer.Transform.PositionY, 1);

        var viewportItemBefore = viewer.ViewportLayers.First(v => v.LayerId == layer.LayerId);
        var audioConfiguresBeforeDrag = audioSpy.ConfigureCalls;

        // 2. Begin drag -> multi-step drag including steep UPWARD movement (-Y) -> End drag
        Assert.True(viewer.BeginLayerDrag(layer.LayerId));
        Assert.True(viewer.IsDraggingLayer);

        for (int step = 1; step <= 15; step++)
        {
            // Drag upward (-90px on 270px surface = -360px in 1080p comp -> target Y = 180) and right (+60px -> +240px -> target X = 1200)
            var progress = step / 15.0;
            viewer.UpdateLayerDrag(new Vector(60.0 * progress, -90.0 * progress), surfaceSize);
        }

        // ViewportLayerItem instance MUST be preserved in-place (never destroyed by ViewportLayers.Clear())
        var viewportItemDuring = viewer.ViewportLayers.First(v => v.LayerId == layer.LayerId);
        Assert.Same(viewportItemBefore, viewportItemDuring);

        // Dragging visual transform must NOT tear down or reconfigure the audio engine
        Assert.Equal(audioConfiguresBeforeDrag, audioSpy.ConfigureCalls);

        viewer.EndLayerDrag();
        Assert.False(viewer.IsDraggingLayer);
        Assert.Equal(1200.0, layer.Transform.PositionX, 1);
        Assert.Equal(180.0, layer.Transform.PositionY, 1);

        // 3. CRITICAL REGRESSION CHECK: Further mouse movement after release MUST NOT move the layer!
        viewer.UpdateLayerDrag(new Vector(150.0, 150.0), surfaceSize);
        Assert.Equal(1200.0, layer.Transform.PositionX, 1);
        Assert.Equal(180.0, layer.Transform.PositionY, 1);

        // 4. 15 mouse-move updates must coalesce into ONE single Undo step!
        Assert.True(undoRedo.Undo());
        Assert.Equal(960.0, layer.Transform.PositionX, 1);
        Assert.Equal(540.0, layer.Transform.PositionY, 1);

        Assert.True(undoRedo.Redo());
        Assert.Equal(1200.0, layer.Transform.PositionX, 1);
        Assert.Equal(180.0, layer.Transform.PositionY, 1);

        // 5. Drag cancellation (Escape / capture lost cancel) restores initial position without pushing undo
        Assert.True(viewer.BeginLayerDrag(layer.LayerId));
        viewer.UpdateLayerDrag(new Vector(-120.0, -100.0), surfaceSize);
        Assert.NotEqual(1200.0, layer.Transform.PositionX);
        viewer.CancelLayerDrag();
        Assert.False(viewer.IsDraggingLayer);
        Assert.Equal(1200.0, layer.Transform.PositionX, 1);
        Assert.Equal(180.0, layer.Transform.PositionY, 1);

        // 6. Direct audio file drop onto Timeline creates audio track with waveform
        var oggPath = TestMediaGenerator.CreateEncodedAudio(_tempDir, "drop_fx.ogg", 48000, 2, 0.8);
        var timelineDropped = await timeline.DropFilesToTimelineAsync([oggPath]);
        Assert.Single(timelineDropped);
        Assert.Equal(LayerType.Audio, timelineDropped[0].LayerType);
        Assert.True(timeline.Layers.First(l => l.LayerId == timelineDropped[0].LayerId).HasWaveform);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void RaiseException(
        uint dwExceptionCode,
        uint dwExceptionFlags,
        uint nNumberOfArguments,
        IntPtr lpArguments);

    [Fact]
    public void NativeWin32ThreadNameException_0x406D1388_IsSafelyInterceptedWithoutTerminatingProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(FFmpegNativeRuntime.EnsureInitialized());

        // Reproduces the exact Win32 SEH exception 0x406D1388 (MS_VC_EXCEPTION) raised by MinGW winpthreads
        // inside FFmpeg DLLs under Visual Studio's Managed-Only (.NET) debugger.
        RaiseException(0x406D1388u, 0u, 0u, IntPtr.Zero);

        // Regression test for CoreCLR ExecutionEngineException: managed hardware NullReferenceException
        // and managed thrown exceptions in Cooperative GC mode MUST still dispatch cleanly through
        // the pure-native VEH without triggering Reverse-P/Invoke fatal errors.
        bool caughtNullRef = false;
        try
        {
            string? nullText = null;
            _ = nullText!.Length;
        }
        catch (NullReferenceException)
        {
            caughtNullRef = true;
        }
        Assert.True(caughtNullRef);

        bool caughtInvalidOp = false;
        try
        {
            throw new InvalidOperationException("Managed SEH cooperative-mode check");
        }
        catch (InvalidOperationException)
        {
            caughtInvalidOp = true;
        }
        Assert.True(caughtInvalidOp);
    }

    private sealed class SingleThreadPumpSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly Thread _pumpThread;
        public int PumpThreadId => _pumpThread.ManagedThreadId;

        public SingleThreadPumpSynchronizationContext()
        {
            _pumpThread = new Thread(PumpLoop) { IsBackground = true, Name = "TestUiDispatcherThread" };
            _pumpThread.Start();
        }

        private void PumpLoop()
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!_queue.IsAddingCompleted)
            {
                _queue.Add((d, state));
            }
        }

        public Task<T> RunOnUiAsync<T>(Func<Task<T>> work)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try
                {
                    var result = await work();
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task;
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _pumpThread.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
        }
    }

    [Fact]
    public async Task MediaImport_FiresProjectStateChangedOnCallerUiSynchronizationContext()
    {
        var (session, _, _, frameDecoder, _, _) = CreateMediaEnvironment();
        using var _ = frameDecoder;
        using var uiSyncCtx = new SingleThreadPumpSynchronizationContext();

        var pngPath = TestMediaGenerator.CreatePng(_tempDir, "ui_ctx.png", 120, 80, SKColors.MediumPurple);
        var mp4Path = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "ui_ctx.mp4", 90, 160, 24, 12); // portrait odd width

        int observedEventThreadId = -1;
        SynchronizationContext? observedSyncCtx = null;
        session.ProjectStateChanged += (_, _) =>
        {
            observedEventThreadId = Environment.CurrentManagedThreadId;
            observedSyncCtx = SynchronizationContext.Current;
        };

        var outcomes = await uiSyncCtx.RunOnUiAsync(() => session.ImportMediaAsync([pngPath, mp4Path]));

        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, o => Assert.True(o.IsSuccess, o.ErrorMessage));
        Assert.Equal(uiSyncCtx.PumpThreadId, observedEventThreadId);
        Assert.Same(uiSyncCtx, observedSyncCtx);
    }

    private sealed class StubImportDialogService(IReadOnlyList<string> files) : IFileDialogService
    {
        public Task<string?> ShowOpenProjectDialogAsync() => Task.FromResult<string?>(null);
        public Task<string?> ShowSaveProjectDialogAsync(string suggestedFileName) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> ShowImportMediaDialogAsync() => Task.FromResult(files);
    }

    private sealed class StubCompDialogService : ICompositionDialogService
    {
        public Task<CompositionSettingsInput?> ShowCompositionSettingsAsync(string title, CompositionSettingsInput init)
            => Task.FromResult<CompositionSettingsInput?>(init);
    }

    private sealed class ThrowingProbeDecorator(IMediaProbe inner, string poisonFileName) : IMediaProbe
    {
        public bool IsFFmpegAvailable => inner.IsFFmpegAvailable;

        public Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken cancellationToken = default)
        {
            if (string.Equals(Path.GetFileName(filePath), poisonFileName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Simulated catastrophic demuxer failure");
            }

            return inner.ProbeAsync(filePath, cancellationToken);
        }
    }

    [Fact]
    public async Task BatchRepeatedAndFaultyImports_PreserveExistingAssetsShowReadableErrorsAndLogDiagnostics()
    {
        var logger = new MediaDiagnosticsLogger(_logPath);
        var locator = new FFmpegLocator(null, null);
        var throwingProbe = new ThrowingProbeDecorator(new MediaProbeService(locator, logger), "poison_throw.mp4");
        var store = new SqliteMediaMetadataStore(_dbPath);
        var thumbs = new ThumbnailAndWaveformGenerator(locator, _thumbsDir, logger);
        var importService = new MediaImportService(throwingProbe, store, thumbs, logger);
        using var frameDecoder = new MediaFrameDecoder(locator, logger);
        var session = new ProjectSessionService(new UndoRedoService(), new JsonProjectSerializer(), importService, frameDecoder, logger: logger);
        var status = new StudioStatusService();

        // 1. Pre-import an initial PNG asset and verify it stays intact when a subsequent batch has failures
        var preExistingPng = TestMediaGenerator.CreatePng(_tempDir, "existing.png", 100, 100, SKColors.DodgerBlue);
        var initialOutcome = await session.ImportMediaAsync([preExistingPng]);
        Assert.True(initialOutcome[0].IsSuccess);
        Assert.Single(session.CurrentProject.MediaAssets);

        // 2. Prepare mixed batch: JPG, portrait MP4 (odd scaled width 40x72), MOV, WAV, MP3, zero-byte MP4, poison throwing MP4, unsupported .exe, duplicate in same batch
        var jpgPath = TestMediaGenerator.CreateJpeg(_tempDir, "batch.jpg", 220, 140, SKColors.Coral);
        var mp4Portrait = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "portrait.mp4", 90, 160, 30, 15);
        var movPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "take.mov", 160, 120, 24, 12);
        var wavPath = TestMediaGenerator.CreateWav(_tempDir, "alert.wav", 44100, 1, 0.6);
        var mp3Path = TestMediaGenerator.CreateEncodedAudio(_tempDir, "track.mp3", 44100, 2, 0.8);
        var zeroByteMp4 = Path.Combine(_tempDir, "empty.mp4");
        await File.WriteAllBytesAsync(zeroByteMp4, []);
        var poisonMp4 = Path.Combine(_tempDir, "poison_throw.mp4");
        await File.WriteAllBytesAsync(poisonMp4, [0x11, 0x22, 0x33]);
        var unsupportedExe = Path.Combine(_tempDir, "script.exe");
        await File.WriteAllBytesAsync(unsupportedExe, [0x4D, 0x5A]);

        var batchList = new[]
        {
            jpgPath,
            zeroByteMp4,
            mp4Portrait,
            poisonMp4,
            movPath,
            unsupportedExe,
            wavPath,
            mp3Path,
            jpgPath // duplicate inside the exact same multi-select batch
        };

        var panelVm = new ProjectPanelViewModel(
            session,
            status,
            new StubCompDialogService(),
            new StubImportDialogService(batchList),
            logger);

        // Trigger through the UI ViewModel command just like clicking "Import Media..."
        await panelVm.ImportMediaCommand.ExecuteAsync(null);

        // Pre-existing PNG + 5 valid new assets (JPG, MP4, MOV, WAV, MP3) = 6 preserved assets!
        Assert.Equal(6, session.CurrentProject.MediaAssets.Count);
        Assert.NotNull(session.CurrentProject.FindMediaAssetByPath(preExistingPng));
        Assert.NotNull(session.CurrentProject.FindMediaAssetByPath(jpgPath));
        Assert.NotNull(session.CurrentProject.FindMediaAssetByPath(mp4Portrait));
        Assert.NotNull(session.CurrentProject.FindMediaAssetByPath(movPath));
        Assert.NotNull(session.CurrentProject.FindMediaAssetByPath(wavPath));
        Assert.NotNull(session.CurrentProject.FindMediaAssetByPath(mp3Path));

        // Readable status bar summary shown to user
        Assert.Contains("Imported 5 file(s)", status.StatusMessage);
        Assert.Contains("failed", status.StatusMessage);

        // 3. Repeated & concurrent imports do not duplicate or throw
        var pngConcurrent = TestMediaGenerator.CreatePng(_tempDir, "concurrent.png", 80, 80, SKColors.LimeGreen);
        await Task.WhenAll(
            session.ImportMediaAsync([pngConcurrent, jpgPath]),
            session.ImportMediaAsync([pngConcurrent, movPath]));

        Assert.Equal(7, session.CurrentProject.MediaAssets.Count);

        // 4. Verify portrait odd-width video decodes cleanly without SIMD buffer overrun
        var portraitAsset = session.CurrentProject.FindMediaAssetByPath(mp4Portrait)!;
        var decodedPortrait = await frameDecoder.DecodeFrameAsync(portraitAsset, 0, 30.0, maxWidth: 128, maxHeight: 72);
        Assert.NotNull(decodedPortrait);
        Assert.Equal(40, decodedPortrait!.Width);
        Assert.Equal(72, decodedPortrait.Height);

        // 5. Verify diagnostic logging recorded import start/completion, metadata, thumbnails, and exception stack trace
        Assert.True(File.Exists(_logPath));
        var logText = await File.ReadAllTextAsync(_logPath);
        Assert.Contains("[MediaImport]", logText);
        Assert.Contains("Starting import of", logText);
        Assert.Contains("Completed import of", logText);
        Assert.Contains("[MediaProbe]", logText);
        Assert.Contains("[Thumbnail]", logText);
        Assert.Contains("Simulated catastrophic demuxer failure", logText);
        Assert.Contains("StackTrace:", logText);
    }

    [Fact]
    public async Task Win32OleDragDropPayload_MarshalsSafelyWithoutBinaryFormatterAndHandlesImageVideoAudioInvalidAndRepeatedDrops()
    {
        var (session, _, _, frameDecoder, _, audioSpy) = CreateMediaEnvironment();
        using var _ = frameDecoder;
        using var playback = new PlaybackService(audioSpy);
        var status = new StudioStatusService();
        var viewer = new CompositionViewerViewModel(session, playback, status, frameDecoder);
        var graph = new GraphEditorViewModel(session, playback, status);
        var timeline = new TimelinePanelViewModel(session, playback, status, graph);

        var imgPath = TestMediaGenerator.CreatePng(_tempDir, "ole_img.png", 200, 120, SKColors.SteelBlue);
        var vidPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "ole_vid.mp4", 160, 96, 24, 12);
        var audPath = TestMediaGenerator.CreateWav(_tempDir, "ole_aud.wav", 44100, 2, 0.8);

        var outcomes = await session.ImportMediaAsync([imgPath, vidPath, audPath]);
        Assert.All(outcomes, o => Assert.True(o.IsSuccess, o.ErrorMessage));

        var footageFolder = session.CurrentProject.ProjectItems.First(i => i.Name == "Footage");
        var audioFolder = session.CurrentProject.ProjectItems.First(i => i.Name == "Audio");
        var imgItem = footageFolder.Children.First(c => c.Name == "ole_img.png");
        var vidItem = footageFolder.Children.First(c => c.Name == "ole_vid.mp4");
        var audItem = audioFolder.Children.First(c => c.Name == "ole_aud.wav");

        // 1. Verify Avalonia.Win32.DataObject.WriteDataToHGlobal marshals ProjectItemIdDragFormat cleanly (hr == 0, no BinaryFormatter!)
        if (OperatingSystem.IsWindows())
        {
            var win32Asm = typeof(Avalonia.Win32PlatformOptions).Assembly;
            var win32DataObjType = win32Asm.GetType("Avalonia.Win32.DataObject")!;
            var writeMethod = win32DataObjType.GetMethod("WriteDataToHGlobal", BindingFlags.NonPublic | BindingFlags.Instance)!;

            var payload = new DataObject();
            payload.Set(MotionStudio.UI.Views.Panels.ProjectPanelView.ProjectItemIdDragFormat, vidItem.ItemId.ToString("D"));
            var oleWrapper = Activator.CreateInstance(win32DataObjType, [payload])!;
            var invokeArgs = new object?[] { MotionStudio.UI.Views.Panels.ProjectPanelView.ProjectItemIdDragFormat, IntPtr.Zero };
            var hr = (uint)writeMethod.Invoke(oleWrapper, invokeArgs)!;
            Assert.Equal(0u, hr);
            Assert.NotEqual(IntPtr.Zero, (IntPtr)invokeArgs[1]!);
        }

        // 2. Drop Image and Video onto Composition Viewer by ItemId (including repeated drops)
        var surfaceSize = new Size(480, 270);
        Assert.True(viewer.CanDropProjectItemById(imgItem.ItemId));
        Assert.True(viewer.CanDropProjectItemById(vidItem.ItemId));

        var imgLayer1 = viewer.DropProjectItemByIdAtSurfacePoint(imgItem.ItemId, new Point(120, 90), surfaceSize);
        var vidLayer1 = viewer.DropProjectItemByIdAtSurfacePoint(vidItem.ItemId, new Point(240, 135), surfaceSize);
        var vidLayer2 = viewer.DropProjectItemByIdAtSurfacePoint(vidItem.ItemId, new Point(360, 180), surfaceSize);

        Assert.NotNull(imgLayer1);
        Assert.NotNull(vidLayer1);
        Assert.NotNull(vidLayer2);
        Assert.Equal(LayerType.Image, imgLayer1!.LayerType);
        Assert.Equal(LayerType.Video, vidLayer1!.LayerType);
        Assert.Equal(LayerType.Video, vidLayer2!.LayerType);
        Assert.Equal(vidItem.MediaAssetId, vidLayer1.MediaAssetId);
        Assert.Equal(vidItem.MediaAssetId, vidLayer2.MediaAssetId);
        Assert.NotEqual(vidLayer1.LayerId, vidLayer2.LayerId);
        Assert.NotNull(session.CurrentProject.FindMediaAsset(vidLayer1.MediaAssetId!.Value));

        // 3. Audio item is rejected cleanly on Composition Viewer and accepted on Timeline with waveform
        Assert.False(viewer.CanDropProjectItemById(audItem.ItemId));
        Assert.Null(viewer.DropProjectItemByIdAtSurfacePoint(audItem.ItemId, new Point(240, 135), surfaceSize));
        Assert.True(timeline.CanDropProjectItemByIdToTimeline(audItem.ItemId));
        var audLayer = timeline.DropProjectItemByIdToTimeline(audItem.ItemId);
        Assert.NotNull(audLayer);
        Assert.Equal(LayerType.Audio, audLayer!.LayerType);
        Assert.True(timeline.Layers.First(l => l.LayerId == audLayer.LayerId).HasWaveform);

        // 4. Invalid / missing media and unknown GUIDs are safely rejected without throwing
        Assert.False(viewer.CanDropProjectItemById(Guid.Empty));
        Assert.False(viewer.CanDropProjectItemById(Guid.NewGuid()));
        Assert.Null(viewer.DropProjectItemByIdAtSurfacePoint(Guid.NewGuid(), new Point(100, 100), surfaceSize));
        Assert.Null(timeline.DropProjectItemByIdToTimeline(Guid.NewGuid()));

        frameDecoder.EvictAsset(imgItem.MediaAssetId!.Value);
        File.Delete(imgPath);
        session.RefreshMediaStates();
        Assert.False(viewer.CanDropProjectItemById(imgItem.ItemId));
        Assert.Null(viewer.DropProjectItemByIdAtSurfacePoint(imgItem.ItemId, new Point(100, 100), surfaceSize));
    }

    [Fact]
    public async Task PlaybackService_WallClockTimestampAccuracyAndRepeatedPlayStopPauseResumeCycles()
    {
        var audioSpy = new RecordingAudioPlaybackEngine();
        using var playback = new PlaybackService(audioSpy);
        playback.Configure(30.0, TimeSpan.FromSeconds(5.0));
        playback.IsLooping = true;

        // Cycle 1: Play from frame 0 -> advances smoothly according to wall-clock time
        playback.Play();
        Assert.True(playback.IsPlaying);
        await Task.Delay(350);

        playback.Pause();
        Assert.False(playback.IsPlaying);
        var pausedFrame = playback.CurrentFrame;
        Assert.InRange(pausedFrame, 4, 22);

        // Frozen while paused
        await Task.Delay(120);
        Assert.Equal(pausedFrame, playback.CurrentFrame);

        // Resume continues from exact paused frame
        playback.Play();
        await Task.Delay(250);
        playback.Pause();
        Assert.True(playback.CurrentFrame > pausedFrame, $"Expected resume to advance past {pausedFrame}, got {playback.CurrentFrame}.");

        // Stop resets cleanly to frame 0
        playback.Stop();
        Assert.False(playback.IsPlaying);
        Assert.Equal(0, playback.CurrentFrame);

        // Cycle 2: Seek while playing + repeated restart without recreating PlaybackService
        playback.Play();
        await Task.Delay(120);
        playback.SeekToFrame(60);
        Assert.True(playback.CurrentFrame >= 60);
        await Task.Delay(150);
        Assert.True(playback.CurrentFrame > 60);
        playback.Stop();
        Assert.Equal(0, playback.CurrentFrame);
    }

    [Fact]
    public async Task MediaFrameDecoder_AsyncPrefetchBuffersAheadDropsStaleTargetsAndBoundsMemory()
    {
        var (session, _, _, frameDecoder, _, _) = CreateMediaEnvironment();
        using var _ = frameDecoder;

        // 30fps, 2.0s (60 frames) color-stepped video: 0..19 Red, 20..39 Green, 40..59 Blue
        var videoPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "prefetch60.mp4", 320, 180, fps: 30, totalFrames: 60);
        await session.ImportMediaAsync([videoPath]);
        var asset = session.CurrentProject.FindMediaAssetByPath(videoPath)!;

        // Request background prefetch for frame 0 with look-ahead of 10 frames (non-blocking)
        frameDecoder.RequestPrefetch(asset, compositionFrame: 0, compositionFps: 30.0, prefetchFramesAhead: 10);

        // Wait up to 3 seconds for background worker to populate the look-ahead window
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline &&
               frameDecoder.TryGetCachedFrame(asset, 10, 30.0) is null)
        {
            await Task.Delay(25);
        }

        // Current frame and look-ahead frames must now be cached for O(1) UI lookup
        var f0 = frameDecoder.TryGetCachedFrame(asset, 0, 30.0);
        var f5 = frameDecoder.TryGetCachedFrame(asset, 5, 30.0);
        var f10 = frameDecoder.TryGetCachedFrame(asset, 10, 30.0);
        Assert.NotNull(f0);
        Assert.NotNull(f5);
        Assert.NotNull(f10);

        var (r0, g0, b0) = SampleCenterRgb(f0!);
        Assert.True(r0 > 150 && r0 > g0 + 50 && r0 > b0 + 50);

        // Jump playhead forward to frame 45 (Blue) — worker must jump straight to 45..50 and skip stale frames 20..35
        frameDecoder.RequestPrefetch(asset, compositionFrame: 45, compositionFps: 30.0, prefetchFramesAhead: 5);

        deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline &&
               frameDecoder.TryGetCachedFrame(asset, 45, 30.0) is null)
        {
            await Task.Delay(25);
        }

        var f45 = frameDecoder.TryGetCachedFrame(asset, 45, 30.0);
        Assert.NotNull(f45);
        var (r45, g45, b45) = SampleCenterRgb(f45!);
        Assert.True(b45 > 150 && b45 > r45 + 50 && b45 > g45 + 50, $"Expected Blue at frame 45, got RGB({r45},{g45},{b45})");

        // Stale intermediate frames between 15 and 40 were skipped gracefully
        Assert.Null(frameDecoder.TryGetCachedFrame(asset, 25, 30.0));

        // Cache memory remains strictly bounded and EvictAsset releases all buffered frames cleanly
        Assert.InRange(frameDecoder.CachedFrameCount, 1, 96);
        Assert.InRange(frameDecoder.CachedBytes, 1, 160L * 1024 * 1024);

        frameDecoder.EvictAsset(asset.AssetId);
        Assert.Equal(0, frameDecoder.CachedFrameCount);
        Assert.Equal(0, frameDecoder.CachedBytes);
    }

    [Fact]
    public async Task MediaLibrary_EmptyStateImportFilteringGridListMultiSelectDeleteAndComps_WorkEndToEnd()
    {
        var (session, _, _, frameDecoder, _, _) = CreateMediaEnvironment();
        using var _ = frameDecoder;

        var status = new StudioStatusService();
        var pngPath = TestMediaGenerator.CreatePng(_tempDir, "poster.png", 160, 90, SKColors.DodgerBlue);
        var mp4Path = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "clip.mp4", 128, 72, 15, 15);
        var wavPath = TestMediaGenerator.CreateWav(_tempDir, "music.wav", 44100, 1, 0.6);

        var panelVm = new ProjectPanelViewModel(
            session,
            status,
            new StubCompDialogService(),
            new StubImportDialogService([pngPath, mp4Path, wavPath]));

        // 1. Fresh project starts in Media Library empty state (0 imported media)
        Assert.True(panelVm.IsAllMediaSelected);
        Assert.True(panelVm.ShowEmptyMediaState);
        Assert.False(panelVm.ShowCompactImportControls);
        Assert.Equal("0 items", panelVm.HeaderCountLabel);
        Assert.Equal("Add Media", panelVm.EmptyStateHeading);
        Assert.Equal("Drag and drop your media files here", panelVm.EmptyStateInstruction);
        Assert.Equal("Images, Videos and Audio", panelVm.EmptyStateFormats);
        Assert.Single(panelVm.CompositionItems);
        Assert.True(panelVm.CompositionItems[0].IsActiveComposition);

        // 2. Import Media via button command -> empty state disappears, thumbnails populate in Grid View
        await panelVm.ImportMediaCommand.ExecuteAsync(null);
        Assert.False(panelVm.ShowEmptyMediaState);
        Assert.True(panelVm.ShowCompactImportControls);
        Assert.True(panelVm.ShowMediaGrid);
        Assert.False(panelVm.ShowMediaList);
        Assert.Equal(3, panelVm.MediaItems.Count);
        Assert.Equal("3 items", panelVm.HeaderCountLabel);

        // 3. Filter categories (Videos, Images, Audio, Comps, All Media)
        panelVm.SelectCategoryCommand.Execute(ProjectPanelViewModel.CategoryVideos);
        Assert.Single(panelVm.MediaItems);
        Assert.True(panelVm.MediaItems[0].IsVideo);

        panelVm.SelectCategoryCommand.Execute(ProjectPanelViewModel.CategoryImages);
        Assert.Single(panelVm.MediaItems);
        Assert.True(panelVm.MediaItems[0].IsImage);

        panelVm.SelectCategoryCommand.Execute(ProjectPanelViewModel.CategoryAudio);
        Assert.Single(panelVm.MediaItems);
        Assert.True(panelVm.MediaItems[0].IsAudio);

        panelVm.SelectCategoryCommand.Execute(ProjectPanelViewModel.CategoryCompositions);
        Assert.True(panelVm.IsCompsSelected);
        Assert.Single(panelVm.CompositionItems);
        Assert.NotEmpty(panelVm.GeneratedAssetItems);

        panelVm.SelectCategoryCommand.Execute(ProjectPanelViewModel.CategoryAllMedia);
        Assert.Equal(3, panelVm.MediaItems.Count);

        // 4. Switch between Grid View and List View
        panelVm.SetListViewCommand.Execute(null);
        Assert.True(panelVm.ShowMediaList);
        Assert.False(panelVm.ShowMediaGrid);

        panelVm.SetGridViewCommand.Execute(null);
        Assert.True(panelVm.ShowMediaGrid);
        Assert.False(panelVm.ShowMediaList);

        // 5. Add imported media directly to active composition
        var initialLayers = session.ActiveComposition!.Layers.Count;
        panelVm.AddItemToActiveCompositionCommand.Execute(panelVm.MediaItems[0]);
        Assert.Equal(initialLayers + 1, session.ActiveComposition.Layers.Count);

        // 6. Multi-select and batch delete all 3 media items -> returns cleanly to Empty State
        panelVm.UpdateSelectedMediaItems(panelVm.MediaItems.ToList());
        Assert.Equal(3, panelVm.SelectedMediaCount);
        panelVm.RemoveSelectedItemsCommand.Execute(null);
        Assert.Empty(panelVm.MediaItems);
        Assert.True(panelVm.ShowEmptyMediaState);
        Assert.Equal("0 items", panelVm.HeaderCountLabel);
    }

    [Fact]
    public async Task Phase85_ClosingProjectAndSqliteCache_ReleaseAllFFmpegAndDatabaseFileLocks()
    {
        var (session, _, _, frameDecoder, _, _) = CreateMediaEnvironment();
        using var _ = frameDecoder;

        var videoPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "lock_check.mp4", 160, 96, fps: 24, totalFrames: 24);
        await session.ImportMediaAsync([videoPath]);
        var asset = session.CurrentProject.FindMediaAssetByPath(videoPath)!;
        session.AddMediaLayer(asset.AssetId, 640, 360);

        // Open persistent FFmpeg decoder session & prefetch worker
        var decoded = await frameDecoder.DecodeFrameAsync(asset, 0, 24.0);
        Assert.NotNull(decoded);
        frameDecoder.RequestPrefetch(asset, 0, 24.0, prefetchFramesAhead: 4);
        await Task.Delay(80);
        Assert.True(frameDecoder.CachedFrameCount > 0);

        // Creating a new project MUST clear frameDecoder cache, stop workers, and close native FFmpeg file handles
        session.CreateNewProject("Clean Slate");
        Assert.Equal(0, frameDecoder.CachedFrameCount);

        // Verify zero lingering OS file locks on both the video file and the SQLite metadata DB file
        File.Delete(videoPath);
        Assert.False(File.Exists(videoPath));

        File.Delete(_dbPath);
        Assert.False(File.Exists(_dbPath));
    }

    private static (byte R, byte G, byte B) SampleCenterRgb(DecodedFrameData frame)
    {
        int cx = frame.Width / 2;
        int cy = frame.Height / 2;
        int idx = ((cy * frame.Width) + cx) * 4;
        byte b = frame.BgraPixels[idx + 0];
        byte g = frame.BgraPixels[idx + 1];
        byte r = frame.BgraPixels[idx + 2];
        return (r, g, b);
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
            // Ignore transient temp directory cleanup locks
        }
    }
}
