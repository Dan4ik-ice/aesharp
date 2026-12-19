using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;
using MotionStudio.Domain.Media;
using Xunit;

namespace MotionStudio.Tests;

public sealed class CoreEngineTests
{
    private static ProjectSessionService CreateSession(out UndoRedoService undoRedo, out JsonProjectSerializer serializer)
    {
        undoRedo = new UndoRedoService();
        serializer = new JsonProjectSerializer();
        return new ProjectSessionService(undoRedo, serializer);
    }

    [Fact]
    public void ProjectCreation_InitializesDefaultCompositionAndCleanState()
    {
        var session = CreateSession(out var undoRedo, out _);

        Assert.Equal("Untitled Project", session.CurrentProject.Name);
        Assert.False(session.IsDirty);
        Assert.NotNull(session.ActiveComposition);
        Assert.Equal(1920, session.ActiveComposition!.Width);
        Assert.Equal(1080, session.ActiveComposition.Height);
        Assert.Empty(session.ActiveComposition.Layers);
        Assert.False(undoRedo.CanUndo);

        session.CreateNewProject("Commercial Spot");
        Assert.Equal("Commercial Spot", session.CurrentProject.Name);
        Assert.False(session.IsDirty);
        Assert.NotNull(session.ActiveComposition);
    }

    [Fact]
    public void CompositionManagement_CreateRenameDeleteAndValidate()
    {
        var session = CreateSession(out _, out _);

        var second = session.CreateComposition("Intro 4K", 3840, 2160, 60.0, TimeSpan.FromSeconds(15));
        Assert.Equal(2, session.CurrentProject.Compositions.Count);
        Assert.Same(second, session.ActiveComposition);
        Assert.True(session.IsDirty);

        session.RenameComposition(second.CompositionId, "Intro UHD");
        Assert.Equal("Intro UHD", second.Name);

        Assert.Throws<DomainValidationException>(() =>
            session.UpdateCompositionSettings(second.CompositionId, "Bad", 0, 1080, 30, TimeSpan.FromSeconds(5)));
        Assert.Throws<DomainValidationException>(() =>
            session.UpdateCompositionSettings(second.CompositionId, "Bad", 1920, 1080, 0, TimeSpan.FromSeconds(5)));

        Assert.True(session.DeleteComposition(second.CompositionId));
        Assert.Single(session.CurrentProject.Compositions);
        // Last remaining composition cannot be deleted
        Assert.False(session.DeleteComposition(session.ActiveComposition!.CompositionId));
    }

    [Theory]
    [InlineData(LayerType.Text)]
    [InlineData(LayerType.Image)]
    [InlineData(LayerType.Video)]
    [InlineData(LayerType.Shape)]
    [InlineData(LayerType.Solid)]
    [InlineData(LayerType.Audio)]
    public void LayerCreation_SupportsAllInitialLayerTypes(LayerType layerType)
    {
        var session = CreateSession(out _, out _);
        var initialCount = session.ActiveComposition!.Layers.Count;

        var layer = session.AddLayer(layerType);

        Assert.Equal(layerType, layer.LayerType);
        Assert.Equal(initialCount + 1, session.ActiveComposition.Layers.Count);
        Assert.Same(layer, session.SelectedLayer);
    }

    [Fact]
    public void LayerSelectionDeletionAndReordering_WorkAndSupportUndoRedo()
    {
        var session = CreateSession(out var undoRedo, out _);
        var comp = session.ActiveComposition!;
        var second = session.AddLayer(LayerType.Shape, "Second Layer");
        var first = session.AddLayer(LayerType.Text, "First Layer");
        Assert.Same(first, comp.Layers[0]);
        Assert.Same(second, comp.Layers[1]);

        session.SelectLayer(second.LayerId);
        Assert.Same(second, session.SelectedLayer);

        // Reorder second layer to top (index 0)
        Assert.True(session.ReorderLayer(second.LayerId, 0));
        Assert.Same(second, comp.Layers[0]);
        Assert.Same(first, comp.Layers[1]);

        Assert.True(undoRedo.Undo());
        Assert.Same(first, comp.Layers[0]);
        Assert.Same(second, comp.Layers[1]);

        Assert.True(undoRedo.Redo());
        Assert.Same(second, comp.Layers[0]);

        // Delete & Undo
        Assert.True(session.RemoveLayer(second.LayerId));
        Assert.Null(comp.FindLayer(second.LayerId));

        Assert.True(undoRedo.Undo());
        Assert.Same(second, comp.FindLayer(second.LayerId));
    }

