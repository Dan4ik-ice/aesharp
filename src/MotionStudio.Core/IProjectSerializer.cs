using MotionStudio.Domain;

namespace MotionStudio.Core;

public sealed record ProjectSerializationResult(
    bool IsSuccess,
    Project? Project,
    string? ErrorMessage = null,
    int SourceFormatVersion = 0,
    bool WasMigrated = false)
{
    public static ProjectSerializationResult Success(Project project, int sourceVersion, bool wasMigrated = false)
        => new(true, project, null, sourceVersion, wasMigrated);

    public static ProjectSerializationResult Failure(string errorMessage, int sourceVersion = 0)
        => new(false, null, errorMessage, sourceVersion, false);
}

public interface IProjectSerializer
{
    int CurrentFormatVersion { get; }
    string Serialize(Project project);
    ProjectSerializationResult Deserialize(string json);
    Task SaveToFileAsync(Project project, string filePath, CancellationToken cancellationToken = default);
    Task<ProjectSerializationResult> LoadFromFileAsync(string filePath, CancellationToken cancellationToken = default);
}
