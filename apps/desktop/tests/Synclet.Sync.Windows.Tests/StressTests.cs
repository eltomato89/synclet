using System.Collections.Concurrent;
using Synclet.Sync.Placeholders;
using static Vanara.PInvoke.CldApi;

namespace Synclet.Sync.Windows.Tests;

/// <summary>
/// Manual stress test for the cancel path (a TRANSFER_DATA cancel once answered E_ABORT, cause unknown): two sync roots
/// at once, reads that wait for data, then both providers disconnect while the reads are waiting, several rounds. Not
/// run by default; run it with <c>windows-remote.sh test --project tests/Synclet.Sync.Windows.Tests -- --explicit only</c>.
/// </summary>
[Collection(CloudFilesCollection.Name)]
public sealed class StressTests
{
    private const int Rounds = 5;

    [Fact(Explicit = true)]
    public async Task Two_roots_cancel_waiting_reads_cleanly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Cloud Files API is Windows only");
        var roots = Enumerable.Range(0, 2).Select(_ => new Root()).ToArray();
        try
        {
            foreach (var r in roots) await r.RegisterAsync();
            for (var round = 0; round < Rounds; round++)
                await Task.WhenAll(roots.Select(r => Task.Run(r.CancelOnceAsync)));
            foreach (var r in roots)
                Assert.True(r.Failures.IsEmpty, string.Join("\n", r.Failures));
        }
        finally
        {
            foreach (var r in roots) r.Cleanup();
        }
    }

    private sealed class Root : IContentSource
    {
        private readonly string _key = Guid.NewGuid().ToString("N")[..16];
        private readonly TestLog _log = new();
        private string _id = "";
        private string _path = "";
        private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<string> Failures { get; } = new();

        public async Task RegisterAsync()
        {
            _id = SyncRootRegistrar.SyncRootId(_key, provider: "SyncletTest");
            _path = Path.Combine(Path.GetTempPath(), $"SyncletStress-{_key}");
            await SyncRootRegistrar.RegisterAsync(new SyncRootSettings(_id, _path, $"Synclet stress {_key}",
                @"%SystemRoot%\system32\imageres.dll,-1043", "0.0.1"));
        }

        public async Task CancelOnceAsync()
        {
            _started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var provider = new CloudFilesProvider(_path, this, _log);
            var executed = new ConcurrentQueue<(CF_OPERATION_TYPE Type, int Status, string Hr)>();
            provider.Executed += (type, status, hr) => executed.Enqueue((type, status, hr.ToString()));
            provider.Connect();
            using var reader = Reader.Start($"[IO.File]::ReadAllBytes('{Path.Combine(_path, "slow.bin")}') | Out-Null");
            try
            {
                await _started.Task.WaitAsync(TimeSpan.FromSeconds(30));
                provider.Disconnect();
                foreach (var e in executed.Where(e => e.Type == CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA && !e.Hr.StartsWith("S_OK", StringComparison.Ordinal)))
                    Failures.Enqueue($"{_key}: TRANSFER_DATA status {e.Status:X} answered {e.Hr}");
                if (provider.LateExecutes > 0) Failures.Enqueue($"{_key}: {provider.LateExecutes} late execute(s)");
            }
            finally
            {
                reader.Kill(entireProcessTree: true);
                await reader.WaitForExitAsync();
            }
        }

        public Task<IReadOnlyList<PlaceholderInfo>> ChildrenAsync(string folderId, CancellationToken ct)
        {
            var at = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
            return Task.FromResult<IReadOnlyList<PlaceholderInfo>>([new PlaceholderInfo("f-slow", "slow.bin", false, 1 << 20, at, at, false)]);
        }

        public async Task<long> ReadAsync(string id, Stream dest, long offset, long length, CancellationToken ct)
        {
            _started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public void Cleanup()
        {
            try
            {
                if (_id != "" && SyncRootRegistrar.IsRegistered(_id)) SyncRootRegistrar.Unregister(_id, _path, deleteFolder: true, _log);
                if (Directory.Exists(_path))
                {
                    CfUnregisterSyncRoot(_path);
                    Directory.Delete(_path, recursive: true);
                }
            }
            catch (Exception ex)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"cleanup of {_path} failed: {ex}");
            }
            _log.Dump();
        }
    }
}
