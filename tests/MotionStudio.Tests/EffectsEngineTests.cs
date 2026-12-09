using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;
using MotionStudio.Media;
using MotionStudio.Rendering;
using MotionStudio.UI.Services;
using MotionStudio.UI.ViewModels;
using SkiaSharp;
using Xunit;

namespace MotionStudio.Tests;

public sealed class EffectsEngineTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ms_fx_tests_{Guid.NewGuid():N}");

    public EffectsEngineTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    private static (
        ProjectSessionService Session,
        UndoRedoService UndoRedo,
        PlaybackService Playback,
        StudioStatusService Status,
        D3D11RenderEngine GpuEngine,
        CompositionViewerViewModel Viewer,
        TimelinePanelViewModel Timeline,
        PropertiesPanelViewModel Properties,
        EffectsPanelViewModel EffectsPanel) CreateEffectsWorkspace()
    {
        var undoRedo = new UndoRedoService();
        var serializer = new JsonProjectSerializer();
        var registry = new EffectRegistry();
        var session = new ProjectSessionService(undoRedo, serializer, effectRegistry: registry);
        var playback = new PlaybackService();
        var status = new StudioStatusService();
        var gpuEngine = new D3D11RenderEngine();

        var viewer = new CompositionViewerViewModel(session, playback, status, frameDecoder: null, renderEngine: gpuEngine);
        var graph = new GraphEditorViewModel(session, playback, status);
        var timeline = new TimelinePanelViewModel(session, playback, status, graph);
        var properties = new PropertiesPanelViewModel(session, playback, status);
        var effectsPanel = new EffectsPanelViewModel(status, session);

        return (session, undoRedo, playback, status, gpuEngine, viewer, timeline, properties, effectsPanel);
    }

    [Fact]
    public void EffectRegistry_DiscoversAllBuiltInEffectsAndSupportsCustomRegistration()
    {
        var registry = new EffectRegistry();
        var all = registry.GetAll();
        Assert.Equal(8, all.Count);

        Assert.NotNull(registry.FindByTypeId(BuiltInEffectTypes.GaussianBlur));
        Assert.NotNull(registry.FindByTypeId(BuiltInEffectTypes.Glow));
        Assert.NotNull(registry.FindByTypeId(BuiltInEffectTypes.DropShadow));
        Assert.NotNull(registry.FindByTypeId(BuiltInEffectTypes.ColorCorrection));
        Assert.NotNull(registry.FindByTypeId(BuiltInEffectTypes.Grayscale));
        Assert.NotNull(registry.FindByTypeId(BuiltInEffectTypes.Invert));
        Assert.NotNull(registry.FindByTypeId(BuiltInEffectTypes.Vignette));
        Assert.NotNull(registry.FindByTypeId(BuiltInEffectTypes.Sharpen));

        // Register a custom effect dynamically
        var customDef = new EffectDefinition(
            "custom_posterize",
            "Posterize",
            "Stylize",
            "Quantize tonal levels",
            "GPU",
            [new EffectParameterDefinition("levels", "Levels", EffectParameterKind.Float, 6.0, 2.0, 32.0, 1.0)]);

        registry.Register(customDef);
        Assert.Equal(9, registry.GetAll().Count);

        var instance = registry.CreateInstance("custom_posterize");
        Assert.NotNull(instance);
        Assert.Equal(6.0, instance!.EvaluateNumeric("levels", 0));
    }

    [Fact]
    public void GpuEffects_EachIndividualBuiltInEffectTransformsPixelsAccurately()
    {
        using var engine = new D3D11RenderEngine();
        Assert.True(engine.EnsureInitialized());

        // Centered 400x400 pure Red solid on 1920x1080 rendered to 480x270 (box covers X: 190..290, Y: 85..185)
        var baseLayer = new RenderLayerCommand(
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
            BaseWidth: 400,
            BaseHeight: 400,
            FillColor: new RenderColorRgba(1f, 0f, 0f, 1f));

        var baseline = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [baseLayer]))!;
        Assert.True(SamplePixel(baseline, 240, 135).R > 240);
        var bgR = SamplePixel(baseline, 293, 135).R; // 3px outside right edge (290)
        Assert.True(bgR < 40);

        // 1. Gaussian Blur: spreads red energy outside the original sharp right edge (x=293) and softens inside edge (x=287)
        // Also verify horizontal-only blur spreads right (x=293) without spreading top (y=78)
        var hBlurFx = new RenderEffectCommand(
            BuiltInEffectTypes.GaussianBlur,
            new Dictionary<string, double> { ["radius"] = 60.0, ["horizontal"] = 100.0, ["vertical"] = 0.0, ["quality"] = 2.0 },
            new Dictionary<string, RenderColorRgba>());
        var hBlurred = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [baseLayer with { Effects = [hBlurFx] }]))!;
        Assert.True(SamplePixel(hBlurred, 293, 135).R > bgR + 55, $"Expected horizontal Gaussian Blur to spread past right edge, got R={SamplePixel(hBlurred, 293, 135).R} vs bg={bgR}.");
        Assert.True(SamplePixel(hBlurred, 287, 135).R < 220, "Expected Gaussian Blur to soften inner right edge.");
        Assert.Equal(SamplePixel(baseline, 240, 78).R, SamplePixel(hBlurred, 240, 78).R);

        // 2. Glow: bright red solid blooms cyan/blue glow (#00B2FF) outside layer edge (x=293)
        var glowFx = new RenderEffectCommand(
            BuiltInEffectTypes.Glow,
            new Dictionary<string, double> { ["intensity"] = 250.0, ["threshold"] = 20.0, ["radius"] = 60.0, ["blend_mode"] = 0.0 },
            new Dictionary<string, RenderColorRgba> { ["color"] = new RenderColorRgba(0f, 0.7f, 1f, 1f) });
        var glowFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [baseLayer with { Effects = [glowFx] }]))!;
        Assert.True(SamplePixel(glowFrame, 293, 135).B > SamplePixel(baseline, 293, 135).B + 50, $"Expected blue Glow halo outside layer bounds, got B={SamplePixel(glowFrame, 293, 135).B}.");

        // 3. Drop Shadow: green shadow (#00FF00) at angle 90 deg (pure right, distance 80 comp px = 20 target px)
        var shadowFx = new RenderEffectCommand(
            BuiltInEffectTypes.DropShadow,
            new Dictionary<string, double> { ["opacity"] = 100.0, ["angle"] = 90.0, ["distance"] = 80.0, ["softness"] = 4.0 },
            new Dictionary<string, RenderColorRgba> { ["color"] = new RenderColorRgba(0f, 1f, 0f, 1f) });
        var shadowFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [baseLayer with { Effects = [shadowFx] }]))!;
        Assert.True(SamplePixel(shadowFrame, 240, 135).R > 230, "Foreground layer must remain crisp red.");
        Assert.True(SamplePixel(shadowFrame, 302, 135).G > 150, $"Expected green drop shadow to the right of layer, got G={SamplePixel(shadowFrame, 302, 135).G}");

        // 4. Color Correction: Hue shift +120 deg rotates Red toward Green; Brightness +60 lifts dark tones
        var hueFx = new RenderEffectCommand(
            BuiltInEffectTypes.ColorCorrection,
            new Dictionary<string, double>
            {
                ["brightness"] = 0.0, ["contrast"] = 0.0, ["saturation"] = 0.0,
                ["hue"] = 120.0, ["gamma"] = 1.0, ["temperature"] = 0.0, ["tint"] = 0.0
            },
            new Dictionary<string, RenderColorRgba>());
        var hueFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [baseLayer with { Effects = [hueFx] }]))!;
        var hueCenter = SamplePixel(hueFrame, 240, 135);
        Assert.True(hueCenter.G > hueCenter.R + 100, $"Expected +120 deg Hue shift on Red to become Green-dominant, got RGB({hueCenter.R},{hueCenter.G},{hueCenter.B})");

        // 5. Grayscale: pure Red (255,0,0) becomes neutral gray (R == G == B)
        var grayFx = new RenderEffectCommand(
            BuiltInEffectTypes.Grayscale,
            new Dictionary<string, double> { ["amount"] = 100.0 },
            new Dictionary<string, RenderColorRgba>());
        var grayFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [baseLayer with { Effects = [grayFx] }]))!;
        var grayCenter = SamplePixel(grayFrame, 240, 135);
        Assert.InRange(Math.Abs(grayCenter.R - grayCenter.G), 0, 2);
        Assert.InRange(Math.Abs(grayCenter.G - grayCenter.B), 0, 2);

        // 6. Invert: pure Red (255,0,0) becomes pure Cyan (0,255,255) while background outside layer stays dark!
        var invertFx = new RenderEffectCommand(
            BuiltInEffectTypes.Invert,
            new Dictionary<string, double> { ["amount"] = 100.0 },
            new Dictionary<string, RenderColorRgba>());
        var invFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [baseLayer with { Effects = [invertFx] }]))!;
        var invCenter = SamplePixel(invFrame, 240, 135);
        Assert.True(invCenter.R < 15 && invCenter.G > 235 && invCenter.B > 235, $"Expected Cyan after Invert, got RGB({invCenter.R},{invCenter.G},{invCenter.B})");
        Assert.True(SamplePixel(invFrame, 20, 20).G < 50, "Outside transparent area must not invert background.");

        // 7. Vignette: full-frame white solid darkens at corners while center remains bright
        var fullWhite = baseLayer with { BaseWidth = 1920, BaseHeight = 1080, FillColor = new RenderColorRgba(1f, 1f, 1f, 1f) };
        var vigFx = new RenderEffectCommand(
            BuiltInEffectTypes.Vignette,
            new Dictionary<string, double> { ["amount"] = 90.0, ["midpoint"] = 35.0, ["feather"] = 35.0 },
            new Dictionary<string, RenderColorRgba>());
        var vigFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [fullWhite with { Effects = [vigFx] }]))!;
        Assert.True(SamplePixel(vigFrame, 240, 135).R > 235);
        Assert.True(SamplePixel(vigFrame, 8, 8).R < 130, $"Expected darkened corner from Vignette, got R={SamplePixel(vigFrame, 8, 8).R}");

        // 8. Sharpen: blurred edge followed by Sharpen increases edge gradient slope (inner brighter, outer darker)
        var softBlur = new RenderEffectCommand(
            BuiltInEffectTypes.GaussianBlur,
            new Dictionary<string, double> { ["radius"] = 24.0, ["horizontal"] = 100.0, ["vertical"] = 100.0, ["quality"] = 1.0 },
            new Dictionary<string, RenderColorRgba>());
        var sharpenFx = new RenderEffectCommand(
            BuiltInEffectTypes.Sharpen,
            new Dictionary<string, double> { ["amount"] = 250.0, ["radius"] = 3.0 },
            new Dictionary<string, RenderColorRgba>());
        var onlySoft = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [baseLayer with { Effects = [softBlur] }]))!;
        var softThenSharpen = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 480, 270, false, RenderColorChannel.Rgb, [baseLayer with { Effects = [softBlur, sharpenFx] }]))!;
        var innerBefore = SamplePixel(onlySoft, 288, 135).R;
        var innerAfter = SamplePixel(softThenSharpen, 288, 135).R;
        Assert.True(innerAfter > innerBefore, $"Expected Sharpen to boost inner edge contrast ({innerBefore} -> {innerAfter}).");
    }

    [Fact]
    public void EffectsWorkflow_ChainingReorderingEnableDisableRemoveAndUndoRedo()
    {
        var (session, undoRedo, playback, _, gpuEngine, viewer, _, properties, effectsPanel) = CreateEffectsWorkspace();
        using var _1 = playback;
        using var _2 = gpuEngine;

        var comp = session.CreateComposition("FX Workflow", 1920, 1080, 30.0, TimeSpan.FromSeconds(4));
        var solid = session.AddLayer(LayerType.Solid, "Red Card", Transform.CreateDefault(1920, 1080), labelColorHex: "#CC2020");
        session.SelectLayer(solid.LayerId);

        // Apply Color Correction (Brightness +80) then Invert via EffectsPanel / Session
        effectsPanel.SearchQuery = "Color Correction";
        effectsPanel.SelectEffectCommand.Execute(effectsPanel.Categories[0].Effects[0]);
        effectsPanel.ApplyEffectCommand.Execute(null);

        effectsPanel.SearchQuery = "Invert";
        effectsPanel.SelectEffectCommand.Execute(effectsPanel.Categories[0].Effects[0]);
        effectsPanel.ApplyEffectCommand.Execute(null);

        Assert.Equal(2, solid.Effects.Count);
        Assert.Equal(2, properties.AppliedEffects.Count);

        var ccFx = solid.Effects[0];
        var invFx = solid.Effects[1];

        // Edit Brightness via Properties Panel AppliedEffectParameterItem (simulating rapid slider drag -> merged Undo!)
        var brightnessParamVm = properties.AppliedEffects[0].Parameters.First(p => p.Key == "brightness");
        brightnessParamVm.SliderValue = 30.0;
        brightnessParamVm.SliderValue = 55.0;
        brightnessParamVm.SliderValue = 80.0;
        Assert.Equal(80.0, ccFx.EvaluateNumeric("brightness", 0));

        // Order A: Brightness(+80) -> Invert (bright pink/white inverts to dark cyan)
        var frameOrderA = viewer.RenderGpuFrameNow()!;
        var centerA = SamplePixel(frameOrderA, frameOrderA.Width / 2, frameOrderA.Height / 2);

        // Reorder via PropertiesPanelViewModel drag-drop API: Invert -> Brightness(+80) (dark cyan brightened to light cyan!)
        Assert.True(properties.ReorderAppliedEffect(invFx.EffectId, ccFx.EffectId));
        Assert.Equal(invFx.EffectId, solid.Effects[0].EffectId);
        Assert.Equal(ccFx.EffectId, solid.Effects[1].EffectId);

        var frameOrderB = viewer.RenderGpuFrameNow()!;
        var centerB = SamplePixel(frameOrderB, frameOrderB.Width / 2, frameOrderB.Height / 2);
        Assert.True(centerB.R > centerA.R + 40, $"Expected effect order change to alter GPU output (OrderA.R={centerA.R}, OrderB.R={centerB.R})");

        // Disable Invert non-destructively -> returns to brightened Red!
        properties.AppliedEffects[0].IsEnabled = false;
        Assert.False(invFx.IsEnabled);
        var frameDisabledInv = viewer.RenderGpuFrameNow()!;
        var centerNoInv = SamplePixel(frameDisabledInv, frameDisabledInv.Width / 2, frameDisabledInv.Height / 2);
        Assert.True(centerNoInv.R > 220 && centerNoInv.R > centerNoInv.B + 80);

        // Undo disable -> Invert active again
        Assert.True(undoRedo.Undo());
        Assert.True(invFx.IsEnabled);

        // Undo reorder -> back to CC first, Invert second
        Assert.True(undoRedo.Undo());
        Assert.Equal(ccFx.EffectId, solid.Effects[0].EffectId);

        // Single Undo reverses all 3 coalesced Brightness slider updates back to 0!
        Assert.True(undoRedo.Undo());
        Assert.Equal(0.0, ccFx.EvaluateNumeric("brightness", 0));

        // Redo restores Brightness = 80
        Assert.True(undoRedo.Redo());
        Assert.Equal(80.0, ccFx.EvaluateNumeric("brightness", 0));

        // Remove Color Correction and Undo removal restores it at index 0 with Brightness = 80!
        properties.AppliedEffects[0].RemoveCommand.Execute(null);
        Assert.Single(solid.Effects);
        Assert.True(undoRedo.Undo());
        Assert.Equal(2, solid.Effects.Count);
        Assert.Equal(ccFx.EffectId, solid.Effects[0].EffectId);
        Assert.Equal(80.0, solid.Effects[0].EvaluateNumeric("brightness", 0));
    }

    [Fact]
    public async Task EffectsAnimationAndSerialization_EvaluatesKeyframesPreservesTransformsAndPersistsToJson()
    {
        var (session, undoRedo, playback, _, gpuEngine, viewer, timeline, properties, _) = CreateEffectsWorkspace();
        using var _1 = playback;
        using var _2 = gpuEngine;

        var comp = session.CreateComposition("Animated FX Comp", 1920, 1080, 30.0, TimeSpan.FromSeconds(3));
        var layer = session.AddLayer(LayerType.Solid, "Animated Hero", Transform.CreateDefault(1920, 1080), labelColorHex: "#FF0000");
        session.SelectLayer(layer.LayerId);

        // Existing transform keyframe (PositionX) must continue working seamlessly alongside effect keyframes
        session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, 0, 960.0);
        session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, 30, 960.0);

        // Add Invert + Glow with custom color, animate Invert amount from 0% @ frame 0 to 100% @ frame 30
        var invert = session.AddEffect(layer.LayerId, BuiltInEffectTypes.Invert)!;
        var glow = session.AddEffect(layer.LayerId, BuiltInEffectTypes.Glow)!;
        session.SetEffectParameterColor(layer.LayerId, glow.EffectId, "color", "#FF4D6D");
        session.SetEffectEnabled(layer.LayerId, glow.EffectId, false); // keep glow bypassed to test clean invert pixel curve

        playback.SeekToFrame(0);
        var invParamVm = properties.AppliedEffects[0].Parameters.First(p => p.Key == "amount");
        invParamVm.SliderValue = 0.0;
        invParamVm.ToggleKeyframeCommand.Execute(null); // Keyframe @ 0f = 0%

        playback.SeekToFrame(30);
        invParamVm.SliderValue = 100.0; // Auto-creates Keyframe @ 30f = 100% because parameter is now animated!

        Assert.Equal(2, invert.GetParameter("amount")!.Keyframes.Count);

        // Timeline displays both Transform tracks (6) + Effect animatable tracks
        var timelineLayer = timeline.Layers.First(l => l.LayerId == layer.LayerId);
        Assert.Contains(timelineLayer.PropertyTracks, t => t.IsEffectTrack && t.EffectId == invert.EffectId);

        // Evaluate on GPU at frame 0 (0% Invert = pure Red), frame 15 (50% Invert = mid gray), frame 30 (100% Invert = pure Cyan)
        playback.SeekToFrame(0);
        var f0 = viewer.RenderGpuFrameNow()!;
        var c0 = SamplePixel(f0, f0.Width / 2, f0.Height / 2);
        Assert.True(c0.R > 240 && c0.G < 15);

        playback.SeekToFrame(15);
        var f15 = viewer.RenderGpuFrameNow()!;
        var c15 = SamplePixel(f15, f15.Width / 2, f15.Height / 2);
        Assert.InRange(c15.R, 110, 145);
        Assert.InRange(c15.G, 110, 145);

        playback.SeekToFrame(30);
        var f30 = viewer.RenderGpuFrameNow()!;
        var c30 = SamplePixel(f30, f30.Width / 2, f30.Height / 2);
        Assert.True(c30.R < 15 && c30.G > 240 && c30.B > 240);

        // Save and reopen project -> preserves effects, order, enabled state, hex colors, and animated keyframes
        var projectFile = Path.Combine(_tempDir, "effects_project.motionstudio");
        var saveRes = await session.SaveProjectAsAsync(projectFile);
        Assert.True(saveRes.IsSuccess);

        var reopenSession = new ProjectSessionService(new UndoRedoService(), new JsonProjectSerializer());
        var openRes = await reopenSession.OpenProjectAsync(projectFile);
        Assert.True(openRes.IsSuccess);

        var restoredLayer = reopenSession.ActiveComposition!.FindLayer(layer.LayerId)!;
        Assert.Single(restoredLayer.GetAnimatedProperty(AnimatedPropertyType.PositionX)!.Keyframes, k => k.Frame == 30);
        Assert.Equal(2, restoredLayer.Effects.Count);
        Assert.Equal(invert.EffectId, restoredLayer.Effects[0].EffectId);
        Assert.True(restoredLayer.Effects[0].IsEnabled);
        Assert.Equal(0.0, restoredLayer.Effects[0].EvaluateNumeric("amount", 0), 2);
        Assert.Equal(50.0, restoredLayer.Effects[0].EvaluateNumeric("amount", 15), 2);
        Assert.Equal(100.0, restoredLayer.Effects[0].EvaluateNumeric("amount", 30), 2);

        Assert.Equal(glow.EffectId, restoredLayer.Effects[1].EffectId);
        Assert.False(restoredLayer.Effects[1].IsEnabled);
        Assert.Equal("#FF4D6D", restoredLayer.Effects[1].GetColorHex("color"));

        // Undo/Redo keyframe edit on original session
        Assert.True(undoRedo.Undo());
        Assert.Single(invert.GetParameter("amount")!.Keyframes);
        Assert.True(undoRedo.Redo());
        Assert.Equal(2, invert.GetParameter("amount")!.Keyframes.Count);
    }

    [Fact]
    public async Task EffectsPlaybackAndResourceCleanup_StreamsVideoWithChainedGpuEffectsSmoothly()
    {
        var locator = new FFmpegLocator();
        var probe = new MediaProbeService(locator);
        var store = new SqliteMediaMetadataStore(Path.Combine(_tempDir, "fx_vid.db"));
        var thumbs = new ThumbnailAndWaveformGenerator(locator, Path.Combine(_tempDir, "fx_thumbs"));
        var importer = new MediaImportService(probe, store, thumbs);
        using var decoder = new MediaFrameDecoder(locator);
        var session = new ProjectSessionService(new UndoRedoService(), new JsonProjectSerializer(), importer, decoder);
        using var playback = new PlaybackService();
        var status = new StudioStatusService();
        var gpuEngine = new D3D11RenderEngine();

        var comp = session.CreateComposition("Video FX Playback", 1280, 720, 24.0, TimeSpan.FromSeconds(2));
        playback.Configure(comp.FrameRate, comp.Duration);
        var viewer = new CompositionViewerViewModel(session, playback, status, decoder, gpuEngine);

        var videoPath = TestMediaGenerator.CreateColorSteppedVideo(_tempDir, "fx_clip.mp4", 320, 180, 24, 24);
        await session.ImportMediaAsync([videoPath]);
        var asset = session.CurrentProject.FindMediaAssetByPath(videoPath)!;
        var videoLayer = session.AddMediaLayer(asset.AssetId, 640, 360)!;

        // Chain Color Correction + Gaussian Blur + Drop Shadow + Vignette on the live video layer
        var cc = session.AddEffect(videoLayer.LayerId, BuiltInEffectTypes.ColorCorrection)!;
        var blur = session.AddEffect(videoLayer.LayerId, BuiltInEffectTypes.GaussianBlur)!;
        session.AddEffect(videoLayer.LayerId, BuiltInEffectTypes.DropShadow);
        session.AddEffect(videoLayer.LayerId, BuiltInEffectTypes.Vignette);
        session.AddOrUpdateEffectKeyframe(videoLayer.LayerId, blur.EffectId, "radius", 0, 4.0);
        session.AddOrUpdateEffectKeyframe(videoLayer.LayerId, blur.EffectId, "radius", 24, 24.0);
        session.SetEffectParameterValue(videoLayer.LayerId, cc.EffectId, "contrast", 20.0);

        await decoder.DecodeFrameAsync(asset, 0, 24.0);

        playback.Play();
        await Task.Delay(300);
        gpuEngine.Resize(640, 360);
        await Task.Delay(150);
        playback.Pause();

        Assert.NotNull(viewer.LastGpuRenderedFrame);
        Assert.True(gpuEngine.GetDiagnostics().TotalFramesRendered > 0);

        // Clean GPU disposal (including 3-surface ping-pong effect pool & all 8 compiled effect shaders)
        gpuEngine.Dispose();
        Assert.False(gpuEngine.IsGpuAvailable);
    }

    private static (byte R, byte G, byte B, byte A) SamplePixel(GpuRenderedFrame frame, int x, int y)
    {
        x = Math.Clamp(x, 0, frame.Width - 1);
        y = Math.Clamp(y, 0, frame.Height - 1);
        var idx = (y * frame.StrideBytes) + (x * 4);
        return (frame.BgraPixels[idx + 2], frame.BgraPixels[idx + 1], frame.BgraPixels[idx + 0], frame.BgraPixels[idx + 3]);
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
            // Ignore transient cleanup locks
        }
    }
}
