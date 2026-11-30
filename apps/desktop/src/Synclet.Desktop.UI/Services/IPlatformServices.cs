namespace Synclet.Desktop.UI.Services;

/// <summary>What the shared UI needs of the platform (Windows, Linux); faked in tests.</summary>
public interface IPlatformServices
{
    Task OpenBrowserAsync(Uri uri);

    void OpenFolder(string path);

    void OpenLogs();

    /// <summary>Start with the user session. Setting it may throw (registry, desktop file); the UI shows the error.</summary>
    bool Autostart { get; set; }

    /// <summary>The signed-in accounts, in display order.</summary>
    IReadOnlyList<AccountSession> Sessions { get; }

    /// <summary>
    /// Signs in through the browser and starts the account; returns its session (it replaces a session of the same
    /// account, e.g. after <c>AuthRequired</c>). Throws <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    Task<AccountSession> AddAccountAsync(Uri origin, string? loginHint, CancellationToken ct);

    /// <summary>
    /// Stops the account, signs the device out and removes the local folder. With <paramref name="rescueFolder"/>,
    /// the not yet uploaded files are copied there first.
    /// </summary>
    Task SignOutAsync(AccountSession session, string? rescueFolder);

    /// <summary>"Jetzt synchronisieren": asks every account to check the server now.</summary>
    void SyncNow();
}
