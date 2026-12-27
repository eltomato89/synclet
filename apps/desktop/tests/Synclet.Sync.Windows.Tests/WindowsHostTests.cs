using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.Tests.Fakes;
using Synclet.Sync.Placeholders;
using static Vanara.PInvoke.CldApi;

namespace Synclet.Sync.Windows.Tests;

/// <summary>
/// The whole Windows host against real Cloud Files and the in-memory server (behind <see cref="ISyncApi"/>). Every test
/// registers its own sync root (unique account key) below its own temp folder and always unregisters and deletes it.
/// Explorer is played by a child Windows PowerShell: the provider process gets no callbacks for its own I/O.
/// </summary>
[Collection(CloudFilesCollection.Name)]
public sealed class WindowsHostTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(45);
    private const string Personal = "Meine Dateien";

    private readonly FakeSyncServer _server = new();
    private readonly SerializedApi _api;
    private readonly MemoryVault _vault = new();
    private readonly TestLog _log = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SyncletHost-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly Account _account;
    private readonly AppPaths _paths;
    private readonly List<LocalProblem> _problems = [];
    private WindowsAccountHost? _host;
    private FakeEventSource? _events;

    public WindowsHostTests()
    {
        _api = new SerializedApi(_server);
        _account = new Account("srv1:" + Guid.NewGuid().ToString("N"), "", new Uri("https://sync.example"), "u1", "anna",
            "Anna", "Test PC", DateTimeOffset.UtcNow);
        _account = _account with { Key16 = AccountStore.Key16(_account.Key) };
        _paths = new AppPaths(Path.Combine(_dir, "data"), Path.Combine(_dir, "profile"),
            @"%SystemRoot%\system32\imageres.dll,-1043", "0.0.1");
    }

    private string Root => _paths.SyncRootPath(_account);
    private string Id => SyncRootRegistrar.SyncRootId(_account.Key16);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_paths.UserProfile);
        await _vault.SetAsync(_account.Key, "device-token");
    }

    public async ValueTask DisposeAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (_host is not null) await _host.StopAsync();
            _server.BeforeCallAsync = null;
        }
        finally
        {
            try
            {
                if (SyncRootRegistrar.IsRegistered(Id)) SyncRootRegistrar.Unregister(Id, Root, deleteFolder: true, _log);
            }
            catch (Exception ex)
            {
                _log.Error("unregister failed", ex);
            }
            try
            {
                if (Directory.Exists(Root)) CfUnregisterSyncRoot(Root);
                if (Directory.Exists(_dir))
                {
                    foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                        File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(_dir, recursive: true);
                }
            }
            catch (Exception ex)
            {
                _log.Error($"cleanup of {_dir} failed", ex);
            }
            _log.Dump();
        }
    }

    private static void RequireWindows() => CloudFilesAvailability.Require();

    private async Task<WindowsAccountHost> StartAsync(IReadOnlyList<TimeSpan>? applyRetryDelays = null)
    {
        _host = await WindowsAccountHost.StartAsync(_account, _vault, _paths, (db, host, _) =>
        {
            _events = new FakeEventSource();
            var runtime = new SyncAccountRuntime(_account, _api, _events, db, host, TimeProvider.System,
                new CultureInfo("de-DE"), _account.DeviceName, WindowsAccountHost.FallbackDevice);
            return (runtime, _api);
        }, _log, Ct, applyRetryDelays);
        _host.Problem += p =>
        {
            lock (_problems) _problems.Add(p);
        };
        return _host;
    }

    private string Local(params string[] parts) => Path.Combine([Root, .. parts]);

    // ------------------------------------------------------------ tests

    [Fact]
    public async Task Explorer_listing_shows_spaces_and_files()
    {
        RequireWindows();
        var team = _server.AddSpace("Team");
        _server.AddFile(SyncIds.PersonalRoot, "plan.txt", "hello");
        _server.AddFolder(SyncIds.PersonalRoot, "Docs");
        _server.AddFile(_server.RootOf(team), "t.txt", "team");
        await StartAsync();

        Assert.True(SyncRootRegistrar.IsRegistered(Id, Root));
        Assert.Equal([Personal, "Team"], Reader.List(Root));
        Assert.Equal(["Docs", "plan.txt"], Reader.List(Local(Personal)));
        Assert.Equal(["t.txt"], Reader.List(Local("Team")));
        var plan = Local(Personal, "plan.txt");
        Assert.Equal(5, new FileInfo(plan).Length);
        Assert.True(IsDehydrated(plan));
        Assert.Empty(Reader.List(Local(Personal, "Docs")));
        // Listed folders are confirmed: their placeholders count as created.
        Assert.False(_host!.State.IsUnconfirmed(_host.State.Get($"{Personal}/plan.txt")!.ItemId!));
    }

    [Fact]
    public async Task Open_file_downloads_once()
    {
        RequireWindows();
        var content = RandomNumberGenerator.GetBytes(300_000);
        var file = _server.AddFile(SyncIds.PersonalRoot, "photo.jpg", content);
        await StartAsync();
        var path = Local(Personal, "photo.jpg");
        Reader.List(Local(Personal));

        Assert.Equal(Sha256(content), Reader.Hash(path));
        Assert.Equal(Sha256(content), Reader.Hash(path));

        Assert.Equal(1, _api.Count($"download {file.Id}"));
        Assert.False(IsDehydrated(path));
    }

    [Fact]
    public async Task Interrupted_download_fails_the_read_and_the_next_one_gets_the_whole_file()
    {
        RequireWindows();
        var content = RandomNumberGenerator.GetBytes(2 * CloudFilesProvider.TransferChunkSize + 300_000);
        var file = _server.AddFile(SyncIds.PersonalRoot, "photo.jpg", content);
        await StartAsync();
        Reader.List(Local(Personal));
        var path = Local(Personal, "photo.jpg");
        _server.BreakDownloadsAfter = CloudFilesProvider.TransferChunkSize + 100_000; // one block is on the disk by then

        Assert.NotEqual(0, Reader.TryRun($"[IO.File]::ReadAllBytes('{path}') | Out-Null").Exit);
        Assert.True(_api.Count($"download {file.Id}") > 0);

        _server.BreakDownloadsAfter = null;
        Assert.Equal(Sha256(content), Reader.Hash(path));
        await _host!.Processor.ScanAsync();
        Assert.True(_host.FileSystem.IsInSync($"{Personal}/photo.jpg"));
        Assert.Equal(0, _api.Count("put"));
        Assert.Equal(0, _api.Count("upload"));
    }

    [Fact]
    public async Task Local_create_appears_on_server()
    {
        RequireWindows();
        await StartAsync();
        Reader.List(Local(Personal));
        var path = Local(Personal, "new.txt");

        await File.WriteAllTextAsync(path, "made on Windows", Ct);

        var item = await Eventually(() => _api.Locked(() =>
            _server.ListChildrenAsync(SyncIds.PersonalRoot, null).GetAwaiter().GetResult().Items.FirstOrDefault(i => i.Name == "new.txt")));
        Assert.Equal(SyncIds.PersonalRoot, item.ParentId);
        Assert.Equal("made on Windows", _api.Locked(() => _server.ContentText(item.Id)));
        // The local file became the item's in-sync placeholder.
        await Eventually(() => _host!.State.Get($"{Personal}/new.txt")?.ItemId == item.Id);
        await Eventually(() => _host!.Placeholders.IsPlaceholder($"{Personal}/new.txt"));
    }

    [Fact]
    public async Task Local_rename_and_move_reach_the_server_and_keep_the_item()
    {
        RequireWindows();
        var folder = _server.AddFolder(SyncIds.PersonalRoot, "Docs");
        var file = _server.AddFile(SyncIds.PersonalRoot, "old.txt", "content");
        await StartAsync();
        Reader.List(Local(Personal));
        Reader.List(Local(Personal, "Docs"));

        Reader.Run($"Rename-Item -LiteralPath '{Local(Personal, "old.txt")}' -NewName 'new.txt'");
        await Eventually(() => _api.Locked(() => _server[file.Id].Name) == "new.txt");
        Reader.Run($"Move-Item -LiteralPath '{Local(Personal, "new.txt")}' -Destination '{Local(Personal, "Docs")}'");
        await Eventually(() => _api.Locked(() => _server[file.Id].ParentId) == folder.Id);

        Assert.Equal("content", _api.Locked(() => _server.ContentText(file.Id)));
        Assert.Equal(0, _api.Count("upload")); // a move, not a new file
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes("content")), Reader.Hash(Local(Personal, "Docs", "new.txt")));
    }

    [Fact]
    public async Task Online_only_file_moved_over_another_keeps_its_content()
    {
        RequireWindows();
        var folder = _server.AddFolder(SyncIds.PersonalRoot, "Docs");
        var moved = _server.AddFile(SyncIds.PersonalRoot, "a.txt", "only on the server");
        var replaced = _server.AddFile(folder.Id, "a.txt", "replaced");
        await StartAsync();
        Reader.List(Local(Personal));
        Reader.List(Local(Personal, "Docs"));
        Assert.True(IsDehydrated(Local(Personal, "a.txt")));

        Reader.Run($"Move-Item -Force -LiteralPath '{Local(Personal, "a.txt")}' -Destination '{Local(Personal, "Docs", "a.txt")}'");
        await Eventually(() => _api.Locked(() => _server[moved.Id].ParentId) == folder.Id);
        await Task.Delay(LocalChangeProcessor.DeleteGrace + TimeSpan.FromSeconds(4), Ct);

        Assert.True(_api.Locked(() => _server.Exists(moved.Id)));
        Assert.False(_api.Locked(() => _server.Exists(replaced.Id)));
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes("only on the server")), Reader.Hash(Local(Personal, "Docs", "a.txt")));
    }

    [Fact]
    public async Task Moved_folder_keeps_what_was_never_opened()
    {
        RequireWindows();
        var target = _server.AddFolder(SyncIds.PersonalRoot, "Archive");
        var folder = _server.AddFolder(SyncIds.PersonalRoot, "Project");
        var file = _server.AddFile(_server.AddFolder(folder.Id, "Unopened").Id, "a.txt", "deep");
        await StartAsync();
        Reader.List(Local(Personal));
        Reader.List(Local(Personal, "Project"));

        Reader.Run($"Move-Item -LiteralPath '{Local(Personal, "Project")}' -Destination '{Local(Personal, "Archive")}'");
        await Eventually(() => _api.Locked(() => _server.Exists(folder.Id) && _server[folder.Id].ParentId == target.Id));
        await Task.Delay(LocalChangeProcessor.DeleteGrace + TimeSpan.FromSeconds(4), Ct);

        Assert.Equal(0, _api.Count("delete"));
        Assert.True(_api.Locked(() => _server.Exists(file.Id)));
        Reader.List(Local(Personal, "Archive", "Project", "Unopened"));
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes("deep")), Reader.Hash(Local(Personal, "Archive", "Project", "Unopened", "a.txt")));
    }

    [Fact]
    public async Task Edit_on_both_sides_keeps_both_versions()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "report.txt", "base");
        await StartAsync();
        Reader.List(Local(Personal));
        var path = Local(Personal, "report.txt");
        Reader.Hash(path);
        _api.Locked(() => _server.Write(file.Id, "from the server")); // no event: the client does not know yet

        await File.WriteAllTextAsync(path, "edited here", Ct);

        var copy = await Eventually(() => _api.Locked(() => _server.ListChildrenAsync(SyncIds.PersonalRoot, null).GetAwaiter()
            .GetResult().Items.FirstOrDefault(i => i.Name.StartsWith("report (Konflikt", StringComparison.Ordinal))));
        Assert.Equal("edited here", _api.Locked(() => _server.ContentText(copy.Id)));
        Assert.Equal("from the server", _api.Locked(() => _server.ContentText(file.Id)));
        await Eventually(() => _host!.State.GetByItem(file.Id)?.SyncedVersion == 2);
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes("from the server")), Reader.Hash(path));
        await Eventually(() => File.Exists(Local(Personal, copy.Name)));
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes("edited here")), Reader.Hash(Local(Personal, copy.Name)));
    }

    [Fact]
    public async Task Changes_made_while_stopped_are_found_at_the_next_start()
    {
        RequireWindows();
        var edited = _server.AddFile(SyncIds.PersonalRoot, "edited.txt", "before");
        var renamed = _server.AddFile(SyncIds.PersonalRoot, "renamed.txt", "same");
        var deleted = _server.AddFile(SyncIds.PersonalRoot, "deleted.txt", "bye");
        var untouched = _server.AddFile(SyncIds.PersonalRoot, "untouched.txt", "stays");
        await StartAsync();
        Reader.List(Local(Personal));
        foreach (var name in new[] { "edited.txt", "renamed.txt", "deleted.txt" }) Reader.Hash(Local(Personal, name));
        await _host!.StopAsync();

        await File.WriteAllTextAsync(Local(Personal, "edited.txt"), "after", Ct);
        await File.WriteAllTextAsync(Local(Personal, "created.txt"), "brand new", Ct);
        File.Move(Local(Personal, "renamed.txt"), Local(Personal, "other name.txt"));
        File.Delete(Local(Personal, "deleted.txt"));
        await StartAsync();

        await Eventually(() => _api.Locked(() => _server.ContentText(edited.Id)) == "after");
        await Eventually(() => _api.Locked(() => _server[renamed.Id].Name) == "other name.txt");
        await Eventually(() => !_api.Locked(() => _server.Exists(deleted.Id)));
        var created = await Eventually(() => _api.Locked(() => _server.ListChildrenAsync(SyncIds.PersonalRoot, null).GetAwaiter()
            .GetResult().Items.FirstOrDefault(i => i.Name == "created.txt")));
        Assert.Equal("brand new", _api.Locked(() => _server.ContentText(created.Id)));
        Assert.True(_api.Locked(() => _server.Exists(untouched.Id)));
        Assert.Equal(1, _api.Locked(() => _server[untouched.Id].Version));
    }

    [Fact]
    public async Task Missing_sync_folder_at_start_deletes_nothing_on_the_server()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "a.txt", "on the server");
        await StartAsync();
        Reader.List(Local(Personal));
        await _host!.StopAsync();
        Directory.Move(Root, Path.Combine(_dir, "moved away"));

        try
        {
            await StartAsync();
        }
        catch (Exception e)
        {
            _log.Error("The start without its folder failed", e); // not starting is fine, deleting is not
        }
        await Task.Delay(LocalChangeProcessor.DeleteGrace + TimeSpan.FromSeconds(4), Ct);

        Assert.True(_api.Locked(() => _server.Exists(file.Id)));
        Assert.Equal(0, _api.Count("delete"));
    }

    [Fact]
    public async Task Delete_space_folder_is_refused_by_notify_delete()
    {
        RequireWindows();
        _server.AddSpace("Team");
        var file = _server.AddFile(SyncIds.PersonalRoot, "old.txt", "bye");
        await StartAsync();
        Assert.Empty(Reader.List(Local("Team")));
        Reader.List(Local(Personal));

        var delete = Reader.TryRun($"Remove-Item -LiteralPath '{Local("Team")}'");
        var rename = Reader.TryRun($"Rename-Item -LiteralPath '{Local("Team")}' -NewName 'Other'");

        Assert.NotEqual(0, delete.Exit);
        Assert.NotEqual(0, rename.Exit);
        Assert.True(Directory.Exists(Local("Team")));
        Assert.False(Directory.Exists(Local("Other")));
        await Eventually(() => Problems().Count(p => p.Code == LocalProblemCodes.SpaceFolder && p.Path == "Team") >= 2);

        // Deleting a file in a writable space is allowed and reaches the server.
        Reader.Run($"Remove-Item -LiteralPath '{Local(Personal, "old.txt")}'");
        Assert.False(File.Exists(Local(Personal, "old.txt")));
        await Eventually(() => !_api.Locked(() => _server.Exists(file.Id)));
    }

    [Fact]
    public async Task Pin_attribute_pins_in_core_and_hydrates()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "keep.txt", "always here");
        await StartAsync();
        Reader.List(Local(Personal));
        var path = Local(Personal, "keep.txt");
        Assert.True(IsDehydrated(path));

        // What Explorer's "Always keep on this device" does.
        Reader.Run($"attrib +P '{path}'");

        await Eventually(() => _host!.Runtime.IsPinned(file.Id));
        await Eventually(() => !IsDehydrated(path));
        Assert.Equal(CF_PIN_STATE.CF_PIN_STATE_PINNED, _host!.Placeholders.GetPinState($"{Personal}/keep.txt"));
        Assert.Equal("always here", await File.ReadAllTextAsync(path, Ct));
    }

    [Fact]
    public async Task Pinned_file_whose_download_failed_is_downloaded_after_a_reconnect()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "keep.txt", "always here");
        await StartAsync();
        var resolved = new System.Collections.Concurrent.ConcurrentQueue<LocalProblem>();
        _host!.ProblemResolved += resolved.Enqueue;
        Reader.List(Local(Personal));
        var path = Local(Personal, "keep.txt");
        _server.BeforeCall = c =>
        {
            if (c.StartsWith("download", StringComparison.Ordinal)) throw new SyncApiException(0, null, "offline", null, null);
        };
        await _host.Pins.PinAsync(file.Id, Ct);
        var problem = await Eventually(() => Problems().FirstOrDefault(p => p.Code == HostProblemCodes.DownloadFailed));
        Assert.True(IsDehydrated(path));

        _server.BeforeCall = null;
        _ = _events!.PushAsync(new SyncEvent.Hello("0", new Dictionary<string, string>()));

        await Eventually(() => !IsDehydrated(path));
        await Eventually(() => resolved.Contains(problem));
        Assert.Equal("always here", await File.ReadAllTextAsync(path, Ct));
    }

    [Fact]
    public async Task Free_up_space_dehydrates_and_unpins()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "big.bin", RandomNumberGenerator.GetBytes(100_000));
        await StartAsync();
        Reader.List(Local(Personal));
        var rel = $"{Personal}/big.bin";
        var path = Local(Personal, "big.bin");

        // Pinned from the app: core pin, Explorer pin state, download.
        await _host!.Pins.PinAsync(file.Id, Ct);
        Assert.True(_host.Runtime.IsPinned(file.Id));
        Assert.Equal(CF_PIN_STATE.CF_PIN_STATE_PINNED, _host.Placeholders.GetPinState(rel));
        await Eventually(() => !IsDehydrated(path));

        // What Explorer's "Free up space" does.
        Reader.Run($"attrib -P +U '{path}'");

        await Eventually(() => !_host.Runtime.IsPinned(file.Id));
        await Eventually(() => IsDehydrated(path));
        await Eventually(() => _host.Placeholders.GetPinState(rel) == CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED);
        Assert.Equal(100_000, new FileInfo(path).Length);
    }

    [Fact]
    public async Task Dpapi_roundtrip()
    {
        RequireWindows();
        var vault = new DpapiVault(_paths.TokensDirectory);
        const string token = "synclet-device-token-0123456789";

        Assert.Null(await vault.GetAsync("srv1:u1"));
        await vault.SetAsync("srv1:u1", token);
        await vault.SetAsync("srv1:u2", "other");

        Assert.Equal(token, await vault.GetAsync("srv1:u1"));
        Assert.Equal("other", await vault.GetAsync("srv1:u2"));
        var file = vault.FileOf("srv1:u1");
        Assert.Equal(Path.Combine(_paths.TokensDirectory, AccountStore.Key16("srv1:u1") + ".bin"), file);
        var stored = await File.ReadAllBytesAsync(file, Ct);
        Assert.DoesNotContain(token, Encoding.UTF8.GetString(stored), StringComparison.Ordinal);
        Assert.DoesNotContain(token, Encoding.Unicode.GetString(stored), StringComparison.Ordinal);

        await vault.SetAsync("srv1:u1", "replaced");
        Assert.Equal("replaced", await vault.GetAsync("srv1:u1"));
        Assert.Single(Directory.GetFiles(_paths.TokensDirectory, AccountStore.Key16("srv1:u1") + "*"));

        // Not decryptable (e.g. copied from another user): no token.
        await File.WriteAllBytesAsync(file, [1, 2, 3], Ct);
        Assert.Null(await vault.GetAsync("srv1:u1"));

        await vault.DeleteAsync("srv1:u1");
        await vault.DeleteAsync("srv1:u1");
        Assert.Null(await vault.GetAsync("srv1:u1"));
        Assert.Equal("other", await vault.GetAsync("srv1:u2"));
    }

    [Fact]
    public async Task Restart_reconnects_existing_root_without_reenumeration()
    {
        RequireWindows();
        var content = Encoding.UTF8.GetBytes("still there");
        var file = _server.AddFile(SyncIds.PersonalRoot, "a.txt", content);
        await StartAsync();
        Assert.Equal(["a.txt"], Reader.List(Local(Personal)));
        Assert.Equal(1, _api.Count($"children {SyncIds.PersonalRoot}"));
        Assert.True(_log.Contains("Sync root registered"));
        await _host!.StopAsync();
        Assert.False(_host.Provider.IsConnected);

        var lines = _log.Count("Sync root registered");
        await StartAsync();

        Assert.Equal(lines, _log.Count("Sync root registered")); // not registered again
        Assert.True(_host.Provider.IsConnected);
        Assert.Equal(["a.txt"], Reader.List(Local(Personal)));
        Assert.Equal(1, _api.Count($"children {SyncIds.PersonalRoot}"));
        Assert.Equal(Sha256(content), Reader.Hash(Local(Personal, "a.txt"))); // served by the new connection
        Assert.Equal(1, _api.Count($"download {file.Id}"));
    }


    // ------------------------------------------------------------ cleanup before unregistering (installer)

    [Fact]
    public async Task Cleanup_removes_online_only_stubs_and_keeps_files_with_local_content()
    {
        RequireWindows();
        _server.AddFile(SyncIds.PersonalRoot, "stub.txt", "only online");
        _server.AddFile(SyncIds.PersonalRoot, "hydrated.txt", "downloaded");
        var folder = _server.AddFolder(SyncIds.PersonalRoot, "stubs-only");
        _server.AddFile(folder.Id, "inside.txt", "only online too");
        _server.AddFolder(SyncIds.PersonalRoot, "never-opened");
        await StartAsync();
        Assert.Contains("stub.txt", Reader.List(Local(Personal)));
        Reader.List(Local(Personal, "stubs-only"));
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes("downloaded")), Reader.Hash(Local(Personal, "hydrated.txt")));
        await _host!.StopAsync();
        // Written after the stop: not uploaded, so only local.
        await File.WriteAllTextAsync(Local(Personal, "unsynced.txt"), "mine", Ct);

        var dry = SyncRootCleanup.Run(Root, dryRun: true, _log);

        Assert.Equal(new SyncRootCleanupResult(2, 2, 2, 0), dry);
        Assert.True(File.Exists(Local(Personal, "stub.txt")));
        Assert.True(Directory.Exists(Local(Personal, "stubs-only")));

        var result = SyncRootCleanup.Run(Root, dryRun: false, _log);

        Assert.Equal(dry, result);
        Assert.False(File.Exists(Local(Personal, "stub.txt")));
        Assert.False(Directory.Exists(Local(Personal, "stubs-only")));
        Assert.False(Directory.Exists(Local(Personal, "never-opened"))); // never listed: nothing of it is local
        Assert.Equal("downloaded", await File.ReadAllTextAsync(Local(Personal, "hydrated.txt"), Ct));
        Assert.Equal("mine", await File.ReadAllTextAsync(Local(Personal, "unsynced.txt"), Ct));
        Assert.True(Directory.Exists(Root));
        Assert.True(Directory.Exists(Local(Personal)));
    }

    [Fact]
    public async Task Reinstall_with_kept_state_restores_the_removed_stubs_and_deletes_nothing()
    {
        RequireWindows();
        var stub = _server.AddFile(SyncIds.PersonalRoot, "stub.txt", "only online");
        var hydrated = _server.AddFile(SyncIds.PersonalRoot, "hydrated.txt", "downloaded");
        var folder = _server.AddFolder(SyncIds.PersonalRoot, "never-opened");
        var inside = _server.AddFile(folder.Id, "inside.txt", "only online too");
        await StartAsync();
        Reader.List(Local(Personal));
        Reader.Hash(Local(Personal, "hydrated.txt"));
        await _host!.StopAsync();
        SyncRootCleanup.Run(Root, dryRun: false, _log);
        SyncRootRegistrar.Unregister(Id, Root, deleteFolder: false, _log);
        Assert.False(File.Exists(Local(Personal, "stub.txt")));

        await StartAsync();
        await Eventually(() => File.Exists(Local(Personal, "stub.txt")));
        await Task.Delay(LocalChangeProcessor.DeleteGrace + TimeSpan.FromSeconds(4), Ct);

        foreach (var id in new[] { stub.Id, hydrated.Id, folder.Id, inside.Id }) Assert.True(_api.Locked(() => _server.Exists(id)));
        Assert.True(IsDehydrated(Local(Personal, "stub.txt")));
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes("only online")), Reader.Hash(Local(Personal, "stub.txt")));
        Assert.True(_host.Placeholders.IsPlaceholder($"{Personal}/hydrated.txt"));
        Assert.Equal(["inside.txt"], Reader.List(Local(Personal, "never-opened")));
        Assert.Empty(Problems());
    }

    [Fact]
    public async Task Cleanup_removes_read_only_stubs_and_the_dry_run_counts_the_same()
    {
        RequireWindows();
        var team = _server.AddSpace("Team", canWrite: false);
        var folder = _server.AddFolder(_server.RootOf(team), "docs");
        _server.AddFile(_server.RootOf(team), "info.txt", "read-only stub");
        _server.AddFile(folder.Id, "deep.txt", "in a read-only folder");
        await StartAsync();
        Reader.List(Local("Team"));
        Reader.List(Local("Team", "docs"));
        Assert.True(File.GetAttributes(Local("Team", "info.txt")).HasFlag(FileAttributes.ReadOnly));
        await _host!.StopAsync();

        var dry = SyncRootCleanup.Run(Root, dryRun: true, _log);
        Assert.Equal(new SyncRootCleanupResult(2, 0, 3, 0), dry); // docs, Team and the empty personal space folder
        Assert.True(File.Exists(Local("Team", "info.txt")));

        var result = SyncRootCleanup.Run(Root, dryRun: false, _log);

        Assert.Equal(dry, result);
        Assert.False(File.Exists(Local("Team", "info.txt")));
        Assert.False(Directory.Exists(Local("Team", "docs")));
    }

    [Fact]
    public async Task Cleanup_does_not_enter_junctions_that_leave_the_sync_root()
    {
        RequireWindows();
        _server.AddFile(SyncIds.PersonalRoot, "stub.txt", "only online");
        await StartAsync();
        Reader.List(Local(Personal));
        await _host!.StopAsync();
        // Outside the sync root: a normal file and an empty folder; a junction inside the root points at it.
        var outside = Path.Combine(_dir, "elsewhere");
        Directory.CreateDirectory(Path.Combine(outside, "empty"));
        await File.WriteAllTextAsync(Path.Combine(outside, "theirs.txt"), "not ours", Ct);
        var junction = Local(Personal, "link");
        Reader.Run($"cmd /c mklink /J '{junction}' '{outside}'");
        Assert.True(File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint));

        var result = SyncRootCleanup.Run(Root, dryRun: false, _log);

        try
        {
            Assert.Equal(new SyncRootCleanupResult(1, 0, 0, 0), result); // only stub.txt; nothing found behind the junction
            Assert.False(File.Exists(Local(Personal, "stub.txt")));
            Assert.True(_log.Contains($"Not entering {junction}"));
            Assert.True(Directory.Exists(junction)); // the junction itself stays
            Assert.Equal("not ours", await File.ReadAllTextAsync(Path.Combine(outside, "theirs.txt"), Ct));
            Assert.True(Directory.Exists(Path.Combine(outside, "empty")));
        }
        finally
        {
            // Only the link; the teardown of the sync root must not meet it.
            if (Directory.Exists(junction)) Directory.Delete(junction);
        }
    }

    // ------------------------------------------------------------ sign-out

    [Fact]
    public async Task Sign_out_without_unsynced_files_deletes_root()
    {
        RequireWindows();
        _server.AddFile(SyncIds.PersonalRoot, "a.txt", "on the server");
        await StartAsync();
        Reader.List(Local(Personal));
        var stateDir = Path.Combine(_paths.DataDirectory, _account.Key16);

        var outcome = await _host!.SignOutAsync(rescueFolder: null);

        Assert.True(outcome.RootDeleted, outcome.Reason);
        Assert.Null(outcome.Reason);
        Assert.Empty(outcome.KeptPaths);
        Assert.False(Directory.Exists(Root));
        Assert.False(SyncRootRegistrar.IsRegistered(Id));
        Assert.Null(await _vault.GetAsync(_account.Key));
        Assert.True(_api.Locked(() => _server.Unregistered));
        Assert.False(Directory.Exists(stateDir));
    }

    [Fact]
    public async Task Sign_out_rescues_unsynced_files_then_deletes_root()
    {
        RequireWindows();
        await StartAsync();
        Reader.List(Local(Personal));
        // Written right before signing out: the upload never starts (2 s debounce).
        await File.WriteAllTextAsync(Local(Personal, "neu.txt"), "not uploaded", Ct);
        var rescue = Path.Combine(_dir, "rescue");

        var outcome = await _host!.SignOutAsync(rescue);

        Assert.True(outcome.RootDeleted, outcome.Reason);
        Assert.Null(outcome.Reason);
        Assert.Equal("not uploaded", await File.ReadAllTextAsync(Path.Combine(rescue, Personal, "neu.txt"), Ct));
        Assert.False(Directory.Exists(Root));
        Assert.False(SyncRootRegistrar.IsRegistered(Id));
    }

    [Fact]
    public async Task Sign_out_rescues_files_with_scratch_names()
    {
        RequireWindows();
        await StartAsync();
        Reader.List(Local(Personal));
        Directory.CreateDirectory(Local(Personal, "backup~"));
        string[] names = ["20261130", "notes~", "DEADBEEF.tmp", Path.Combine("backup~", "a.txt")];
        foreach (var name in names) await File.WriteAllTextAsync(Local(Personal, name), "mine", Ct);
        var rescue = Path.Combine(_dir, "rescue");

        var outcome = await _host!.SignOutAsync(rescue);

        Assert.True(outcome.RootDeleted, outcome.Reason);
        foreach (var name in names) Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(rescue, Personal, name), Ct));
    }

    [Fact]
    public async Task Sign_out_without_rescue_folder_keeps_unsynced_files()
    {
        RequireWindows();
        _server.AddFile(SyncIds.PersonalRoot, "online.txt", "only on the server");
        await StartAsync();
        Reader.List(Local(Personal));
        await File.WriteAllTextAsync(Local(Personal, "neu.txt"), "not uploaded", Ct);

        var outcome = await _host!.SignOutAsync(rescueFolder: null);

        Assert.False(outcome.RootDeleted);
        Assert.Equal(SignOutReasons.NoRescueFolder, outcome.Reason);
        Assert.Equal([$"{Personal}/neu.txt"], outcome.KeptPaths);
        AssertKept(Local(Personal, "neu.txt"), "not uploaded");
        Assert.False(File.Exists(Local(Personal, "online.txt"))); // had no local content
    }

    [Fact]
    public async Task Sign_out_keeps_root_when_a_copy_fails()
    {
        RequireWindows();
        await StartAsync();
        Reader.List(Local(Personal));
        await File.WriteAllTextAsync(Local(Personal, "neu.txt"), "not uploaded", Ct);
        // A file where the rescue folder should be: nothing can be copied there.
        var rescue = Path.Combine(_dir, "rescue-file");
        await File.WriteAllTextAsync(rescue, "in the way", Ct);

        var outcome = await _host!.SignOutAsync(rescue);

        Assert.False(outcome.RootDeleted);
        Assert.Equal(SignOutReasons.CopyFailed, outcome.Reason);
        Assert.Equal([$"{Personal}/neu.txt"], outcome.KeptPaths);
        AssertKept(Local(Personal, "neu.txt"), "not uploaded");
    }

    [Fact]
    public async Task Sign_out_keeps_root_when_listing_fails()
    {
        RequireWindows();
        await StartAsync();
        Reader.List(Local(Personal));
        await File.WriteAllTextAsync(Local(Personal, "neu.txt"), "not uploaded", Ct);
        _host!.ListUnsyncedOverride = () => throw new IOException("disk gone");

        var outcome = await _host.SignOutAsync(Path.Combine(_dir, "rescue"));

        Assert.False(outcome.RootDeleted);
        Assert.Equal(SignOutReasons.ListingFailed, outcome.Reason);
        AssertKept(Local(Personal, "neu.txt"), "not uploaded");
        Assert.False(Directory.Exists(Path.Combine(_dir, "rescue")));
    }

    [Fact]
    public async Task Sign_out_keeps_root_when_a_file_is_saved_right_before_the_delete()
    {
        RequireWindows();
        await StartAsync();
        Reader.List(Local(Personal));
        _host!.BeforeDelete = () => File.WriteAllText(Local(Personal, "letzte.txt"), "saved at the last moment");

        var outcome = await _host.SignOutAsync(Path.Combine(_dir, "rescue"));

        Assert.False(outcome.RootDeleted);
        Assert.Equal(SignOutReasons.ChangedDuringSignOut, outcome.Reason);
        Assert.Contains($"{Personal}/letzte.txt", outcome.KeptPaths);
        AssertKept(Local(Personal, "letzte.txt"), "saved at the last moment");
        Assert.True(_api.Locked(() => _server.Unregistered));
    }

    [Fact]
    public async Task Sign_out_with_unopened_folders_deletes_root()
    {
        RequireWindows();
        var docs = _server.AddFolder(SyncIds.PersonalRoot, "Docs");
        _server.AddFile(docs.Id, "remote.txt", "x");
        await StartAsync();
        Reader.List(Local(Personal)); // Docs stays unopened

        var outcome = await _host!.SignOutAsync(rescueFolder: null);

        Assert.True(outcome.RootDeleted, outcome.Reason);
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public async Task Unsynced_files_include_unopened_folders()
    {
        RequireWindows();
        var docs = _server.AddFolder(SyncIds.PersonalRoot, "Docs");
        _server.AddFile(docs.Id, "remote.txt", "x");
        await StartAsync();
        Reader.List(Local(Personal)); // Docs exists, but was never opened
        Assert.False(_host!.State.Get($"{Personal}/Docs")!.Populated);
        await File.WriteAllTextAsync(Local(Personal, "Docs", "lokal.txt"), "only here", Ct);

        Assert.Contains($"{Personal}/Docs/lokal.txt", _host.UnsyncedLocalPaths());

        var outcome = await _host.SignOutAsync(rescueFolder: null);
        Assert.False(outcome.RootDeleted);
        Assert.Contains($"{Personal}/Docs/lokal.txt", outcome.KeptPaths);
        AssertKept(Local(Personal, "Docs", "lokal.txt"), "only here");
    }


    [Fact]
    public async Task Sign_out_rescues_files_at_the_account_level()
    {
        RequireWindows();
        await StartAsync();
        Reader.List(Root);
        await File.WriteAllTextAsync(Local("x.txt"), "next to the spaces", Ct); // never syncs (account level)
        Assert.Contains("x.txt", _host!.UnsyncedLocalPaths());
        var rescue = Path.Combine(_dir, "rescue");
        Directory.CreateDirectory(rescue);
        await File.WriteAllTextAsync(Path.Combine(rescue, "x.txt"), "an earlier rescue", Ct);

        var outcome = await _host.SignOutAsync(rescue);

        Assert.True(outcome.RootDeleted, outcome.Reason);
        Assert.Equal("an earlier rescue", await File.ReadAllTextAsync(Path.Combine(rescue, "x.txt"), Ct)); // not overwritten
        Assert.Equal("next to the spaces", await File.ReadAllTextAsync(Path.Combine(rescue, "x (2).txt"), Ct));
    }

    [Fact]
    public async Task Sign_out_without_rescue_keeps_files_at_the_account_level()
    {
        RequireWindows();
        await StartAsync();
        Reader.List(Root);
        await File.WriteAllTextAsync(Local("x.txt"), "next to the spaces", Ct);

        var outcome = await _host!.SignOutAsync(rescueFolder: null);

        Assert.False(outcome.RootDeleted);
        Assert.Equal(SignOutReasons.NoRescueFolder, outcome.Reason);
        Assert.Equal(["x.txt"], outcome.KeptPaths);
        AssertKept(Local("x.txt"), "next to the spaces");
    }

    [Fact]
    public async Task Sign_out_keeps_root_when_a_file_changes_during_it()
    {
        RequireWindows();
        await StartAsync();
        Reader.List(Local(Personal));
        await File.WriteAllTextAsync(Local(Personal, "neu.txt"), "not uploaded", Ct);
        var rescue = Path.Combine(_dir, "rescue");
        // Saved while the copies run, after the first listing.
        _host!.AfterRescue = () => File.WriteAllText(Local(Personal, "spät.txt"), "saved during sign-out");

        var outcome = await _host.SignOutAsync(rescue);

        Assert.False(outcome.RootDeleted);
        Assert.Equal(SignOutReasons.ChangedDuringSignOut, outcome.Reason);
        Assert.Contains($"{Personal}/spät.txt", outcome.KeptPaths);
        AssertKept(Local(Personal, "spät.txt"), "saved during sign-out");
        Assert.True(File.Exists(Local(Personal, "neu.txt")));
        Assert.True(File.Exists(Path.Combine(rescue, Personal, "neu.txt")));
    }

    [Fact]
    public async Task Remote_update_in_read_only_space_dehydrates_and_stays_read_only()
    {
        RequireWindows();
        var team = _server.AddSpace("Team", canWrite: false);
        var file = _server.AddFile(_server.RootOf(team), "info.txt", "version one");
        await StartAsync();
        Reader.List(Local("Team"));
        var path = Local("Team", "info.txt");
        Reader.Hash(path); // hydrated
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));

        _api.Locked(() => _server.Write(file.Id, "version two, longer"));
        _ = _events!.PushAsync(new SyncEvent.Changes(team, "999999"));

        // Clearing read-only before VERIFY_IN_SYNC must not count as a local change.
        await Eventually(() => _host!.State.GetByItem(file.Id)?.SyncedVersion == 2);
        Assert.True(IsDehydrated(path));
        Assert.Equal(19, new FileInfo(path).Length);
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        Assert.DoesNotContain(Problems(), p => p.Code == HostProblemCodes.ApplyFailed);
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes("version two, longer")), Reader.Hash(path));
    }

    [Fact]
    public async Task Remote_update_of_an_open_file_is_retried_after_it_closes()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "busy.txt", "old");
        await StartAsync();
        Reader.List(Local(Personal));
        var path = Local(Personal, "busy.txt");
        Reader.Hash(path);
        using var holder = Reader.Start(
            $"$f = [IO.File]::Open('{path}', 'Open', 'Read', 'ReadWrite'); 'ready'; [Console]::Out.Flush(); Start-Sleep 60");
        try
        {
            Assert.Equal("ready", (await holder.StandardOutput.ReadLineAsync(Ct))?.Trim());
            _api.Locked(() => _server.Write(file.Id, "newer content"));
            _ = _events!.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999999"));
            await Eventually(() => _log.Contains("Applying a remote change of " + file.Id));
            Assert.False(IsDehydrated(path));
        }
        finally
        {
            holder.Kill(entireProcessTree: true);
            await holder.WaitForExitAsync(Ct);
        }

        // Closed: the retry applies it without another remote change.
        await Eventually(() => _host!.State.GetByItem(file.Id)?.SyncedVersion == 2);
        Assert.True(IsDehydrated(path));
    }

    [Fact]
    public async Task Remote_delete_of_an_open_file_is_applied_after_it_closes()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "open.docx", "being read");
        await StartAsync();
        Reader.List(Local(Personal));
        var path = Local(Personal, "open.docx");
        Reader.Hash(path);
        // Like Word: open, sharing read and write but not delete.
        using var holder = Reader.Start(
            $"$f = [IO.File]::Open('{path}', 'Open', 'Read', 'ReadWrite'); 'ready'; [Console]::Out.Flush(); Start-Sleep 60");
        try
        {
            Assert.Equal("ready", (await holder.StandardOutput.ReadLineAsync(Ct))?.Trim());
            _api.Locked(() =>
            {
                _server.Delete(file.Id);
                return true;
            });
            _ = _events!.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999999"));
            await Eventually(() => _log.Contains("Applying a remote change of " + file.Id));
            Assert.True(File.Exists(path));
        }
        finally
        {
            holder.Kill(entireProcessTree: true);
            await holder.WaitForExitAsync(Ct);
        }

        // Closed: the retry removes it although the item is gone from the mirror.
        await Eventually(() => !File.Exists(path) && _host!.State.GetByItem(file.Id) is null);
        Assert.DoesNotContain(Problems(), p => p.Code == HostProblemCodes.ApplyFailed);
        Assert.Equal(0, _api.Count("delete")); // nothing was sent back to the server
    }

    [Fact]
    public async Task Remote_delete_of_a_file_open_too_long_is_reported()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "held.txt", "held open");
        TimeSpan[] delays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];
        await StartAsync(delays);
        Reader.List(Local(Personal));
        var path = Local(Personal, "held.txt");
        Reader.Hash(path);
        using var holder = Reader.Start(
            $"$f = [IO.File]::Open('{path}', 'Open', 'Read', 'ReadWrite'); 'ready'; [Console]::Out.Flush(); Start-Sleep 90");
        try
        {
            Assert.Equal("ready", (await holder.StandardOutput.ReadLineAsync(Ct))?.Trim());
            _api.Locked(() =>
            {
                _server.Delete(file.Id);
                return true;
            });
            _ = _events!.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999999"));

            // Every attempt fails (the engine's retries, here 1 + 1 + 2 s): the user is told instead of the delete being
            // dropped silently.
            var problem = await Eventually(() => Problems().FirstOrDefault(p => p.Code == HostProblemCodes.ApplyFailed));
            Assert.Equal($"{Personal}/held.txt", problem.Path);
            Assert.Equal(delays.Length + 1, _log.Count("Applying a remote change of " + file.Id));
            Assert.Equal(1, _log.Count($"Applying a remote change of {file.Id} keeps failing;"));
            Assert.True(File.Exists(path));
        }
        finally
        {
            holder.Kill(entireProcessTree: true);
            await holder.WaitForExitAsync(Ct);
        }
    }

    [Fact]
    public async Task Stamp_checked_delete_refuses_a_changed_file_and_deletes_a_read_only_one()
    {
        RequireWindows();
        var team = _server.AddSpace("Team", canWrite: false);
        _server.AddFile(_server.RootOf(team), "info.txt", "read only");
        await StartAsync();
        Reader.List(Local("Team"));
        await _host!.StopAsync(); // the provider's own deletes are not under test here, only the Cloud Files call
        var path = Local("Team", "info.txt");
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
        var info = new FileInfo(path);
        var (mtime, size) = (info.LastWriteTimeUtc.Ticks, info.Length);
        var placeholders = new CloudFilesPlaceholders(new WindowsFileSystem(Root), _log);

        Assert.False(placeholders.DeleteIfUnchanged($"Team/info.txt", mtime + 1, size));
        Assert.False(placeholders.DeleteIfUnchanged($"Team/info.txt", mtime, size + 1));
        Assert.True(File.Exists(path));

        // Open elsewhere: a sharing violation (the host retries), the file stays.
        using (var holder = Reader.Start(
                   $"$f = [IO.File]::Open('{path}', 'Open', 'Read', 'ReadWrite'); 'ready'; [Console]::Out.Flush(); Start-Sleep 60"))
        {
            try
            {
                Assert.Equal("ready", (await holder.StandardOutput.ReadLineAsync(Ct))?.Trim());
                var e = Assert.Throws<IOException>(() => placeholders.DeleteIfUnchanged("Team/info.txt", mtime, size));
                Assert.Equal(unchecked((int)0x80070020), e.HResult);
                Assert.True(File.Exists(path));
            }
            finally
            {
                holder.Kill(entireProcessTree: true);
                await holder.WaitForExitAsync(Ct);
            }
        }

        // A scanner (Defender on CI runners) may hold the file briefly after the holder exits; the host retries
        // sharing violations, so does the test.
        Assert.True(await DeleteRetryingSharingViolationsAsync(placeholders, "Team/info.txt", mtime, size));
        Assert.False(File.Exists(path));
        Assert.True(placeholders.DeleteIfUnchanged("Team/info.txt", mtime, size)); // nothing there
    }

    private static async Task<bool> DeleteRetryingSharingViolationsAsync(
        CloudFilesPlaceholders placeholders, string relative, long mtime, long size)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return placeholders.DeleteIfUnchanged(relative, mtime, size); }
            catch (IOException e) when (e.HResult == unchecked((int)0x80070020) && attempt < 50)
            {
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
        }
    }

    // ------------------------------------------------------------ dehydration is safe

    [Fact]
    public async Task Dehydrate_keeps_a_file_written_since_its_sync()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "doc.txt", "server text");
        await StartAsync();
        Reader.List(Local(Personal));
        var rel = $"{Personal}/doc.txt";
        var path = Local(Personal, "doc.txt");
        Reader.Hash(path); // hydrated, in sync
        var stamp = new FileInfo(path);
        var (mtime, size) = (stamp.LastWriteTimeUtc.Ticks, stamp.Length);

        // Another program writes after the engine found the file clean.
        Reader.Run($"[IO.File]::AppendAllText('{path}', ' + local edit')");

        var info = new PlaceholderInfo(file.Id, "doc.txt", false, 11, file.CreatedAt, file.ModifiedAt, false);
        Assert.Throws<IOException>(() => _host!.Placeholders.Update(rel, info, dehydrate: true));
        Assert.False(_host!.Placeholders.Dehydrate(rel, mtime, size)); // stamps differ
        Assert.False(IsDehydrated(path));
        Assert.Equal("server text + local edit", await File.ReadAllTextAsync(path, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_renamed_on_either_side_still_follows_the_server(bool onServer)
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "old.txt", "version one");
        await StartAsync();
        Reader.List(Local(Personal));
        Reader.Hash(Local(Personal, "old.txt"));
        var path = Local(Personal, "new.txt");
        if (onServer)
        {
            await _api.PatchItemAsync(file.Id, "new.txt", null, null, Ct);
            _ = _events!.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999998"));
            await Eventually(() => File.Exists(path));
        }
        else
        {
            Reader.Run($"Rename-Item -LiteralPath '{Local(Personal, "old.txt")}' -NewName 'new.txt'");
            await Eventually(() => _api.Locked(() => _server[file.Id].Name) == "new.txt");
        }
        await Eventually(() => _host!.FileSystem.IsInSync($"{Personal}/new.txt"));

        _api.Locked(() => _server.Write(file.Id, "version two, longer"));
        _ = _events!.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999999"));

        await Eventually(() => _host!.State.GetByItem(file.Id)?.SyncedVersion == 2);
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes("version two, longer")), Reader.Hash(path));
        Assert.Equal(0, _api.Count("put"));
    }

    [Fact]
    public async Task Edit_that_keeps_time_and_size_is_uploaded_and_never_dropped()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "doc.txt", "content");
        await StartAsync();
        Reader.List(Local(Personal));
        var rel = $"{Personal}/doc.txt";
        var path = Local(Personal, "doc.txt");
        Reader.Hash(path);
        var stamp = new FileInfo(path);
        var (mtime, size) = (stamp.LastWriteTimeUtc.Ticks, stamp.Length);
        Assert.True(_host!.FileSystem.IsInSync(rel));

        // In place: the file stays a placeholder.
        Reader.Run($"$t = [IO.File]::GetLastWriteTimeUtc('{path}'); $f = [IO.File]::OpenWrite('{path}'); $f.WriteByte(67); $f.Close(); [IO.File]::SetLastWriteTimeUtc('{path}', $t)");

        Assert.Equal((mtime, size), (new FileInfo(path).LastWriteTimeUtc.Ticks, new FileInfo(path).Length));
        Assert.False(_host.Placeholders.DeleteIfUnchanged(rel, mtime, size));
        await Eventually(() => _api.Locked(() => _server.ContentText(file.Id)) == "Content");
        await Eventually(() => _host.FileSystem.IsInSync(rel));
        Assert.Equal("Content", await File.ReadAllTextAsync(path, Ct));
    }

    [Fact]
    public async Task Open_file_is_not_dehydrated()
    {
        RequireWindows();
        var file = _server.AddFile(SyncIds.PersonalRoot, "open.txt", "in use");
        await StartAsync();
        Reader.List(Local(Personal));
        var rel = $"{Personal}/open.txt";
        var path = Local(Personal, "open.txt");
        Reader.Hash(path);
        var stamp = new FileInfo(path);
        var info = new PlaceholderInfo(file.Id, "open.txt", false, 6, file.CreatedAt, file.ModifiedAt, false);

        using (var holder = Reader.Start(
                   $"$f = [IO.File]::Open('{path}', 'Open', 'Read', 'ReadWrite'); 'ready'; [Console]::Out.Flush(); Start-Sleep 60"))
        {
            try
            {
                Assert.Equal("ready", (await holder.StandardOutput.ReadLineAsync(Ct))?.Trim());
                Assert.Throws<IOException>(() => _host!.Placeholders.Update(rel, info, dehydrate: true));
                Assert.Throws<IOException>(() => _host!.Placeholders.Dehydrate(rel, stamp.LastWriteTimeUtc.Ticks, stamp.Length));
                Assert.False(IsDehydrated(path));
            }
            finally
            {
                holder.Kill(entireProcessTree: true);
                await holder.WaitForExitAsync(Ct);
            }
        }

        // Closed again: now it can be freed (the handle may outlive the killed process for a moment, as can a scanner's).
        await Eventually(() =>
        {
            try
            {
                return _host!.Placeholders.Dehydrate(rel, stamp.LastWriteTimeUtc.Ticks, stamp.Length);
            }
            catch (IOException)
            {
                return false;
            }
        });
        Assert.True(IsDehydrated(path));
    }

    // ------------------------------------------------------------ pins inside pinned folders

    [Fact]
    public async Task Free_up_space_inside_pinned_folder_excludes_the_child()
    {
        RequireWindows();
        var docs = _server.AddFolder(SyncIds.PersonalRoot, "Docs");
        var a = _server.AddFile(docs.Id, "a.txt", "aaa");
        var b = _server.AddFile(docs.Id, "b.txt", "bbb");
        await StartAsync();
        Reader.List(Local(Personal));
        Reader.List(Local(Personal, "Docs"));
        await _host!.Pins.PinAsync(docs.Id, Ct);
        var pathA = Local(Personal, "Docs", "a.txt");
        var pathB = Local(Personal, "Docs", "b.txt");
        await Eventually(() => !IsDehydrated(pathA) && !IsDehydrated(pathB));

        Reader.Run($"attrib -P +U '{pathA}'");

        // Unspecified is the bridge's last step for a.txt: the core decision is made by then.
        await Eventually(() => _host.Placeholders.GetPinState($"{Personal}/Docs/a.txt") == CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED);
        Assert.True(IsDehydrated(pathA));
        Assert.False(_host.Runtime.IsPinned(a.Id));
        Assert.True(_host.Runtime.IsPinned(docs.Id));
        Assert.True(_host.Runtime.IsPinned(b.Id));
        Assert.Equal(CF_PIN_STATE.CF_PIN_STATE_PINNED, _host.Placeholders.GetPinState($"{Personal}/Docs"));
        Assert.Equal(CF_PIN_STATE.CF_PIN_STATE_PINNED, _host.Placeholders.GetPinState($"{Personal}/Docs/b.txt"));
        Assert.False(IsDehydrated(pathB));

        // A file added to the folder later is kept on the device; the freed one is not downloaded with it.
        var c = _api.Locked(() => _server.AddFile(docs.Id, "c.txt", "ccc"));
        _ = _events!.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999999"));
        var pathC = Local(Personal, "Docs", "c.txt");
        await Eventually(() => File.Exists(pathC) && !IsDehydrated(pathC));
        Assert.True(_host.Runtime.IsPinned(c.Id));
        Assert.True(IsDehydrated(pathA));
        Assert.False(_host.Runtime.IsPinned(a.Id));
    }

    // ------------------------------------------------------------ stopping

    [Fact]
    public async Task Remote_change_during_stop_touches_nothing_disposed()
    {
        RequireWindows();
        await StartAsync();
        Reader.List(Local(Personal));
        var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.Locked(() =>
        {
            _server.AddFile(SyncIds.PersonalRoot, "late.txt", "arrives while stopping");
            _server.BeforeCallAsync = async call =>
            {
                if (!call.StartsWith("changes personal", StringComparison.Ordinal)) return;
                draining.TrySetResult();
                await Task.Delay(1500);
            };
            return true;
        });

        _ = _events!.PushAsync(new SyncEvent.Changes(SyncIds.PersonalSpace, "999999"));
        await draining.Task.WaitAsync(Wait, Ct);
        await _host!.StopAsync();

        Assert.False(_log.Contains("ObjectDisposedException"));
        Assert.False(_log.Contains("Stopping:")); // everything finished in time, state disposed afterwards
        Assert.DoesNotContain(Problems(), p => p.Code == HostProblemCodes.ApplyFailed);
        Assert.DoesNotContain(_host.Runtime.Status.Problems, p => p.Code == "host_callback");
    }

    // ------------------------------------------------------------ helpers

    /// <summary>The file is still there, readable by other programs, and the sync root is gone.</summary>
    private void AssertKept(string path, string content)
    {
        Assert.False(SyncRootRegistrar.IsRegistered(Id));
        Assert.True(File.Exists(path));
        Assert.Equal(Sha256(Encoding.UTF8.GetBytes(content)), Reader.Hash(path));
        Assert.Null(_vault.GetAsync(_account.Key).Result);
    }

    private List<LocalProblem> Problems()
    {
        lock (_problems) return [.. _problems];
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not met in time");
            await Task.Delay(100, Ct);
        }
    }

    private static async Task<T> Eventually<T>(Func<T?> read) where T : class
    {
        T? value = null;
        await Eventually(() => (value = read()) is not null);
        return value!;
    }

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static bool IsDehydrated(string path)
    {
        const FileAttributes recallOnDataAccess = (FileAttributes)0x00400000;
        return (File.GetAttributes(path) & (recallOnDataAccess | FileAttributes.Offline)) != 0;
    }
}

