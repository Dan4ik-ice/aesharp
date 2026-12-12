using Avalonia;
using Avalonia.Controls;
using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.UI.Services;
using MotionStudio.UI.ViewModels;
using MotionStudio.UI.Views;
using Xunit;

namespace MotionStudio.Tests;

public sealed class UiInteractionTests
{
    private sealed class StubFileDialogService : IFileDialogService
    {
        public Task<string?> ShowOpenProjectDialogAsync() => Task.FromResult<string?>(null);
        public Task<string?> ShowSaveProjectDialogAsync(string suggestedFileName) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> ShowImportMediaDialogAsync() => Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class StubCompositionDialogService : ICompositionDialogService
    {
        public Task<CompositionSettingsInput?> ShowCompositionSettingsAsync(
            string dialogTitle,
            CompositionSettingsInput initialValues)
            => Task.FromResult<CompositionSettingsInput?>(initialValues);
    }

    private static (
        ProjectSessionService Session,
        UndoRedoService UndoRedo,
        PlaybackService Playback,
        StudioStatusService Status,
        ProjectPanelViewModel ProjectPanel,
        CompositionViewerViewModel CompositionViewer,
        TimelinePanelViewModel Timeline,
        PropertiesPanelViewModel Properties,
        EffectsPanelViewModel Effects,
        GraphEditorViewModel GraphEditor) CreateWorkspace()
    {
        var undoRedo = new UndoRedoService();
        var serializer = new JsonProjectSerializer();
        var session = new ProjectSessionService(undoRedo, serializer);
        var playback = new PlaybackService();
        var status = new StudioStatusService();
        var compDialog = new StubCompositionDialogService();
        var fileDialog = new StubFileDialogService();

        var projectPanel = new ProjectPanelViewModel(session, status, compDialog, fileDialog);
        var compositionViewer = new CompositionViewerViewModel(session, playback, status);
        var graphEditor = new GraphEditorViewModel(session, playback, status);
        var timeline = new TimelinePanelViewModel(session, playback, status, graphEditor);
        var properties = new PropertiesPanelViewModel(session, playback, status);
        var effects = new EffectsPanelViewModel(status, session);

        return (session, undoRedo, playback, status, projectPanel, compositionViewer, timeline, properties, effects, graphEditor);
    }

    [Fact]
    public void Timeline_SeekAndPlaybackControls_UpdateTimecodeAndPlayhead()
    {
        var (_, _, _, _, _, _, timeline, _, _, _) = CreateWorkspace();

        timeline.SeekToPixelCommand.Execute(320.0);
        Assert.Equal(4.0, timeline.CurrentTimeSeconds, 2);
        Assert.InRange(timeline.PlayheadLeftPx, 319.0, 321.0);
        Assert.Equal("00:00:04:00", timeline.TimecodeDisplay);

        timeline.TogglePlayCommand.Execute(null);
        Assert.True(timeline.IsPlaying);

        timeline.StopCommand.Execute(null);
        Assert.False(timeline.IsPlaying);
        Assert.Equal(0.0, timeline.CurrentTimeSeconds, 3);
        Assert.Equal("00:00:00:00", timeline.TimecodeDisplay);
    }

    [Fact]
    public void Timeline_LayerSelectionAndEdits_SyncWithPropertiesAndSession()
    {
        var (session, _, _, _, _, _, timeline, properties, _, _) = CreateWorkspace();
        session.AddLayer(LayerType.Solid, "Base Layer");
        session.AddLayer(LayerType.Text, "Top Layer");

        var secondLayerItem = timeline.Layers[1];
        timeline.SelectLayerCommand.Execute(secondLayerItem);

        Assert.Equal(secondLayerItem.LayerId, session.SelectedLayer!.LayerId);
        Assert.Equal(secondLayerItem.LayerId, properties.SelectedLayer!.LayerId);
        Assert.Equal((decimal)session.SelectedLayer.Transform.ScaleX, properties.ScaleX);

        properties.PositionX = 1234.5m;
        properties.PositionY = 678.0m;
        properties.AnchorPointX = 15m;
        properties.ScaleX = 150m;
        properties.Rotation = 45m;
        properties.Opacity = 62.0;

        var layer = session.SelectedLayer!;
        Assert.Equal(1234.5, layer.Transform.PositionX, 2);
        Assert.Equal(678.0, layer.Transform.PositionY, 2);
        Assert.Equal(15.0, layer.Transform.AnchorPointX, 2);
        Assert.Equal(150.0, layer.Transform.ScaleX, 2);
        Assert.Equal(150.0, layer.Transform.ScaleY, 2);
        Assert.Equal(45.0, layer.Transform.Rotation, 2);
        Assert.Equal(62.0, layer.Opacity, 2);
        Assert.Equal(62m, properties.OpacityNumeric);
    }

