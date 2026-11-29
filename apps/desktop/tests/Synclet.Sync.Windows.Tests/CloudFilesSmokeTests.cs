using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using static Vanara.PInvoke.CldApi;

namespace Synclet.Sync.Windows.Tests;

/// <summary>
/// Real Cloud Files round trip against a throw-away sync root: registration, on-demand folder population
/// (FETCH_PLACEHOLDERS), hydration (FETCH_DATA) and cancellation. Every test registers its own root under
/// %TEMP% with a unique ID and always unregisters and deletes it again.
/// </summary>
public sealed class CloudFilesSmokeTests : IAsyncLifetime
{
    private const int TenMegabytes = 10 * 1024 * 1024;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly MemorySource _source = new();
    private readonly TestLog _log = new();
    private readonly string _key = Guid.NewGuid().ToString("N")[..16];
    private string _id = "";
    private string _root = "";
    private CloudFilesProvider? _provider;

    public async ValueTask InitializeAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        _id = SyncRootRegistrar.SyncRootId(_key, provider: "SyncletTest");
        _root = Path.Combine(Path.GetTempPath(), $"SyncletTest-{_key}");
        await SyncRootRegistrar.RegisterAsync(new SyncRootSettings(
            _id, _root, $"Synclet test {_key}", @"%SystemRoot%\system32\imageres.dll,-1043", "0.0.1"));
        _provider = new CloudFilesProvider(_root, _source, _log);
        _provider.Connect();
    }

    public ValueTask DisposeAsync()
    {
        if (!OperatingSystem.IsWindows()) return ValueTask.CompletedTask;
        try
        {
            _provider?.Dispose();
        }
        finally
        {
            try
            {
                if (_id != "" && SyncRootRegistrar.IsRegistered(_id)) SyncRootRegistrar.Unregister(_id, _root, deleteFolder: true);
            }
            finally
            {
                if (_root != "" && Directory.Exists(_root))
                {
                    try
                    {
                        CfUnregisterSyncRoot(_root);
                        Directory.Delete(_root, recursive: true);
                    }
                    catch (Exception ex)
                    {
                        TestContext.Current.TestOutputHelper?.WriteLine($"cleanup of {_root} failed: {ex}");
                    }
                }
                _log.Dump();
            }
        }
        return ValueTask.CompletedTask;
    }

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Cloud Files API is Windows only");

    [Fact]
    public void Registers_root_from_ssh_session()
    {
        RequireWindows();
        Assert.True(SyncRootRegistrar.IsRegistered(_id));
        Assert.True(_provider!.IsConnected);
        Assert.True(Directory.Exists(_root));
        // The folder is a sync root at filter level, too, with on-demand folders and full hydration.
        var info = CfGetSyncRootInfoByPath<CF_SYNC_ROOT_STANDARD_INFO>(_root);
        Assert.Equal(CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_FULL, info.PopulationPolicy.Primary);
        Assert.Equal(CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL, info.HydrationPolicy.Primary);
        Assert.Equal("SyncletTest", info.ProviderName);
    }

    [Fact]
    public void Listing_a_folder_triggers_fetch_placeholders_once()
    {
        RequireWindows();
        Assert.Equal(["big.bin", "Docs", "readme.txt", "slow.bin"], Reader.List(_root));
        Assert.Equal(1, _source.Listings(CloudFilesProvider.RootId));
        Assert.Equal(0, _source.Listings("d-docs"));

        var docs = Path.Combine(_root, "Docs");
        Assert.Equal(["a.txt", "Deep"], Reader.List(docs));
        Assert.Equal(["a.txt", "Deep"], Reader.List(docs));
        Assert.Equal(["big.bin", "Docs", "readme.txt", "slow.bin"], Reader.List(_root));

        Assert.Equal(1, _source.Listings(CloudFilesProvider.RootId));
        Assert.Equal(1, _source.Listings("d-docs"));
        Assert.Equal(0, _source.Listings("d-deep"));
        Assert.Equal(TenMegabytes, new FileInfo(Path.Combine(_root, "big.bin")).Length);
        Assert.True(IsDehydrated(Path.Combine(_root, "big.bin")));
    }

    [Fact]
    public void Reading_a_file_hydrates_in_4MB_blocks()
    {
        RequireWindows();
        var blocks = new ConcurrentQueue<(long Offset, long Length)>();
        _provider!.DataTransferred += (offset, length) => blocks.Enqueue((offset, length));
        var path = Path.Combine(_root, "big.bin");

        Assert.Equal(Sha256(_source.Content("f-big")), Reader.Hash(path));

        var ordered = blocks.OrderBy(b => b.Offset).ToList();
        _log.Line($"blocks: {string.Join(", ", ordered.Select(b => $"{b.Offset}+{b.Length}"))}");
        Assert.All(ordered, b =>
        {
            Assert.Equal(0, b.Offset % 4096);
            Assert.True(b.Length <= CloudFilesProvider.TransferChunkSize, $"block of {b.Length} bytes");
        });
        Assert.Contains(ordered, b => b.Length == CloudFilesProvider.TransferChunkSize);
        long next = 0;
        foreach (var b in ordered)
        {
            Assert.True(b.Offset <= next, $"gap before {b.Offset}");
            next = Math.Max(next, b.Offset + b.Length);
        }
        Assert.Equal(TenMegabytes, next);
        Assert.False(IsDehydrated(path));
    }

    [Fact]
    public void Unlisted_subfolder_is_fetched_on_open()
    {
        RequireWindows();
        // Neither the root nor Docs nor Deep was listed before: opening the path populates each level.
        var note = Path.Combine(_root, "Docs", "Deep", "note.txt");

        Assert.Equal(Sha256(_source.Content("f-note")), Reader.Hash(note));
        Assert.Equal(1, _source.Listings(CloudFilesProvider.RootId));
        Assert.Equal(1, _source.Listings("d-docs"));
        Assert.Equal(1, _source.Listings("d-deep"));

        Assert.Equal(["note.txt"], Reader.List(Path.Combine(_root, "Docs", "Deep")));
        Assert.Equal(1, _source.Listings("d-deep"));
    }

    [Fact]
    public async Task Cancelled_read_reports_cancel_status()
    {
        RequireWindows();
        var completed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider!.FetchDataCompleted += (id, status) => { if (id == "f-slow") completed.TrySetResult(status); };
        var path = Path.Combine(_root, "slow.bin");
        var ct = TestContext.Current.CancellationToken;

        // The reader goes away while its read waits for data. Windows keeps the hydration request alive (full
        // hydration policy) and cancels it with CANCEL_FETCH_DATA (IO_TIMEOUT) once the provider has not
        // transferred anything for 60 s; the provider must then answer with the cancel status.
        using var reader = Reader.Start($"[IO.File]::ReadAllBytes('{path}') | Out-Null");
        await _source.SlowReadStarted.WaitAsync(Wait, ct);
        reader.Kill(entireProcessTree: true);

        var killed = Stopwatch.StartNew();
        var status = await completed.Task.WaitAsync(TimeSpan.FromSeconds(120), ct);
        _log.Line($"cancel answered {killed.Elapsed} after the reader was killed");
        Assert.Equal(CloudFilesProvider.StatusCloudFileRequestCanceled, status);
        Assert.True(_source.SlowReadCancelled);
        Assert.True(IsDehydrated(path));
    }

    [Fact]
    public void Unregister_removes_root_and_folder()
    {
        RequireWindows();
        Assert.Equal(Sha256(_source.Content("f-readme")), Reader.Hash(Path.Combine(_root, "readme.txt")));
        Assert.Equal(["a.txt", "Deep"], Reader.List(Path.Combine(_root, "Docs")));
        _provider!.Disconnect();

        SyncRootRegistrar.Unregister(_id, _root, deleteFolder: true);

        Assert.False(SyncRootRegistrar.IsRegistered(_id));
        Assert.False(Directory.Exists(_root));
    }

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static bool IsDehydrated(string path)
    {
        const FileAttributes recallOnDataAccess = (FileAttributes)0x00400000;
        var attrs = File.GetAttributes(path);
        return (attrs & (recallOnDataAccess | FileAttributes.Offline)) != 0;
    }

    /// <summary>
    /// File access from another process. Windows never sends Cloud Files callbacks for I/O of the connected
    /// provider process itself, so the tests read and list through Windows PowerShell like any other program.
    /// </summary>
    private static class Reader
    {
        public static string[] List(string folder) =>
            Run($"Get-ChildItem -Force -LiteralPath '{folder}' | ForEach-Object Name")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();

        public static string Hash(string file) =>
            Run($"[BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([IO.File]::ReadAllBytes('{file}'))).Replace('-', '')").Trim();

        public static Process Start(string script)
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // A PowerShell 7 parent's module path breaks Windows PowerShell's own modules.
            psi.Environment.Remove("PSModulePath");
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) psi.ArgumentList.Add(arg);
            return Process.Start(psi)!;
        }

        private static string Run(string script)
        {
            using var process = Start("$ErrorActionPreference = 'Stop'; " + script);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Wait))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException($"powershell did not finish: {script}");
            }
            if (process.ExitCode != 0) throw new InvalidOperationException($"powershell failed ({process.ExitCode}): {script}\n{stderr.Result}");
            return stdout.Result;
        }
    }

    /// <summary>
    /// Three levels: root → Docs → Deep, plus a 10 MB file and a file whose read never finishes on its own.
    /// Counts listings per folder.
    /// </summary>
    private sealed class MemorySource : IContentSource
    {
        private static readonly DateTimeOffset Stamp = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        private readonly Dictionary<string, PlaceholderInfo[]> _folders = new();
        private readonly Dictionary<string, byte[]> _files = new();
        private readonly ConcurrentDictionary<string, int> _listings = new();
        private readonly TaskCompletionSource _slowStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MemorySource()
        {
            _folders[CloudFilesProvider.RootId] =
            [
                Folder("d-docs", "Docs"),
                File("f-readme", "readme.txt", 1000),
                File("f-big", "big.bin", TenMegabytes),
                File("f-slow", "slow.bin", 1024 * 1024),
            ];
            _folders["d-docs"] = [Folder("d-deep", "Deep"), File("f-a", "a.txt", 5000)];
            _folders["d-deep"] = [File("f-note", "note.txt", 4321)];
        }

        public Task SlowReadStarted => _slowStarted.Task;
        public volatile bool SlowReadCancelled;

        public int Listings(string folderId) => _listings.GetValueOrDefault(folderId);
        public byte[] Content(string id) => _files[id];

        public Task<IReadOnlyList<PlaceholderInfo>> ChildrenAsync(string folderId, CancellationToken ct)
        {
            _listings.AddOrUpdate(folderId, 1, (_, n) => n + 1);
            return Task.FromResult<IReadOnlyList<PlaceholderInfo>>(_folders[folderId]);
        }

        public async Task<long> ReadAsync(string id, Stream dest, long offset, long length, CancellationToken ct)
        {
            if (id == "f-slow")
            {
                _slowStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    SlowReadCancelled = true;
                    throw;
                }
            }
            var data = _files[id];
            var end = Math.Min(data.Length, offset + length);
            const int piece = 64 * 1024;
            for (var at = offset; at < end; at += piece)
                await dest.WriteAsync(data.AsMemory((int)at, (int)Math.Min(piece, end - at)), ct);
            return end - offset;
        }

        private static PlaceholderInfo Folder(string id, string name) => new(id, name, true, 0, Stamp, Stamp, false);

        private PlaceholderInfo File(string id, string name, int size)
        {
            var data = new byte[size];
            var seed = id.Length * 7;
            for (var i = 0; i < size; i++) data[i] = (byte)(i * 31 + seed + (i >> 12));
            _files[id] = data;
            return new PlaceholderInfo(id, name, false, size, Stamp, Stamp, false);
        }
    }

    private sealed class TestLog : ISyncLog
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public void Line(string text) => _lines.Enqueue(text);
        public void Info(string message) => _lines.Enqueue($"INFO  {message}");
        public void Warn(string message, Exception? error = null) => _lines.Enqueue($"WARN  {message} {error?.Message}");
        public void Error(string message, Exception? error = null) => _lines.Enqueue($"ERROR {message} {error?.Message}");

        public void Dump()
        {
            var output = TestContext.Current.TestOutputHelper;
            if (output == null) return;
            foreach (var line in _lines) output.WriteLine(line);
        }
    }
}