    [Fact]
    public void TransformAndLayerFlags_UpdateAndUndoRedoCleanly()
    {
        var session = CreateSession(out var undoRedo, out _);
        var layer = session.AddLayer(LayerType.Text, "Hero Layer");
        undoRedo.Clear();
        var originalTransform = layer.Transform with { };

        var updated = originalTransform with
        {
            PositionX = 400,
            PositionY = 300,
            ScaleX = 125,
            ScaleY = 125,
            Rotation = 35,
            AnchorPointX = 12,
            AnchorPointY = -8
        };

        session.UpdateLayerTransform(layer.LayerId, updated);
        Assert.Equal(updated, layer.Transform);

        // Rapid consecutive transform updates merge into a single undo entry
        session.UpdateLayerTransform(layer.LayerId, updated with { PositionX = 450 });
        Assert.Equal(1, undoRedo.UndoCount);

        undoRedo.Undo();
        Assert.Equal(originalTransform, layer.Transform);

        undoRedo.Redo();
        Assert.Equal(450, layer.Transform.PositionX);

        // Rename, Visibility, Lock undo/redo
        var originalName = layer.Name;
        session.RenameLayer(layer.LayerId, "Renamed Hero");
        Assert.Equal("Renamed Hero", layer.Name);
        undoRedo.Undo();
        Assert.Equal(originalName, layer.Name);

        session.SetLayerVisibility(layer.LayerId, false);
        Assert.False(layer.IsVisible);
        undoRedo.Undo();
        Assert.True(layer.IsVisible);

        session.SetLayerLocked(layer.LayerId, true);
        Assert.True(layer.IsLocked);
        undoRedo.Undo();
        Assert.False(layer.IsLocked);
    }