    [Fact]
    public void Timeline_AddRenameAndDeleteLayer_ReflectInRealComposition()
    {
        var (session, undoRedo, _, _, _, _, timeline, _, _, _) = CreateWorkspace();
        var initialCount = timeline.Layers.Count;

        timeline.AddLayerCommand.Execute(LayerType.Image);
        Assert.Equal(initialCount + 1, timeline.Layers.Count);
        Assert.Equal(LayerType.Image, session.SelectedLayer!.LayerType);

        timeline.BeginRenameSelectedLayerCommand.Execute(null);
        var selectedRow = timeline.SelectedLayer!;
        Assert.True(selectedRow.IsRenaming);
        selectedRow.EditableName = "Product Shot";
        timeline.CommitLayerRenameCommand.Execute(selectedRow);
        Assert.Equal("Product Shot", session.SelectedLayer.Name);

        timeline.RemoveSelectedLayerCommand.Execute(null);
        Assert.Equal(initialCount, timeline.Layers.Count);

        Assert.True(undoRedo.Undo());
        Assert.Equal(initialCount + 1, timeline.Layers.Count);
    }

    [Fact]
    public void ProjectPanel_FolderToggleAndCompositionSelection_WorkCorrectly()
    {
        var (session, _, _, _, projectPanel, _, _, _, _, _) = CreateWorkspace();
        var secondComp = session.CreateComposition("Secondary Comp", 1280, 720, 24.0);

        var compsFolder = projectPanel.Items[0];
        Assert.True(compsFolder.IsExpanded);

        projectPanel.ActivateItemCommand.Execute(compsFolder);
        Assert.False(compsFolder.IsExpanded);

        projectPanel.ActivateItemCommand.Execute(compsFolder);
        Assert.True(compsFolder.IsExpanded);

        var firstCompNode = compsFolder.Children[0];
        projectPanel.ActivateItemCommand.Execute(firstCompNode);
        Assert.NotEqual(secondComp.CompositionId, session.ActiveComposition!.CompositionId);
    }

    [Fact]
    public void EffectsPanel_SearchSelectAndApply_ProvideFeedback()
    {
        var (session, _, _, _, _, _, _, _, effects, _) = CreateWorkspace();
        session.AddLayer(LayerType.Solid, "Effect Target");

        effects.SearchQuery = "Blur";
        Assert.Single(effects.Categories);
        Assert.Equal(2, effects.Categories[0].Effects.Count);

        effects.SearchQuery = "Gaussian";
        Assert.Single(effects.Categories);
        Assert.Single(effects.Categories[0].Effects);

        var blur = effects.Categories[0].Effects[0];
        effects.SelectEffectCommand.Execute(blur);
        Assert.True(blur.IsSelected);
        Assert.Same(blur, effects.SelectedEffect);

        effects.ApplyEffectCommand.Execute(null);
        Assert.True(effects.HasAppliedFeedback);
        Assert.Contains("Gaussian Blur", effects.FeedbackMessage);
        Assert.Single(session.SelectedLayer!.Effects);
    }

