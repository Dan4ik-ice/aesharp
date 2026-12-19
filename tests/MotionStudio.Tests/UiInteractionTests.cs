using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using MotionStudio.Application.Serialization;
using MotionStudio.Application.Services;
using MotionStudio.Application.UndoRedo;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;
using MotionStudio.Domain.Media;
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
        Assert.Equal(2, effects.Categories.Count); // Blur & Sharpen + Blur & Motion
        Assert.Contains(effects.Categories, c => c.Name == "Blur & Sharpen" && c.Effects.Count == 2);
        Assert.Contains(effects.Categories, c => c.Name == "Blur & Motion" && c.Effects.Count == 2);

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

    [Fact]
    public async Task CropApply_FitsSelectionBoxAndHitTestingToCroppedBounds_AndSyncsResetUndoRedoSaveLoad()
    {
        var (session, undoRedo, playback, status, _, viewer, _, _, _, _) = CreateWorkspace();
        var cropTool = new CropToolViewModel(session, status);
        viewer.AttachCropTool(cropTool);
        viewer.OnContainerSizeChanged(new Size(960, 560));

        // Create a 1600x1000 (16:10) image layer centered on the 1920x1080 composition
        var asset = new MediaAsset(
            Guid.NewGuid(),
            "photo_16x10.png",
            @"C:\fake\photo_16x10.png",
            MediaType.Image,
            width: 1600,
            height: 1000,
            status: MediaImportStatus.Ready);
        session.CurrentProject.AddMediaAsset(asset);
        var layer = session.AddMediaLayer(asset.AssetId, 960, 540)!;
        session.SelectLayer(layer.LayerId);

        var viewportItem = viewer.ViewportLayers.Single(v => v.LayerId == layer.LayerId);
        var fullW = viewportItem.DisplayWidthPx;
        var fullH = viewportItem.DisplayHeightPx;

        // Before crop: selection box wraps full uncropped dimensions
        Assert.Equal(0.0, viewportItem.SelectionLeftPx, 2);
        Assert.Equal(0.0, viewportItem.SelectionTopPx, 2);
        Assert.Equal(fullW, viewportItem.SelectionWidthPx, 2);
        Assert.Equal(fullH, viewportItem.SelectionHeightPx, 2);

        // Apply 1:1 crop on 16:10 image -> Left=0.1875, Right=0.8125, Top=0, Bottom=1 (Width=62.5%)
        cropTool.SelectPresetCommand.Execute(CropAspectPreset.Square1x1);
        cropTool.ApplyCropCommand.Execute(null);

        Assert.False(cropTool.IsCropModeActive);
        Assert.True(viewportItem.ShowSelectionBox);
        Assert.Equal(fullW, viewportItem.DisplayWidthPx, 2); // full uncropped source bounds preserved for later re-cropping
        Assert.Equal(fullW * 0.1875, viewportItem.SelectionLeftPx, 1);
        Assert.Equal(0.0, viewportItem.SelectionTopPx, 1);
        Assert.Equal(fullW * 0.625, viewportItem.SelectionWidthPx, 1);
        Assert.Equal(fullH, viewportItem.SelectionHeightPx, 1);

        // Hit-testing rejects cropped-out left/right margins and accepts visible cropped interior
        var croppedOutLeftPoint = new Point(viewportItem.CanvasLeftPx + (fullW * 0.05), viewportItem.CanvasTopPx + (fullH * 0.5));
        var croppedOutRightPoint = new Point(viewportItem.CanvasLeftPx + (fullW * 0.95), viewportItem.CanvasTopPx + (fullH * 0.5));
        var visibleCenterPoint = new Point(viewportItem.VisibleCanvasLeftPx + (viewportItem.SelectionWidthPx * 0.5),
            viewportItem.VisibleCanvasTopPx + (viewportItem.SelectionHeightPx * 0.5));

        Assert.Null(viewer.HitTestLayerAtSurfacePoint(croppedOutLeftPoint));
        Assert.Null(viewer.HitTestLayerAtSurfacePoint(croppedOutRightPoint));
        var hit = viewer.HitTestLayerAtSurfacePoint(visibleCenterPoint);
        Assert.NotNull(hit);
        Assert.Equal(layer.LayerId, hit!.LayerId);

        // Undo restores full uncropped selection bounds; Redo re-tightens to cropped bounds
        Assert.True(undoRedo.Undo());
        Assert.Equal(0.0, viewportItem.SelectionLeftPx, 1);
        Assert.Equal(fullW, viewportItem.SelectionWidthPx, 1);
        Assert.NotNull(viewer.HitTestLayerAtSurfacePoint(croppedOutLeftPoint));

        Assert.True(undoRedo.Redo());
        Assert.Equal(fullW * 0.1875, viewportItem.SelectionLeftPx, 1);
        Assert.Equal(fullW * 0.625, viewportItem.SelectionWidthPx, 1);
        Assert.Null(viewer.HitTestLayerAtSurfacePoint(croppedOutLeftPoint));

        // Save & reload preserves cropped selection bounds cleanly
        var tempFile = Path.Combine(Path.GetTempPath(), $"ms_crop_bounds_{Guid.NewGuid():N}.motionstudio");
        try
        {
            var save = await session.SaveProjectAsAsync(tempFile);
            Assert.True(save.IsSuccess);

            var reopenSession = new ProjectSessionService(new UndoRedoService(), new JsonProjectSerializer());
            var reopenStatus = new StudioStatusService();
            var reopenPlayback = new PlaybackService();
            var reopenViewer = new CompositionViewerViewModel(reopenSession, reopenPlayback, reopenStatus);
            reopenViewer.OnContainerSizeChanged(new Size(960, 560));

            var open = await reopenSession.OpenProjectAsync(tempFile);
            Assert.True(open.IsSuccess);

            var reopenedItem = reopenViewer.ViewportLayers.Single(v => v.LayerId == layer.LayerId);
            Assert.Equal(reopenedItem.DisplayWidthPx * 0.1875, reopenedItem.SelectionLeftPx, 1);
            Assert.Equal(reopenedItem.DisplayWidthPx * 0.625, reopenedItem.SelectionWidthPx, 1);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }

        // Reset immediately restores full uncropped bounds
        cropTool.ResetCropCommand.Execute(null);
        Assert.Equal(0.0, viewportItem.SelectionLeftPx, 1);
        Assert.Equal(fullW, viewportItem.SelectionWidthPx, 1);
        Assert.Equal(fullH, viewportItem.SelectionHeightPx, 1);
    }

    [Fact]
    public void CropOverlay_SideAndCornerHandles_WorkSmoothlyInFreeAndFixedAspectRatioModes()
    {
        var (session, _, _, status, _, viewer, _, _, _, _) = CreateWorkspace();
        var cropTool = new CropToolViewModel(session, status);
        viewer.AttachCropTool(cropTool);
        viewer.OnContainerSizeChanged(new Size(960, 560));

        // 1600x1000 (16:10) image layer
        var asset = new MediaAsset(
            Guid.NewGuid(),
            "wide.png",
            @"C:\fake\wide.png",
            MediaType.Image,
            width: 1600,
            height: 1000,
            status: MediaImportStatus.Ready);
        session.CurrentProject.AddMediaAsset(asset);
        var layer = session.AddMediaLayer(asset.AssetId, 960, 540)!;
        session.SelectLayer(layer.LayerId);

        var viewportItem = viewer.ViewportLayers.Single(v => v.LayerId == layer.LayerId);

        // 1. Free mode: each side handle (Left, Right, Top, Bottom) moves ONLY its edge independently
        cropTool.SelectPresetCommand.Execute(CropAspectPreset.Free);
        Assert.True(cropTool.IsCropModeActive);

        // Drag Left edge inward by +20% of DisplayWidthPx via viewer drag pipeline
        var startPt = new Point(100, 100);
        Assert.True(viewer.BeginCropHandleDrag(layer.LayerId, CropHandleKind.Left, startPt));
        viewer.UpdateCropHandleDrag(new Point(startPt.X + viewportItem.DisplayWidthPx * 0.20, startPt.Y));
        viewer.EndCropHandleDrag();
        Assert.Equal(0.20, cropTool.DraftCrop.Left, 3);
        Assert.Equal(1.00, cropTool.DraftCrop.Right, 3);
        Assert.Equal(0.00, cropTool.DraftCrop.Top, 3);
        Assert.Equal(1.00, cropTool.DraftCrop.Bottom, 3);

        // Drag Right edge inward by -15%
        Assert.True(viewer.BeginCropHandleDrag(layer.LayerId, CropHandleKind.Right, startPt));
        viewer.UpdateCropHandleDrag(new Point(startPt.X - viewportItem.DisplayWidthPx * 0.15, startPt.Y));
        viewer.EndCropHandleDrag();
        Assert.Equal(0.20, cropTool.DraftCrop.Left, 3);
        Assert.Equal(0.85, cropTool.DraftCrop.Right, 3);

        // Drag Top edge downward by +10%
        Assert.True(viewer.BeginCropHandleDrag(layer.LayerId, CropHandleKind.Top, startPt));
        viewer.UpdateCropHandleDrag(new Point(startPt.X, startPt.Y + viewportItem.DisplayHeightPx * 0.10));
        viewer.EndCropHandleDrag();
        Assert.Equal(0.10, cropTool.DraftCrop.Top, 3);
        Assert.Equal(1.00, cropTool.DraftCrop.Bottom, 3);

        // Drag Bottom edge upward by -25%
        Assert.True(viewer.BeginCropHandleDrag(layer.LayerId, CropHandleKind.Bottom, startPt));
        viewer.UpdateCropHandleDrag(new Point(startPt.X, startPt.Y - viewportItem.DisplayHeightPx * 0.25));
        viewer.EndCropHandleDrag();
        Assert.Equal(0.10, cropTool.DraftCrop.Top, 3);
        Assert.Equal(0.75, cropTool.DraftCrop.Bottom, 3);

        // Minimum crop span enforced so opposite edges cannot cross
        var beforeExtreme = cropTool.DraftCrop;
        cropTool.UpdateDraftFromInteractiveDrag(CropHandleKind.Left, beforeExtreme, +5.0, 0.0);
        Assert.True(cropTool.DraftCrop.Right - cropTool.DraftCrop.Left >= CropRect.MinNormalizedSpan - 0.0001);
        Assert.True(cropTool.DraftCrop.Left < cropTool.DraftCrop.Right);

        // Apply crop, then re-enter Crop mode and verify user can EXPAND back toward full uncropped source bounds
        cropTool.ApplyCropCommand.Execute(null);
        cropTool.ToggleCropModeCommand.Execute(null);
        Assert.True(cropTool.IsCropModeActive);
        var croppedDraft = cropTool.DraftCrop;
        cropTool.UpdateDraftFromInteractiveDrag(CropHandleKind.Left, croppedDraft, -1.0, 0.0);
        Assert.Equal(0.0, cropTool.DraftCrop.Left, 3);

        // 2. Fixed Aspect Ratio (1:1 on 16:10 -> normAspect = 0.625): dragging Left/Right/Top/Bottom keeps exact 1:1 ratio
        cropTool.SelectPresetCommand.Execute(CropAspectPreset.Square1x1);
        var squareStart = cropTool.DraftCrop; // L=0.1875, T=0, R=0.8125, B=1

        // Drag Left side handle inward by +0.125 -> width shrinks from 0.625 to 0.50, height shrinks symmetrically to 0.80
        cropTool.UpdateDraftFromInteractiveDrag(CropHandleKind.Left, squareStart, +0.125, 0.0);
        var afterLeft = cropTool.DraftCrop;
        Assert.Equal(squareStart.Right, afterLeft.Right, 4);
        Assert.Equal(0.50, afterLeft.Width, 3);
        Assert.Equal(0.80, afterLeft.Height, 3);
        Assert.Equal(0.10, afterLeft.Top, 3);
        Assert.Equal(0.90, afterLeft.Bottom, 3);
        Assert.Equal(1.0, (afterLeft.Width * 1600.0) / (afterLeft.Height * 1000.0), 3);

        // Drag Bottom side handle upward on a cropped square touching Top=0 -> horizontal edges adjust proportionally
        var topTouching = new CropRect(0.25, 0.0, 0.625, 0.60); // 600x600 px (1:1)
        cropTool.UpdateDraftFromInteractiveDrag(CropHandleKind.Right, topTouching, +0.125, 0.0);
        var expandedFromTop = cropTool.DraftCrop;
        // Even though Top was at 0.0, expanding Right must shift downward cleanly instead of getting stuck!
        Assert.Equal(0.0, expandedFromTop.Top, 3);
        Assert.Equal(0.80, expandedFromTop.Bottom, 3);
        Assert.Equal(0.50, expandedFromTop.Width, 3);
        Assert.Equal(1.0, (expandedFromTop.Width * 1600.0) / (expandedFromTop.Height * 1000.0), 3);

        // Drag Top side handle downward on squareStart -> height shrinks to 0.60, width shrinks symmetrically to 0.375
        cropTool.UpdateDraftFromInteractiveDrag(CropHandleKind.Top, squareStart, 0.0, +0.40);
        var afterTop = cropTool.DraftCrop;
        Assert.Equal(squareStart.Bottom, afterTop.Bottom, 4);
        Assert.Equal(0.60, afterTop.Height, 3);
        Assert.Equal(0.375, afterTop.Width, 3);
        Assert.Equal(1.0, (afterTop.Width * 1600.0) / (afterTop.Height * 1000.0), 3);

        // Drag BottomRight corner purely vertically in 16:9 fixed ratio -> responds smoothly and keeps 16:9
        cropTool.SelectPresetCommand.Execute(CropAspectPreset.Landscape16x9);
        var wideStart = cropTool.DraftCrop;
        cropTool.UpdateDraftFromInteractiveDrag(CropHandleKind.BottomRight, wideStart, 0.0, -0.30);
        var afterCorner = cropTool.DraftCrop;
        Assert.True(afterCorner.Height < wideStart.Height - 0.20);
        Assert.Equal(16.0 / 9.0, (afterCorner.Width * 1600.0) / (afterCorner.Height * 1000.0), 3);
    }

    [Fact]
    public void Phase85_KeyboardShortcutsUndoRedoSyncFilteredReorderAndCropLockTransitions_WorkCleanly()
    {
        var (session, undoRedo, playback, status, projectPanel, viewer, timeline, properties, effects, _) = CreateWorkspace();
        using var _1 = playback;
        using var _2 = viewer;
        using var _3 = projectPanel;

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

        var layerA = session.AddLayer(LayerType.Solid, "Alpha Background");
        var layerB = session.AddLayer(LayerType.Image, "Beta Image");
        var layerC = session.AddLayer(LayerType.Text, "Gamma Title");
        Assert.Equal(3, session.ActiveComposition!.Layers.Count);
        Assert.Same(layerC, session.SelectedLayer);

        // 1. Space toggles Play/Pause and sets suppressNextSpaceKeyUp=true (so focused UI buttons don't click),
        //    and is ignored while editing text fields!
        Assert.False(playback.IsPlaying);
        Assert.False(MainWindow.TryProcessEditorShortcut(mainVm, Key.Space, KeyModifiers.None, isTextEditing: true, out var suppressWhenEditing));
        Assert.False(suppressWhenEditing);
        Assert.False(playback.IsPlaying);

        Assert.True(MainWindow.TryProcessEditorShortcut(mainVm, Key.Space, KeyModifiers.None, isTextEditing: false, out var suppressWhenNotEditing));
        Assert.True(suppressWhenNotEditing);
        Assert.True(playback.IsPlaying);

        Assert.True(MainWindow.TryProcessEditorShortcut(mainVm, Key.Space, KeyModifiers.None, isTextEditing: false, out _));
        Assert.False(playback.IsPlaying);

        // 2. Delete & Ctrl+Z / Ctrl+Y / Ctrl+D MUST NOT fire while editing text fields (rename, search, properties)
        Assert.False(MainWindow.TryProcessEditorShortcut(mainVm, Key.Delete, KeyModifiers.None, isTextEditing: true, out _));
        Assert.False(MainWindow.TryProcessEditorShortcut(mainVm, Key.Z, KeyModifiers.Control, isTextEditing: true, out _));
        Assert.False(MainWindow.TryProcessEditorShortcut(mainVm, Key.Y, KeyModifiers.Control, isTextEditing: true, out _));
        Assert.False(MainWindow.TryProcessEditorShortcut(mainVm, Key.D, KeyModifiers.Control, isTextEditing: true, out _));
        Assert.Equal(3, session.ActiveComposition.Layers.Count);

        // When NOT editing text, Delete deletes ONLY the selected layer (layerC), and Ctrl+Z / Ctrl+Y restore/re-delete it
        Assert.True(MainWindow.TryProcessEditorShortcut(mainVm, Key.Delete, KeyModifiers.None, isTextEditing: false, out _));
        Assert.Equal(2, session.ActiveComposition.Layers.Count);
        Assert.Null(session.ActiveComposition.FindLayer(layerC.LayerId));

        Assert.True(MainWindow.TryProcessEditorShortcut(mainVm, Key.Z, KeyModifiers.Control, isTextEditing: false, out _));
        Assert.Equal(3, session.ActiveComposition.Layers.Count);
        Assert.NotNull(session.ActiveComposition.FindLayer(layerC.LayerId));

        // 3. Multi-domain Undo/Redo synchronization: Keyframe + Effect + CropRect all revert & reapply without desync
        session.SelectLayer(layerB.LayerId);
        session.AddOrUpdateKeyframe(layerB.LayerId, AnimatedPropertyType.PositionX, 15, 1200.0);
        var fx = session.AddEffect(layerB.LayerId, BuiltInEffectTypes.Invert)!;
        var crop = new CropRect(0.2, 0.1, 0.8, 0.9);
        session.UpdateLayerCrop(layerB.LayerId, crop, CropAspectPreset.Free);

        Assert.Equal(crop, layerB.Crop);
        Assert.Single(layerB.Effects);
        Assert.Single(layerB.GetAnimatedProperty(AnimatedPropertyType.PositionX)!.Keyframes);

        // Undo Crop -> Undo Effect -> Undo Keyframe via Ctrl+Z shortcut
        MainWindow.TryProcessEditorShortcut(mainVm, Key.Z, KeyModifiers.Control, isTextEditing: false, out _);
        Assert.Equal(CropRect.Full, layerB.Crop);
        Assert.Equal(CropRect.Full, mainVm.CropTool.DraftCrop);

        MainWindow.TryProcessEditorShortcut(mainVm, Key.Z, KeyModifiers.Control, isTextEditing: false, out _);
        Assert.Empty(layerB.Effects);
        Assert.Empty(properties.AppliedEffects);

        MainWindow.TryProcessEditorShortcut(mainVm, Key.Z, KeyModifiers.Control, isTextEditing: false, out _);
        Assert.Empty(layerB.GetAnimatedProperty(AnimatedPropertyType.PositionX)!.Keyframes);

        // Redo all three via Ctrl+Y
        MainWindow.TryProcessEditorShortcut(mainVm, Key.Y, KeyModifiers.Control, isTextEditing: false, out _);
        MainWindow.TryProcessEditorShortcut(mainVm, Key.Y, KeyModifiers.Control, isTextEditing: false, out _);
        MainWindow.TryProcessEditorShortcut(mainVm, Key.Y, KeyModifiers.Control, isTextEditing: false, out _);
        Assert.Equal(crop, layerB.Crop);
        Assert.Single(layerB.Effects);
        Assert.Single(layerB.GetAnimatedProperty(AnimatedPropertyType.PositionX)!.Keyframes);

        // 4. Locking a layer while Crop Overlay is active immediately exits Crop Overlay and blocks Delete
        mainVm.CropTool.ToggleCropModeCommand.Execute(null);
        Assert.True(mainVm.CropTool.IsCropModeActive);
        session.SetLayerLocked(layerB.LayerId, true);
        Assert.False(mainVm.CropTool.IsCropModeActive);
        Assert.False(viewer.IsCropOverlayActive);
        MainWindow.TryProcessEditorShortcut(mainVm, Key.Delete, KeyModifiers.None, isTextEditing: false, out _);
        Assert.NotNull(session.ActiveComposition.FindLayer(layerB.LayerId));
        session.SetLayerLocked(layerB.LayerId, false);

        // 5. Filtered timeline MoveSelectedLayerUp uses true composition index rather than filtered UI index
        // Current comp order: [0]=Gamma Title, [1]=Beta Image, [2]=Alpha Background
        timeline.LayerSearchQuery = "Alpha"; // Only Alpha Background visible in filtered timeline list (UI index 0, comp index 2)
        Assert.Single(timeline.Layers);
        session.SelectLayer(layerA.LayerId);
        timeline.MoveSelectedLayerUpCommand.Execute(null);
        Assert.Equal(1, session.ActiveComposition.IndexOfLayer(layerA.LayerId));
    }

    [Fact]
    public void Phase10_GraphEditor_MultiPropertyOverlayInteractiveBezierHandlesBoxSelectAndPresets_WorkEndToEnd()
    {
        var (session, undoRedo, playback, _, projectPanel, viewer, timeline, _, _, graph) = CreateWorkspace();
        using var _1 = playback;
        using var _2 = viewer;
        using var _3 = projectPanel;

        var layer = session.AddLayer(LayerType.Shape, "Motion Curve Layer");

        // Animate PositionX (3 keyframes), PositionY (2 keyframes), and Opacity (2 keyframes)
        var x0 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, 0, 200.0, KeyframeInterpolation.Bezier);
        var x30 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, 30, 800.0, KeyframeInterpolation.Bezier);
        var x60 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, 60, 1400.0, KeyframeInterpolation.Bezier);
        var y0 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionY, 0, 100.0);
        var y60 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionY, 60, 600.0);
        var op0 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.Opacity, 0, 20.0);
        var op60 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.Opacity, 60, 100.0);
        undoRedo.Clear();

        // 1. Multi-property overlay shows all 3 animated curves simultaneously with distinct studio colors
        graph.ShowAllAnimatedPropertiesCommand.Execute(null);
        Assert.Equal(3, graph.Curves.Count);
        Assert.Equal(3, graph.Curves.Select(c => c.ColorHex).Distinct().Count());
        Assert.Equal(7, graph.Nodes.Count);

        // Toggle Opacity off via legend -> 2 curves and 5 nodes remain
        var opLegend = graph.PropertyLegend.First(p => p.PropertyType == AnimatedPropertyType.Opacity);
        Assert.True(opLegend.IsVisible);
        graph.TogglePropertyVisibilityCommand.Execute(opLegend);
        Assert.Equal(2, graph.Curves.Count);
        Assert.Equal(5, graph.Nodes.Count);

        // 2. Selecting middle keyframe x30 displays BOTH Incoming and Outgoing draggable Bezier handles
        var midNode = graph.Nodes.First(n => n.KeyframeId == x30.KeyframeId);
        graph.SelectNodeCommand.Execute(midNode);
        Assert.Equal(2, graph.TangentHandles.Count);
        var outHandleNode = graph.TangentHandles.First(h => h.Kind == GraphTangentHandleKind.Outgoing);
        var inHandleBefore = x30.EffectiveInHandle with { };
        var outHandleBefore = x30.EffectiveOutHandle with { };

        // Drag Outgoing handle in Unified mode -> adjusts OutHandle AND mirrors slope onto InHandle, Undo reverts both!
        Assert.True(graph.BeginTangentDrag(outHandleNode));
        graph.UpdateTangentDrag(new Point(outHandleNode.HandleX + 18.0, outHandleNode.HandleY - 22.0), breakTangentModifier: false);
        graph.EndTangentDrag();

        Assert.NotEqual(outHandleBefore, x30.EffectiveOutHandle);
        Assert.NotEqual(inHandleBefore, x30.EffectiveInHandle);
        Assert.Equal(TangentMode.Unified, x30.TangentMode);

        Assert.True(undoRedo.Undo());
        Assert.Equal(outHandleBefore, x30.EffectiveOutHandle);
        Assert.Equal(inHandleBefore, x30.EffectiveInHandle);

        // 3. Dragging with Shift/Alt break modifier breaks tangent independently without moving opposite handle
        var midNodeAgain = graph.Nodes.First(n => n.KeyframeId == x30.KeyframeId);
        graph.SelectNodeCommand.Execute(midNodeAgain);
        var outHandleBroken = graph.TangentHandles.First(h => h.Kind == GraphTangentHandleKind.Outgoing);
        var inSnapshotBeforeBroken = x30.EffectiveInHandle with { };

        Assert.True(graph.BeginTangentDrag(outHandleBroken));
        graph.UpdateTangentDrag(new Point(outHandleBroken.HandleX + 15.0, outHandleBroken.HandleY + 20.0), breakTangentModifier: true);
        graph.EndTangentDrag();

        Assert.Equal(TangentMode.Broken, x30.TangentMode);
        Assert.Equal(inSnapshotBeforeBroken, x30.EffectiveInHandle);

        // 4. Marquee Box-Select selects multiple keyframes across overlaid curves + applies Hold preset & batch delete
        graph.BeginBoxSelection(new Point(0, 0), additive: false);
        graph.UpdateBoxSelection(new Point(graph.CanvasWidth, graph.CanvasHeight));
        graph.EndBoxSelection();
        Assert.Equal(5, graph.SelectedNodeCount);

        graph.ApplyEasingPresetCommand.Execute("Hold");
        Assert.Equal(KeyframeInterpolation.Hold, x0.Interpolation);
        Assert.Equal(KeyframeInterpolation.Hold, y0.Interpolation);
        Assert.True(undoRedo.Undo());
        Assert.Equal(KeyframeInterpolation.Bezier, x0.Interpolation);
        Assert.Equal(KeyframeInterpolation.Linear, y0.Interpolation);

        // Ctrl+Click multi-selection of 2 specific nodes + batch drag + batch delete with Undo
        var nodeX0 = graph.Nodes.First(n => n.KeyframeId == x0.KeyframeId);
        var nodeY0 = graph.Nodes.First(n => n.KeyframeId == y0.KeyframeId);
        graph.SelectNodeWithModifiers(nodeX0, toggleMultiSelect: false);
        graph.SelectNodeWithModifiers(nodeY0, toggleMultiSelect: true);
        Assert.Equal(2, graph.SelectedNodeCount);

        Assert.True(graph.BeginNodeDrag(nodeX0, new Point(nodeX0.X, nodeX0.Y), toggleMultiSelect: false));
        graph.UpdateNodeDrag(new Point(nodeX0.X + 40.0, nodeX0.Y));
        graph.EndNodeDrag();
        Assert.True(x0.Frame > 0);
        Assert.True(y0.Frame > 0);
        Assert.True(undoRedo.Undo());
        Assert.Equal(0, x0.Frame);
        Assert.Equal(0, y0.Frame);

        // Timeline quick easing preset updates keyframe cleanly
        var kfMarker = timeline.Layers[0].PropertyTracks
            .First(t => t.PropertyType == AnimatedPropertyType.PositionY)
            .Keyframes.First(k => k.KeyframeId == y0.KeyframeId);
        timeline.SelectKeyframeCommand.Execute(kfMarker);
        timeline.ApplySelectedKeyframeEasingPresetCommand.Execute("EasyEase");
        Assert.Equal(KeyframeInterpolation.Bezier, y0.Interpolation);
        Assert.Equal(BezierHandle.EasyEaseOut, y0.OutHandle);

        // 5. Layer lock hides tangent handles and blocks edits in Graph Editor
        session.SetLayerLocked(layer.LayerId, true);
        Assert.True(graph.IsSelectedLayerLocked);
        Assert.False(graph.CanEditGraph);
        Assert.Empty(graph.TangentHandles);
    }

    [Fact]
    public void GraphEditor_MouseHitTestingCurveDragPlayheadScrubPanZoomAndSingleUndo_WorkCleanly()
    {
        var (session, undoRedo, playback, _, projectPanel, viewer, _, _, _, graph) = CreateWorkspace();
        using var _1 = playback;
        using var _2 = viewer;
        using var _3 = projectPanel;

        var layer = session.AddLayer(LayerType.Shape, "Interactive Curve Target");
        var initialPosX = layer.Transform.PositionX;
        undoRedo.Clear();

        // 1. Flat unkeyframed value line: hit-test detects curve, vertical drag adjusts PositionX with ONE Undo entry
        var flatCurve = Assert.Single(graph.Curves);
        var midCurvePt = new Point((flatCurve.Points[0].X + flatCurve.Points[1].X) * 0.5, flatCurve.Points[0].Y);
        var flatHit = graph.HitTestCanvas(new Point(midCurvePt.X, midCurvePt.Y + 4.0));
        Assert.Equal(GraphHitTargetKind.Curve, flatHit.Kind);

        Assert.True(graph.BeginCurveDrag(flatHit.Curve!, midCurvePt));
        graph.UpdateCurveDrag(new Point(midCurvePt.X, midCurvePt.Y - 15.0));
        graph.UpdateCurveDrag(new Point(midCurvePt.X, midCurvePt.Y - 30.0));
        graph.UpdateCurveDrag(new Point(midCurvePt.X, midCurvePt.Y - 45.0));
        Assert.False(undoRedo.CanUndo); // No undo flood during PointerMoved!
        graph.EndCurveDrag();

        Assert.True(undoRedo.CanUndo);
        Assert.True(layer.Transform.PositionX > initialPosX + 10.0);
        Assert.True(undoRedo.Undo());
        Assert.Equal(initialPosX, layer.Transform.PositionX, 2);
        Assert.False(undoRedo.CanUndo); // Strictly ONE undo entry for the whole drag!

        // 2. Double-click on curve adds a keyframe immediately at clicked frame
        var addedNode = graph.AddKeyframeAtCanvasPoint(midCurvePt, graph.Curves[0]);
        Assert.NotNull(addedNode);
        Assert.Single(graph.Nodes);

        // Generous 12px hit-test radius around keyframe dot
        var nodeHit = graph.HitTestCanvas(new Point(addedNode!.X + 9.0, addedNode.Y - 6.0));
        Assert.Equal(GraphHitTargetKind.KeyframeNode, nodeHit.Kind);
        Assert.Equal(addedNode.KeyframeId, nodeHit.Node!.KeyframeId);

        // 3. Add a second keyframe and verify Bezier handle hit-test priority + single Undo on drag
        var kf2 = session.AddOrUpdateKeyframe(layer.LayerId, AnimatedPropertyType.PositionX, 0, initialPosX - 100.0, KeyframeInterpolation.Bezier);
        var node0 = graph.Nodes.First(n => n.KeyframeId == kf2.KeyframeId);
        graph.SelectNodeCommand.Execute(node0);
        var outHandle = Assert.Single(graph.TangentHandles, h => h.Kind == GraphTangentHandleKind.Outgoing);

        var handleHit = graph.HitTestCanvas(new Point(outHandle.HandleX + 8.0, outHandle.HandleY - 5.0));
        Assert.Equal(GraphHitTargetKind.TangentHandle, handleHit.Kind);

        undoRedo.Clear();
        Assert.True(graph.BeginTangentDrag(outHandle));
        graph.UpdateTangentDrag(new Point(outHandle.HandleX + 12.0, outHandle.HandleY - 10.0), breakTangentModifier: false);
        graph.UpdateTangentDrag(new Point(outHandle.HandleX + 24.0, outHandle.HandleY - 20.0), breakTangentModifier: false);
        Assert.False(undoRedo.CanUndo); // Preview only during drag
        graph.EndTangentDrag();
        Assert.True(undoRedo.CanUndo);
        Assert.True(undoRedo.Undo());
        Assert.False(undoRedo.CanUndo); // Strictly ONE undo entry!

        // 4. Playhead hit-test, scrubbing, pan, and zoom all work cleanly — even on a LOCKED layer!
        session.SetLayerLocked(layer.LayerId, true);
        Assert.False(graph.BeginCurveDrag(graph.Curves[0], midCurvePt));
        Assert.Null(graph.AddKeyframeAtCanvasPoint(midCurvePt, graph.Curves[0]));

        graph.ScrubPlayheadToCanvasX(graph.MapFrameToX(45));
        Assert.Equal(45, playback.CurrentFrame);
        var playheadHit = graph.HitTestCanvas(new Point(graph.PlayheadX + 4.0, 40.0));
        Assert.Equal(GraphHitTargetKind.Playhead, playheadHit.Kind);

        graph.ZoomAtPoint(1.0, new Point(320, 80), zoomVertical: false);
        Assert.True(graph.ZoomX > 1.1);
        Assert.True(graph.IsViewTransformed);

        graph.PanByDelta(40.0, -15.0);
        Assert.Equal(-15.0, graph.PanOffsetY, 2);

        graph.ResetViewCommand.Execute(null);
        Assert.Equal(1.0, graph.ZoomX, 4);
        Assert.Equal(0.0, graph.PanOffsetX, 4);
        Assert.False(graph.IsViewTransformed);
    }

    [Fact]
    public void MotCutRedesign_HeaderRailPlayerPillAndTimelineSplit_WorkCleanlyWithUndoRedo()
    {
        var (session, undoRedo, playback, status, projectPanel, viewer, _, properties, effects, _) = CreateWorkspace();
        using var _1 = playback;
        var graph = new GraphEditorViewModel(session, playback, status);
        using var timeline = new TimelinePanelViewModel(session, playback, status, graph, frameDecoder: null, undoRedo: undoRedo);
        var cropTool = new CropToolViewModel(session, status);
        using var mainVm = new MainWindowViewModel(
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

        // 1. MotCut branding in window title & centered project name
        Assert.StartsWith("MotCut — ", mainVm.Title);
        Assert.Equal("Untitled Project", mainVm.ProjectNameDisplay);

        // 2. 5 icon-only rail tabs (Media, Effects, Text, Shapes, AI) + click-active-to-collapse
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabShapes);
        Assert.True(mainVm.IsLeftDrawerOpen);
        Assert.True(mainVm.IsShapesTabActive);
        Assert.True(mainVm.IsToolsTabActive);

        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabAi);
        Assert.True(mainVm.IsLeftDrawerOpen);
        Assert.True(mainVm.IsAiTabActive);

        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabAi);
        Assert.False(mainVm.IsLeftDrawerOpen);
        Assert.False(mainVm.IsAiTabActive);

        // 3. Floating Player Tool Pill has ONLY Selection, Hand, Zoom, Crop (Pen removed; no "(Soon)" tooltips)
        Assert.Equal(4, viewer.PlayerTools.Count);
        Assert.Equal(["select", "hand", "zoom", "crop"], viewer.PlayerTools.Select(t => t.Id).ToArray());
        Assert.DoesNotContain(viewer.PlayerTools, t => t.TooltipText.Contains("Soon", StringComparison.OrdinalIgnoreCase));
        Assert.True(mainVm.SelectToolByShortcut("C"));
        Assert.Equal("crop", mainVm.ActiveTool.Id);
        Assert.False(mainVm.IsLeftDrawerOpen); // Switching to Crop must NEVER shift left drawer layout!

        // 4. Shapes tab creates Shape & Solid layers cleanly
        cropTool.AddShapeLayerCommand.Execute(null);
        Assert.Single(session.ActiveComposition!.Layers);
        var shapeLayer = session.ActiveComposition.Layers[0];
        Assert.Equal(LayerType.Shape, shapeLayer.LayerType);

        // 5. Timeline CapCut control bar: Snapping sync, Split at playhead, and Undo/Redo
        timeline.IsSnappingEnabled = false;
        Assert.False(mainVm.IsSnappingEnabled);
        Assert.False(viewer.IsSnappingEnabled);

        session.UpdateLayerTiming(shapeLayer.LayerId, TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(4));
        session.SelectLayer(shapeLayer.LayerId);
        playback.SeekToFrame((long)Math.Round(2.0 * session.ActiveComposition.FrameRate));

        timeline.SplitSelectedLayerCommand.Execute(null);
        Assert.Equal(2, session.ActiveComposition.Layers.Count);
        Assert.Equal(2.0, shapeLayer.Duration.TotalSeconds, 1);

        // Undo merges back into single 4s layer cleanly via Timeline UndoCommand
        Assert.True(timeline.CanUndo);
        timeline.UndoCommand.Execute(null);
        Assert.Single(session.ActiveComposition.Layers);
        Assert.Equal(4.0, shapeLayer.Duration.TotalSeconds, 1);

        // Redo re-splits cleanly
        Assert.True(timeline.CanRedo);
        timeline.RedoCommand.Execute(null);
        Assert.Equal(2, session.ActiveComposition.Layers.Count);

        // Locked layer cannot be split
        var secondSegment = session.ActiveComposition.Layers[0];
        session.SetLayerLocked(secondSegment.LayerId, true);
        session.SelectLayer(secondSegment.LayerId);
        playback.SeekToFrame((long)Math.Round(3.0 * session.ActiveComposition.FrameRate));
        timeline.SplitSelectedLayerCommand.Execute(null);
        Assert.Equal(2, session.ActiveComposition.Layers.Count);
    }

    [Fact]
    public void CanvasToolsAndGlobalHotkeys_ZoomAtCursorHandPanAndSplitOnS_WorkCleanly()
    {
        var (session, undoRedo, playback, status, projectPanel, viewer, _, properties, effects, _) = CreateWorkspace();
        using var _1 = playback;
        var graph = new GraphEditorViewModel(session, playback, status);
        using var timeline = new TimelinePanelViewModel(session, playback, status, graph, frameDecoder: null, undoRedo: undoRedo);
        var cropTool = new CropToolViewModel(session, status);
        using var mainVm = new MainWindowViewModel(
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

        var containerSize = new Size(800, 500);
        viewer.OnContainerSizeChanged(containerSize);
        Assert.Equal("Fit", viewer.SelectedZoom);
        Assert.Equal(0.0, viewer.PanOffsetX, 3);
        Assert.Equal(0.0, viewer.PanOffsetY, 3);

        // 1. Zoom Tool: +25% step centered on an off-center cursor keeps the exact composition point anchored!
        var oldW = viewer.CanvasDisplayWidth;
        var oldH = viewer.CanvasDisplayHeight;
        var cursor = new Point(560, 310); // +160px right, +60px down from center (400, 250)
        var relXBefore = (cursor.X - (containerSize.Width * 0.5 + viewer.PanOffsetX)) / oldW;
        var relYBefore = (cursor.Y - (containerSize.Height * 0.5 + viewer.PanOffsetY)) / oldH;

        viewer.ZoomAtContainerPoint(+0.25, cursor, containerSize, snapToQuarterStep: true);
        Assert.Equal("125%", viewer.SelectedZoom);
        Assert.Equal(1.25, viewer.ZoomScale, 3);
        Assert.Contains("125%", viewer.ZoomPresets);

        var newW = viewer.CanvasDisplayWidth;
        var newH = viewer.CanvasDisplayHeight;
        var relXAfter = (cursor.X - (containerSize.Width * 0.5 + viewer.PanOffsetX)) / newW;
        var relYAfter = (cursor.Y - (containerSize.Height * 0.5 + viewer.PanOffsetY)) / newH;
        Assert.Equal(relXBefore, relXAfter, 2);
        Assert.Equal(relYBefore, relYAfter, 2);

        // Zoom Out (-25%) syncs back to 100%, and +/- toolbar commands stay 100% in sync
        viewer.ZoomAtContainerPoint(-0.25, cursor, containerSize, snapToQuarterStep: true);
        Assert.Equal("100%", viewer.SelectedZoom);
        viewer.ZoomInCommand.Execute(null);
        Assert.Equal("125%", viewer.SelectedZoom);
        viewer.ZoomOutCommand.Execute(null);
        Assert.Equal("100%", viewer.SelectedZoom);

        // Smooth wheel zoom (e.g. +15% -> 115%) syncs custom label in dropdown and cleans up on Fit
        viewer.ZoomAtContainerPoint(+0.15, cursor, containerSize, snapToQuarterStep: false);
        Assert.Equal("115%", viewer.SelectedZoom);
        Assert.Contains("115%", viewer.ZoomPresets);

        // 2. Hand Tool: PanBy shifts viewport freely in any direction; ResetViewport centers back to Fit
        var panBeforeX = viewer.PanOffsetX;
        var panBeforeY = viewer.PanOffsetY;
        viewer.PanBy(85.0, -42.0, containerSize);
        Assert.Equal(panBeforeX + 85.0, viewer.PanOffsetX, 2);
        Assert.Equal(panBeforeY - 42.0, viewer.PanOffsetY, 2);

        viewer.ResetViewportCommand.Execute(null);
        Assert.Equal("Fit", viewer.SelectedZoom);
        Assert.Equal(0.0, viewer.PanOffsetX, 3);
        Assert.Equal(0.0, viewer.PanOffsetY, 3);
        Assert.DoesNotContain("115%", viewer.ZoomPresets);

        // 3. Global Window Tunnel Shortcuts: V, H, Z, C, S (and ignored while editing text!)
        var imgLayer = session.AddLayer(LayerType.Image, "Hero Photo");
        session.UpdateLayerTiming(imgLayer.LayerId, TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(6));
        session.SelectLayer(imgLayer.LayerId);

        // Ignored while typing inside a TextBox / NumericUpDown
        Assert.False(MainWindow.TryProcessEditorShortcut(mainVm, Key.V, KeyModifiers.None, isTextEditing: true, out _));
        Assert.False(MainWindow.TryProcessEditorShortcut(mainVm, Key.H, KeyModifiers.None, isTextEditing: true, out _));
        Assert.False(MainWindow.TryProcessEditorShortcut(mainVm, Key.Z, KeyModifiers.None, isTextEditing: true, out _));
        Assert.False(MainWindow.TryProcessEditorShortcut(mainVm, Key.C, KeyModifiers.None, isTextEditing: true, out _));
        Assert.False(MainWindow.TryProcessEditorShortcut(mainVm, Key.S, KeyModifiers.None, isTextEditing: true, out _));

        // C activates Crop overlay without shifting left drawer; H/Z/V cleanly dismiss Crop overlay
        var drawerBefore = mainVm.IsLeftDrawerOpen;
        Assert.True(MainWindow.TryProcessEditorShortcut(mainVm, Key.C, KeyModifiers.None, isTextEditing: false, out _));
        Assert.Equal("crop", viewer.ActiveCanvasToolId);
        Assert.True(cropTool.IsCropModeActive);
        Assert.Equal(drawerBefore, mainVm.IsLeftDrawerOpen);

        Assert.True(MainWindow.TryProcessEditorShortcut(mainVm, Key.H, KeyModifiers.None, isTextEditing: false, out _));
        Assert.Equal("hand", viewer.ActiveCanvasToolId);
        Assert.False(cropTool.IsCropModeActive);

        Assert.True(MainWindow.TryProcessEditorShortcut(mainVm, Key.Z, KeyModifiers.None, isTextEditing: false, out _));
        Assert.Equal("zoom", viewer.ActiveCanvasToolId);

        Assert.True(MainWindow.TryProcessEditorShortcut(mainVm, Key.V, KeyModifiers.None, isTextEditing: false, out _));
        Assert.Equal("select", viewer.ActiveCanvasToolId);

        // 4. Split on S with NO layer explicitly selected splits the topmost visible unlocked layer under playhead
        session.SelectLayer(null);
        Assert.Null(session.SelectedLayer);
        playback.SeekToFrame((long)Math.Round(3.0 * session.ActiveComposition!.FrameRate));

        Assert.True(MainWindow.TryProcessEditorShortcut(mainVm, Key.S, KeyModifiers.None, isTextEditing: false, out _));
        Assert.Equal(2, session.ActiveComposition.Layers.Count);
        Assert.Equal(3.0, imgLayer.Duration.TotalSeconds, 1);
    }

    [Fact]
    public void TextAutoSizingAndLeftDrawerWidthPersistence_NeverClipTextOrResetWidthAcrossTabs()
    {
        // 1. Dynamic Text Measurement & Rasterization (No Clipping for long, large, italic, spaced, stroked text)
        var baseStyle = TextStyle.Default with { FontSize = 48, IsItalic = false, LetterSpacing = 0, StrokeEnabled = false };
        var shortLayout = MotionStudio.Rendering.D3D11TextRasterizer.MeasureTextLayout("Hi", baseStyle);
        var longText = "THIS IS A VERY LONG MOTCUT HEADLINE THAT MUST NEVER CLIP AT 760 PX";
        var longLayout = MotionStudio.Rendering.D3D11TextRasterizer.MeasureTextLayout(longText, baseStyle);

        Assert.True(longLayout.ContentWidth > 760, $"Expected long text ContentWidth > 760, got {longLayout.ContentWidth}");
        Assert.True(longLayout.ContentWidth > shortLayout.ContentWidth * 3);
        Assert.True(longLayout.TextureWidth >= longLayout.ContentWidth);

        var bigStyled = baseStyle with
        {
            FontSize = 140,
            IsBold = true,
            IsItalic = true,
            LetterSpacing = 14,
            LineHeight = 1.35,
            StrokeEnabled = true,
            StrokeThickness = 10,
            BackgroundEnabled = true,
            BackgroundPaddingX = 28,
            BackgroundPaddingY = 18
        };
        var multiLineText = "ITALIC BOLD\nSECOND LINE\nTHIRD LINE";
        var bigLayout = MotionStudio.Rendering.D3D11TextRasterizer.MeasureTextLayout(multiLineText, bigStyled);
        Assert.True(bigLayout.ContentWidth > 900, $"Expected large italic stroked text ContentWidth > 900, got {bigLayout.ContentWidth}");
        Assert.True(bigLayout.ContentHeight > 450, $"Expected 3-line 140px text ContentHeight > 450, got {bigLayout.ContentHeight}");
        Assert.True(bigLayout.TextureWidth <= MotionStudio.Rendering.D3D11TextRasterizer.MaxTextureWidth);
        Assert.True(bigLayout.TextureHeight <= MotionStudio.Rendering.D3D11TextRasterizer.MaxTextureHeight);

        // Rasterize italic + stroked text at auto-measured texture size and verify outer edge pixels are NOT clipped
        var italicStroked = baseStyle with { FontSize = 96, IsItalic = true, LetterSpacing = 8, StrokeEnabled = true, StrokeThickness = 8 };
        var italicLayout = MotionStudio.Rendering.D3D11TextRasterizer.MeasureTextLayout("WAVY ITALIC TEXT!", italicStroked);
        var raster = MotionStudio.Rendering.D3D11TextRasterizer.Rasterize(
            "WAVY ITALIC TEXT!",
            italicLayout.TextureWidth,
            italicLayout.TextureHeight,
            new MotionStudio.Core.RenderColorRgba(1, 1, 1, 1),
            italicStroked);
        Assert.NotNull(raster);

        // Outer 1px border of rasterized bitmap must remain transparent (zero edge clipping on left/right/top/bottom)
        bool hasClippedEdgePixel = false;
        for (int x = 0; x < raster!.Width; x++)
        {
            if (raster.BgraPixels[(x * 4) + 3] > 20 ||
                raster.BgraPixels[(((raster.Height - 1) * raster.Width + x) * 4) + 3] > 20)
            {
                hasClippedEdgePixel = true;
                break;
            }
        }
        for (int y = 0; y < raster.Height && !hasClippedEdgePixel; y++)
        {
            if (raster.BgraPixels[((y * raster.Width) * 4) + 3] > 20 ||
                raster.BgraPixels[(((y * raster.Width) + (raster.Width - 1)) * 4) + 3] > 20)
            {
                hasClippedEdgePixel = true;
                break;
            }
        }
        Assert.False(hasClippedEdgePixel, "Text glyphs or stroke clipped against texture boundary.");

        // 2. Viewport Selection Bounding Box expands dynamically as text content & style grow
        var (session, undoRedo, playback, status, projectPanel, viewer, _, properties, effects, _) = CreateWorkspace();
        using var _1 = playback;
        var graph = new GraphEditorViewModel(session, playback, status);
        using var timeline = new TimelinePanelViewModel(session, playback, status, graph, frameDecoder: null, undoRedo: undoRedo);
        var cropTool = new CropToolViewModel(session, status);
        using var mainVm = new MainWindowViewModel(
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

        viewer.OnContainerSizeChanged(new Size(960, 560));
        var textLayer = session.AddTextLayer("Hi", baseStyle);
        var vpShort = viewer.ViewportLayers.Single(v => v.LayerId == textLayer.LayerId);
        var shortSelW = vpShort.SelectionWidthPx;
        var shortSelH = vpShort.SelectionHeightPx;

        session.SetLayerText(textLayer.LayerId, longText);
        var vpLong = viewer.ViewportLayers.Single(v => v.LayerId == textLayer.LayerId);
        Assert.True(vpLong.SelectionWidthPx > shortSelW * 3.0, $"Expected selection box width to expand for long text ({shortSelW:0.#} -> {vpLong.SelectionWidthPx:0.#})");

        session.UpdateLayerTextStyle(textLayer.LayerId, bigStyled);
        session.SetLayerText(textLayer.LayerId, multiLineText);
        var vpBig = viewer.ViewportLayers.Single(v => v.LayerId == textLayer.LayerId);
        Assert.True(vpBig.SelectionHeightPx > shortSelH * 3.0, $"Expected selection box height to expand for 3-line large text ({shortSelH:0.#} -> {vpBig.SelectionHeightPx:0.#})");

        // 3. Left Drawer custom width persists across tab switches, collapse/expand, and fullscreen; clears on Reset
        Assert.Null(mainVm.CustomLeftDrawerWidthPx);
        mainVm.SetCustomLeftDrawerWidth(540.0);
        Assert.Equal(540.0, mainVm.CustomLeftDrawerWidthPx);

        var layoutEventsDuringTabSwitch = 0;
        mainVm.WorkspaceLayoutChanged += (_, _) => layoutEventsDuringTabSwitch++;

        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabEffects);
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabText);
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabShapes);
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabAi);
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabMedia);

        Assert.Equal(0, layoutEventsDuringTabSwitch); // Switching tabs while open must NOT trigger layout reset!
        Assert.Equal(540.0, mainVm.CustomLeftDrawerWidthPx);

        // Collapse then re-expand -> remembers exact custom width
        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabMedia);
        Assert.False(mainVm.IsLeftDrawerOpen);
        Assert.Equal(540.0, mainVm.CustomLeftDrawerWidthPx);

        mainVm.ToggleLeftTabCommand.Execute(MainWindowViewModel.LeftTabText);
        Assert.True(mainVm.IsLeftDrawerOpen);
        Assert.Equal(540.0, mainVm.CustomLeftDrawerWidthPx);

        // Full-screen toggle preserves custom width
        mainVm.ToggleFullScreenPreviewCommand.Execute(null);
        mainVm.ExitFullScreenPreview();
        Assert.Equal(540.0, mainVm.CustomLeftDrawerWidthPx);

        // Explicit Reset Workspace Layout clears custom width back to default
        mainVm.ResetWorkspaceLayoutCommand.Execute(null);
        Assert.Null(mainVm.CustomLeftDrawerWidthPx);
    }
}
