using Synclet.Sync.Windows;

namespace Synclet.Sync.Windows.Tests;

public class ProjectTests
{
    [Fact]
    public void Project_builds() => Assert.Equal("Synclet.Sync.Windows", WindowsAssembly.Name);
}
