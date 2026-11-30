using System.Collections.Concurrent;

namespace Synclet.Sync.Windows.Tests;

internal sealed class TestLog : ISyncLog
{
    private readonly ConcurrentQueue<string> _lines = new();

    public void Line(string text) => Add(text);
    public void Info(string message) => Add($"INFO  {message}");
    public void Warn(string message, Exception? error = null) => Add($"WARN  {message} {Describe(error)}");
    public void Error(string message, Exception? error = null) => Add($"ERROR {message} {Describe(error)}");

    public bool Contains(string text) => Count(text) > 0;

    public int Count(string text) => _lines.Count(l => l.Contains(text, StringComparison.Ordinal));

    private void Add(string line) => _lines.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {line}");

    private static string Describe(Exception? e) => e is null ? "" : $"{e.GetType().Name}: {e.Message}";

    public void Dump()
    {
        var output = TestContext.Current.TestOutputHelper;
        if (output == null) return;
        foreach (var line in _lines) output.WriteLine(line);
    }
}
