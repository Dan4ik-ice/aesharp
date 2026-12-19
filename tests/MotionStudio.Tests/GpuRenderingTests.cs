using System.Runtime.InteropServices;
using Avalonia;
using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Media;
using MotionStudio.Rendering;
using MotionStudio.UI.Services;
using MotionStudio.UI.ViewModels;
using SkiaSharp;
using Xunit;

namespace MotionStudio.Tests;

public sealed class GpuRenderingTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ms_gpu_tests_{Guid.NewGuid():N}");

    public GpuRenderingTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    private sealed class FailingRenderEngineStub : IRenderEngine
    {
        public string BackendName => "Simulated Failed GPU";
        public bool IsGpuAvailable => false;
        public string AdapterName => "None";
        public string? InitializationError => "Simulated Direct3D device creation failure";
        public event EventHandler<GpuRenderedFrame>? FrameRendered { add { } remove { } }
        public bool EnsureInitialized() => false;
        public void Resize(int width, int height) { }
        public bool AttachSwapChain(nint hwnd, int width, int height) => false;
        public void DetachSwapChain() { }
        public void RequestRender(RenderSceneSnapshot scene) { }
        public GpuRenderedFrame? RenderFrame(RenderSceneSnapshot scene) => null;
        public void EvictTexture(Guid keyId) { }
        public void ClearTextureCache() { }
        public GpuRenderDiagnostics GetDiagnostics() => new(false, false, BackendName, AdapterName, 0, 0, 0, 0, 0, InitializationError);
        public void Dispose() { }
    }

    [Fact]
    public void GpuRenderer_InitializesDirect3D11AndReportsAdapter()
    {
        using var engine = new D3D11RenderEngine();

        Assert.True(engine.EnsureInitialized(), $"Direct3D 11 failed to initialize: {engine.InitializationError}");
        Assert.True(engine.IsGpuAvailable);
        Assert.False(string.IsNullOrWhiteSpace(engine.AdapterName));
        Assert.Null(engine.InitializationError);

        var diag = engine.GetDiagnostics();
        Assert.True(diag.IsInitialized);
        Assert.Contains("Direct3D 11", diag.BackendName);
    }

    [Fact]
    public async Task GpuRenderer_RendersSolidImageVideoAndTextLayersAccurately()
    {
        using var engine = new D3D11RenderEngine();
        Assert.True(engine.EnsureInitialized());

        var locator = new FFmpegLocator();
        var probe = new MediaProbeService(locator);
        var store = new SqliteMediaMetadataStore(Path.Combine(_tempDir, "gpu_media.db"));
        var thumbs = new ThumbnailAndWaveformGenerator(locator, Path.Combine(_tempDir, "thumbs"));
        var importer = new MediaImportService(probe, store, thumbs);
        using var decoder = new MediaFrameDecoder(locator);

        var project = Project.CreateDefault();

        // 1. Solid layer (pure red)
        var solidLayer = new RenderLayerCommand(
            LayerId: Guid.NewGuid(),
            LayerType: LayerType.Solid,
            PositionX: 960,
            PositionY: 540,
            ScaleX: 100,
            ScaleY: 100,
            RotationDegrees: 0,
            AnchorPointX: 0,
            AnchorPointY: 0,
            OpacityNormalized: 1.0,
            BaseWidth: 800,
            BaseHeight: 450,
            FillColor: new RenderColorRgba(1f, 0.08f, 0.08f, 1f));

        var solidFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [solidLayer]));
        Assert.NotNull(solidFrame);
        var (sr, sg, sb, sa) = SamplePixel(solidFrame!, 240, 135);
        Assert.True(sr > 220 && sg < 45 && sb < 45 && sa == 255, $"Expected red solid center, got RGBA({sr},{sg},{sb},{sa})");
        var (bgr, bgg, bgb, _) = SamplePixel(solidFrame!, 10, 10);
        Assert.True(bgr < 60 && bgg < 60 && bgb < 60, $"Expected dark background at corner, got RGB({bgr},{bgg},{bgb})");

        // 2. Image layer (pure green PNG)
        var pngPath = TestMediaGenerator.CreatePng(_tempDir, "gpu_green.png", 320, 180, new SKColor(20, 235, 30, 255));
        var imgOutcome = await importer.ImportAsync(project, pngPath);
        Assert.True(imgOutcome.IsSuccess);
        var imgAsset = imgOutcome.Asset!;
        var imgDecoded = await decoder.DecodeFrameAsync(imgAsset, 0, 30.0);
        Assert.NotNull(imgDecoded);

        var imgLayer = new RenderLayerCommand(
            LayerId: Guid.NewGuid(),
            LayerType: LayerType.Image,
            PositionX: 960,
            PositionY: 540,
            ScaleX: 100,
            ScaleY: 100,
            RotationDegrees: 0,
            AnchorPointX: 0,
            AnchorPointY: 0,
            OpacityNormalized: 1.0,
            BaseWidth: 640,
            BaseHeight: 360,
            FillColor: new RenderColorRgba(1, 1, 1, 1),
            PixelFrame: imgDecoded,
            TextureKeyId: imgAsset.AssetId);

        var imgRendered = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [imgLayer]));
        Assert.NotNull(imgRendered);
        var (ir, ig, ib, _) = SamplePixel(imgRendered!, 240, 135);
        Assert.True(ig > 200 && ir < 60 && ib < 60, $"Expected green image on GPU, got RGB({ir},{ig},{ib})");
        Assert.Equal(1, engine.GetDiagnostics().CachedTextureCount);

        // 3. Video layer (frame 0 = Red, frame 20 = Blue — reuses SAME GPU texture slot!)
        var vidPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "gpu_vid.mp4", 320, 180, fps: 24, totalFrames: 24);
        var vidOutcome = await importer.ImportAsync(project, vidPath);
        Assert.True(vidOutcome.IsSuccess);
        var vidAsset = vidOutcome.Asset!;

        var vidFrame0 = await decoder.DecodeFrameAsync(vidAsset, 0, 24.0);
        var vidFrame20 = await decoder.DecodeFrameAsync(vidAsset, 20, 24.0);
        Assert.NotNull(vidFrame0);
        Assert.NotNull(vidFrame20);

        var vidLayer0 = new RenderLayerCommand(
            LayerId: Guid.NewGuid(),
            LayerType: LayerType.Video,
            PositionX: 960,
            PositionY: 540,
            ScaleX: 100,
            ScaleY: 100,
            RotationDegrees: 0,
            AnchorPointX: 0,
            AnchorPointY: 0,
            OpacityNormalized: 1.0,
            BaseWidth: 960,
            BaseHeight: 540,
            FillColor: new RenderColorRgba(1, 1, 1, 1),
            PixelFrame: vidFrame0,
            TextureKeyId: vidAsset.AssetId);

        var gpuVid0 = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [vidLayer0]));
        Assert.NotNull(gpuVid0);
        var (vr0, vg0, vb0, _) = SamplePixel(gpuVid0!, 240, 135);
        Assert.True(vr0 > 150 && vr0 > vg0 + 50 && vr0 > vb0 + 50, $"Expected Red video frame 0, got RGB({vr0},{vg0},{vb0})");

        var texturesAfterVid0 = engine.GetDiagnostics().CachedTextureCount;
        var gpuVid20 = engine.RenderFrame(new RenderSceneSnapshot(
            1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [vidLayer0 with { PixelFrame = vidFrame20 }]));
        Assert.NotNull(gpuVid20);
        var (vr20, vg20, vb20, _) = SamplePixel(gpuVid20!, 240, 135);
        Assert.True(vb20 > 150 && vb20 > vr20 + 50 && vb20 > vg20 + 50, $"Expected Blue video frame 20, got RGB({vr20},{vg20},{vb20})");
        Assert.Equal(texturesAfterVid0, engine.GetDiagnostics().CachedTextureCount); // Texture reused via WriteDiscard!

        // 4. Text layer (white bold glyphs over dark matte)
        var textLayer = new RenderLayerCommand(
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
            BaseWidth: 800,
            BaseHeight: 200,
            FillColor: new RenderColorRgba(1, 1, 1, 1),
            TextContent: "MMMMM");

        var gpuText = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [textLayer]));
        Assert.NotNull(gpuText);
        var brightPixels = CountBrightPixelsInRegion(gpuText!, 140, 105, 200, 60, luminanceThreshold: 180);
        Assert.True(brightPixels > 40, $"Expected visible rasterized text pixels on GPU, found {brightPixels}.");
    }

    [Fact]
    public void GpuRenderer_AppliesPositionScaleRotationAndAlphaBlendingOpacity()
    {
        using var engine = new D3D11RenderEngine();
        Assert.True(engine.EnsureInitialized());

        // 1. Position test: left vs right half of 1920x1080 rendered at 480x270
        var leftSolid = new RenderLayerCommand(
            Guid.NewGuid(), LayerType.Solid,
            PositionX: 480, PositionY: 540, ScaleX: 100, ScaleY: 100, RotationDegrees: 0,
            AnchorPointX: 0, AnchorPointY: 0, OpacityNormalized: 1.0,
            BaseWidth: 400, BaseHeight: 400, FillColor: new RenderColorRgba(1f, 0f, 0f, 1f));

        var leftFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [leftSolid]))!;
        Assert.True(SamplePixel(leftFrame, 120, 135).R > 220);
        Assert.True(SamplePixel(leftFrame, 360, 135).R < 60);

        var rightFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [leftSolid with { PositionX = 1440 }]))!;
        Assert.True(SamplePixel(rightFrame, 120, 135).R < 60);
        Assert.True(SamplePixel(rightFrame, 360, 135).R > 220);

        // 2. Scale test: 50% vs 200%
        var smallSolid = leftSolid with { PositionX = 960, PositionY = 540, ScaleX = 50, ScaleY = 50, BaseWidth = 400, BaseHeight = 400 };
        var smallFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [smallSolid]))!;
        Assert.True(SamplePixel(smallFrame, 240, 135).R > 220);
        Assert.True(SamplePixel(smallFrame, 310, 135).R < 60); // Outside 50% (radius = 25px)

        var largeFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [smallSolid with { ScaleX = 200, ScaleY = 200 }]))!;
        Assert.True(SamplePixel(largeFrame, 310, 135).R > 220); // Inside 200% (radius = 100px)

        // 3. Rotation test: horizontal bar 800x100 rotated 90 degrees becomes vertical 100x800
        var bar = new RenderLayerCommand(
            Guid.NewGuid(), LayerType.Solid,
            PositionX: 960, PositionY: 540, ScaleX: 100, ScaleY: 100, RotationDegrees: 0,
            AnchorPointX: 0, AnchorPointY: 0, OpacityNormalized: 1.0,
            BaseWidth: 800, BaseHeight: 100, FillColor: new RenderColorRgba(0f, 0f, 1f, 1f));

        var horizFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [bar]))!;
        Assert.True(SamplePixel(horizFrame, 320, 135).B > 220); // Far right covered
        Assert.True(SamplePixel(horizFrame, 240, 60).B < 60);   // Above center empty

        var vertFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [bar with { RotationDegrees = 90 }]))!;
        Assert.True(SamplePixel(vertFrame, 320, 135).B < 60);   // Far right empty after 90 deg rotation
        Assert.True(SamplePixel(vertFrame, 240, 60).B > 220);   // Above center covered after 90 deg rotation

        // 4. Opacity & premultiplied alpha blending: 50% Green over 100% Red => R~127, G~127, B~0
        var redBase = new RenderLayerCommand(
            Guid.NewGuid(), LayerType.Solid,
            960, 540, 100, 100, 0, 0, 0, 1.0, 900, 600, new RenderColorRgba(1f, 0f, 0f, 1f));
        var halfGreenTop = new RenderLayerCommand(
            Guid.NewGuid(), LayerType.Solid,
            960, 540, 100, 100, 0, 0, 0, 0.5, 900, 600, new RenderColorRgba(0f, 1f, 0f, 1f));

        var blended = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [redBase, halfGreenTop]))!;
        var (br, bg, bb, ba) = SamplePixel(blended, 240, 135);
        Assert.InRange(br, 115, 140);
        Assert.InRange(bg, 115, 140);
        Assert.True(bb < 15 && ba == 255, $"Expected blended yellow-olive RGBA(~127,~127,0,255), got RGBA({br},{bg},{bb},{ba})");
    }

    [Fact]
    public void GpuRenderer_RespectsMultiLayerOrderingVisibilityAndPlaybackAnimation()
    {
        var undoRedo = new UndoRedoService();
        var serializer = new JsonProjectSerializer();
        var session = new ProjectSessionService(undoRedo, serializer);
        using var playback = new PlaybackService();
        var status = new StudioStatusService();
        using var gpuEngine = new D3D11RenderEngine();

        var comp = session.CreateComposition("GPU Multi-Layer Comp", 1920, 1080, 30.0, TimeSpan.FromSeconds(3.0));
        playback.Configure(comp.FrameRate, comp.Duration);

        var viewer = new CompositionViewerViewModel(session, playback, status, frameDecoder: null, renderEngine: gpuEngine);
        Assert.True(viewer.IsGpuRenderingActive);

        // Add Blue bottom layer and Red top layer (AddLayer inserts at index 0 = top)
        var blueLayer = session.AddLayer(LayerType.Solid, "Blue Base", Transform.CreateDefault(1920, 1080), labelColorHex: "#0000FF");
        var redLayer = session.AddLayer(LayerType.Solid, "Red Top", Transform.CreateDefault(1920, 1080), labelColorHex: "#FF0000");

        Assert.All(viewer.ViewportLayers, item => Assert.True(item.IsGpuRendered));

        // 1. Red is on top -> center pixel is Red
        var frameTopRed = viewer.RenderGpuFrameNow()!;
        var (r1, _, b1, _) = SamplePixel(frameTopRed, frameTopRed.Width / 2, frameTopRed.Height / 2);
        Assert.True(r1 > 220 && b1 < 30, $"Expected Red on top, got R={r1}, B={b1}");

        // 2. Hide Red -> Blue becomes visible
        session.SetLayerVisibility(redLayer.LayerId, false);
        var frameRedHidden = viewer.RenderGpuFrameNow()!;
        var (r2, _, b2, _) = SamplePixel(frameRedHidden, frameRedHidden.Width / 2, frameRedHidden.Height / 2);
        Assert.True(b2 > 220 && r2 < 30, $"Expected Blue visible when Red hidden, got R={r2}, B={b2}");

        // 3. Unhide Red and animate Red PositionX from 384 (left) at frame 0 to 1536 (right) at frame 30
        session.SetLayerVisibility(redLayer.LayerId, true);
        session.AddOrUpdateKeyframe(redLayer.LayerId, AnimatedPropertyType.PositionX, 0, 384.0);
        session.AddOrUpdateKeyframe(redLayer.LayerId, AnimatedPropertyType.PositionX, 30, 1536.0);

        playback.SeekToFrame(0);
        var f0 = viewer.RenderGpuFrameNow()!;
        Assert.True(SamplePixel(f0, f0.Width / 5, f0.Height / 2).R > 220);

        playback.SeekToFrame(30);
        var f30 = viewer.RenderGpuFrameNow()!;
        Assert.True(SamplePixel(f30, (f30.Width * 4) / 5, f30.Height / 2).R > 220);

        // 4. Playback runs while GPU async rendering is active without errors
        playback.SeekToFrame(0);
        playback.Play();
        Thread.Sleep(220);
        playback.Pause();
        Assert.True(playback.CurrentFrame > 0);
        Assert.NotNull(viewer.LastGpuRenderedFrame);
    }

    [Fact]
    public void GpuRenderer_HandlesWindowResizingAndNativeWin32SwapChain()
    {
        using var engine = new D3D11RenderEngine();
        Assert.True(engine.EnsureInitialized());

        var solid = new RenderLayerCommand(
            Guid.NewGuid(), LayerType.Solid,
            960, 540, 100, 100, 0, 0, 0, 1.0, 600, 400, new RenderColorRgba(0.2f, 0.7f, 1.0f, 1.0f));

        // Dynamic target resizing across multiple viewport dimensions
        foreach (var (w, h) in new[] { (320, 180), (960, 540), (1280, 720), (480, 270) })
        {
            engine.Resize(w, h);
            var rendered = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, w, h, true, RenderColorChannel.Rgb, [solid]));
            Assert.NotNull(rendered);
            Assert.Equal(w, rendered!.Width);
            Assert.Equal(h, rendered.Height);
            Assert.Equal(w * h * 4, rendered.BgraPixels.Length);
            Assert.True(SamplePixel(rendered, w / 2, h / 2).B > 200);
        }

        // Real Win32 HWND + DXGI IDXGISwapChain1 attach, render, resize, and detach verification
        if (OperatingSystem.IsWindows())
        {
            nint hwnd = CreateWindowExW(
                0,
                "STATIC",
                "MotionStudioGpuSwapChainTest",
                0x00000000, // hidden non-visible window
                0, 0, 640, 360,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            Assert.NotEqual(IntPtr.Zero, hwnd);
            try
            {
                Assert.True(engine.AttachSwapChain(hwnd, 640, 360));
                var frame1 = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 640, 360, false, RenderColorChannel.Rgb, [solid]));
                Assert.NotNull(frame1);

                engine.Resize(800, 450);
                var frame2 = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 800, 450, false, RenderColorChannel.Rgb, [solid]));
                Assert.NotNull(frame2);
                Assert.Equal(800, frame2!.Width);
                Assert.Equal(450, frame2.Height);

                engine.DetachSwapChain();
            }
            finally
            {
                DestroyWindow(hwnd);
            }
        }
    }

    [Fact]
    public void GpuRenderer_DisposesCleanlyAndViewerFallsBackGracefullyWhenGpuUnavailable()
    {
        var engine = new D3D11RenderEngine();
        Assert.True(engine.EnsureInitialized());

        var textLayer = new RenderLayerCommand(
            Guid.NewGuid(), LayerType.Text,
            960, 540, 100, 100, 0, 0, 0, 1.0, 400, 120,
            new RenderColorRgba(1, 1, 1, 1), TextContent: "Cleanup");

        Assert.NotNull(engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [textLayer])));
        Assert.Equal(1, engine.GetDiagnostics().CachedTextureCount);

        engine.EvictTexture(textLayer.LayerId);
        Assert.Equal(0, engine.GetDiagnostics().CachedTextureCount);

        engine.Dispose();
        engine.Dispose(); // Idempotent disposal must never throw
        Assert.False(engine.IsGpuAvailable);
        Assert.Null(engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [textLayer])));

        // Graceful CPU fallback when GPU initialization fails
        var session = new ProjectSessionService(new UndoRedoService(), new JsonProjectSerializer());
        session.AddLayer(LayerType.Solid, "Fallback Solid");
        using var playback = new PlaybackService();
        var status = new StudioStatusService();
        using var failingGpu = new FailingRenderEngineStub();

        var viewer = new CompositionViewerViewModel(session, playback, status, frameDecoder: null, renderEngine: failingGpu);
        Assert.False(viewer.IsGpuRenderingActive);
        Assert.NotEmpty(viewer.ViewportLayers);
        Assert.All(viewer.ViewportLayers, item => Assert.True(item.ShowCpuPreview));
    }

    [Fact]
    public async Task GpuRenderer_NonDestructiveCropRectDiscardsOutsidePixelsInHlslShader()
    {
        using var engine = new D3D11RenderEngine();
        Assert.True(engine.EnsureInitialized());

        var locator = new FFmpegLocator();
        var probe = new MediaProbeService(locator);
        var store = new SqliteMediaMetadataStore(Path.Combine(_tempDir, "crop_gpu.db"));
        var thumbs = new ThumbnailAndWaveformGenerator(locator, Path.Combine(_tempDir, "crop_thumbs"));
        var importer = new MediaImportService(probe, store, thumbs);
        using var decoder = new MediaFrameDecoder(locator);

        var project = Project.CreateDefault();
        var pngPath = TestMediaGenerator.CreatePng(_tempDir, "bright_crop.png", 320, 180, new SKColor(20, 230, 60, 255));
        var outcome = await importer.ImportAsync(project, pngPath);
        Assert.True(outcome.IsSuccess);
        var decoded = await decoder.DecodeFrameAsync(outcome.Asset!, 0, 30.0);
        Assert.NotNull(decoded);

        // Full-frame layer with centered 50% crop (Left=0.25, Top=0.25, Right=0.75, Bottom=0.75)
        var croppedLayer = new RenderLayerCommand(
            LayerId: Guid.NewGuid(),
            LayerType: LayerType.Image,
            PositionX: 960,
            PositionY: 540,
            ScaleX: 100,
            ScaleY: 100,
            RotationDegrees: 0,
            AnchorPointX: 0,
            AnchorPointY: 0,
            OpacityNormalized: 1.0,
            BaseWidth: 1920,
            BaseHeight: 1080,
            FillColor: new RenderColorRgba(1, 1, 1, 1),
            PixelFrame: decoded,
            TextureKeyId: outcome.Asset!.AssetId,
            CropLeft: 0.25,
            CropTop: 0.25,
            CropRight: 0.75,
            CropBottom: 0.75);

        var frame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [croppedLayer]));
        Assert.NotNull(frame);

        // Center pixel (inside crop) must be bright green
        var (cr, cg, cb, _) = SamplePixel(frame!, 160, 90);
        Assert.True(cg > 200 && cr < 60, $"Expected bright green inside crop, got RGB({cr},{cg},{cb})");

        // Left margin pixel (x=20 -> u=0.0625 < 0.25) must be discarded -> dark studio background
        var (lr, lg, lb, _) = SamplePixel(frame!, 20, 90);
        Assert.True(lr < 50 && lg < 50 && lb < 55, $"Expected dark background outside crop, got RGB({lr},{lg},{lb})");
    }

    private static (byte R, byte G, byte B, byte A) SamplePixel(GpuRenderedFrame frame, int x, int y)
    {
        x = Math.Clamp(x, 0, frame.Width - 1);
        y = Math.Clamp(y, 0, frame.Height - 1);
        var idx = (y * frame.StrideBytes) + (x * 4);
        byte b = frame.BgraPixels[idx + 0];
        byte g = frame.BgraPixels[idx + 1];
        byte r = frame.BgraPixels[idx + 2];
        byte a = frame.BgraPixels[idx + 3];
        return (r, g, b, a);
    }

    private static int CountBrightPixelsInRegion(GpuRenderedFrame frame, int x0, int y0, int w, int h, int luminanceThreshold)
    {
        int count = 0;
        for (int y = y0; y < Math.Min(frame.Height, y0 + h); y++)
        {
            for (int x = x0; x < Math.Min(frame.Width, x0 + w); x++)
            {
                var (r, g, b, _) = SamplePixel(frame, x, y);
                if (((r + g + b) / 3) >= luminanceThreshold)
                {
                    count++;
                }
            }
        }
        return count;
    }

    [Fact]
    public async Task Phase85_GpuTextureCacheEvictsDeletedMediaLayerAssets_AndFaultyEffectsFallbackCleanly()
    {
        var locator = new FFmpegLocator();
        var probe = new MediaProbeService(locator);
        var store = new SqliteMediaMetadataStore(Path.Combine(_tempDir, "gpu_evict.db"));
        var thumbs = new ThumbnailAndWaveformGenerator(locator, Path.Combine(_tempDir, "gpu_evict_thumbs"));
        var importer = new MediaImportService(probe, store, thumbs);
        using var decoder = new MediaFrameDecoder(locator);
        var session = new ProjectSessionService(new UndoRedoService(), new JsonProjectSerializer(), importer, decoder);
        using var playback = new PlaybackService();
        var status = new StudioStatusService();
        using var gpuEngine = new D3D11RenderEngine();
        using var viewer = new CompositionViewerViewModel(session, playback, status, decoder, gpuEngine);

        // 1. Import an image, add layer, decode & render -> 1 texture cached under MediaAsset.AssetId
        var imgPath = TestMediaGenerator.CreatePng(_tempDir, "evict_test.png", 320, 180, SkiaSharp.SKColors.Crimson);
        await session.ImportMediaAsync([imgPath]);
        var asset = session.CurrentProject.FindMediaAssetByPath(imgPath)!;
        var layer = session.AddMediaLayer(asset.AssetId, 960, 540)!;
        await decoder.DecodeFrameAsync(asset, 0, 30.0);

        var rendered = viewer.RenderGpuFrameNow();
        Assert.NotNull(rendered);
        Assert.Equal(1, gpuEngine.GetDiagnostics().CachedTextureCount);

        // Delete the media layer -> GPU texture keyed by asset.AssetId MUST be evicted (0 leaked textures!)
        Assert.True(session.RemoveLayer(layer.LayerId));
        Assert.Equal(0, gpuEngine.GetDiagnostics().CachedTextureCount);

        // 2. Fault-tolerant effect chain: NaN parameters & unknown effect ID fall back cleanly without failing the render
        var badAndGoodEffects = new List<RenderEffectCommand>
        {
            new("unknown_broken_shader_id", new Dictionary<string, double> { ["radius"] = double.NaN }, new Dictionary<string, RenderColorRgba>()),
            new(MotionStudio.Domain.Effects.BuiltInEffectTypes.Invert, new Dictionary<string, double> { ["amount"] = 100.0, ["bad"] = double.PositiveInfinity }, new Dictionary<string, RenderColorRgba>())
        };
        var redSolid = new RenderLayerCommand(
            Guid.NewGuid(), LayerType.Solid,
            960, 540, 100, 100, 0, 0, 0, 1.0, 600, 400,
            new RenderColorRgba(1f, 0f, 0f, 1f),
            Effects: badAndGoodEffects);

        var fallbackFrame = gpuEngine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [redSolid]));
        Assert.NotNull(fallbackFrame);
        var center = SamplePixel(fallbackFrame!, 240, 135);
        // Invert still ran cleanly after unknown effect was bypassed (pure Red -> Cyan)
        Assert.True(center.R < 20 && center.G > 235 && center.B > 235);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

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
}
