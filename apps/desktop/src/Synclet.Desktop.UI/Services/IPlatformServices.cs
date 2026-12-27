using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;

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
    /// Connects without any credentials: null when the system trusts the server's certificate, else the certificate the
    /// user has to judge (<see cref="SyncHttp.CheckCertificateAsync"/>). Throws when the server cannot be reached.
    /// </summary>
    Task<ServerCertificate?> CheckCertificateAsync(Uri origin, CancellationToken ct);

    /// <summary>
    /// The user accepted a certificate for the account's server: stores it and starts the account again with it.
    /// Returns the session that replaces <paramref name="session"/>.
    /// </summary>
    Task<AccountSession> AcceptCertificateAsync(AccountSession session, string certificateSha256);

    /// <summary>
    /// Signs in through the browser and starts the account; returns its session (it replaces a session of the same
    /// account, e.g. after <c>AuthRequired</c>). Throws <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    /// <param name="signInAgain">The account to sign in again (its user name is suggested, its folder stays); null adds one.</param>
    /// <param name="certificateSha256">The certificate the user accepted for <paramref name="origin"/>; null: only trusted ones.</param>
    Task<AccountSession> AddAccountAsync(Uri origin, Account? signInAgain, string? certificateSha256, CancellationToken ct);

    /// <summary>
    /// Stops the account, signs the device out and removes the local folder. With <paramref name="rescueFolder"/>,
    /// the not yet uploaded files are copied there first.
    /// </summary>
    Task SignOutAsync(AccountSession session, string? rescueFolder);

    /// <summary>"Jetzt synchronisieren": asks every account to check the server now.</summary>
    void SyncNow();
}
