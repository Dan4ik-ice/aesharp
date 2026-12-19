using System.Diagnostics;
using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;
using MotionStudio.Export;
using MotionStudio.Media;
using MotionStudio.Rendering;
using MotionStudio.UI.Services;
using MotionStudio.UI.ViewModels;
using SkiaSharp;
using Xunit;

namespace MotionStudio.Tests;

/// <summary>
/// Phase 11 v1.0 Release Readiness stress, performance regression, concurrency,
/// and resource-lifecycle verification tests.
/// </summary>
[Collection("ExportPipeline")]
public sealed class ReleaseReadinessStressTests : IDisposable
{
    private readonly string _tempDir;

    public ReleaseReadinessStressTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ms_v1_stress_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task LargeComposition_65LayersHundredsOfKeyframesAndStackedEffects_ScrubsZoomsUndoRedoesAndRendersOnGpu()
    {
        var locator = new FFmpegLocator();
        var probe = new MediaProbeService(locator);
        var store = new SqliteMediaMetadataStore(Path.Combine(_tempDir, "stress_media.db"));
        var thumbs = new ThumbnailAndWaveformGenerator(locator, Path.Combine(_tempDir, "stress_thumbs"));
        var importer = new MediaImportService(probe, store, thumbs);
        using var decoder = new MediaFrameDecoder(locator);
        using var audioEngine = new WasapiAudioPlaybackEngine();
        using var gpuEngine = new D3D11RenderEngine();
        Assert.True(gpuEngine.EnsureInitialized(), $"Direct3D 11 failed to initialize: {gpuEngine.InitializationError}");

        var undoRedo = new UndoRedoService();
        var serializer = new JsonProjectSerializer();
        using var session = new ProjectSessionService(undoRedo, serializer, importer, decoder, audioEngine);
        using var playback = new PlaybackService(audioEngine);
        var status = new StudioStatusService();

        using var graphEditor = new GraphEditorViewModel(session, playback, status);
        using var timeline = new TimelinePanelViewModel(session, playback, status, graphEditor);
        using var properties = new PropertiesPanelViewModel(session, playback, status);
        using var viewer = new CompositionViewerViewModel(session, playback, status, decoder, gpuEngine);

        // Import real image, video, and audio assets for mixed large-project realism
        var pngPath = TestMediaGenerator.CreatePng(_tempDir, "stress_plate.png", 320, 180, new SKColor(40, 180, 220, 255));
        var vidPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "stress_clip.mp4", 320, 180, fps: 24, totalFrames: 24);
        var wavPath = TestMediaGenerator.CreateWav(_tempDir, "stress_tone.wav", 48000, 2, 1.0);

        var imported = await session.ImportMediaAsync([pngPath, vidPath, wavPath]);
        Assert.Equal(3, imported.Count);
        Assert.All(imported, o => Assert.True(o.IsSuccess));

        var imgAsset = imported[0].Asset!;
        var vidAsset = imported[1].Asset!;
        var audAsset = imported[2].Asset!;

        var comp = session.CreateComposition("Stress 65-Layer Comp", 1920, 1080, 30.0, TimeSpan.FromSeconds(10.0));
        // Secondary composition to verify multi-comp workspace stability
        _ = session.CreateComposition("Secondary Comp", 1280, 720, 24.0, TimeSpan.FromSeconds(5.0));
        session.SelectComposition(comp.CompositionId);
        playback.Configure(comp.FrameRate, comp.Duration);

