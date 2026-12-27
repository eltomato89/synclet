using Synclet.Sync.Core.Api;

namespace Synclet.Sync.Core.Hosting;

/// <summary>State of one account's sync runtime.</summary>
public enum SyncState
{
    /// <summary>Started, the account was not loaded yet.</summary>
    Starting,
    /// <summary>Up to date as far as the client knows.</summary>
    Idle,
    /// <summary>Loading the account or draining changes.</summary>
    Syncing,
    /// <summary>The server is not reachable (transient error); retried by polling.</summary>
    Offline,
    /// <summary>401: the token is no longer accepted. Everything stopped, local data kept; sign in again.</summary>
    AuthRequired,
    /// <summary>401 <c>device_revoked</c>: everything stopped; the platform removes the account's local data.</summary>
    SignedOut,
    /// <summary>The last round failed with a non-transient error (see <see cref="SyncStatus.Problems"/>); retried by polling.</summary>
    Error,
    /// <summary>
    /// The server's certificate is neither trusted by the system nor the accepted one: nothing is sent, everything
    /// local (also queued uploads) stays. The user has to look at it (<see cref="SyncProblem.CertificateRefused"/>);
    /// polling goes on, so an acceptable certificate resumes by itself.
    /// </summary>
    CertificateRefused,
}

/// <summary>A problem to show to the user. <see cref="Code"/> is the stable error code (or a client code).</summary>
public sealed record SyncProblem(DateTimeOffset At, string? Path, string Code, string Message)
{
    /// <summary><see cref="Code"/> of the problem that goes with <see cref="SyncState.CertificateRefused"/>.</summary>
    public const string CertificateRefused = "certificate_refused";
}

public enum TransferDirection
{
    Download,
    Upload,
}

/// <summary>A running transfer. <see cref="BytesTotal"/> null = unknown.</summary>
public sealed record TransferInfo(string ItemId, string Name, TransferDirection Direction, long BytesDone, long? BytesTotal);

/// <summary>A snapshot of the runtime. <see cref="Problems"/>: at most <see cref="MaxProblems"/>, newest first.</summary>
public sealed record SyncStatus(
    SyncState State,
    int PendingUploads,
    IReadOnlyList<TransferInfo> Transfers,
    IReadOnlyList<SyncProblem> Problems,
    DateTimeOffset? LastSync)
{
    public const int MaxProblems = 50;
}

/// <summary>The server's event stream (<see cref="EventStream"/>; a fake in tests).</summary>
public interface IEventSource
{
    /// <summary>
    /// Events until <paramref name="ct"/> is cancelled (then the sequence ends). Reconnects by itself and reports
    /// that through <see cref="SyncEvent.Connected"/>/<see cref="SyncEvent.Disconnected"/>; a 401 throws.
    /// </summary>
    IAsyncEnumerable<SyncEvent> RunAsync(CancellationToken ct = default);
}
