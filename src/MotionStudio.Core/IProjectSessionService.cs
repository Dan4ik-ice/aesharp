using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;
using MotionStudio.Domain.Media;

namespace MotionStudio.Core;

public sealed record OperationResult(bool IsSuccess, string? ErrorMessage = null)
{
    public static OperationResult Ok() => new(true);
    public static OperationResult Fail(string errorMessage) => new(false, errorMessage);
}

public sealed record KeyframeTangentChange(
    AnimatedPropertyType PropertyType,
    Guid KeyframeId,
    KeyframeInterpolation Interpolation,
    BezierHandle InHandle,
    BezierHandle OutHandle,
    TangentMode TangentMode);

public sealed record KeyframeTransformDelta(
    AnimatedPropertyType PropertyType,
    Guid KeyframeId,
    long Frame,
    double Value);

public interface IProjectSessionService
{
    Project CurrentProject { get; }
    Composition? ActiveComposition { get; }
    Layer? SelectedLayer { get; }
    IEffectRegistry EffectRegistry { get; }
    bool IsDirty { get; }

    event EventHandler? ProjectStateChanged;
    event EventHandler? ActiveCompositionChanged;
    event EventHandler? LayersChanged;
    event EventHandler? SelectedLayerChanged;
    event EventHandler? DirtyStateChanged;
    event EventHandler? AnimationChanged;
    event EventHandler? EffectsChanged;

    // Project management
    void CreateNewProject(string name = "Untitled Project");
    Task<OperationResult> OpenProjectAsync(string filePath, CancellationToken cancellationToken = default);
    Task<OperationResult> SaveProjectAsync(CancellationToken cancellationToken = default);
    Task<OperationResult> SaveProjectAsAsync(string filePath, CancellationToken cancellationToken = default);
    void RenameProject(string name);

    // Composition management
    Composition CreateComposition(
        string name,
        int width = 1920,
        int height = 1080,
        double frameRate = 29.97,
        TimeSpan? duration = null);
    void RenameComposition(Guid compositionId, string name);
    bool DeleteComposition(Guid compositionId);
    void UpdateCompositionSettings(
        Guid compositionId,
        string name,
        int width,
        int height,
        double frameRate,
        TimeSpan duration);
    void SelectComposition(Guid compositionId);

    // Layer management
    Layer AddLayer(
        LayerType layerType,
        string? name = null,
        Transform? initialTransform = null,
        Guid? sourceItemId = null,
        string? labelColorHex = null,
        Guid? mediaAssetId = null,
        TimeSpan? duration = null);
    Layer AddTextLayer(
        string? text = null,
        TextStyle? style = null,
        TimeSpan? startTime = null,
        string? name = null);
    Layer? AddEffectLayer(
        string effectTypeId,
        TimeSpan? startTime = null,
        TimeSpan? duration = null,
        string? name = null);
    ProjectItem AddProjectAsset(string name, ProjectItemKind kind);
    ProjectItem? FindProjectItem(Guid projectItemId);
    bool CanDropProjectItem(ProjectItemKind kind);
    Layer? AddLayerFromProjectItem(Guid projectItemId, double compX, double compY);
    Layer? AddMediaLayer(Guid mediaAssetId, double? compX = null, double? compY = null);
    Task<IReadOnlyList<MediaImportOutcome>> ImportMediaAsync(
        IEnumerable<string> filePaths,
        IProgress<(int Completed, int Total, string CurrentFile)>? progress = null,
        CancellationToken cancellationToken = default);
    void RenameProjectItem(Guid itemId, string newName);
    bool RemoveProjectItem(Guid itemId);
    void RefreshMediaStates();
    bool RemoveLayer(Guid layerId);
    void RenameLayer(Guid layerId, string newName);
    Layer? DuplicateLayer(Guid layerId);
    Layer? SplitLayerAtTime(Guid layerId, TimeSpan splitTime);
    void SelectLayer(Guid? layerId);
    bool ReorderLayer(Guid layerId, int targetIndex);
    void SetLayerVisibility(Guid layerId, bool isVisible);
    void SetLayerLocked(Guid layerId, bool isLocked);
    void SetLayerOpacity(Guid layerId, double opacity);
    void UpdateLayerTransform(Guid layerId, Transform newTransform);
    void PreviewLayerTransform(Guid layerId, Transform previewTransform);
    void CommitLayerTransform(Guid layerId, Transform initialTransform, Transform finalTransform);
    void SetLayerText(Guid layerId, string text);
    void UpdateLayerTextStyle(Guid layerId, TextStyle newStyle, string? description = null);
    void UpdateLayerTiming(Guid layerId, TimeSpan newStartTime, TimeSpan newDuration);
    void PreviewLayerTiming(Guid layerId, TimeSpan previewStartTime, TimeSpan previewDuration);
    void CommitLayerTiming(Guid layerId, TimeSpan initialStartTime, TimeSpan initialDuration, TimeSpan finalStartTime, TimeSpan finalDuration);
    void CommitLayerTimingAndReorder(
        Guid layerId,
        TimeSpan initialStartTime,
        TimeSpan initialDuration,
        TimeSpan finalStartTime,
        TimeSpan finalDuration,
        int targetIndex);
    void UpdateLayerCrop(Guid layerId, CropRect newCrop, CropAspectPreset? aspectPreset = null);
    void ResetLayerCrop(Guid layerId);

