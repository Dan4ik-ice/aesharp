using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Media;

namespace MotionStudio.Application.Serialization;

internal sealed class ProjectDocumentDto
{
    public int FormatVersion { get; set; }
    public Guid ProjectId { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ModifiedAt { get; set; }
    public Guid? ActiveCompositionId { get; set; }
    public List<CompositionDto> Compositions { get; set; } = [];
    public List<ProjectItemDto> ProjectItems { get; set; } = [];
    public List<MediaAssetDto> MediaAssets { get; set; } = [];
}

internal sealed class MediaAssetDto
{
    public Guid AssetId { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public MediaType MediaType { get; set; }
    public long? DurationTicks { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public double? FrameRate { get; set; }
    public int? AudioSampleRate { get; set; }
    public int? AudioChannels { get; set; }
    public string? ThumbnailPath { get; set; }
    public float[]? WaveformPeaks { get; set; }
    public string? VideoCodec { get; set; }
    public string? AudioCodec { get; set; }
}

internal sealed class CompositionDto
{
    public Guid CompositionId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public double FrameRate { get; set; }
    public double DurationSeconds { get; set; }
    public List<LayerDto> Layers { get; set; } = [];
}

internal sealed class LayerDto
{
    public Guid LayerId { get; set; }
    public string Name { get; set; } = string.Empty;
    public LayerType LayerType { get; set; }
    public bool IsVisible { get; set; } = true;
    public bool IsLocked { get; set; }
    public double Opacity { get; set; } = 100.0;
    public BlendMode BlendMode { get; set; } = BlendMode.Normal;
    public TransformDto? Transform { get; set; }
    public double StartTimeSeconds { get; set; }
    public double DurationSeconds { get; set; }
    public Guid? SourceItemId { get; set; }
    public Guid? MediaAssetId { get; set; }
    public string? LabelColorHex { get; set; }
    public string? TextContent { get; set; }
    public CropRectDto? Crop { get; set; }
    public List<AnimatedPropertyDto> AnimatedProperties { get; set; } = [];
    public List<EffectInstanceDto> Effects { get; set; } = [];
}

internal sealed class EffectInstanceDto
{
    public Guid EffectId { get; set; }
    public string EffectTypeId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public bool IsExpanded { get; set; } = true;
    public List<EffectParameterDto> Parameters { get; set; } = [];
}

internal sealed class EffectParameterDto
{
    public string Key { get; set; } = string.Empty;
    public double BaseValue { get; set; }
    public string? ColorHex { get; set; }
    public List<KeyframeDto> Keyframes { get; set; } = [];
}

internal sealed class AnimatedPropertyDto
{
    public AnimatedPropertyType PropertyType { get; set; }
    public List<KeyframeDto> Keyframes { get; set; } = [];
}

internal sealed class KeyframeDto
{
    public Guid KeyframeId { get; set; }
    public long Frame { get; set; }
    public double Value { get; set; }
    public KeyframeInterpolation Interpolation { get; set; }
    public BezierHandleDto? InHandle { get; set; }
    public BezierHandleDto? OutHandle { get; set; }
}

internal sealed class BezierHandleDto
{
    public double X { get; set; }
    public double Y { get; set; }
}

internal sealed class TransformDto
{
    public double PositionX { get; set; }
    public double PositionY { get; set; }
    public double ScaleX { get; set; } = 100.0;
    public double ScaleY { get; set; } = 100.0;
    public double Rotation { get; set; }
    public double AnchorPointX { get; set; }
    public double AnchorPointY { get; set; }
}

internal sealed class CropRectDto
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Right { get; set; } = 1.0;
    public double Bottom { get; set; } = 1.0;
    public CropAspectPreset AspectPreset { get; set; } = CropAspectPreset.Original;
}

internal sealed class ProjectItemDto
{
    public Guid ItemId { get; set; }
    public string Name { get; set; } = string.Empty;
    public ProjectItemKind Kind { get; set; }
    public Guid? CompositionId { get; set; }
    public Guid? MediaAssetId { get; set; }
    public string? SourcePath { get; set; }
    public string? ProxyPath { get; set; }
    public string? Details { get; set; }
    public List<ProjectItemDto> Children { get; set; } = [];
}
