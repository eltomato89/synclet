using System.Security.Cryptography;
using System.Text;

namespace Synclet.Sync.Core.Auth;

/// <summary>PKCE values of the browser login (SYNC_API §2.1, RFC 7636 S256).</summary>
public static class Pkce
{
    /// <summary>
    /// <c>Verifier</c>: 32 random bytes as base64url (43 characters); <c>Challenge</c>:
    /// <c>BASE64URL(SHA256(verifier))</c> (43 characters); <c>State</c>: 16 random bytes (22 characters). No padding.
    /// </summary>
    public static (string Verifier, string Challenge, string State) Create()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (verifier, ChallengeFor(verifier), Base64Url(RandomNumberGenerator.GetBytes(16)));
    }

    /// <summary><c>BASE64URL(SHA256(verifier))</c> without padding.</summary>
    public static string ChallengeFor(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
