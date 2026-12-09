namespace MotionStudio.Domain;

/// <summary>
/// Represents core metadata for a Motion Studio project.
/// </summary>
public sealed record ProjectMetadata(Guid Id, string Name, DateTimeOffset CreatedAtUtc);