    // Animation & Keyframe management
    Keyframe AddOrUpdateKeyframe(
        Guid layerId,
        AnimatedPropertyType propertyType,
        long frame,
        double value,
        KeyframeInterpolation interpolation = KeyframeInterpolation.Linear);
    bool RemoveKeyframe(Guid layerId, AnimatedPropertyType propertyType, Guid keyframeId);
    bool MoveKeyframe(Guid layerId, AnimatedPropertyType propertyType, Guid keyframeId, long newFrame);
    void UpdateKeyframeValue(Guid layerId, AnimatedPropertyType propertyType, Guid keyframeId, double newValue);
    void UpdateKeyframeInterpolation(
        Guid layerId,
        AnimatedPropertyType propertyType,
        Guid keyframeId,
        KeyframeInterpolation interpolation,
        BezierHandle? inHandle = null,
        BezierHandle? outHandle = null,
        TangentMode? tangentMode = null);
    void PreviewKeyframeTangents(Guid layerId, IReadOnlyList<KeyframeTangentChange> changes);
    void CommitKeyframeTangents(
        Guid layerId,
        IReadOnlyList<KeyframeTangentChange> initialStates,
        IReadOnlyList<KeyframeTangentChange> finalStates,
        string description = "Edit Bezier Tangents");
    void BatchUpdateKeyframeInterpolation(
        Guid layerId,
        IReadOnlyList<(AnimatedPropertyType PropertyType, Guid KeyframeId)> targets,
        KeyframeInterpolation interpolation,
        BezierHandle? inHandle = null,
        BezierHandle? outHandle = null,
        TangentMode? tangentMode = null);
    void PreviewBatchMoveKeyframes(Guid layerId, IReadOnlyList<KeyframeTransformDelta> targets);
    void CommitBatchMoveKeyframes(
        Guid layerId,
        IReadOnlyList<KeyframeTransformDelta> initialStates,
        IReadOnlyList<KeyframeTransformDelta> finalStates);
    int BatchRemoveKeyframes(Guid layerId, IReadOnlyList<(AnimatedPropertyType PropertyType, Guid KeyframeId)> targets);
    void CopyKeyframes(IEnumerable<(AnimatedPropertyType PropertyType, Keyframe Keyframe)> keyframes);
    IReadOnlyList<Keyframe> PasteKeyframes(Guid targetLayerId, long targetFrame);

    // Layer Effects & Effect Parameter Animation
    EffectInstance? AddEffect(Guid layerId, string effectTypeId);
    bool RemoveEffect(Guid layerId, Guid effectId);
    bool ReorderEffect(Guid layerId, Guid effectId, int targetIndex);
    void SetEffectEnabled(Guid layerId, Guid effectId, bool isEnabled);
    void SetEffectParameterValue(Guid layerId, Guid effectId, string parameterKey, double value);
    void SetEffectParameterColor(Guid layerId, Guid effectId, string parameterKey, string colorHex);
    Keyframe? AddOrUpdateEffectKeyframe(
        Guid layerId,
        Guid effectId,
        string parameterKey,
        long frame,
        double value,
        KeyframeInterpolation interpolation = KeyframeInterpolation.Linear);
    bool RemoveEffectKeyframe(Guid layerId, Guid effectId, string parameterKey, Guid keyframeId);
    bool MoveEffectKeyframe(Guid layerId, Guid effectId, string parameterKey, Guid keyframeId, long newFrame);
    void UpdateEffectKeyframeValue(Guid layerId, Guid effectId, string parameterKey, Guid keyframeId, double newValue);
}
