using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;
using MotionStudio.Export;
using MotionStudio.Rendering;
using MotionStudio.UI.Services;
using MotionStudio.UI.ViewModels;
using Xunit;

namespace MotionStudio.Tests;

[Collection("ExportPipeline")]
public sealed class EffectsAndTextStudioTests : IDisposable
{
    private readonly string _tempDir;

    public EffectsAndTextStudioTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ms_fx_text_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void BuiltInEffects_IncludesAll8PopularAeAndCapCutEffectsWithValidParametersAndCategories()
    {
        var registry = new EffectRegistry();

        string[] expectedIds =
        [
            BuiltInEffectTypes.ChromaticAberration,
            BuiltInEffectTypes.Glitch,
            BuiltInEffectTypes.DirectionalBlur,
            BuiltInEffectTypes.RadialBlur,
            BuiltInEffectTypes.VhsRetro,
            BuiltInEffectTypes.FilmGrain,
            BuiltInEffectTypes.Pixelate,
            BuiltInEffectTypes.CameraShake
        ];

        foreach (var id in expectedIds)
        {
            var def = registry.FindByTypeId(id);
            Assert.NotNull(def);
            Assert.Equal("GPU", def!.BackendTag);
            Assert.NotEmpty(def.Parameters);

            var instance = registry.CreateInstance(id);
            Assert.NotNull(instance);
            Assert.Equal(def.Parameters.Count, instance!.Parameters.Count);
        }

        var categories = registry.GetCategories();
        Assert.Contains("Stylize", categories);
        Assert.Contains("Blur & Motion", categories);
        Assert.Contains("Distortion", categories);
        Assert.Contains("Retro", categories);

        // Verify key parameters are registered with exact expected keys
        var ca = registry.FindByTypeId(BuiltInEffectTypes.ChromaticAberration)!;
        Assert.NotNull(ca.FindParameter("intensity"));
        Assert.NotNull(ca.FindParameter("angle"));
        Assert.NotNull(ca.FindParameter("red_offset"));
        Assert.NotNull(ca.FindParameter("blue_offset"));

        var glitch = registry.FindByTypeId(BuiltInEffectTypes.Glitch)!;
        Assert.NotNull(glitch.FindParameter("intensity"));
        Assert.NotNull(glitch.FindParameter("block_size"));
        Assert.NotNull(glitch.FindParameter("rgb_shift"));
        Assert.NotNull(glitch.FindParameter("scanline_strength"));
        Assert.NotNull(glitch.FindParameter("speed"));
        Assert.True(glitch.FindParameter("speed")!.IsAnimatable);

        var dirBlur = registry.FindByTypeId(BuiltInEffectTypes.DirectionalBlur)!;
        Assert.NotNull(dirBlur.FindParameter("angle"));
        Assert.NotNull(dirBlur.FindParameter("strength"));

        var radBlur = registry.FindByTypeId(BuiltInEffectTypes.RadialBlur)!;
        Assert.NotNull(radBlur.FindParameter("strength"));
        Assert.NotNull(radBlur.FindParameter("center_x"));
        Assert.NotNull(radBlur.FindParameter("center_y"));

        var vhs = registry.FindByTypeId(BuiltInEffectTypes.VhsRetro)!;
        Assert.NotNull(vhs.FindParameter("scanlines"));
        Assert.NotNull(vhs.FindParameter("noise"));
        Assert.NotNull(vhs.FindParameter("color_bleed"));
        Assert.NotNull(vhs.FindParameter("tracking_jitter"));

        var grain = registry.FindByTypeId(BuiltInEffectTypes.FilmGrain)!;
        Assert.NotNull(grain.FindParameter("amount"));
        Assert.NotNull(grain.FindParameter("size"));
        Assert.NotNull(grain.FindParameter("animated"));

        var pixelate = registry.FindByTypeId(BuiltInEffectTypes.Pixelate)!;
        Assert.NotNull(pixelate.FindParameter("block_size"));

        var shake = registry.FindByTypeId(BuiltInEffectTypes.CameraShake)!;
        Assert.NotNull(shake.FindParameter("amplitude_x"));
        Assert.NotNull(shake.FindParameter("amplitude_y"));
        Assert.NotNull(shake.FindParameter("frequency"));
        Assert.NotNull(shake.FindParameter("rotation_shake"));
    }

