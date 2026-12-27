using static Vanara.PInvoke.CldApi;

namespace Synclet.Sync.Windows.Tests;

/// <summary>
/// Whether this machine can run real Cloud Files tests: once per test run a throw-away sync root is registered and
/// asked for its filter-level info (the Cloud Files filter driver <c>cldflt</c> must be there), then removed again.
/// On Windows a missing driver or service is a failure, also on the hosted CI runner (it has both), so the tests never
/// skip silently.
/// </summary>
internal static class CloudFilesAvailability
{
    private static readonly Lazy<string?> Problem = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>True on Windows with a working Cloud Files filter.</summary>
    public static bool Available => OperatingSystem.IsWindows() && Problem.Value is null;

    /// <summary>Skips the test off Windows; fails on Windows without Cloud Files.</summary>
    public static void Require()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Cloud Files API is Windows only");
        if (Problem.Value is { } problem) Assert.Fail($"Cloud Files is not available on this machine: {problem}");
    }

    private static string? Probe()
    {
        if (!OperatingSystem.IsWindows()) return "not Windows";
        var key = Guid.NewGuid().ToString("N")[..16];
        var id = SyncRootRegistrar.SyncRootId(key, provider: "SyncletProbe");
        var root = Path.Combine(Path.GetTempPath(), $"SyncletProbe-{key}");
        try
        {
            SyncRootRegistrar.RegisterAsync(new SyncRootSettings(id, root, $"Synclet probe {key}",
                @"%SystemRoot%\system32\imageres.dll,-1043", "0.0.1")).GetAwaiter().GetResult();
            // Fails when the filter driver is missing or not running ("not supported", service not started).
            _ = CfGetSyncRootInfoByPath<CF_SYNC_ROOT_STANDARD_INFO>(root);
            return null;
        }
        catch (Exception e)
        {
            return $"registering a sync root failed ({e.GetType().Name}, 0x{e.HResult:X8}: {e.Message})";
        }
        finally
        {
            try
            {
                if (SyncRootRegistrar.IsRegistered(id)) SyncRootRegistrar.Unregister(id, root, deleteFolder: true);
                if (Directory.Exists(root))
                {
                    CfUnregisterSyncRoot(root);
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (Exception e)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"cleanup of the probe root {root} failed: {e}");
            }
        }
    }
}
