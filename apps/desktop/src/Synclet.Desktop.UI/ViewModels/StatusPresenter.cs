using Synclet.Desktop.UI.Localization;
using Synclet.Sync.Core.Hosting;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>The tray icon of the overall state; ordered by precedence (the highest wins across accounts).</summary>
public enum TrayIconKind
{
    Synced,
    Syncing,
    Offline,
    Error,
    SignInRequired,
}

/// <summary>How a <see cref="SyncStatus"/> is shown: its text and its tray icon.</summary>
public static class StatusPresenter
{
    public static TrayIconKind Icon(SyncStatus status) => status.State switch
    {
        SyncState.Idle when status.PendingUploads > 0 || status.Transfers.Count > 0 => TrayIconKind.Syncing,
        SyncState.Idle => TrayIconKind.Synced,
        SyncState.Starting or SyncState.Syncing => TrayIconKind.Syncing,
        SyncState.Offline => TrayIconKind.Offline,
        SyncState.Error or SyncState.CertificateRefused => TrayIconKind.Error,
        SyncState.AuthRequired or SyncState.SignedOut => TrayIconKind.SignInRequired,
        _ => TrayIconKind.Error,
    };

    /// <summary>Highest precedence of all accounts; without accounts an account must be added (sign in).</summary>
    public static TrayIconKind Overall(IEnumerable<SyncStatus> statuses)
    {
        var any = false;
        var kind = TrayIconKind.Synced;
        foreach (var s in statuses)
        {
            any = true;
            var k = Icon(s);
            if (k > kind) kind = k;
        }
        return any ? kind : TrayIconKind.SignInRequired;
    }

    public static string Text(SyncStatus status) => status.State switch
    {
        SyncState.Starting => Strings.Get("Status_Starting"),
        SyncState.Idle when status.Transfers.Count > 0 =>
            Strings.Format("Status_Transfers", status.Transfers.Count),
        SyncState.Idle when status.PendingUploads > 0 =>
            Strings.Format("Status_PendingUploads", status.PendingUploads),
        SyncState.Idle => Strings.Get("Status_Idle"),
        SyncState.Syncing => Strings.Get("Status_Syncing"),
        SyncState.Offline => Strings.Get("Status_Offline"),
        SyncState.AuthRequired => Strings.Get("Status_AuthRequired"),
        SyncState.SignedOut => Strings.Get("Status_SignedOut"),
        SyncState.CertificateRefused => Strings.Get("Status_CertificateRefused"),
        _ => Strings.Get("Status_Error"),
    };

    /// <summary>The text of the tray as a whole: one account's status, or the overall state of several.</summary>
    public static string OverallText(IReadOnlyList<SyncStatus> statuses) => statuses.Count switch
    {
        0 => Strings.Get("Status_NoAccount"),
        1 => Text(statuses[0]),
        _ => Overall(statuses) switch
        {
            TrayIconKind.Synced => Strings.Get("Status_Idle"),
            TrayIconKind.Syncing => Strings.Get("Status_Syncing"),
            TrayIconKind.Offline => Strings.Get("Status_Offline"),
            TrayIconKind.Error => Strings.Get("Status_Error"),
            _ => Strings.Get("Status_AuthRequired"),
        },
    };

    public static string LastSync(DateTimeOffset? at) => at is { } t
        ? Strings.Format("Status_LastSync", t.ToLocalTime().ToString("g", Strings.FormatCulture))
        : Strings.Get("Status_NeverSynced");

    /// <summary>"1,2 MB von 4,0 MB" or "1,2 MB".</summary>
    public static string Progress(TransferInfo t) => t.BytesTotal is { } total
        ? Strings.Format("Transfer_Progress", Bytes(t.BytesDone), Bytes(total))
        : Bytes(t.BytesDone);

    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0
            ? bytes.ToString(Strings.FormatCulture) + " B"
            : value.ToString("0.0", Strings.FormatCulture) + " " + units[unit];
    }
}