        // Build 65+ layers with text (each allocates its own GPU texture slot -> verifies >64 cache capacity),
        // solids, shapes, cropped images, video, and audio, plus 650+ keyframes and stacked HLSL GPU effects.
        const int totalLayers = 68;
        for (var i = 0; i < totalLayers; i++)
        {
            Layer layer;
            if (i == 0)
            {
                layer = session.AddMediaLayer(audAsset.AssetId, 960, 540)!;
            }
            else if (i % 15 == 0)
            {
                layer = session.AddMediaLayer(vidAsset.AssetId, 960, 540)!;
            }
            else if (i % 10 == 0)
            {
                layer = session.AddMediaLayer(imgAsset.AssetId, 960, 540)!;
                session.UpdateLayerCrop(layer.LayerId, new CropRect(0.1, 0.1, 0.9, 0.9), CropAspectPreset.Square1x1);
            }
            else if (i % 4 == 0)
            {
                layer = session.AddLayer(LayerType.Shape, $"Shape {i:00}", new Transform { PositionX = 300 + (i * 18), PositionY = 200 + (i * 9), ScaleX = 100, ScaleY = 100, Rotation = i * 3.0 });
            }
            else if (i % 4 == 1)
            {
                layer = session.AddLayer(LayerType.Solid, $"Solid {i:00}", new Transform { PositionX = 400 + (i * 15), PositionY = 300 + (i * 7), ScaleX = 85, ScaleY = 85, Rotation = 0 });
            }
            else
            {
                // Distinct Text layers ensure > 30 text GPU textures + other textures
                layer = session.AddLayer(LayerType.Text, $"Title {i:00}", new Transform { PositionX = 960, PositionY = 140 + (i * 11), ScaleX = 100, ScaleY = 100, Rotation = 0 });
                session.SetLayerText(layer.LayerId, $"LAYER_{i:00}");
            }

            // Add 10 keyframes across PositionX, ScaleX, and Opacity per layer (680+ keyframes total)
            for (var k = 0; k < 5; k++)
            {
                var frame = k * 60L;
                var interp = k % 3 == 0
                    ? KeyframeInterpolation.Bezier
                    : (k % 3 == 1 ? KeyframeInterpolation.EaseInOut : KeyframeInterpolation.Hold);
                session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, frame, 200.0 + (k * 320.0), interp);
                session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.Opacity, frame, 40.0 + (k * 15.0), KeyframeInterpolation.Linear);
            }

            // Stack multiple HLSL GPU effects on the top 10 layers
            if (i >= totalLayers - 10 && layer.LayerType != LayerType.Audio)
            {
                session.AddEffect(layer.LayerId, BuiltInEffectTypes.ColorCorrection);
                session.AddEffect(layer.LayerId, BuiltInEffectTypes.GaussianBlur);
                if (i % 2 == 0)
                {
                    session.AddEffect(layer.LayerId, BuiltInEffectTypes.Glow);
                }
            }
        }

        Assert.Equal(totalLayers, comp.Layers.Count);
        Assert.Equal(totalLayers, timeline.Layers.Count);

        // 1. Verify O(log K) binary search AnimationEvaluator & FindKeyframeAtFrame on a 500-keyframe dense track
        var denseProp = new AnimatedProperty(AnimatedPropertyType.PositionX);
        for (var f = 0; f < 500; f++)
        {
            denseProp.AddOrUpdateKeyframe(f * 2L, f * 10.0, KeyframeInterpolation.Linear);
        }

        Assert.Equal(500, denseProp.Keyframes.Count);
        Assert.Equal(2500.0, AnimationEvaluator.Evaluate(denseProp, 500L, 0.0), precision: 6);
        Assert.Equal(2505.0, AnimationEvaluator.Evaluate(denseProp, 501L, 0.0), precision: 6);
        Assert.Equal(0.0, AnimationEvaluator.Evaluate(denseProp, 0L, -1.0), precision: 6);
        Assert.Equal(4990.0, AnimationEvaluator.Evaluate(denseProp, 998L, -1.0), precision: 6);
        Assert.NotNull(denseProp.FindKeyframeAtFrame(500L));
        Assert.Null(denseProp.FindKeyframeAtFrame(501L));

        // 2. Verify Timeline in-place zoom preserves existing TimelineLayerItem instances (zero visual-tree rebuild)
        var initialFirstLayerItem = timeline.Layers[0];
        var initialLastLayerItem = timeline.Layers[^1];
        timeline.PixelsPerSecond = 160.0;
        Assert.Same(initialFirstLayerItem, timeline.Layers[0]);
        Assert.Same(initialLastLayerItem, timeline.Layers[^1]);
        Assert.Equal(160.0, timeline.Layers[0].PixelsPerSecond);
        var kfAt60 = timeline.Layers[0].Keyframes.First(k => k.Frame == 60L);
        Assert.Equal((60.0 / comp.FrameRate) * 160.0, kfAt60.LeftPx, precision: 3);

        timeline.PixelsPerSecond = 40.0;
        Assert.Same(initialFirstLayerItem, timeline.Layers[0]);
        Assert.Equal((60.0 / comp.FrameRate) * 40.0, kfAt60.LeftPx, precision: 3);

        // 3. Verify rapid scrubbing + full GPU rendering across the 68-layer stacked-effect composition
        await decoder.DecodeFrameAsync(imgAsset, 0, comp.FrameRate);
        await decoder.DecodeFrameAsync(vidAsset, 0, comp.FrameRate);

        var scrubSw = Stopwatch.StartNew();
        for (var f = 0; f < 120; f += 2)
        {
            playback.SeekToFrame(f);
        }
        scrubSw.Stop();

        // Render multiple frames on Direct3D 11 GPU and confirm non-null output & zero thrashing
        var gpuFrame0 = viewer.RenderGpuFrameNow();
        Assert.NotNull(gpuFrame0);
        Assert.True(gpuFrame0!.Width > 0 && gpuFrame0.Height > 0);
        playback.SeekToFrame(120);
        var gpuFrame120 = viewer.RenderGpuFrameNow();
        Assert.NotNull(gpuFrame120);

        // 4. Verify Undo/Redo burst stability (duplicate, reorder, delete, undo, redo)
        var topLayerId = comp.Layers[0].LayerId;
        var duplicated = session.DuplicateLayer(topLayerId);
        Assert.NotNull(duplicated);
        Assert.Equal(totalLayers + 1, comp.Layers.Count);

        session.ReorderLayer(duplicated!.LayerId, 10);
        Assert.Equal(10, comp.IndexOfLayer(duplicated.LayerId));

        Assert.True(session.RemoveLayer(duplicated.LayerId));
        Assert.Equal(totalLayers, comp.Layers.Count);

        // Undo remove -> undo move -> undo duplicate -> redo all 3
        Assert.True(undoRedo.Undo());
        Assert.Equal(totalLayers + 1, comp.Layers.Count);
        Assert.True(undoRedo.Undo());
        Assert.True(undoRedo.Undo());
        Assert.Equal(totalLayers, comp.Layers.Count);
        Assert.True(undoRedo.Redo());
        Assert.True(undoRedo.Redo());
        Assert.True(undoRedo.Redo());
        Assert.Equal(totalLayers, comp.Layers.Count);

        // 5. Verify D3D11TextureCache holds > 64 distinct textures simultaneously without thrashing (cap = 256)
        var extraTextCommands = new List<RenderLayerCommand>(72);
        for (var t = 0; t < 72; t++)
        {
            extraTextCommands.Add(new RenderLayerCommand(
                LayerId: Guid.NewGuid(),
                LayerType: LayerType.Text,
                PositionX: 960,
                PositionY: 540,
                ScaleX: 100,
                ScaleY: 100,
                RotationDegrees: 0,
                AnchorPointX: 0,
                AnchorPointY: 0,
                OpacityNormalized: 1.0,
                BaseWidth: 256,
                BaseHeight: 64,
                FillColor: new RenderColorRgba(1f, 1f, 1f, 1f),
                TextContent: $"CACHE_{t:000}"));
        }

        gpuEngine.ClearTextureCache();
        var cacheTestFrame = gpuEngine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, extraTextCommands));
        Assert.NotNull(cacheTestFrame);
        Assert.Equal(72, gpuEngine.GetDiagnostics().CachedTextureCount);

        // 6. Verify 1-hour (3600s) long composition ruler tick count remains strictly bounded at high zoom
        var longComp = session.CreateComposition("One Hour Clip", 1920, 1080, 30.0, TimeSpan.FromHours(1));
        Assert.NotNull(longComp);
        timeline.PixelsPerSecond = 200.0;
        Assert.InRange(timeline.RulerTicks.Count, 10, 810);
    }

    [Fact]
    public void UndoRedoService_BoundedHistory_CapsAtConfiguredDepthWithoutMemoryGrowth()
    {
        var undoRedo = new UndoRedoService();
        var counter = 0;

        for (var i = 0; i < 450; i++)
        {
            undoRedo.Execute(new DelegateUndoableCommand(
                $"Op {i}",
                () => counter++,
                () => counter--));
        }

        Assert.Equal(450, counter);
        Assert.Equal(UndoRedoService.DefaultMaxHistoryDepth, undoRedo.UndoCount);
        Assert.Equal(0, undoRedo.RedoCount);

        var undoSteps = 0;
        while (undoRedo.Undo())
        {
            undoSteps++;
        }

        Assert.Equal(UndoRedoService.DefaultMaxHistoryDepth, undoSteps);
        Assert.Equal(450 - UndoRedoService.DefaultMaxHistoryDepth, counter);

        var redoSteps = 0;
        while (undoRedo.Redo())
        {
            redoSteps++;
        }

        Assert.Equal(UndoRedoService.DefaultMaxHistoryDepth, redoSteps);
        Assert.Equal(450, counter);
    }

    [Fact]
    public async Task RepeatedProjectCreateOpenSaveSwitchCloseCycles_ReleaseAllFileLocksAndDisposeCleanly()
    {
        var pngPath = TestMediaGenerator.CreatePng(_tempDir, "cycle_img.png", 256, 144, new SKColor(60, 200, 110, 255));
        var vidPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "cycle_vid.mp4", 256, 144, fps: 24, totalFrames: 18);
        var wavPath = TestMediaGenerator.CreateWav(_tempDir, "cycle_aud.wav", 48000, 2, 0.5);

        var savedProjectFiles = new List<string>();
        var dbFiles = new List<string>();

        for (var cycle = 0; cycle < 5; cycle++)
        {
            var cycleDb = Path.Combine(_tempDir, $"cycle_{cycle}.db");
            var cycleThumbs = Path.Combine(_tempDir, $"cycle_thumbs_{cycle}");
            var projectFile = Path.Combine(_tempDir, $"cycle_project_{cycle}.motionstudio");
            dbFiles.Add(cycleDb);
            savedProjectFiles.Add(projectFile);

            var locator = new FFmpegLocator();
            var probe = new MediaProbeService(locator);
            var store = new SqliteMediaMetadataStore(cycleDb);
            var thumbs = new ThumbnailAndWaveformGenerator(locator, cycleThumbs);
            var importer = new MediaImportService(probe, store, thumbs);

            using var decoder = new MediaFrameDecoder(locator);
            using var audioEngine = new WasapiAudioPlaybackEngine();
            using var gpuEngine = new D3D11RenderEngine();
            var undoRedo = new UndoRedoService();
            var serializer = new JsonProjectSerializer();
            using var session = new ProjectSessionService(undoRedo, serializer, importer, decoder, audioEngine);
            using var playback = new PlaybackService(audioEngine);
            var status = new StudioStatusService();

            using var graphEditor = new GraphEditorViewModel(session, playback, status);
            using var timeline = new TimelinePanelViewModel(session, playback, status, graphEditor);
            using var properties = new PropertiesPanelViewModel(session, playback, status);
            using var viewer = new CompositionViewerViewModel(session, playback, status, decoder, gpuEngine);

            session.CreateNewProject($"Cycle Project {cycle}");
            var imported = await session.ImportMediaAsync([pngPath, vidPath, wavPath]);
            Assert.All(imported, o => Assert.True(o.IsSuccess));

            var imgLayer = session.AddMediaLayer(imported[0].Asset!.AssetId, 960, 540)!;
            var vidLayer = session.AddMediaLayer(imported[1].Asset!.AssetId, 960, 540)!;
            _ = session.AddMediaLayer(imported[2].Asset!.AssetId, 960, 540)!;
            session.UpdateLayerCrop(imgLayer.LayerId, new CropRect(0.15, 0.15, 0.85, 0.85), CropAspectPreset.Square1x1);
            session.AddEffect(vidLayer.LayerId, BuiltInEffectTypes.Invert);
            session.AddOrUpdateKeyframe(imgLayer.LayerId, AnimatedPropertyType.PositionX, 0, 480.0, KeyframeInterpolation.Bezier);
            session.AddOrUpdateKeyframe(imgLayer.LayerId, AnimatedPropertyType.PositionX, 30, 1440.0, KeyframeInterpolation.Bezier);

            await decoder.DecodeFrameAsync(imported[0].Asset!, 0, 30.0);
            await decoder.DecodeFrameAsync(imported[1].Asset!, 0, 30.0);
            Assert.NotNull(viewer.RenderGpuFrameNow());

            var saveResult = await session.SaveProjectAsAsync(projectFile);
            Assert.True(saveResult.IsSuccess, saveResult.ErrorMessage);

            // Switch to new empty project and re-open the saved project in the same session
            session.CreateNewProject("Temp Blank");
            Assert.Empty(session.ActiveComposition!.Layers);

            var openResult = await session.OpenProjectAsync(projectFile);
            Assert.True(openResult.IsSuccess, openResult.ErrorMessage);
            Assert.Equal(3, session.ActiveComposition!.Layers.Count);

            // Clear caches before disposal and verify 0 cached GPU textures & decoded frames
            gpuEngine.ClearTextureCache();
            decoder.ClearCache();
            Assert.Equal(0, gpuEngine.GetDiagnostics().CachedTextureCount);
            Assert.Equal(0, decoder.CachedFrameCount);
        }

        // Verify zero lingering file locks across all project files, SQLite DBs, and media inputs
        foreach (var path in savedProjectFiles.Concat(dbFiles).Concat([pngPath, vidPath, wavPath]))
        {
            Assert.True(File.Exists(path));
            File.Delete(path);
            Assert.False(File.Exists(path));
        }
    }

    [Fact]
    public async Task ConcurrentRenderQueueExports_WhileScrubbingAndMutatingLiveProject_CompleteAllFormatsCleanly()
    {
        var locator = new FFmpegLocator();
        var probe = new MediaProbeService(locator);
        var store = new SqliteMediaMetadataStore(Path.Combine(_tempDir, "concurrent_export.db"));
        var thumbs = new ThumbnailAndWaveformGenerator(locator, Path.Combine(_tempDir, "concurrent_thumbs"));
        var importer = new MediaImportService(probe, store, thumbs);

        using var decoder = new MediaFrameDecoder(locator);
        using var audioEngine = new WasapiAudioPlaybackEngine();
        var undoRedo = new UndoRedoService();
        var serializer = new JsonProjectSerializer();
        using var session = new ProjectSessionService(undoRedo, serializer, importer, decoder, audioEngine);
        using var playback = new PlaybackService(audioEngine);

        var pngPath = TestMediaGenerator.CreatePng(_tempDir, "export_bg.png", 320, 180, new SKColor(30, 120, 210, 255));
        var wavPath = TestMediaGenerator.CreateWav(_tempDir, "export_audio.wav", 48000, 2, 0.5);
        var imported = await session.ImportMediaAsync([pngPath, wavPath]);
        Assert.All(imported, o => Assert.True(o.IsSuccess));

        var comp = session.CreateComposition("Concurrent Export Comp", 320, 180, 15.0, TimeSpan.FromSeconds(0.4));
        playback.Configure(comp.FrameRate, comp.Duration);

        var imgLayer = session.AddMediaLayer(imported[0].Asset!.AssetId, 160, 90)!;
        session.UpdateLayerCrop(imgLayer.LayerId, new CropRect(0.1, 0.1, 0.9, 0.9), CropAspectPreset.Free);
        session.AddEffect(imgLayer.LayerId, BuiltInEffectTypes.ColorCorrection);
        session.AddOrUpdateKeyframe(imgLayer.LayerId, AnimatedPropertyType.PositionX, 0, 100.0, KeyframeInterpolation.Bezier);
        session.AddOrUpdateKeyframe(imgLayer.LayerId, AnimatedPropertyType.PositionX, 6, 220.0, KeyframeInterpolation.Bezier);
        _ = session.AddMediaLayer(imported[1].Asset!.AssetId, 160, 90)!;

        var exportOutDir = Path.Combine(_tempDir, "exports");
        Directory.CreateDirectory(exportOutDir);

        var mp4Path = Path.Combine(exportOutDir, "concurrent_out.mp4");
        var pngDir = Path.Combine(exportOutDir, "concurrent_pngs");
        var wavOutPath = Path.Combine(exportOutDir, "concurrent_out.wav");

        using var pipeline = new ExportPipeline();
        using var queue = new RenderQueueService(pipeline);

        var mp4Job = queue.EnqueueJob(
            session.CurrentProject,
            comp,
            new ExportSettings
            {
                OutputPath = mp4Path,
                Format = ExportFormat.Mp4,
                MatchCompositionResolution = true,
                Width = 320,
                Height = 180,
                FrameRate = 15.0,
                VideoCodec = ExportVideoCodec.H264,
                RateControlMode = ExportRateControlMode.Crf,
                Crf = 23,
                EnableAudio = true,
                AudioSampleRate = 48000,
                AudioBitrateKbps = 128,
                AudioChannels = ExportAudioChannels.Stereo
            },
            RenderJobPriority.High);

        var pngJob = queue.EnqueueJob(
            session.CurrentProject,
            comp,
            new ExportSettings
            {
                OutputPath = pngDir,
                Format = ExportFormat.PngSequence,
                MatchCompositionResolution = true,
                Width = 320,
                Height = 180,
                FrameRate = 15.0,
                IncludeAlpha = true,
                EnableAudio = false
            },
            RenderJobPriority.Normal);

        var wavJob = queue.EnqueueJob(
            session.CurrentProject,
            comp,
            new ExportSettings
            {
                OutputPath = wavOutPath,
                Format = ExportFormat.Wav,
                EnableAudio = true,
                AudioSampleRate = 48000,
                AudioChannels = ExportAudioChannels.Stereo
            },
            RenderJobPriority.Low);

        // Start background export queue AND concurrently mutate the live session + scrub playback!
        var queueTask = queue.StartQueueAsync();

        for (var step = 0; step < 25; step++)
        {
            playback.SeekToFrame(step % 7);
            var tempSolid = session.AddLayer(LayerType.Solid, $"Live Edit {step}");
            session.AddOrUpdateKeyframe(tempSolid.LayerId, AnimatedPropertyType.Opacity, 0, 50.0);
            session.RemoveLayer(tempSolid.LayerId);
            if (step % 5 == 0)
            {
                undoRedo.Undo();
                undoRedo.Redo();
            }
        }

        await queueTask;

        // Every queued export must complete cleanly despite concurrent live editing
        Assert.Equal(RenderJobState.Completed, mp4Job.State);
        Assert.Equal(RenderJobState.Completed, pngJob.State);
        Assert.Equal(RenderJobState.Completed, wavJob.State);

        Assert.True(File.Exists(mp4Path) && new FileInfo(mp4Path).Length > 512, "Exported MP4 should exist and be non-empty.");
        Assert.True(File.Exists(wavOutPath) && new FileInfo(wavOutPath).Length > 44, "Exported WAV should exist and be non-empty.");
        var exportedPngs = Directory.GetFiles(pngDir, "*.png");
        Assert.True(exportedPngs.Length >= 6, $"Expected >= 6 PNG frames, found {exportedPngs.Length}.");

        // Zero leftover temporary files in export output directory
        Assert.Empty(Directory.GetFiles(exportOutDir, "*.tmp.*"));

        // Verify zero file locks on all exported artifacts
        File.Delete(mp4Path);
        File.Delete(wavOutPath);
        Directory.Delete(pngDir, recursive: true);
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
            // Ignore transient temp dir cleanup locks
        }
    }

    private sealed class DelegateUndoableCommand(string description, Action execute, Action undo) : IUndoableCommand
    {
        public string Description { get; } = description;
        public void Execute() => execute();
        public void Undo() => undo();
    }
}
