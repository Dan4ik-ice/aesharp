using MotionStudio.Domain;
using Xunit;

namespace MotionStudio.Tests;

public sealed class ProjectMetadataTests
{
    [Fact]
    public void ProjectMetadata_PreservesAssignedValues()
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var metadata = new ProjectMetadata(id, "Untitled Project", now);

        Assert.Equal(id, metadata.Id);
        Assert.Equal("Untitled Project", metadata.Name);
        Assert.Equal(now, metadata.CreatedAtUtc);
    }
}
