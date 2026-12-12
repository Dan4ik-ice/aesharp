using System.Text.Json;
using System.Text.Json.Serialization;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Animation;
using MotionStudio.Domain.Effects;
using MotionStudio.Domain.Media;

namespace MotionStudio.Application.Serialization;

public sealed class JsonProjectSerializer : IProjectSerializer
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public int CurrentFormatVersion => 1;

    public string Serialize(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var dto = new ProjectDocumentDto
        {
            FormatVersion = CurrentFormatVersion,
            ProjectId = project.ProjectId,
            Name = project.Name,
            CreatedAt = project.CreatedAt,
            ModifiedAt = project.ModifiedAt,
            ActiveCompositionId = project.ActiveCompositionId,
            Compositions = project.Compositions.Select(ToDto).ToList(),
            ProjectItems = project.ProjectItems.Select(ToDto).ToList(),
            MediaAssets = project.MediaAssets.Select(ToDto).ToList()
        };

        return JsonSerializer.Serialize(dto, SerializerOptions);
    }

    public ProjectSerializationResult Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return ProjectSerializationResult.Failure("Project file is empty.");
        }

        ProjectDocumentDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ProjectDocumentDto>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            return ProjectSerializationResult.Failure($"Invalid project JSON: {ex.Message}");
        }

        if (dto is null)
        {
            return ProjectSerializationResult.Failure("Project file could not be parsed.");
        }

        if (dto.FormatVersion <= 0)
        {
            return ProjectSerializationResult.Failure("Missing or invalid project format version.");
        }

        if (dto.FormatVersion > CurrentFormatVersion)
        {
            return ProjectSerializationResult.Failure(
                $"Unsupported project format version {dto.FormatVersion}. Maximum supported version is {CurrentFormatVersion}.",
                dto.FormatVersion);
        }

        var sourceVersion = dto.FormatVersion;
        var migrated = false;
        if (sourceVersion < CurrentFormatVersion)
        {
            dto = MigrateDocument(dto);
            migrated = true;
        }

        try
        {
            var compositions = (dto.Compositions ?? []).Select(FromDto).ToList();
            if (compositions.Count == 0)
            {
                return ProjectSerializationResult.Failure("Project must contain at least one composition.", sourceVersion);
            }

            var items = (dto.ProjectItems ?? []).Select(FromDto).ToList();
            var mediaAssets = (dto.MediaAssets ?? []).Select(FromDto).ToList();
            var project = new Project(
                dto.ProjectId,
                dto.Name,
                null,
                compositions,
                items,
                dto.ActiveCompositionId,
                dto.CreatedAt == default ? DateTimeOffset.UtcNow : dto.CreatedAt,
                dto.ModifiedAt == default ? DateTimeOffset.UtcNow : dto.ModifiedAt,
                mediaAssets);

            project.RefreshMissingMediaStates();
            return ProjectSerializationResult.Success(project, sourceVersion, migrated);
        }
        catch (Exception ex) when (ex is DomainValidationException or ArgumentException)
        {
            return ProjectSerializationResult.Failure($"Invalid project data: {ex.Message}", sourceVersion);
        }
    }

    public async Task SaveToFileAsync(Project project, string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path cannot be empty.", nameof(filePath));
        }

        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = Serialize(project);
        await File.WriteAllTextAsync(filePath, json, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProjectSerializationResult> LoadFromFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return ProjectSerializationResult.Failure("File path cannot be empty.");
        }

        if (!File.Exists(filePath))
        {
            return ProjectSerializationResult.Failure($"Project file not found: {filePath}");
        }

        try
        {
            var json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
            var result = Deserialize(json);
            if (result.IsSuccess && result.Project is not null)
            {
                result.Project.FilePath = filePath;
            }

            return result;
        }
        catch (IOException ex)
        {
            return ProjectSerializationResult.Failure($"Failed to read project file: {ex.Message}");
        }
    }

    private ProjectDocumentDto MigrateDocument(ProjectDocumentDto dto)
    {
        // Reserved for future schema upgrades (e.g., v1 -> v2).
        dto.FormatVersion = CurrentFormatVersion;
        return dto;
    }

    private static CompositionDto ToDto(Composition comp) => new()
    {
        CompositionId = comp.CompositionId,
        Name = comp.Name,
        Width = comp.Width,
        Height = comp.Height,
        FrameRate = comp.FrameRate,
        DurationSeconds = comp.Duration.TotalSeconds,
        Layers = comp.Layers.Select(ToDto).ToList()
    };

    private static Composition FromDto(CompositionDto dto)
    {
        var layers = (dto.Layers ?? []).Select(FromDto).ToList();
        return new Composition(
            dto.CompositionId,
            dto.Name,
            dto.Width,
            dto.Height,
            dto.FrameRate,
            TimeSpan.FromSeconds(dto.DurationSeconds),
            layers);
    }

    private static LayerDto ToDto(Layer layer) => new()
    {
        LayerId = layer.LayerId,
        Name = layer.Name,
        LayerType = layer.LayerType,
        IsVisible = layer.IsVisible,
        IsLocked = layer.IsLocked,
        Opacity = layer.Opacity,
        BlendMode = layer.BlendMode,
        Transform = new TransformDto
        {
            PositionX = layer.Transform.PositionX,
            PositionY = layer.Transform.PositionY,
            ScaleX = layer.Transform.ScaleX,
            ScaleY = layer.Transform.ScaleY,
            Rotation = layer.Transform.Rotation,
            AnchorPointX = layer.Transform.AnchorPointX,
            AnchorPointY = layer.Transform.AnchorPointY
        },
        StartTimeSeconds = layer.StartTime.TotalSeconds,
        DurationSeconds = layer.Duration.TotalSeconds,
        SourceItemId = layer.SourceItemId,
        MediaAssetId = layer.MediaAssetId,
        LabelColorHex = layer.LabelColorHex,
        TextContent = layer.TextContent,
        Crop = (layer.Crop.IsCropped || layer.CropAspectPreset != CropAspectPreset.Original)
            ? new CropRectDto
            {
                Left = layer.Crop.Left,
                Top = layer.Crop.Top,
                Right = layer.Crop.Right,
                Bottom = layer.Crop.Bottom,
                AspectPreset = layer.CropAspectPreset
            }
            : null,
        AnimatedProperties = layer.AnimatedProperties.Values
            .Where(p => p.IsAnimated)
            .Select(p => new AnimatedPropertyDto
            {
                PropertyType = p.PropertyType,
                Keyframes = p.Keyframes.Select(ToKeyframeDto).ToList()
            }).ToList(),
        Effects = layer.Effects.Select(e => new EffectInstanceDto
        {
            EffectId = e.EffectId,
            EffectTypeId = e.EffectTypeId,
            DisplayName = e.DisplayName,
            IsEnabled = e.IsEnabled,
            IsExpanded = e.IsExpanded,
            Parameters = e.Parameters.Values.Select(p => new EffectParameterDto
            {
                Key = p.Key,
                BaseValue = p.BaseValue,
                ColorHex = p.ColorHex,
                Keyframes = p.Keyframes.Select(ToKeyframeDto).ToList()
            }).ToList()
        }).ToList()
    };

    private static KeyframeDto ToKeyframeDto(Keyframe k) => new()
    {
        KeyframeId = k.KeyframeId,
        Frame = k.Frame,
        Value = k.Value,
        Interpolation = k.Interpolation,
        InHandle = k.InHandle is null ? null : new BezierHandleDto { X = k.InHandle.X, Y = k.InHandle.Y },
        OutHandle = k.OutHandle is null ? null : new BezierHandleDto { X = k.OutHandle.X, Y = k.OutHandle.Y }
    };

    private static Keyframe FromKeyframeDto(KeyframeDto k) => new(
        k.KeyframeId,
        k.Frame,
        k.Value,
        k.Interpolation,
        k.InHandle is null ? null : new BezierHandle(k.InHandle.X, k.InHandle.Y),
        k.OutHandle is null ? null : new BezierHandle(k.OutHandle.X, k.OutHandle.Y));

    private static Layer FromDto(LayerDto dto)
    {
        var transform = dto.Transform is null
            ? Transform.CreateDefault()
            : new Transform
            {
                PositionX = dto.Transform.PositionX,
                PositionY = dto.Transform.PositionY,
                ScaleX = dto.Transform.ScaleX,
                ScaleY = dto.Transform.ScaleY,
                Rotation = dto.Transform.Rotation,
                AnchorPointX = dto.Transform.AnchorPointX,
                AnchorPointY = dto.Transform.AnchorPointY
            };

        var animatedProps = (dto.AnimatedProperties ?? []).Select(p => new AnimatedProperty(
            p.PropertyType,
            (p.Keyframes ?? []).Select(FromKeyframeDto)));

        var effects = (dto.Effects ?? []).Select(e =>
        {
            var effectId = e.EffectId == Guid.Empty ? Guid.NewGuid() : e.EffectId;
            var displayName = string.IsNullOrWhiteSpace(e.DisplayName) ? e.EffectTypeId : e.DisplayName;
            var parameters = (e.Parameters ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p.Key))
                .Select(p => new EffectParameterState(
                    p.Key,
                    double.IsFinite(p.BaseValue) ? p.BaseValue : 0.0,
                    p.ColorHex,
                    (p.Keyframes ?? []).Select(FromKeyframeDto)));

            return new EffectInstance(effectId, e.EffectTypeId, displayName, e.IsEnabled, parameters)
            {
                IsExpanded = e.IsExpanded
            };
        });

        var crop = dto.Crop is null
            ? CropRect.Full
            : new CropRect(dto.Crop.Left, dto.Crop.Top, dto.Crop.Right, dto.Crop.Bottom).Validate();
        var cropPreset = dto.Crop?.AspectPreset ?? CropAspectPreset.Original;

        return new Layer(
            dto.LayerId,
            dto.Name,
            dto.LayerType,
            transform,
            TimeSpan.FromSeconds(dto.StartTimeSeconds),
            TimeSpan.FromSeconds(dto.DurationSeconds),
            dto.Opacity,
            dto.BlendMode,
            dto.IsVisible,
            dto.IsLocked,
            dto.SourceItemId,
            dto.LabelColorHex,
            animatedProps,
            dto.TextContent,
            dto.MediaAssetId,
            effects,
            crop,
            cropPreset);
    }

    private static ProjectItemDto ToDto(ProjectItem item) => new()
    {
        ItemId = item.ItemId,
        Name = item.Name,
        Kind = item.Kind,
        CompositionId = item.CompositionId,
        MediaAssetId = item.MediaAssetId,
        SourcePath = item.SourcePath,
        ProxyPath = item.ProxyPath,
        Details = item.Details,
        Children = item.Children.Select(ToDto).ToList()
    };

    private static ProjectItem FromDto(ProjectItemDto dto) => new(
        dto.ItemId,
        dto.Name,
        dto.Kind,
        dto.CompositionId,
        dto.Details,
        dto.SourcePath,
        dto.ProxyPath,
        (dto.Children ?? []).Select(FromDto),
        dto.MediaAssetId);

    private static MediaAssetDto ToDto(MediaAsset asset) => new()
    {
        AssetId = asset.AssetId,
        FilePath = asset.FilePath,
        FileName = asset.FileName,
        MediaType = asset.MediaType,
        DurationTicks = asset.Duration?.Ticks,
        Width = asset.Width,
        Height = asset.Height,
        FrameRate = asset.FrameRate,
        AudioSampleRate = asset.AudioSampleRate,
        AudioChannels = asset.AudioChannels,
        ThumbnailPath = asset.ThumbnailPath,
        WaveformPeaks = asset.WaveformPeaks,
        VideoCodec = asset.VideoCodec,
        AudioCodec = asset.AudioCodec
    };

    private static MediaAsset FromDto(MediaAssetDto dto)
    {
        var thumbPath = !string.IsNullOrEmpty(dto.ThumbnailPath) && File.Exists(dto.ThumbnailPath)
            ? dto.ThumbnailPath
            : null;
        var status = File.Exists(dto.FilePath) ? MediaImportStatus.Ready : MediaImportStatus.Missing;
        return new MediaAsset(
            dto.AssetId,
            dto.FilePath,
            dto.FileName,
            dto.MediaType,
            dto.DurationTicks.HasValue ? TimeSpan.FromTicks(dto.DurationTicks.Value) : null,
            dto.Width,
            dto.Height,
            dto.FrameRate,
            dto.AudioSampleRate,
            dto.AudioChannels,
            thumbPath,
            status,
            status == MediaImportStatus.Missing ? "Source file is missing on disk." : null,
            dto.WaveformPeaks,
            dto.VideoCodec,
            dto.AudioCodec);
    }
}
