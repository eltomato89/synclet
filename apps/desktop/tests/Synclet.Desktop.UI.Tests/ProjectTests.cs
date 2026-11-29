using Synclet.Desktop.UI;

namespace Synclet.Desktop.UI.Tests;

public class ProjectTests
{
    [Fact]
    public void Project_builds() => Assert.Equal("Synclet.Desktop.UI", UiAssembly.Name);
}
