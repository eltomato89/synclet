namespace Synclet.Sync.Windows.Tests;

/// <summary>Links below the sync root (no Cloud Files needed).</summary>
public sealed class WindowsFileSystemTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SyncletLinks-" + Guid.NewGuid().ToString("N")[..12]);
    private string Root => Path.Combine(_dir, "root");
    private string Outside => Path.Combine(_dir, "outside");
    private string Junction => Path.Combine(Root, "Docs", "link");

    public void Dispose()
    {
        if (Directory.Exists(Junction)) Directory.Delete(Junction); // only the link
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Junctions_are_not_part_of_the_sync_root()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs junctions");
        Directory.CreateDirectory(Path.Combine(Root, "Docs"));
        Directory.CreateDirectory(Outside);
        File.WriteAllText(Path.Combine(Outside, "secret.txt"), "not ours");
        File.WriteAllText(Path.Combine(Root, "Docs", "a.txt"), "ours");
        Reader.Run($"cmd /c mklink /J '{Junction}' '{Outside}'");
        Assert.True(File.Exists(Path.Combine(Junction, "secret.txt")));
        var fs = new WindowsFileSystem(Root);

        Assert.Equal(["Docs/a.txt"], fs.GetChildren("Docs").Select(e => e.Path));
        Assert.Null(fs.GetEntry("Docs/link"));
        Assert.Null(fs.GetEntry("Docs/link/secret.txt"));
        Assert.Empty(fs.GetChildren("Docs/link"));
        Assert.True(fs.IsLink("Docs/link"));
        Assert.True(fs.IsLink("Docs/link/secret.txt"));
        Assert.True(fs.HasLinks("Docs"));

        Assert.False(fs.IsLink("Docs"));
        Assert.False(fs.IsLink("Docs/a.txt"));
        Assert.False(fs.IsLink("Docs/missing.txt"));
        Assert.False(fs.HasLinks(""));
        Assert.NotNull(fs.GetEntry("Docs/a.txt"));
    }
}
