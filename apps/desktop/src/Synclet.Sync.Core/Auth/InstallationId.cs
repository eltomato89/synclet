using System.Security.Cryptography;
using System.Text;

namespace Synclet.Sync.Core.Auth;

/// <summary>The hashed installation id of the device registration (SYNC_API §2.2).</summary>
public static class InstallationId
{
    /// <summary>
    /// <c>sha256hex("synclet-sync-installation:" + rawId)</c>, lowercase, like SyncletKit. The raw id comes from the
    /// platform (Windows: MachineGuid, Linux: <c>/etc/machine-id</c>) and is trimmed; null when it is empty.
    /// </summary>
    public static string? From(string? rawId)
    {
        var raw = rawId?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("synclet-sync-installation:" + raw)));
    }
}
