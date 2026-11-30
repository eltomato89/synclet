using Synclet.Sync.Placeholders;

namespace Synclet.Sync.Placeholders.Tests;

public class ProjectTests
{
    [Fact]
    public void Project_builds() => Assert.Equal("Synclet.Sync.Placeholders", PlaceholdersAssembly.Name);
}