    [Fact]
    public async Task EndToEnd_KeyframeCreationEvaluationGraphAndPersistence_WorkThroughUiViewModels()
    {
        var (session, _, playback, _, _, _, timeline, properties, _, graphEditor) = CreateWorkspace();
        session.AddLayer(LayerType.Shape, "Animated Card");

        // 1. Select a layer
        var layerItem = timeline.Layers[0];
        timeline.SelectLayerCommand.Execute(layerItem);
        timeline.ToggleLayerExpandCommand.Execute(layerItem);
        Assert.True(layerItem.IsExpanded);
        Assert.Equal(6, layerItem.PropertyTracks.Count);

        // 2. Select Position X
        var posXTrack = layerItem.PropertyTracks[0];
        Assert.Equal(AnimatedPropertyType.PositionX, posXTrack.PropertyType);
        timeline.SelectPropertyTrackCommand.Execute(posXTrack);
        Assert.Equal(AnimatedPropertyType.PositionX, graphEditor.SelectedProperty);

        // 3. Move playhead to frame 0
        playback.SeekToFrame(0);

        // 4. Set Position X to 200
        properties.PositionX = 200m;

        // 5. Add a keyframe
        properties.ToggleKeyframeCommand.Execute(AnimatedPropertyType.PositionX);
        Assert.True(properties.HasPositionXKeyframe);

        // 6. Move playhead to frame 60
        playback.SeekToFrame(60);

        // 7. Set Position X to 800
        properties.PositionX = 800m;
        Assert.Equal(800m, properties.PositionX);

        // 8. Add another keyframe (must NOT delete or revert to 200!)
        properties.ToggleKeyframeCommand.Execute(AnimatedPropertyType.PositionX);
        Assert.True(properties.HasPositionXKeyframe);

        // 9. Verify two keyframe diamonds appear in Timeline sub-track & Graph Editor
        var updatedLayerItem = timeline.Layers[0];
        var updatedPosXTrack = updatedLayerItem.PropertyTracks[0];
        Assert.Equal(2, updatedPosXTrack.Keyframes.Count);
        Assert.Equal(2, graphEditor.Nodes.Count);
        Assert.Equal(200.0, updatedPosXTrack.Keyframes[0].Value);
        Assert.Equal(800.0, updatedPosXTrack.Keyframes[1].Value);

        // Verify Graph Editor curve is NOT a flat line
        var minY = graphEditor.CurvePoints.Min(p => p.Y);
        var maxY = graphEditor.CurvePoints.Max(p => p.Y);
        Assert.True(maxY - minY > 10.0);

        // 10. Verify evaluated value changes between frames (midpoint frame 30 == 500)
        playback.SeekToFrame(30);
        Assert.Equal(500m, properties.PositionX);

        // Verify mouse click creation on sub-track respects zoom & pixel->frame conversion
        timeline.ZoomInTimelineCommand.Execute(null); // 80 * 1.25 = 100 px/sec
        var clickedPixel = (90.0 / timeline.FrameRate) * timeline.PixelsPerSecond;
        var addedByMouse = timeline.AddKeyframeOnTrackAtPixel(updatedPosXTrack, clickedPixel);
        Assert.NotNull(addedByMouse);
        Assert.Equal(90L, addedByMouse!.Frame);
        Assert.Equal(3, timeline.Layers[0].PropertyTracks[0].Keyframes.Count);

        // Remove frame 90 so 2 remain, then test save & reopen
        playback.SeekToFrame(90);
        timeline.TogglePropertyKeyframeCommand.Execute(timeline.Layers[0].PropertyTracks[0]);
        Assert.Equal(2, timeline.Layers[0].PropertyTracks[0].Keyframes.Count);

        // 11-12. Save and reopen project -> both keyframes remain
        var tempFile = Path.Combine(Path.GetTempPath(), $"ms_ui_kf_{Guid.NewGuid():N}.motionstudio");
        try
        {
            var saveResult = await session.SaveProjectAsAsync(tempFile);
            Assert.True(saveResult.IsSuccess);

            var (_, _, _, _, _, _, reopenedTimeline, _, _, _) = CreateWorkspace();
            // Open via underlying session
            var newSession = new ProjectSessionService(new UndoRedoService(), new JsonProjectSerializer());
            var openResult = await newSession.OpenProjectAsync(tempFile);
            Assert.True(openResult.IsSuccess);

            var restoredProp = newSession.ActiveComposition!.Layers[0].GetAnimatedProperty(AnimatedPropertyType.PositionX)!;
            Assert.Equal(2, restoredProp.Keyframes.Count);
            Assert.Equal(0L, restoredProp.Keyframes[0].Frame);
            Assert.Equal(200.0, restoredProp.Keyframes[0].Value);
            Assert.Equal(60L, restoredProp.Keyframes[1].Frame);
            Assert.Equal(800.0, restoredProp.Keyframes[1].Value);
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
    public async Task EndToEnd_DragAndDropObjectToCompositionViewer_SelectsMovesPersistsAndSurvivesPlayheadChange()
    {
        var (session, undoRedo, playback, _, projectPanel, viewer, timeline, properties, _, _) = CreateWorkspace();

        // 1. Create a composition (1920x1080)
        var comp = session.CreateComposition("Drop Scene", 1920, 1080, 30.0, TimeSpan.FromSeconds(10));
        Assert.Same(comp, session.ActiveComposition);

        // 2. Add a supported object (Solid) and verify unsupported kinds cannot drop
        projectPanel.AddProjectAssetCommand.Execute(ProjectItemKind.Solid);
        var solidsFolder = projectPanel.Items.First(i => i.Name == "Solids");
        var addedSolidNode = solidsFolder.Children[^1];
        Assert.True(addedSolidNode.CanDrag);
        Assert.True(viewer.CanDropProjectItem(addedSolidNode));

        var footageFolder = projectPanel.Items.First(i => i.Name == "Footage");
        Assert.False(footageFolder.CanDrag);
        Assert.False(viewer.CanDropProjectItem(footageFolder));

        // 3. Drag/drop onto center-right of Composition Viewer (75% X, 25% Y)
        var dropPoint = new Point(viewer.CanvasDisplayWidth * 0.75, viewer.CanvasDisplayHeight * 0.25);
        var droppedLayer = viewer.DropProjectItemAtSurfacePoint(addedSolidNode, dropPoint);

        // 4. Confirm it appears in scene, Timeline, and is selected at drop coordinates
        Assert.NotNull(droppedLayer);
        Assert.Equal(1440.0, droppedLayer!.Transform.PositionX, 1);
        Assert.Equal(270.0, droppedLayer.Transform.PositionY, 1);
        Assert.Single(timeline.Layers);
        Assert.Same(droppedLayer, session.SelectedLayer);
        Assert.Equal(droppedLayer.LayerId, timeline.SelectedLayer!.LayerId);
        Assert.Single(viewer.ViewportLayers);
        Assert.Equal(droppedLayer.LayerId, viewer.ViewportLayers[0].LayerId);

        // 5. Select and move it inside Composition Viewer
        viewer.SelectViewportLayer(droppedLayer.LayerId);
        viewer.MoveLayerBySurfaceDelta(droppedLayer.LayerId, new Vector(-viewer.CanvasDisplayWidth * 0.25, viewer.CanvasDisplayHeight * 0.25));
        Assert.Equal(960.0, droppedLayer.Transform.PositionX, 1);
        Assert.Equal(540.0, droppedLayer.Transform.PositionY, 1);
        Assert.Equal(960.0m, properties.PositionX);
        Assert.Equal(540.0m, properties.PositionY);

        // Layer remains visible when changing playhead position
        playback.SeekToFrame(120);
        Assert.Single(viewer.ViewportLayers);
        Assert.Equal(droppedLayer.LayerId, viewer.ViewportLayers[0].LayerId);

        // Undo/Redo works
        Assert.True(undoRedo.Undo());
        Assert.Equal(1440.0, droppedLayer.Transform.PositionX, 1);
        Assert.True(undoRedo.Redo());
        Assert.Equal(960.0, droppedLayer.Transform.PositionX, 1);

        // 6-7. Save and reopen project -> layer is still present with saved position
        var tempFile = Path.Combine(Path.GetTempPath(), $"ms_dnd_{Guid.NewGuid():N}.motionstudio");
        try
        {
            var saveResult = await session.SaveProjectAsAsync(tempFile);
            Assert.True(saveResult.IsSuccess);

            var reopenSession = new ProjectSessionService(new UndoRedoService(), new JsonProjectSerializer());
            var openResult = await reopenSession.OpenProjectAsync(tempFile);
            Assert.True(openResult.IsSuccess);

            var reopenedLayer = reopenSession.ActiveComposition!.FindLayer(droppedLayer.LayerId);
            Assert.NotNull(reopenedLayer);
            Assert.Equal(droppedLayer.Name, reopenedLayer!.Name);
            Assert.Equal(960.0, reopenedLayer.Transform.PositionX, 1);
            Assert.Equal(540.0, reopenedLayer.Transform.PositionY, 1);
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
    public void Playback_PauseFreezesFrameResumeContinuesAndStopResetsToZero()
    {
        var (_, _, playback, _, _, viewer, timeline, _, _, _) = CreateWorkspace();

        playback.SeekToFrame(42);
        Assert.Equal(42, playback.CurrentFrame);
        Assert.Equal("00:00:01:12", timeline.TimecodeDisplay);
        Assert.Equal("00:00:01:12", viewer.Timecode);

        timeline.PlayCommand.Execute(null);
        Assert.True(timeline.IsPlaying);
        Assert.True(playback.IsPlaying);
        Assert.False(timeline.PlayCommand.CanExecute(null));
        Assert.True(timeline.PauseCommand.CanExecute(null));

        // Pause freezes at current frame without resetting to 0
        timeline.PauseCommand.Execute(null);
        var pausedFrame = playback.CurrentFrame;
        Assert.False(timeline.IsPlaying);
        Assert.False(playback.IsPlaying);
        Assert.True(pausedFrame >= 42);
        Assert.Equal(playback.Timecode, timeline.TimecodeDisplay);
        Assert.Equal(playback.Timecode, viewer.Timecode);

        // Pressing Play after Pause continues from the exact paused frame (does not reset to 0)
        timeline.PlayCommand.Execute(null);
        Assert.True(playback.IsPlaying);
        Assert.True(playback.CurrentFrame >= pausedFrame);

        // Stop resets playback to frame 0 and syncs Timeline + Composition Viewer
        timeline.StopCommand.Execute(null);
        Assert.False(timeline.IsPlaying);
        Assert.Equal(0, playback.CurrentFrame);
        Assert.Equal("00:00:00:00", timeline.TimecodeDisplay);
        Assert.Equal("00:00:00:00", viewer.Timecode);
    }

    [Fact]
    public async Task TextLayer_EditContentInProperties_UpdatesViewerAndPersistsAcrossSaveLoad()
    {
        var (session, undoRedo, playback, _, _, viewer, timeline, properties, _, _) = CreateWorkspace();

        // Create a Text layer ("Hero Title Text") and add a keyframe to ensure settings/keyframes are preserved
        var textLayer = session.AddLayer(LayerType.Text, "Hero Title Text");
        session.SelectLayer(textLayer.LayerId);
        playback.SeekToFrame(10);
        session.AddOrUpdateKeyframe(textLayer.LayerId, AnimatedPropertyType.Opacity, 10, 85.0);

        Assert.True(properties.IsTextLayerSelected);
        Assert.Equal("Hero Title Text", properties.TextContent);

        // Edit text content in Properties Panel -> immediately reflected in Composition Viewer
        properties.TextContent = "Motion Studio 2026";
        Assert.Equal("Motion Studio 2026", textLayer.TextContent);
        Assert.Equal("Hero Title Text", textLayer.Name); // layer name & transform preserved
        Assert.Single(textLayer.GetAnimatedProperty(AnimatedPropertyType.Opacity)!.Keyframes);

        var viewportTextLayer = viewer.ViewportLayers.First(v => v.LayerId == textLayer.LayerId);
        Assert.Equal("Motion Studio 2026", viewportTextLayer.DisplayText);

        // Undo/Redo preserves text edits cleanly
        Assert.True(undoRedo.Undo());
        Assert.Equal("Hero Title Text", properties.TextContent);
        Assert.True(undoRedo.Redo());
        Assert.Equal("Motion Studio 2026", properties.TextContent);

        // Save and reopen project -> text content and keyframes remain intact
        var tempFile = Path.Combine(Path.GetTempPath(), $"ms_text_{Guid.NewGuid():N}.motionstudio");
        try
        {
            var saveResult = await session.SaveProjectAsAsync(tempFile);
            Assert.True(saveResult.IsSuccess);

            var reopenSession = new ProjectSessionService(new UndoRedoService(), new JsonProjectSerializer());
            var openResult = await reopenSession.OpenProjectAsync(tempFile);
            Assert.True(openResult.IsSuccess);

            var restored = reopenSession.ActiveComposition!.FindLayer(textLayer.LayerId)!;
            Assert.Equal("Motion Studio 2026", restored.TextContent);
            Assert.Equal("Hero Title Text", restored.Name);
            Assert.Equal(85.0, restored.GetAnimatedProperty(AnimatedPropertyType.Opacity)!.Keyframes[0].Value);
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
    public void KeyboardShortcuts_SpaceTogglesPlaybackAndDeleteRemovesOnlySelectedLayerWithUndoRedo()
    {
        var (session, undoRedo, playback, status, projectPanel, viewer, timeline, properties, effects, _) = CreateWorkspace();
        using var _ = playback;

        var mainVm = new MainWindowViewModel(
            session,
            undoRedo,
            status,
            new StubFileDialogService(),
            new StubCompositionDialogService(),
            projectPanel,
            viewer,
            timeline,
            properties,
            effects);

        // 1. Space -> TogglePlaybackCommand plays, then pauses at exact frame, then resumes
        playback.SeekToFrame(15);
        Assert.False(playback.IsPlaying);

        mainVm.TogglePlaybackCommand.Execute(null);
        Assert.True(playback.IsPlaying);
        Assert.True(timeline.IsPlaying);

        mainVm.TogglePlaybackCommand.Execute(null);
        var pausedFrame = playback.CurrentFrame;
        Assert.False(playback.IsPlaying);
        Assert.False(timeline.IsPlaying);
        Assert.True(pausedFrame >= 15);

        mainVm.TogglePlaybackCommand.Execute(null);
        Assert.True(playback.IsPlaying);
        Assert.True(playback.CurrentFrame >= pausedFrame);
        playback.Stop();

        // 2. Delete -> deletes ONLY the currently selected layer, never double-deletes, preserves Undo/Redo
        var comp = session.ActiveComposition!;
        session.AddLayer(LayerType.Solid, "Layer B");
        session.AddLayer(LayerType.Text, "Layer A");
        var initialCount = comp.Layers.Count;
        Assert.True(initialCount >= 2);

        var targetLayer = comp.Layers[0];
        var otherLayer = comp.Layers[1];
        session.SelectLayer(targetLayer.LayerId);

        mainVm.DeleteLayerCommand.Execute(null);
        Assert.Equal(initialCount - 1, comp.Layers.Count);
        Assert.Null(comp.FindLayer(targetLayer.LayerId));
        Assert.NotNull(comp.FindLayer(otherLayer.LayerId));

        // Undo restores the deleted layer cleanly
        Assert.True(mainVm.UndoCommand.CanExecute(null));
        mainVm.UndoCommand.Execute(null);
        Assert.Equal(initialCount, comp.Layers.Count);
        Assert.NotNull(comp.FindLayer(targetLayer.LayerId));

        // Redo deletes it again cleanly
        Assert.True(mainVm.RedoCommand.CanExecute(null));
        mainVm.RedoCommand.Execute(null);
        Assert.Equal(initialCount - 1, comp.Layers.Count);
        Assert.Null(comp.FindLayer(targetLayer.LayerId));

        // 3. Delete with NO layer selected does nothing and does not create an undo step
        session.SelectLayer(null);
        Assert.Null(session.SelectedLayer);
        var countBeforeNoOp = comp.Layers.Count;
        var undoTitleBefore = undoRedo.NextUndoDescription;
        mainVm.DeleteLayerCommand.Execute(null);
        Assert.Equal(countBeforeNoOp, comp.Layers.Count);
        Assert.Equal(undoTitleBefore, undoRedo.NextUndoDescription);

        // 4. Text-editing guard prevents Space / Delete from firing while typing in text inputs
        Assert.True(MainWindow.IsTextEditingElement(new TextBox()));
        Assert.True(MainWindow.IsTextEditingElement(new NumericUpDown()));
        Assert.True(MainWindow.IsTextEditingElement(new MaskedTextBox()));
        Assert.True(MainWindow.IsTextEditingElement(new AutoCompleteBox()));
        Assert.False(MainWindow.IsTextEditingElement(new Button()));
        Assert.False(MainWindow.IsTextEditingElement(new ListBox()));
        Assert.False(MainWindow.IsTextEditingElement(new Border()));
        Assert.False(MainWindow.IsTextEditingElement(null));
    }

    [Fact]
    public void RedesignedWorkspace_ToolRailCropOverlayEmptyStartupAndFilters_WorkCorrectly()
    {
        var (session, undoRedo, _, status, projectPanel, viewer, timeline, properties, effects, _) = CreateWorkspace();

        // 0. New project starts empty with solid dark background (Transparency Grid off by default)
        Assert.Empty(session.ActiveComposition!.Layers);
        Assert.Empty(timeline.Layers);
        Assert.False(viewer.ShowCheckerboard);

        var cropTool = new CropToolViewModel(session, status);
        var mainVm = new MainWindowViewModel(
            session,
            undoRedo,
            status,
            new StubFileDialogService(),
            new StubCompositionDialogService(),
            projectPanel,
            viewer,
            timeline,
            properties,
            effects,
            cropTool);

        // 1. Left Tool Rail switching & click-active-to-collapse behavior
        Assert.True(mainVm.IsLeftDrawerOpen);
        Assert.True(mainVm.IsMediaTabActive);
        Assert.False(mainVm.IsEffectsTabActive);
        Assert.False(mainVm.IsToolsTabActive);

        // Click active Media tab -> collapses left panel
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabMedia);
        Assert.False(mainVm.IsLeftDrawerOpen);
        Assert.False(mainVm.IsMediaTabActive);

        // Click Effects tab -> opens Effects in left panel
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabEffects);
        Assert.True(mainVm.IsLeftDrawerOpen);
        Assert.True(mainVm.IsEffectsTabActive);

        // Click Tools tab -> opens Crop & Aspect Ratio tool
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabTools);
        Assert.True(mainVm.IsLeftDrawerOpen);
        Assert.True(mainVm.IsToolsTabActive);

        // Workspace presets & Full-Screen Preview toggle restore prior panel state
        mainVm.SelectWorkspacePresetCommand.Execute("Animation");
        Assert.False(mainVm.IsLeftDrawerOpen);
        Assert.True(mainVm.IsPropertiesPanelVisible);
        Assert.True(mainVm.IsTimelinePanelVisible);

        mainVm.ToggleFullScreenPreviewCommand.Execute(null);
        Assert.True(mainVm.IsFullScreenPreview);
        Assert.True(viewer.IsFullScreenPreview);
        Assert.False(mainVm.IsTimelinePanelVisible);

        mainVm.ExitFullScreenPreview();
        Assert.False(mainVm.IsFullScreenPreview);
        Assert.True(mainVm.IsTimelinePanelVisible);
        Assert.True(mainVm.IsPropertiesPanelVisible);

        mainVm.ResetWorkspaceLayoutCommand.Execute(null);
        Assert.True(mainVm.IsMediaTabActive);
        Assert.True(mainVm.IsPropertiesPanelVisible);
        Assert.True(mainVm.IsTimelinePanelVisible);

        // 2. Single-key tool shortcut selection
        Assert.True(mainVm.SelectToolByShortcut("T"));
        Assert.Equal("type", mainVm.ActiveTool.Id);
        Assert.True(mainVm.SelectToolByShortcut("V"));
        Assert.Equal("select", mainVm.ActiveTool.Id);

        // 3. Viewer container-aware Fit scaling & Grid/Guides
        viewer.OnContainerSizeChanged(new Size(960, 560));
        Assert.Equal("Fit", viewer.SelectedZoom);
        Assert.True(viewer.CanvasDisplayWidth > 700.0);
        Assert.True(viewer.CanvasDisplayHeight > 400.0);
        viewer.ShowGridGuides = true;
        Assert.True(viewer.ShowGridGuides);

        // 4. Add Image & Text layers and verify Crop & Aspect Ratio Tool + Interactive Overlay + Undo/Redo
        var textLayer = session.AddLayer(LayerType.Text, "Hero Title");
        Assert.False(cropTool.IsCropSupportedLayer);

        var imgLayer = session.AddLayer(LayerType.Image, "Photo Layer");
        Assert.True(cropTool.IsCropSupportedLayer);
        Assert.True(cropTool.CanEditCrop);

        cropTool.SelectPresetCommand.Execute(CropAspectPreset.Square1x1);
        Assert.True(cropTool.IsCropModeActive);
        Assert.True(viewer.IsCropOverlayActive);
        Assert.True(cropTool.DraftCrop.IsCropped);

        // Interactive move inside crop region keeps width/height intact
        var beforeMove = cropTool.DraftCrop;
        cropTool.UpdateDraftFromInteractiveDrag(CropHandleKind.Move, beforeMove, 0.05, 0.0);
        Assert.Equal(beforeMove.Width, cropTool.DraftCrop.Width, 3);
        Assert.True(cropTool.DraftCrop.Left > beforeMove.Left);

        cropTool.ApplyCropCommand.Execute(null);
        Assert.False(cropTool.IsCropModeActive);
        Assert.True(imgLayer.Crop.IsCropped);
        Assert.Equal(CropAspectPreset.Square1x1, imgLayer.CropAspectPreset);

        cropTool.ResetCropCommand.Execute(null);
        Assert.False(imgLayer.Crop.IsCropped);
        Assert.Equal(CropAspectPreset.Original, imgLayer.CropAspectPreset);

        // 5. Interactive corner scale handle with Undo/Redo
        var initialScaleX = imgLayer.Transform.ScaleX;
        var surfaceSize = new Size(viewer.CanvasDisplayWidth, viewer.CanvasDisplayHeight);
        var centerPx = new Point(surfaceSize.Width / 2.0, surfaceSize.Height / 2.0);
        Assert.True(viewer.BeginLayerScale(imgLayer.LayerId, new Point(centerPx.X + 50, centerPx.Y + 50), surfaceSize));
        viewer.UpdateLayerScale(new Point(centerPx.X + 100, centerPx.Y + 100), surfaceSize);
        viewer.EndLayerScale();
        Assert.True(imgLayer.Transform.ScaleX > initialScaleX * 1.5);
        Assert.True(undoRedo.Undo());
        Assert.Equal(initialScaleX, imgLayer.Transform.ScaleX, 1);

        // 6. Timeline search filter, fit, and drag-to-reorder
        var firstId = session.ActiveComposition.Layers[0].LayerId;
        var secondId = session.ActiveComposition.Layers[1].LayerId;
        Assert.True(timeline.ReorderLayerToTarget(firstId, secondId));
        Assert.Equal(firstId, session.ActiveComposition.Layers[1].LayerId);

        timeline.LayerSearchQuery = "Hero";
        Assert.Single(timeline.Layers);
        timeline.LayerSearchQuery = string.Empty;
        Assert.Equal(session.ActiveComposition.Layers.Count, timeline.Layers.Count);

        timeline.FitTimelineToViewCommand.Execute(900.0);
        Assert.InRange(timeline.PixelsPerSecond, 20.0, 320.0);

        // 7. Effects category filter chips
        effects.SelectCategoryFilterCommand.Execute("Blur & Sharpen");
        Assert.Single(effects.Categories);
        Assert.Equal("Blur & Sharpen", effects.Categories[0].Name);
        effects.ClearFiltersCommand.Execute(null);
        Assert.True(effects.Categories.Count > 1);
    }
}