    [Fact]
    public void GpuRenderer_ExecutesAll8NewHlslEffectsAccuratelyWithoutEdgeTearing()
    {
        using var engine = new D3D11RenderEngine();
        Assert.True(engine.EnsureInitialized(), $"Direct3D 11 failed to initialize: {engine.InitializationError}");

        var baseSolid = new RenderLayerCommand(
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
            BaseHeight: 500,
            FillColor: new RenderColorRgba(0.95f, 0.95f, 0.95f, 1.0f));

        var baseline = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid]))!;
        Assert.NotNull(baseline);

        // 1. Chromatic Aberration creates RGB split fringe along the vertical edge of the bright white card
        var caFx = new RenderEffectCommand(
            BuiltInEffectTypes.ChromaticAberration,
            new Dictionary<string, double> { ["intensity"] = 30.0, ["angle"] = 0.0, ["red_offset"] = 100.0, ["blue_offset"] = -100.0 },
            new Dictionary<string, RenderColorRgba>());
        var caFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [caFx] }]))!;
        Assert.True(HasColorChannelDivergence(caFrame), "Chromatic Aberration must visibly separate R and B channels.");

        // 2. Glitch Distortion modifies image pixels and changes between animated frames
        var glitchFx = new RenderEffectCommand(
            BuiltInEffectTypes.Glitch,
            new Dictionary<string, double> { ["intensity"] = 85.0, ["block_size"] = 16.0, ["rgb_shift"] = 24.0, ["scanline_strength"] = 50.0, ["speed"] = 25.0 },
            new Dictionary<string, RenderColorRgba>());
        var glitchF0 = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [glitchFx] }], FrameNumber: 1))!;
        var glitchF5 = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [glitchFx] }], FrameNumber: 15))!;
        Assert.True(FramesDiffer(baseline, glitchF0));
        Assert.True(FramesDiffer(glitchF0, glitchF5));

        // 3. Directional Blur softens edge horizontally
        var dirFx = new RenderEffectCommand(
            BuiltInEffectTypes.DirectionalBlur,
            new Dictionary<string, double> { ["angle"] = 0.0, ["strength"] = 60.0 },
            new Dictionary<string, RenderColorRgba>());
        var dirFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [dirFx] }]))!;
        Assert.True(FramesDiffer(baseline, dirFrame));

        // 4. Radial / Zoom Blur transforms edge pixels radially
        var radFx = new RenderEffectCommand(
            BuiltInEffectTypes.RadialBlur,
            new Dictionary<string, double> { ["strength"] = 65.0, ["center_x"] = 50.0, ["center_y"] = 50.0 },
            new Dictionary<string, RenderColorRgba>());
        var radFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [radFx] }]))!;
        Assert.True(FramesDiffer(baseline, radFrame));

        // 5. VHS / Retro CRT modifies scanlines, chroma bleed, and tracking
        var vhsFx = new RenderEffectCommand(
            BuiltInEffectTypes.VhsRetro,
            new Dictionary<string, double> { ["scanlines"] = 70.0, ["noise"] = 45.0, ["color_bleed"] = 75.0, ["tracking_jitter"] = 40.0 },
            new Dictionary<string, RenderColorRgba>());
        var vhsFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [vhsFx] }], FrameNumber: 4))!;
        Assert.True(FramesDiffer(baseline, vhsFrame));

        // 6. Film Grain adds frame-varying texture when Animated=On, static when Animated=Off
        var grainAnim = new RenderEffectCommand(
            BuiltInEffectTypes.FilmGrain,
            new Dictionary<string, double> { ["amount"] = 60.0, ["size"] = 2.0, ["animated"] = 1.0 },
            new Dictionary<string, RenderColorRgba>());
        var g1 = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [grainAnim] }], FrameNumber: 1))!;
        var g2 = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [grainAnim] }], FrameNumber: 2))!;
        Assert.True(FramesDiffer(baseline, g1));
        Assert.True(FramesDiffer(g1, g2));

        var grainStatic = new RenderEffectCommand(
            BuiltInEffectTypes.FilmGrain,
            new Dictionary<string, double> { ["amount"] = 60.0, ["size"] = 2.0, ["animated"] = 0.0 },
            new Dictionary<string, RenderColorRgba>());
        var gs1 = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [grainStatic] }], FrameNumber: 1))!;
        var gs2 = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [grainStatic] }], FrameNumber: 10))!;
        Assert.False(FramesDiffer(gs1, gs2));

        // 7. Pixelate / Mosaic quantizes borders into discrete blocks
        var pixFx = new RenderEffectCommand(
            BuiltInEffectTypes.Pixelate,
            new Dictionary<string, double> { ["block_size"] = 36.0 },
            new Dictionary<string, RenderColorRgba>());
        var pixFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [baseSolid with { Effects = [pixFx] }]))!;
        Assert.True(FramesDiffer(baseline, pixFrame));

        // 8. Camera Shake with full-bleed solid must NEVER produce black tearing at border pixels (mirrored UV)
        var fullBleedRed = baseSolid with
        {
            BaseWidth = 1920,
            BaseHeight = 1080,
            FillColor = new RenderColorRgba(0.9f, 0.1f, 0.1f, 1.0f),
            Effects =
            [
                new RenderEffectCommand(
                    BuiltInEffectTypes.CameraShake,
                    new Dictionary<string, double> { ["amplitude_x"] = 80.0, ["amplitude_y"] = 60.0, ["frequency"] = 30.0, ["rotation_shake"] = 8.0 },
                    new Dictionary<string, RenderColorRgba>())
            ]
        };
        var shakeFrame = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 320, 180, false, RenderColorChannel.Rgb, [fullBleedRed], FrameNumber: 7))!;
        // All 4 viewport corners must still be red (zero black border tearing!)
        foreach (var (cx, cy) in new[] { (1, 1), (318, 1), (1, 178), (318, 178) })
        {
            var (r, g, b, a) = SamplePixel(shakeFrame, cx, cy);
            Assert.True(r > 200 && g < 45 && b < 45 && a == 255, $"Camera shake edge ({cx},{cy}) tore to RGBA({r},{g},{b},{a})");
        }
    }

    [Fact]
    public void TextStyle_SerializationRoundTrip_AndLegacyProjectBackwardCompatibility()
    {
        var serializer = new JsonProjectSerializer();
        var project = Project.CreateDefault("Text Style Test");
        var comp = project.GetActiveComposition()!;

        var richStyle = new TextStyle
        {
            FontFamily = "Georgia",
            FontSize = 74.0,
            IsBold = false,
            IsItalic = true,
            Alignment = TextHorizontalAlignment.Right,
            LetterSpacing = 6.5,
            LineHeight = 1.45,
            TextColorHex = "#F5EEDB",
            StrokeEnabled = true,
            StrokeColorHex = "#1A1D24",
            StrokeThickness = 5.5,
            ShadowEnabled = true,
            ShadowColorHex = "#000000",
            ShadowOpacity = 80.0,
            ShadowBlurRadius = 9.0,
            ShadowOffsetX = 4.0,
            ShadowOffsetY = 6.0,
            GlowEnabled = true,
            GlowColorHex = "#4389D8",
            GlowRadius = 20.0,
            GlowIntensity = 140.0,
            BackgroundEnabled = true,
            BackgroundColorHex = "#15171A",
            BackgroundOpacity = 90.0,
            BackgroundPaddingX = 32.0,
            BackgroundPaddingY = 16.0,
            BackgroundCornerRadius = 14.0,
            GradientEnabled = true,
            GradientStartColorHex = "#FDE68A",
            GradientEndColorHex = "#EA580C",
            GradientAngle = 45.0
        };

        var layer = new Layer(
            Guid.NewGuid(),
            "Styled Hero Title",
            LayerType.Text,
            Transform.CreateDefault(),
            textContent: "HELLO\nMOTION STUDIO",
            textStyle: richStyle);
        comp.InsertLayer(0, layer);

        // 1. Full round-trip preserves every single TextStyle property
        var json = serializer.Serialize(project);
        var loaded = serializer.Deserialize(json);
        Assert.True(loaded.IsSuccess, loaded.ErrorMessage);

        var roundTrippedLayer = loaded.Project!.GetActiveComposition()!.FindLayer(layer.LayerId)!;
        Assert.Equal("HELLO\nMOTION STUDIO", roundTrippedLayer.TextContent);
        Assert.Equal(richStyle.Validate(), roundTrippedLayer.TextStyle);

        // 2. Legacy JSON without any "textStyle" property loads cleanly with TextStyle.Default
        var legacyJson = """
        {
          "formatVersion": 1,
          "projectId": "22222222-2222-2222-2222-222222222222",
          "name": "Legacy Text Project",
          "compositions": [
            {
              "compositionId": "33333333-3333-3333-3333-333333333333",
              "name": "Main Comp",
              "width": 1920,
              "height": 1080,
              "frameRate": 30,
              "durationSeconds": 10,
              "layers": [
                {
                  "layerId": "44444444-4444-4444-4444-444444444444",
                  "name": "Old Title",
                  "layerType": "Text",
                  "opacity": 100,
                  "startTimeSeconds": 0,
                  "durationSeconds": 10,
                  "textContent": "Legacy Heading"
                }
              ]
            }
          ]
        }
        """;

        var legacyResult = serializer.Deserialize(legacyJson);
        Assert.True(legacyResult.IsSuccess, legacyResult.ErrorMessage);
        var legacyLayer = legacyResult.Project!.GetActiveComposition()!.Layers[0];
        Assert.Equal("Legacy Heading", legacyLayer.TextContent);
        Assert.Equal(TextStyle.Default, legacyLayer.TextStyle);
    }

    [Fact]
    public async Task TextPanelViewModel_ToolRailTab_UndoRedo_Presets_Fonts_Rasterizer_AndExport_WorkEndToEnd()
    {
        var undoRedo = new UndoRedoService();
        var serializer = new JsonProjectSerializer();
        using var session = new ProjectSessionService(undoRedo, serializer);
        using var playback = new PlaybackService();
        var status = new StudioStatusService();
        var fontProvider = new SkiaSystemFontProvider();
        using var gpuEngine = new D3D11RenderEngine();

        var comp = session.ActiveComposition!;
        playback.Configure(comp.FrameRate, comp.Duration);

        // 1. Verify SkiaSystemFontProvider enumerates installed fonts and falls back cleanly on missing font
        var installedFonts = fontProvider.GetInstalledFontFamilies();
        Assert.NotEmpty(installedFonts);
        var resolvedMissing = fontProvider.ResolveFontFamilyOrFallback("NonExistent_Font_XYZ_9999");
        Assert.False(string.IsNullOrWhiteSpace(resolvedMissing));
        Assert.NotEqual("NonExistent_Font_XYZ_9999", resolvedMissing);

        // 2. Verify 4th Left Tool Rail "Text" tab toggles and collapses/expands cleanly
        var projectPanel = new ProjectPanelViewModel(session, status, new StubCompDialogService(), new StubFileDialogService());
        using var viewer = new CompositionViewerViewModel(session, playback, status, frameDecoder: null, renderEngine: gpuEngine);
        using var graph = new GraphEditorViewModel(session, playback, status);
        using var timeline = new TimelinePanelViewModel(session, playback, status, graph);
        using var properties = new PropertiesPanelViewModel(session, playback, status);
        var effectsPanel = new EffectsPanelViewModel(status, session);
        var cropTool = new CropToolViewModel(session, status);
        using var textPanel = new TextPanelViewModel(session, playback, status, fontProvider);

        using var mainVm = new MainWindowViewModel(
            session, undoRedo, status,
            new StubFileDialogService(), new StubCompDialogService(),
            projectPanel, viewer, timeline, properties, effectsPanel,
            cropTool, exportDialog: null, renderQueue: null, textPanel, playback, fontProvider);

        Assert.True(mainVm.IsMediaTabActive);
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabText);
        Assert.True(mainVm.IsLeftDrawerOpen);
        Assert.True(mainVm.IsTextTabActive);
        Assert.False(mainVm.IsMediaTabActive);

        // Clicking active "Text" tab collapses the left drawer
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabText);
        Assert.False(mainVm.IsLeftDrawerOpen);
        Assert.False(mainVm.IsTextTabActive);

        // Clicking again re-expands "Text"
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabText);
        Assert.True(mainVm.IsLeftDrawerOpen);
        Assert.True(mainVm.IsTextTabActive);

        // 3. Clicking a preset when NO text layer is selected creates a new styled Text layer at playhead
        playback.SeekToFrame(60); // 2.0s at 29.97 fps
        var captionPreset = textPanel.StylePresets.First(p => p.Id == "caption_box");
        textPanel.ApplyPresetCommand.Execute(captionPreset);

        Assert.Single(comp.Layers);
        var createdText = comp.Layers[0];
        Assert.Equal(LayerType.Text, createdText.LayerType);
        Assert.True(createdText.StartTime.TotalSeconds > 1.5);
        Assert.True(createdText.TextStyle.BackgroundEnabled);
        Assert.True(textPanel.HasSelectedTextLayer);

        // 4. Editing typography & text effects supports Undo/Redo and respects IsLocked
        textPanel.StrokeEnabled = true;
        textPanel.StrokeThickness = 7.0;
        textPanel.GradientEnabled = true;
        textPanel.GlowEnabled = true;
        Assert.True(createdText.TextStyle.StrokeEnabled);
        Assert.Equal(7.0, createdText.TextStyle.StrokeThickness);
        Assert.True(createdText.TextStyle.GradientEnabled);
        Assert.True(createdText.TextStyle.GlowEnabled);

        Assert.True(undoRedo.Undo());
        Assert.False(createdText.TextStyle.StrokeEnabled);
        Assert.True(undoRedo.Redo());
        Assert.True(createdText.TextStyle.StrokeEnabled);

        // Locked layer blocks style modifications
        session.SetLayerLocked(createdText.LayerId, true);
        Assert.False(textPanel.CanEditSelectedText);
        session.UpdateLayerTextStyle(createdText.LayerId, createdText.TextStyle with { FontSize = 180.0 });
        Assert.NotEqual(180.0, createdText.TextStyle.FontSize);
        session.SetLayerLocked(createdText.LayerId, false);

        // 5. Add Text button inserts another layer at playhead
        textPanel.AddTextCommand.Execute(null);
        Assert.Equal(2, comp.Layers.Count);

        // 6. Verify D3D11TextRasterizer renders rich styled text (background pill + stroke + glow + gradient)
        var retroPreset = textPanel.StylePresets.First(p => p.Id == "retro_impact");
        var rasterized = D3D11TextRasterizer.Rasterize("RETRO", 640, 200, new RenderColorRgba(1, 1, 1, 1), retroPreset.Style);
        Assert.NotNull(rasterized);
        Assert.Contains(rasterized!.BgraPixels, b => b > 180);

        // 7. Verify Export Engine renders styled Text + new GPU effect (Chromatic Aberration) into PNG sequence
        var exportComp = session.CreateComposition("Text Fx Export", 320, 180, 10.0, TimeSpan.FromSeconds(0.2));
        var exportText = session.AddTextLayer("V1.0", retroPreset.Style, TimeSpan.Zero, "Export Title");
        session.AddEffect(exportText.LayerId, BuiltInEffectTypes.ChromaticAberration);

        var pngDir = Path.Combine(_tempDir, "text_fx_pngs");
        using var pipeline = new ExportPipeline();
        var result = await pipeline.ExecuteAsync(
            Guid.NewGuid(),
            session.CurrentProject,
            exportComp,
            new ExportSettings
            {
                OutputPath = pngDir,
                Format = ExportFormat.PngSequence,
                MatchCompositionResolution = true,
                Width = 320,
                Height = 180,
                FrameRate = 10.0,
                IncludeAlpha = true,
                EnableAudio = false
            });

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.True(Directory.GetFiles(pngDir, "*.png").Length >= 2);
    }

    [Fact]
    public void TextGlow_LargeRadius48Px_ExpandsTextureAndQuadSymmetricallyWithoutShrinkingGlyphs()
    {
        using var engine = new D3D11RenderEngine();
        Assert.True(engine.EnsureInitialized(), $"Direct3D 11 failed to initialize: {engine.InitializationError}");

        var noGlowStyle = new TextStyle
        {
            FontFamily = "Segoe UI",
            FontSize = 84.0,
            IsBold = true,
            TextColorHex = "#FFFFFF",
            ShadowEnabled = false,
            StrokeEnabled = false,
            GlowEnabled = false
        };

        var heavyGlowStyle = noGlowStyle with
        {
            GlowEnabled = true,
            GlowColorHex = "#2060FF",
            GlowRadius = 48.0,
            GlowIntensity = 135.0
        };

        var (w0, h0, padX0, padY0) = D3D11TextRasterizer.ComputeExpandedDimensions(760, 220, noGlowStyle);
        var (w1, h1, padX1, padY1) = D3D11TextRasterizer.ComputeExpandedDimensions(760, 220, heavyGlowStyle);
        Assert.True(w1 > w0 && h1 > h0, $"Expected symmetric expansion for 48px glow, got ({w0}x{h0}) -> ({w1}x{h1})");
        Assert.True(padX1 > padX0 && padY1 > padY0);

        var layerNoGlow = new RenderLayerCommand(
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
            BaseWidth: 760,
            BaseHeight: 220,
            FillColor: new RenderColorRgba(1, 1, 1, 1),
            TextContent: "MMMMM",
            TextStyle: noGlowStyle);

        var layerHeavyGlow = layerNoGlow with { LayerId = Guid.NewGuid(), TextStyle = heavyGlowStyle };

        var frameNoGlow = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 640, 360, false, RenderColorChannel.Rgb, [layerNoGlow]))!;
        var frameHeavyGlow = engine.RenderFrame(new RenderSceneSnapshot(1920, 1080, 640, 360, false, RenderColorChannel.Rgb, [layerHeavyGlow]))!;
        Assert.NotNull(frameNoGlow);
        Assert.NotNull(frameHeavyGlow);

        // Measure the pure-white glyph core bounding box (R>210 & G>210 & B>210) on the composited GPU frame
        var boxNoGlow = MeasureBrightCoreBounds(frameNoGlow);
        var boxHeavyGlow = MeasureBrightCoreBounds(frameHeavyGlow);

        Assert.True(boxNoGlow.Width > 40 && boxNoGlow.Height > 12, $"Expected visible glyph core, got {boxNoGlow}");
        // Text glyphs must NOT shrink when Glow Radius increases to 48px!
        Assert.InRange(boxHeavyGlow.Width, boxNoGlow.Width - 3, boxNoGlow.Width + 6);
        Assert.InRange(boxHeavyGlow.Height, boxNoGlow.Height - 3, boxNoGlow.Height + 6);

        // Verify blue glow halo actually radiates outside the original glyph bounding box
        int blueHaloPixels = 0;
        for (int y = 0; y < frameHeavyGlow.Height; y++)
        {
            for (int x = 0; x < frameHeavyGlow.Width; x++)
            {
                if (x >= boxNoGlow.MinX && x <= boxNoGlow.MaxX && y >= boxNoGlow.MinY && y <= boxNoGlow.MaxY)
                {
                    continue;
                }

                var (r, _, b, _) = SamplePixel(frameHeavyGlow, x, y);
                if (b > r + 20 && b > 55)
                {
                    blueHaloPixels++;
                }
            }
        }
        Assert.True(blueHaloPixels > 80, $"Expected visible blue glow radiating outward, found {blueHaloPixels} pixels.");
    }

    [Fact]
    public async Task EffectLayer_GpuCompositingOrder_StartTimeEndTime_UndoRedo_AndJsonRoundTrip()
    {
        var undoRedo = new UndoRedoService();
        var serializer = new JsonProjectSerializer();
        using var session = new ProjectSessionService(undoRedo, serializer);
        using var playback = new PlaybackService();
        var status = new StudioStatusService();
        using var gpuEngine = new D3D11RenderEngine();
        Assert.True(gpuEngine.EnsureInitialized());

        var comp = session.CreateComposition("Adjustment Stack Comp", 1920, 1080, 30.0, TimeSpan.FromSeconds(5.0));
        playback.Configure(comp.FrameRate, comp.Duration);

        using var viewer = new CompositionViewerViewModel(session, playback, status, frameDecoder: null, renderEngine: gpuEngine);
        var effectsPanel = new EffectsPanelViewModel(status, session, playback);

        // 1. Add Bottom Layer (Pure Red Solid on Left Half)
        var redBottom = session.AddLayer(
            LayerType.Solid,
            "Red Bottom",
            new Transform { PositionX = 480, PositionY = 540, ScaleX = 100, ScaleY = 100 },
            labelColorHex: "#FF0000");

        // 2. Apply "Invert" from Effects & Presets at t = 1.0s -> creates an Effect Layer ABOVE Red Bottom
        playback.SeekToTime(1.0);
        var invertItem = effectsPanel.Categories
            .SelectMany(c => c.Effects)
            .First(e => e.TypeId == BuiltInEffectTypes.Invert);
        effectsPanel.ApplyEffectCommand.Execute(invertItem);

        var effectLayer = session.SelectedLayer;
        Assert.NotNull(effectLayer);
        Assert.Equal(LayerType.Effect, effectLayer!.LayerType);
        Assert.Single(effectLayer.Effects);
        Assert.Equal(BuiltInEffectTypes.Invert, effectLayer.Effects[0].EffectTypeId);

        // Trim Effect Layer to [1.0s, 3.0s] using CommitLayerTiming and verify Undo/Redo
        var origStart = effectLayer.StartTime;
        var origDur = effectLayer.Duration;
        session.CommitLayerTiming(effectLayer.LayerId, origStart, origDur, TimeSpan.FromSeconds(1.0), TimeSpan.FromSeconds(2.0));
        Assert.Equal(1.0, effectLayer.StartTime.TotalSeconds, precision: 3);
        Assert.Equal(2.0, effectLayer.Duration.TotalSeconds, precision: 3);

        Assert.True(undoRedo.Undo());
        Assert.Equal(origDur.TotalSeconds, effectLayer.Duration.TotalSeconds, precision: 3);
        Assert.True(undoRedo.Redo());
        Assert.Equal(2.0, effectLayer.Duration.TotalSeconds, precision: 3);

        // 3. Add Top Layer (Pure Green Solid on Right Half) ABOVE the Effect Layer
        var greenTop = session.AddLayer(
            LayerType.Solid,
            "Green Top",
            new Transform { PositionX = 1440, PositionY = 540, ScaleX = 100, ScaleY = 100 },
            labelColorHex: "#00FF00");
        Assert.Equal(0, comp.IndexOfLayer(greenTop.LayerId));
        Assert.Equal(1, comp.IndexOfLayer(effectLayer.LayerId));
        Assert.Equal(2, comp.IndexOfLayer(redBottom.LayerId));

        // 4. Verify GPU compositing at t = 0.0s (before Effect Layer StartTime): Left = Red, Right = Green
        playback.SeekToTime(0.0);
        var fBefore = viewer.RenderGpuFrameNow()!;
        var leftBefore = SamplePixel(fBefore, fBefore.Width / 4, fBefore.Height / 2);
        var rightBefore = SamplePixel(fBefore, (fBefore.Width * 3) / 4, fBefore.Height / 2);
        Assert.True(leftBefore.R > 210 && leftBefore.G < 40 && leftBefore.B < 40, $"Expected un-inverted Red before Effect Layer, got {leftBefore}");
        Assert.True(rightBefore.G > 210 && rightBefore.R < 40 && rightBefore.B < 40, $"Expected Green on top, got {rightBefore}");

        // 5. Verify GPU compositing at t = 1.5s (inside Effect Layer): Left BELOW is Inverted -> Cyan; Right ABOVE stays Green!
        playback.SeekToTime(1.5);
        var fDuring = viewer.RenderGpuFrameNow()!;
        var leftDuring = SamplePixel(fDuring, fDuring.Width / 4, fDuring.Height / 2);
        var rightDuring = SamplePixel(fDuring, (fDuring.Width * 3) / 4, fDuring.Height / 2);
        Assert.True(leftDuring.R < 40 && leftDuring.G > 210 && leftDuring.B > 210, $"Expected Cyan (inverted Red) below Effect Layer, got {leftDuring}");
        Assert.True(rightDuring.G > 210 && rightDuring.R < 40 && rightDuring.B < 40, $"Expected Green ABOVE Effect Layer to remain unaffected, got {rightDuring}");

        // 6. Verify GPU compositing at t = 4.0s (after Effect Layer EndTime): Left returns to Red!
        playback.SeekToTime(4.0);
        var fAfter = viewer.RenderGpuFrameNow()!;
        var leftAfter = SamplePixel(fAfter, fAfter.Width / 4, fAfter.Height / 2);
        Assert.True(leftAfter.R > 210 && leftAfter.G < 40 && leftAfter.B < 40, $"Expected Red after Effect Layer ends, got {leftAfter}");

        // 7. Verify JSON Save/Load round-trip preserves Effect Layer, timing, and effect stack
        var json = serializer.Serialize(session.CurrentProject);
        var loaded = serializer.Deserialize(json);
        Assert.True(loaded.IsSuccess, loaded.ErrorMessage);
        var restoredComp = loaded.Project!.Compositions.First(c => c.CompositionId == comp.CompositionId);
        var restoredEffectLayer = restoredComp.FindLayer(effectLayer.LayerId)!;
        Assert.Equal(LayerType.Effect, restoredEffectLayer.LayerType);
        Assert.Equal(1.0, restoredEffectLayer.StartTime.TotalSeconds, precision: 3);
        Assert.Equal(2.0, restoredEffectLayer.Duration.TotalSeconds, precision: 3);
        Assert.Single(restoredEffectLayer.Effects);
        Assert.Equal(BuiltInEffectTypes.Invert, restoredEffectLayer.Effects[0].EffectTypeId);

        // 8. Verify Offline Export Pipeline renders the Effect Layer cleanly
        var exportDir = Path.Combine(_tempDir, "effect_layer_export");
        var shortComp = session.CreateComposition("Short Effect Export", 320, 180, 10.0, TimeSpan.FromSeconds(0.2));
        session.AddLayer(LayerType.Solid, "Base Red", new Transform { PositionX = 160, PositionY = 90, ScaleX = 100, ScaleY = 100 }, labelColorHex: "#FF0000");
        session.AddEffectLayer(BuiltInEffectTypes.Invert, TimeSpan.Zero, TimeSpan.FromSeconds(0.2));

        using var pipeline = new ExportPipeline();
        var exportResult = await pipeline.ExecuteAsync(
            Guid.NewGuid(),
            session.CurrentProject,
            shortComp,
            new ExportSettings
            {
                OutputPath = exportDir,
                Format = ExportFormat.PngSequence,
                MatchCompositionResolution = true,
                Width = 320,
                Height = 180,
                FrameRate = 10.0,
                IncludeAlpha = false,
                EnableAudio = false
            });
        Assert.True(exportResult.IsSuccess, exportResult.ErrorMessage);
        Assert.True(Directory.GetFiles(exportDir, "*.png").Length >= 2);
    }

    [Fact]
    public void TimelineThumbnailCache_EvictsClearsAndDisposesCleanly()
    {
        using var cache = new TimelineThumbnailCache(frameDecoder: null);
        Assert.Equal(0, cache.CachedBitmapCount);
        Assert.Null(cache.TryGetImageThumbnail(Guid.NewGuid()));
        Assert.Null(cache.TryGetVideoFilmstripBucket(Guid.NewGuid(), 0));
        cache.EvictAsset(Guid.NewGuid());
        cache.Clear();
        cache.Dispose();
        cache.Dispose(); // Idempotent disposal must never throw
        Assert.Equal(0, cache.CachedBitmapCount);
    }

    [Fact]
    public void Timeline_DragReorder2DClipMoveSnappingLockAndSingleUndo_UpdatesGpuCompositingOrder()
    {
        var undoRedo = new UndoRedoService();
        var serializer = new JsonProjectSerializer();
        using var session = new ProjectSessionService(undoRedo, serializer);
        using var playback = new PlaybackService();
        var status = new StudioStatusService();
        using var gpuEngine = new D3D11RenderEngine();
        Assert.True(gpuEngine.EnsureInitialized());

        var comp = session.CreateComposition("Timeline Drag Reorder Comp", 1920, 1080, 30.0, TimeSpan.FromSeconds(10.0));
        playback.Configure(comp.FrameRate, comp.Duration);

        using var graph = new GraphEditorViewModel(session, playback, status);
        using var timeline = new TimelinePanelViewModel(session, playback, status, graph);
        using var viewer = new CompositionViewerViewModel(session, playback, status, frameDecoder: null, renderEngine: gpuEngine);

        // Layer stack top-to-bottom: [0] Effect Layer (Invert), [1] Red Solid, [2] Blue Solid
        var blueBottom = session.AddLayer(LayerType.Solid, "Blue Bottom", Transform.CreateDefault(1920, 1080), labelColorHex: "#0000FF");
        var redMiddle = session.AddLayer(LayerType.Solid, "Red Middle", Transform.CreateDefault(1920, 1080), labelColorHex: "#FF0000");
        var invertTop = session.AddEffectLayer(BuiltInEffectTypes.Invert, TimeSpan.Zero, TimeSpan.FromSeconds(4.0))!;

        Assert.Equal(0, comp.IndexOfLayer(invertTop.LayerId));
        Assert.Equal(1, comp.IndexOfLayer(redMiddle.LayerId));
        Assert.Equal(2, comp.IndexOfLayer(blueBottom.LayerId));

        // 1. Before drag: Invert is ABOVE Red -> GPU center is Cyan (inverted Red)
        playback.SeekToTime(1.0);
        var frameBefore = viewer.RenderGpuFrameNow()!;
        var centerBefore = SamplePixel(frameBefore, frameBefore.Width / 2, frameBefore.Height / 2);
        Assert.True(centerBefore.R < 40 && centerBefore.G > 210 && centerBefore.B > 210, $"Expected Cyan with Invert above Red, got {centerBefore}");

        // 2. Vertical drag of Effect Layer from row 0 down below Red Middle (row 1 bottom edge -> y = 58px)
        timeline.BeginLayerDragVisual(invertTop.LayerId);
        Assert.True(timeline.Layers[0].IsDragging);
        var targetCompIdx = timeline.UpdateLayerDragVerticalTarget(invertTop.LayerId, contentY: 58.0);
        Assert.True(timeline.IsDragReordering);
        Assert.Equal(1, targetCompIdx);
        Assert.True(timeline.DropIndicatorTopPx > 32.0);

        var undoBeforeRowDrag = undoRedo.UndoCount;
        Assert.True(timeline.CommitRowReorder(invertTop.LayerId, targetCompIdx));
        Assert.False(timeline.IsDragReordering);
        Assert.Equal(undoBeforeRowDrag + 1, undoRedo.UndoCount);
        Assert.Equal(0, comp.IndexOfLayer(redMiddle.LayerId));
        Assert.Equal(1, comp.IndexOfLayer(invertTop.LayerId));

        // GPU compositing immediately updates: Red is now ABOVE Invert -> center is Red!
        var frameAfter = viewer.RenderGpuFrameNow()!;
        var centerAfter = SamplePixel(frameAfter, frameAfter.Width / 2, frameAfter.Height / 2);
        Assert.True(centerAfter.R > 210 && centerAfter.G < 40 && centerAfter.B < 40, $"Expected Red after dragging Invert below Red, got {centerAfter}");

        // 3. Horizontal snapping to playhead (t = 2.0s) when IsSnappingEnabled = true
        playback.SeekToTime(2.0);
        timeline.IsSnappingEnabled = true;
        var snappedStart = timeline.SnapClipStartSeconds(invertTop.LayerId, rawStartSeconds: 1.96, durationSeconds: 4.0);
        Assert.Equal(2.0, snappedStart, precision: 3);

        timeline.IsSnappingEnabled = false;
        var unsnappedStart = timeline.SnapClipStartSeconds(invertTop.LayerId, rawStartSeconds: 1.96, durationSeconds: 4.0);
        Assert.Equal(1.96, unsnappedStart, precision: 3);

        // 4. Combined 2D clip drag (horizontal time shift 0s -> 2s AND vertical reorder row 1 -> row 0) = SINGLE Undo entry
        var invertItem = timeline.Layers.First(l => l.LayerId == invertTop.LayerId);
        var undoBefore2D = undoRedo.UndoCount;
        timeline.BeginLayerDragVisual(invertTop.LayerId);
        timeline.PreviewClipTiming(invertItem, newStartSeconds: 2.0, newDurationSeconds: 4.0);
        var backToTopIdx = timeline.UpdateLayerDragVerticalTarget(invertTop.LayerId, contentY: 4.0);
        Assert.Equal(0, backToTopIdx);
        timeline.CommitClipTimingAndOptionalReorder(invertItem, 0.0, 4.0, 2.0, 4.0, backToTopIdx);

        Assert.Equal(undoBefore2D + 1, undoRedo.UndoCount);
        Assert.Equal(0, comp.IndexOfLayer(invertTop.LayerId));
        Assert.Equal(2.0, invertTop.StartTime.TotalSeconds, precision: 3);

        // Single Undo reverts BOTH the vertical track reorder AND the horizontal time move!
        Assert.True(undoRedo.Undo());
        Assert.Equal(1, comp.IndexOfLayer(invertTop.LayerId));
        Assert.Equal(0.0, invertTop.StartTime.TotalSeconds, precision: 3);

        // 5. Locked layer cannot be dragged or reordered
        session.SetLayerLocked(invertTop.LayerId, true);
        Assert.False(timeline.CommitRowReorder(invertTop.LayerId, 0));
        Assert.False(session.ReorderLayer(invertTop.LayerId, 0));
        Assert.Equal(1, comp.IndexOfLayer(invertTop.LayerId));
        session.SetLayerLocked(invertTop.LayerId, false);

        // 6. Move Up / Move Down buttons still work
        timeline.MoveLayerUpCommand.Execute(timeline.Layers.First(l => l.LayerId == invertTop.LayerId));
        Assert.Equal(0, comp.IndexOfLayer(invertTop.LayerId));
        timeline.MoveLayerDownCommand.Execute(timeline.Layers.First(l => l.LayerId == invertTop.LayerId));
        Assert.Equal(1, comp.IndexOfLayer(invertTop.LayerId));
    }

    private static (int MinX, int MaxX, int MinY, int MaxY, int Width, int Height) MeasureBrightCoreBounds(GpuRenderedFrame frame)
    {
        int minX = frame.Width, maxX = -1, minY = frame.Height, maxY = -1;
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width; x++)
            {
                var (r, g, b, _) = SamplePixel(frame, x, y);
                if (r > 210 && g > 210 && b > 210)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            return (0, 0, 0, 0, 0, 0);
        }

        return (minX, maxX, minY, maxY, maxX - minX + 1, maxY - minY + 1);
    }

    private static (byte R, byte G, byte B, byte A) SamplePixel(GpuRenderedFrame frame, int x, int y)
    {
        x = Math.Clamp(x, 0, frame.Width - 1);
        y = Math.Clamp(y, 0, frame.Height - 1);
        var idx = (y * frame.StrideBytes) + (x * 4);
        return (frame.BgraPixels[idx + 2], frame.BgraPixels[idx + 1], frame.BgraPixels[idx + 0], frame.BgraPixels[idx + 3]);
    }

    private static bool FramesDiffer(GpuRenderedFrame a, GpuRenderedFrame b)
    {
        if (a.BgraPixels.Length != b.BgraPixels.Length)
        {
            return true;
        }

        int diffCount = 0;
        for (var i = 0; i < a.BgraPixels.Length; i += 4)
        {
            if (Math.Abs(a.BgraPixels[i] - b.BgraPixels[i]) > 6 ||
                Math.Abs(a.BgraPixels[i + 1] - b.BgraPixels[i + 1]) > 6 ||
                Math.Abs(a.BgraPixels[i + 2] - b.BgraPixels[i + 2]) > 6)
            {
                diffCount++;
                if (diffCount > 20)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasColorChannelDivergence(GpuRenderedFrame frame)
    {
        int divergentPixels = 0;
        for (var i = 0; i < frame.BgraPixels.Length; i += 4)
        {
            var b = frame.BgraPixels[i];
            var r = frame.BgraPixels[i + 2];
            if (Math.Abs(r - b) > 50)
            {
                divergentPixels++;
                if (divergentPixels > 25)
                {
                    return true;
                }
            }
        }

        return false;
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

    private sealed class StubFileDialogService : IFileDialogService
    {
        public Task<string?> ShowOpenProjectDialogAsync() => Task.FromResult<string?>(null);
        public Task<string?> ShowSaveProjectDialogAsync(string suggestedFileName) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> ShowImportMediaDialogAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> ShowSaveExportFileDialogAsync(string suggestedFileName, ExportFormat format) => Task.FromResult<string?>(null);
        public Task<string?> ShowSelectExportFolderDialogAsync(string? suggestedFolder = null) => Task.FromResult<string?>(null);
    }

    private sealed class StubCompDialogService : ICompositionDialogService
    {
        public Task<CompositionSettingsInput?> ShowCompositionSettingsAsync(string dialogTitle, CompositionSettingsInput initialValues)
            => Task.FromResult<CompositionSettingsInput?>(null);
    }
}
