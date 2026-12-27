using CommunityToolkit.Mvvm.Input;
using Synclet.Desktop.UI.Localization;
using Synclet.Sync.Core.Api;

namespace Synclet.Desktop.UI.ViewModels;

/// <summary>
/// "The server's certificate isn't trusted": host, reason, fingerprint(s) and validity, to compare with the server.
/// Cancel is the default. <paramref name="answer"/> gets the user's answer once.
/// </summary>
/// <param name="known">The certificate accepted for this server before, when there is one.</param>
/// <param name="forSignIn">The browser opens next and checks the certificate on its own.</param>
public sealed partial class CertificateViewModel(Uri origin, ServerCertificate certificate, string? known, bool forSignIn,
    Action<bool> answer)
{
    private bool _answered;

    public string Title { get; } = Strings.Get(known is null ? "Certificate_Title" : "Certificate_TitleChanged");

    public string Host { get; } = origin.Authority;

    public string Reason { get; } = string.Join(" ", Reasons(certificate.Issues));

    public string Fingerprint { get; } = ServerCertificate.Format(certificate.Sha256);

    public string? KnownFingerprint { get; } = known is null ? null : ServerCertificate.Format(known);

    public string ValidUntil { get; } = certificate.NotAfter.ToLocalTime().ToString("g", Strings.FormatCulture);

    public bool ForSignIn { get; } = forSignIn;

    [RelayCommand]
    private void Accept() => Answer(true);

    [RelayCommand]
    private void Cancel() => Answer(false);

    private void Answer(bool accepted)
    {
        if (_answered) return;
        _answered = true;
        answer(accepted);
    }

    private static IEnumerable<string> Reasons(CertificateIssues issues)
    {
        if (issues.HasFlag(CertificateIssues.SelfSigned)) yield return Strings.Get("Certificate_SelfSigned");
        if (issues.HasFlag(CertificateIssues.UnknownIssuer)) yield return Strings.Get("Certificate_UnknownIssuer");
        if (issues.HasFlag(CertificateIssues.WrongName)) yield return Strings.Get("Certificate_WrongName");
        if (issues.HasFlag(CertificateIssues.Expired)) yield return Strings.Get("Certificate_Expired");
        if (issues.HasFlag(CertificateIssues.NotYetValid)) yield return Strings.Get("Certificate_NotYetValid");
        if (issues.HasFlag(CertificateIssues.Other)) yield return Strings.Get("Certificate_Other");
    }
}