    [Fact]
    public async Task Serialization_RoundTripsFullProjectAndPreservesIds()
    {
        var session = CreateSession(out _, out var serializer);
        session.RenameProject("Broadcast Package");
        var customLayer = session.AddLayer(LayerType.Video, "Intro Clip");
        session.UpdateLayerTransform(
            customLayer.LayerId,
            customLayer.Transform with { PositionX = 777, Rotation = 15, AnchorPointX = 50 });
        session.SetLayerOpacity(customLayer.LayerId, 82);

        var tempFile = Path.Combine(Path.GetTempPath(), $"ms_test_{Guid.NewGuid():N}.motionstudio");
        try
        {
            var saveResult = await session.SaveProjectAsAsync(tempFile);
            Assert.True(saveResult.IsSuccess);
            Assert.False(session.IsDirty);

            var reopenSession = CreateSession(out _, out _);
            var openResult = await reopenSession.OpenProjectAsync(tempFile);

            Assert.True(openResult.IsSuccess);
            Assert.Equal(session.CurrentProject.ProjectId, reopenSession.CurrentProject.ProjectId);
            Assert.Equal("Broadcast Package", reopenSession.CurrentProject.Name);
            Assert.Equal(tempFile, reopenSession.CurrentProject.FilePath);
            Assert.False(reopenSession.IsDirty);

            var restoredLayer = reopenSession.ActiveComposition!.FindLayer(customLayer.LayerId);
            Assert.NotNull(restoredLayer);
            Assert.Equal("Intro Clip", restoredLayer!.Name);
            Assert.Equal(LayerType.Video, restoredLayer.LayerType);
            Assert.Equal(777, restoredLayer.Transform.PositionX);
            Assert.Equal(15, restoredLayer.Transform.Rotation);
            Assert.Equal(50, restoredLayer.Transform.AnchorPointX);
            Assert.Equal(82, restoredLayer.Opacity);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not valid json")]
    [InlineData("{\"formatVersion\":0,\"name\":\"Test\",\"compositions\":[]}")]
    [InlineData("{\"formatVersion\":999,\"name\":\"Future\",\"compositions\":[]}")]
    [InlineData("{\"formatVersion\":1,\"projectId\":\"11111111-1111-1111-1111-111111111111\",\"name\":\"NoComps\",\"compositions\":[]}")]
    public void Deserialization_HandlesInvalidProjectDataGracefully(string invalidJson)
    {
        var serializer = new JsonProjectSerializer();
        var result = serializer.Deserialize(invalidJson);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Project);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public async Task EndToEnd_CreateRenameDuplicateDeleteUndoRedoReorderSaveReopen()
    {
        var session = CreateSession(out var undoRedo, out _);
        var comp = session.ActiveComposition!;
        session.AddLayer(LayerType.Solid, "Base Background");
        session.AddLayer(LayerType.Shape, "Mid Graphic");
        var initialCount = comp.Layers.Count;

        // 1. Create a layer
        var created = session.AddLayer(LayerType.Text, "Lower Third");
        Assert.Equal(initialCount + 1, comp.Layers.Count);

        // 2. Rename it
        session.RenameLayer(created.LayerId, "Main Lower Third");
        Assert.Equal("Main Lower Third", created.Name);

        // 3. Duplicate it
        var duplicate = session.DuplicateLayer(created.LayerId);
        Assert.NotNull(duplicate);
        Assert.Equal(initialCount + 2, comp.Layers.Count);

        // 4. Delete the duplicate
        var deletedIndex = comp.IndexOfLayer(duplicate!.LayerId);
        Assert.True(session.RemoveLayer(duplicate.LayerId));
        Assert.Null(comp.FindLayer(duplicate.LayerId));
        Assert.Equal(initialCount + 1, comp.Layers.Count);

        // 5. Undo deletion -> restores layer with original properties & position
        Assert.True(undoRedo.Undo());
        Assert.NotNull(comp.FindLayer(duplicate.LayerId));
        Assert.Equal(deletedIndex, comp.IndexOfLayer(duplicate.LayerId));
        Assert.Equal(duplicate.Name, comp.FindLayer(duplicate.LayerId)!.Name);

        // 6. Redo deletion
        Assert.True(undoRedo.Redo());
        Assert.Null(comp.FindLayer(duplicate.LayerId));

        // 7. Reorder layers (move created layer from index 0 to index 2)
        Assert.True(session.ReorderLayer(created.LayerId, 2));
        Assert.Equal(2, comp.IndexOfLayer(created.LayerId));

        // 8. Save and reopen project -> preserves layer names, order, and properties
        var tempFile = Path.Combine(Path.GetTempPath(), $"ms_e2e_{Guid.NewGuid():N}.motionstudio");
        try
        {
            var saveResult = await session.SaveProjectAsAsync(tempFile);
            Assert.True(saveResult.IsSuccess);

            var reopened = CreateSession(out _, out _);
            var openResult = await reopened.OpenProjectAsync(tempFile);
            Assert.True(openResult.IsSuccess);

            var reopenedComp = reopened.ActiveComposition!;
            Assert.Equal(comp.Layers.Count, reopenedComp.Layers.Count);
            Assert.Equal("Main Lower Third", reopenedComp.Layers[2].Name);
            Assert.Equal(created.LayerId, reopenedComp.Layers[2].LayerId);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public async Task LayerCrop_AspectRatioCalculationUndoRedoAndJsonPersistence_WorkCleanly()
    {
        // 1. 16:10 (1600x1000) -> 1:1 square should center-crop horizontally to 62.5% width
        var squareFrom16x10 = CropRect.CalculateForPreset(CropAspectPreset.Square1x1, 1600, 1000);
        Assert.Equal(0.1875, squareFrom16x10.Left, 4);
        Assert.Equal(0.8125, squareFrom16x10.Right, 4);
        Assert.Equal(0.0, squareFrom16x10.Top, 4);
        Assert.Equal(1.0, squareFrom16x10.Bottom, 4);
        Assert.True(squareFrom16x10.IsCropped);

        // 16:9 -> 9:16 vertical crop
        var verticalFrom16x9 = CropRect.CalculateForPreset(CropAspectPreset.Portrait9x16, 1920, 1080);
        Assert.Equal(0.0, verticalFrom16x9.Top, 4);
        Assert.Equal(1.0, verticalFrom16x9.Bottom, 4);
        Assert.Equal((9.0 / 16.0) / (16.0 / 9.0), verticalFrom16x9.Width, 3);

        // 2. Session UpdateLayerCrop + Undo / Redo + JSON roundtrip
        var session = CreateSession(out var undoRedo, out _);
        var imgLayer = session.AddLayer(LayerType.Image, "Hero Photo");

        session.UpdateLayerCrop(imgLayer.LayerId, squareFrom16x10, CropAspectPreset.Square1x1);
        Assert.Equal(squareFrom16x10, imgLayer.Crop);
        Assert.Equal(CropAspectPreset.Square1x1, imgLayer.CropAspectPreset);

        Assert.True(undoRedo.Undo());
        Assert.Equal(CropRect.Full, imgLayer.Crop);
        Assert.Equal(CropAspectPreset.Original, imgLayer.CropAspectPreset);

        Assert.True(undoRedo.Redo());
        Assert.Equal(squareFrom16x10, imgLayer.Crop);

        var tempFile = Path.Combine(Path.GetTempPath(), $"ms_crop_{Guid.NewGuid():N}.motionstudio");
        try
        {
            var saveResult = await session.SaveProjectAsAsync(tempFile);
            Assert.True(saveResult.IsSuccess);

            var reopened = CreateSession(out _, out _);
            var openResult = await reopened.OpenProjectAsync(tempFile);
            Assert.True(openResult.IsSuccess);

            var restored = reopened.ActiveComposition!.FindLayer(imgLayer.LayerId)!;
            Assert.Equal(0.1875, restored.Crop.Left, 4);
            Assert.Equal(0.8125, restored.Crop.Right, 4);
            Assert.Equal(CropAspectPreset.Square1x1, restored.CropAspectPreset);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public async Task Phase85_FullRoundTripSerialization_RestoresAllCompositionsLayersMediaKeyframesEffectsAndCrop()
    {
        var session = CreateSession(out var undoRedo, out var serializer);
        session.RenameProject("Phase 8.5 Master Project");

        // Add media asset reference
        var fakeMediaPath = Path.Combine(Path.GetTempPath(), $"ms_roundtrip_media_{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(fakeMediaPath, [1, 2, 3, 4]);

        var tempProjectFile = Path.Combine(Path.GetTempPath(), $"ms_phase85_{Guid.NewGuid():N}.motionstudio");
        try
        {
            var mediaAsset = new MediaAsset(
                Guid.NewGuid(),
                fakeMediaPath,
                "HeroBanner.png",
                MediaType.Image,
                width: 1920,
                height: 1080,
                status: MediaImportStatus.Ready);
            session.CurrentProject.AddMediaAsset(mediaAsset);

            // Second composition made active
            var comp2 = session.CreateComposition("Secondary 60fps Comp", 2560, 1440, 60.0, TimeSpan.FromSeconds(12));
            Assert.Equal(comp2.CompositionId, session.CurrentProject.ActiveCompositionId);

            // Image layer with CropRect, Bezier keyframes, chained effects (one animated, one disabled with color)
            var imgLayer = session.AddMediaLayer(mediaAsset.AssetId, 1280, 720)!;
            imgLayer.BlendMode = BlendMode.Screen;
            imgLayer.LabelColorHex = "#4389D8";
            imgLayer.SetTiming(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(6.5));
            session.UpdateLayerTransform(imgLayer.LayerId, imgLayer.Transform with
            {
                PositionX = 1100,
                PositionY = 640,
                ScaleX = 85.5,
                ScaleY = 90.0,
                Rotation = -12.5,
                AnchorPointX = 15.0,
                AnchorPointY = -10.0
            });
            session.SetLayerOpacity(imgLayer.LayerId, 76.5);

            var crop = new CropRect(0.1, 0.05, 0.85, 0.95);
            session.UpdateLayerCrop(imgLayer.LayerId, crop, CropAspectPreset.Free);

            var kf0 = session.AddOrUpdateKeyframe(imgLayer.LayerId, AnimatedPropertyType.PositionX, 0, 400.0, KeyframeInterpolation.Bezier);
            session.UpdateKeyframeInterpolation(
                imgLayer.LayerId,
                AnimatedPropertyType.PositionX,
                kf0.KeyframeId,
                KeyframeInterpolation.Bezier,
                new BezierHandle(0.6, 0.9),
                new BezierHandle(0.3, 0.1));
            session.AddOrUpdateKeyframe(imgLayer.LayerId, AnimatedPropertyType.PositionX, 60, 1400.0, KeyframeInterpolation.EaseInOut);

            var blur = session.AddEffect(imgLayer.LayerId, BuiltInEffectTypes.GaussianBlur)!;
            session.AddOrUpdateEffectKeyframe(imgLayer.LayerId, blur.EffectId, "radius", 0, 8.0);
            session.AddOrUpdateEffectKeyframe(imgLayer.LayerId, blur.EffectId, "radius", 60, 32.0);

            var glow = session.AddEffect(imgLayer.LayerId, BuiltInEffectTypes.Glow)!;
            session.SetEffectParameterColor(imgLayer.LayerId, glow.EffectId, "color", "#3BB273");
            session.SetEffectEnabled(imgLayer.LayerId, glow.EffectId, false);

            // Text layer with custom text content and locked flag
            var textLayer = session.AddLayer(LayerType.Text, "Headline");
            session.SetLayerText(textLayer.LayerId, "Stabilized Studio");
            session.SetLayerVisibility(textLayer.LayerId, false);
            session.SetLayerLocked(textLayer.LayerId, true);

            // Locked layer guards prevent accidental deletion, rename, transform, or text edits
            Assert.False(session.RemoveLayer(textLayer.LayerId));
            session.RenameLayer(textLayer.LayerId, "ShouldNotRename");
            Assert.Equal("Headline", textLayer.Name);
            session.SetLayerText(textLayer.LayerId, "ShouldNotChange");
            Assert.Equal("Stabilized Studio", textLayer.TextContent);

            var saveResult = await session.SaveProjectAsAsync(tempProjectFile);
            Assert.True(saveResult.IsSuccess);

            var reopened = CreateSession(out _, out _);
            var openResult = await reopened.OpenProjectAsync(tempProjectFile);
            Assert.True(openResult.IsSuccess, openResult.ErrorMessage);

            Assert.Equal(2, reopened.CurrentProject.Compositions.Count);
            Assert.Equal(comp2.CompositionId, reopened.CurrentProject.ActiveCompositionId);
            Assert.Single(reopened.CurrentProject.MediaAssets);
            Assert.Equal(mediaAsset.AssetId, reopened.CurrentProject.MediaAssets[0].AssetId);

            var restoredImg = reopened.ActiveComposition!.FindLayer(imgLayer.LayerId)!;
            Assert.Equal(BlendMode.Screen, restoredImg.BlendMode);
            Assert.Equal("#4389D8", restoredImg.LabelColorHex);
            Assert.Equal(1.5, restoredImg.StartTime.TotalSeconds, 3);
            Assert.Equal(6.5, restoredImg.Duration.TotalSeconds, 3);
            Assert.Equal(85.5, restoredImg.Transform.ScaleX, 2);
            Assert.Equal(-12.5, restoredImg.Transform.Rotation, 2);
            Assert.Equal(15.0, restoredImg.Transform.AnchorPointX, 2);
            Assert.Equal(76.5, restoredImg.Opacity, 2);
            Assert.Equal(crop, restoredImg.Crop);
            Assert.Equal(CropAspectPreset.Free, restoredImg.CropAspectPreset);

            var restoredPosProp = restoredImg.GetAnimatedProperty(AnimatedPropertyType.PositionX)!;
            Assert.Equal(2, restoredPosProp.Keyframes.Count);
            Assert.Equal(KeyframeInterpolation.Bezier, restoredPosProp.Keyframes[0].Interpolation);
            Assert.Equal(0.3, restoredPosProp.Keyframes[0].OutHandle!.X, 3);

            Assert.Equal(2, restoredImg.Effects.Count);
            Assert.Equal(20.0, restoredImg.Effects[0].EvaluateNumeric("radius", 30), 2);
            Assert.False(restoredImg.Effects[1].IsEnabled);
            Assert.Equal("#3BB273", restoredImg.Effects[1].GetColorHex("color"));

            var restoredText = reopened.ActiveComposition.FindLayer(textLayer.LayerId)!;
            Assert.Equal("Stabilized Studio", restoredText.TextContent);
            Assert.False(restoredText.IsVisible);
            Assert.True(restoredText.IsLocked);

            // Malformed JSON edge cases fail gracefully instead of throwing unhandled exceptions
            var dupLayerJson = """
                {
                  "formatVersion": 1,
                  "projectId": "11111111-1111-1111-1111-111111111111",
                  "name": "DupTest",
                  "compositions": [{
                    "compositionId": "22222222-2222-2222-2222-222222222222",
                    "name": "Main",
                    "width": 1920,
                    "height": 1080,
                    "frameRate": 30,
                    "durationSeconds": 10,
                    "layers": [
                      { "layerId": "33333333-3333-3333-3333-333333333333", "name": "A", "layerType": "Solid", "durationSeconds": 5 },
                      { "layerId": "33333333-3333-3333-3333-333333333333", "name": "B", "layerType": "Solid", "durationSeconds": 5 }
                    ]
                  }]
                }
                """;
            var dupRes = serializer.Deserialize(dupLayerJson);
            Assert.False(dupRes.IsSuccess);
            Assert.Null(dupRes.Project);
        }
        finally
        {
            if (File.Exists(fakeMediaPath)) File.Delete(fakeMediaPath);
            if (File.Exists(tempProjectFile)) File.Delete(tempProjectFile);
        }
    }
}
