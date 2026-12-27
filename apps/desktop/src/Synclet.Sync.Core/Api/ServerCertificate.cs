using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Synclet.Sync.Core.Api;

/// <summary>Why the system does not trust a server certificate.</summary>
[Flags]
public enum CertificateIssues
{
    None = 0,
    SelfSigned = 1,
    /// <summary>Issued by an authority this device does not trust (e.g. a private CA).</summary>
    UnknownIssuer = 2,
    /// <summary>Issued for another host name.</summary>
    WrongName = 4,
    Expired = 8,
    NotYetValid = 16,
    Other = 32,
}

/// <summary>A server's leaf certificate that the system does not trust, as the user has to judge it.</summary>
/// <param name="Host">The host the connection was for (without port); null when unknown.</param>
/// <param name="Sha256">SHA-256 of the DER encoding, 64 uppercase hex digits.</param>
public sealed record ServerCertificate(string? Host, string Sha256, DateTimeOffset NotAfter, CertificateIssues Issues)
{
    /// <summary>As <c>openssl x509 -fingerprint -sha256</c> prints it (<c>AB:CD:…</c>), in four lines of 8 bytes.</summary>
    public static string Format(string sha256) =>
        string.Join('\n', sha256.ToUpperInvariant().Chunk(16).Select(line => string.Join(':', line.Chunk(2).Select(b => new string(b)))));

    /// <summary>Whether both are the fingerprint of the same certificate; a missing one equals nothing.</summary>
    public static bool SameFingerprint(string? a, string? b) =>
        a is { Length: 64 } && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The TLS handshake was refused: the certificate is neither trusted by the system nor the one accepted for this
/// server. Nothing of the request was sent. Arrives inside the <see cref="HttpRequestException"/>, see <see cref="Find"/>.
/// </summary>
public sealed class ServerCertificateException(ServerCertificate certificate)
    : Exception("The server's certificate is not trusted.")
{
    public ServerCertificate Certificate { get; } = certificate;

    /// <summary>The refused certificate behind a failed request, or null when it failed for another reason.</summary>
    public static ServerCertificateException? Find(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is ServerCertificateException refused) return refused;
        return null;
    }
}

/// <summary>
/// The certificate check of one connection handler: what the system trusts, or exactly the certificate the user accepted
/// for one origin. There is no way to turn it off.
/// </summary>
internal static class CertificateValidation
{
    /// <param name="origin">The origin <paramref name="sha256"/> was accepted for; null: only what the system trusts.</param>
    public static RemoteCertificateValidationCallback Callback(Uri? origin = null, string? sha256 = null) =>
        (sender, certificate, chain, errors) =>
            Validate((sender as SslStream)?.TargetHostName, certificate, chain, errors, origin, sha256);

    /// <summary>True for an acceptable certificate; a refused one throws, so the failed request says which it was.</summary>
    private static bool Validate(string? host, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors,
        Uri? origin, string? sha256)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) return false;
        var actual = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
        // The handler is only used for this origin (PinnedOriginHandler); the host is checked again because a
        // connection to an https proxy uses the same callback.
        if (origin is not null && IsHostOf(host, origin) && ServerCertificate.SameFingerprint(sha256, actual)) return true;
        throw new ServerCertificateException(Describe(host, certificate, actual, chain, errors));
    }

    public static bool IsHostOf(string? host, Uri origin) =>
        !string.IsNullOrEmpty(host)
        && string.Equals(host.TrimEnd('.'), origin.IdnHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    private static ServerCertificate Describe(string? host, X509Certificate certificate, string sha256, X509Chain? chain,
        SslPolicyErrors errors)
    {
        var leaf = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
        var issues = CertificateIssues.None;
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) issues |= CertificateIssues.WrongName;
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            var status = (chain?.ChainStatus ?? []).Aggregate(X509ChainStatusFlags.NoError, (all, s) => all | s.Status);
            if ((status & (X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0)
                issues |= leaf.SubjectName.RawData.AsSpan().SequenceEqual(leaf.IssuerName.RawData)
                    ? CertificateIssues.SelfSigned
                    : CertificateIssues.UnknownIssuer;
            var now = DateTime.Now; // NotBefore and NotAfter are local times
            if (now > leaf.NotAfter) issues |= CertificateIssues.Expired;
            else if (now < leaf.NotBefore) issues |= CertificateIssues.NotYetValid;
        }
        if (issues == CertificateIssues.None) issues = CertificateIssues.Other;
        return new ServerCertificate(host, sha256, new DateTimeOffset(leaf.NotAfter), issues);
    }
}

/// <summary>
/// Sends requests of the pinned origin (scheme, host and port) through the handler that accepts its certificate, and
/// every other request through one with the system's validation only.
/// </summary>
internal sealed class PinnedOriginHandler(Uri origin, HttpMessageHandler pinned, HttpMessageHandler normal) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _pinned = new(pinned);
    private readonly HttpMessageInvoker _normal = new(normal);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        (request.RequestUri is { } uri && ServerUrl.SameOrigin(uri, origin) ? _pinned : _normal).SendAsync(request, ct);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pinned.Dispose();
            _normal.Dispose();
        }
        base.Dispose(disposing);
    }
}
