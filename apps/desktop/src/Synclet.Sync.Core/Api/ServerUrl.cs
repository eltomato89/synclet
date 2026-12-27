using System.Net;

namespace Synclet.Sync.Core.Api;

/// <summary>The address is plain <c>http</c> to another device: only <c>https</c> is allowed there.</summary>
public sealed class HttpsRequiredException(string message, string paramName) : ArgumentException(message, paramName);

/// <summary>The server address the user typed, reduced to its origin.</summary>
public static class ServerUrl
{
    /// <summary>
    /// <c>files.example.com</c> → <c>https://files.example.com/</c>. Path, query and fragment are dropped.
    /// <c>http</c> is only accepted for this device itself (<see cref="IsThisDevice"/>), otherwise it throws
    /// <see cref="HttpsRequiredException"/>; anything else invalid throws <see cref="ArgumentException"/>.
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
        if (IsUnencrypted(uri))
            throw new HttpsRequiredException("Plain http is only allowed for this device; use https.", nameof(input));
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException($"'{uri.Scheme}' is not supported; use https.", nameof(input));

        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }

    /// <summary>
    /// Plain <c>http</c> over a network. Not accepted for a new sign-in; accounts that earlier versions signed in at a
    /// private address go on.
    /// </summary>
    public static bool IsUnencrypted(Uri origin) => origin.Scheme == Uri.UriSchemeHttp && !IsThisDevice(origin);

    /// <summary><c>localhost</c>, <c>127.0.0.0/8</c> or <c>::1</c>.</summary>
    private static bool IsThisDevice(Uri uri) =>
        string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(uri.DnsSafeHost, out var ip) && IPAddress.IsLoopback(ip));

    /// <summary>Same scheme, host and port.</summary>
    public static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;
}
