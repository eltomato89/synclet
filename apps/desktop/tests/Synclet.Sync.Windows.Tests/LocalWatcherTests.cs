using System.Collections.Concurrent;
using Synclet.Sync.Placeholders;

namespace Synclet.Sync.Windows.Tests;

/// <summary>The watcher on a plain folder (no Cloud Files needed).</summary>
public sealed class LocalWatcherTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SyncletWatch-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly ConcurrentQueue<LocalChange> _changes = new();
    private readonly TestLog _log = new();
    private int _rescans;

    public LocalWatcherTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        _log.Dump();
    }

    private LocalWatcher Watch(Action<LocalChange>? changed = null, int bufferSize = LocalWatcher.BufferSize) =>
        new(new WindowsFileSystem(_root), changed ?? _changes.Enqueue, _ => { }, () => Interlocked.Increment(ref _rescans), _log, bufferSize);

    [Fact]
    public async Task Watcher_whose_folder_went_away_watches_it_again()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs ReadDirectoryChangesW");
        using var watcher = Watch();
        watcher.Start();

        Directory.Delete(_root); // the watched handle becomes invalid
        await Eventually(() => _log.Contains("Starting the file watcher failed") || Volatile.Read(ref _rescans) > 0);
        Directory.CreateDirectory(_root);
        await Eventually(() => Volatile.Read(ref _rescans) > 0);
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "a", TestContext.Current.CancellationToken);

        await Eventually(() => _changes.Any(c => c is { Kind: LocalChangeKind.Created, Path: "a.txt" }));
        Assert.Equal(1, _rescans);
    }

    [Fact]
    public async Task Overflow_asks_for_a_scan_and_the_watcher_goes_on()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "needs ReadDirectoryChangesW");
        using var release = new ManualResetEventSlim();
        using var watcher = Watch(c =>
        {
            release.Wait(TimeSpan.FromSeconds(60)); // a handler that is slower than the changes
            _changes.Enqueue(c);
        }, bufferSize: 4096);
        watcher.Start();

        for (var i = 0; i < 2000; i++) File.WriteAllText(Path.Combine(_root, $"a long file name to fill the buffer {i}.txt"), "");
        release.Set();

        await Eventually(() => Volatile.Read(ref _rescans) > 0);
        await Eventually(() =>
        {
            File.WriteAllText(Path.Combine(_root, "later.txt"), DateTime.UtcNow.Ticks.ToString());
            return _changes.Any(c => c.Path == "later.txt");
        });
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}