/// <summary><see cref="FakeSyncServer"/> is not thread-safe: every call (and the test's own changes) runs under one lock.</summary>
internal sealed class SerializedApi(FakeSyncServer inner) : ISyncApi
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public T Locked<T>(Func<T> read)
    {
        _gate.Wait();
        try
        {
            return read();
        }
        finally
        {
            _gate.Release();
        }
    }

    public int Count(string call) => Locked(() =>
    {
        lock (inner.Calls) return inner.Calls.Count(c => c == call || c.StartsWith(call + " ", StringComparison.Ordinal));
    });

    private async Task<T> Run<T>(Func<Task<T>> call)
    {
        await _gate.WaitAsync();
        try
        {
            return await call();
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<SyncAccount> GetAccountAsync(CancellationToken ct = default) => Run(() => inner.GetAccountAsync(ct));
    public Task<SyncItem> GetItemAsync(string id, CancellationToken ct = default) => Run(() => inner.GetItemAsync(id, ct));
    public Task<ChildrenPage> ListChildrenAsync(string id, string? pageToken, CancellationToken ct = default) =>
        Run(() => inner.ListChildrenAsync(id, pageToken, ct));
    public Task<string> GetCursorAsync(string spaceId, CancellationToken ct = default) => Run(() => inner.GetCursorAsync(spaceId, ct));
    public Task<ChangesPage> GetChangesAsync(string spaceId, string cursor, CancellationToken ct = default) =>
        Run(() => inner.GetChangesAsync(spaceId, cursor, ct));
    public Task<long> DownloadAsync(string id, Stream destination, long offset, long? length, string? ifRange,
        IProgress<long>? progress, CancellationToken ct = default) =>
        Run(() => inner.DownloadAsync(id, destination, offset, length, ifRange, progress, ct));
    public Task<SyncItem> ReplaceContentAsync(string id, string ifMatch, Stream content, long length,
        DateTimeOffset? modifiedAt, IProgress<long>? progress, CancellationToken ct = default) =>
        Run(() => inner.ReplaceContentAsync(id, ifMatch, content, length, modifiedAt, progress, ct));
    public Task<SyncItem> UploadNewAsync(string parentId, string name, Stream content, long length,
        DateTimeOffset? modifiedAt, string onConflict, IProgress<long>? progress, CancellationToken ct = default) =>
        Run(() => inner.UploadNewAsync(parentId, name, content, length, modifiedAt, onConflict, progress, ct));
    public Task<SyncItem> CreateFolderAsync(string parentId, string name, string onConflict, CancellationToken ct = default) =>
        Run(() => inner.CreateFolderAsync(parentId, name, onConflict, ct));
    public Task<SyncItem> PatchItemAsync(string id, string? name, string? parentId, string? ifMatch, CancellationToken ct = default) =>
        Run(() => inner.PatchItemAsync(id, name, parentId, ifMatch, ct));
    public Task DeleteItemAsync(string id, string? ifMatch, CancellationToken ct = default) =>
        Run(async () =>
        {
            await inner.DeleteItemAsync(id, ifMatch, ct);
            return true;
        });
    public Task UnregisterCurrentDeviceAsync(CancellationToken ct = default) =>
        Run(async () =>
        {
            await inner.UnregisterCurrentDeviceAsync(ct);
            return true;
        });
}
