using System.Net;
using System.Net.Sockets;

namespace Synclet.Sync.Core.Api;

/// <summary>The server address the user typed, reduced to its origin.</summary>
public static class ServerUrl
{
    /// <summary>
    /// <c>files.example.com</c> → <c>https://files.example.com/</c>. Path, query and fragment are dropped.
    /// <c>http</c> is only accepted for localhost, loopback and private IPv4 addresses; anything else throws
    /// <see cref="ArgumentException"/>.
    /// </summary>
    public static Uri Normalize(string input)
    {
        var text = input.Trim();
        if (text.Length == 0) throw new ArgumentException("The server address is empty.", nameof(input));
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            throw new ArgumentException($"'{input}' is not a valid server address.", nameof(input));
        if (uri.UserInfo.Length > 0)
            throw new ArgumentException("The server address must not contain a user name or password.", nameof(input));
        if (uri.Scheme == Uri.UriSchemeHttp && !IsLocal(uri))
            throw new ArgumentException("Plain http is only allowed for local addresses; use https.", nameof(input));
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException($"'{uri.Scheme}' is not supported; use https.", nameof(input));

        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }

    private static bool IsLocal(Uri uri)
    {
        if (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(uri.DnsSafeHost, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }
}
