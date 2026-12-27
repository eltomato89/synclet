import Foundation
import Observation

/// The question "accept this certificate?" with everything the dialog shows.
public struct CertificatePrompt: Sendable, Hashable, Identifiable {
    /// `host` or `host:port`.
    public var host: String
    public var certificate: ServerCertificate
    /// Fingerprint accepted before (the certificate changed).
    public var previousFingerprint: String?
    /// The browser opens next and shows its own warning.
    public var isSignIn: Bool

    public init(host: String, certificate: ServerCertificate, previousFingerprint: String? = nil, isSignIn: Bool = false) {
        self.host = host
        self.certificate = certificate
        self.previousFingerprint = previousFingerprint
        self.isSignIn = isSignIn
    }

    public var id: String { host + certificate.fingerprint }

    public var title: String {
        previousFingerprint == nil
            ? String(format: L10n.string("certificate.title", "The certificate of “%@” is not trusted"), host)
            : L10n.string("certificate.changed", "The server’s certificate has changed")
    }

    public var reason: String { CertificateError.describe(certificate.problems) }
}

/// Why no certificate was accepted.
public enum CertificateError: Error, Sendable, Equatable, LocalizedError {
    /// The user cancelled the dialog.
    case declined
    /// App Transport Security refuses untrusted certificates for this address, whatever the app accepts.
    case notSupported(host: String, problems: [ServerCertificate.Problem])
    /// Another certificate than the one just accepted was presented.
    case changedMeanwhile
    /// The browser sign-in ended without a result; the browser may have refused the certificate.
    case browserStopped

    public var errorDescription: String? {
        switch self {
        case .declined:
            return L10n.string("certificate.declined", "The certificate was not accepted.")
        case .notSupported(let host, let problems):
            return String(format: L10n.string("certificate.title", "The certificate of “%@” is not trusted"), host)
                + ". " + Self.describe(problems) + "\n\n"
                + L10n.string("certificate.notSupported", "The system lets apps accept such a certificate only for addresses in the local network: an IP address, a name without dots or a name ending in “.local”. For this address, use a certificate from a recognized authority such as Let’s Encrypt, or install and trust your own CA on this device.")
        case .changedMeanwhile:
            return L10n.string("certificate.changedMeanwhile", "The server presented another certificate than the one you accepted. Nothing was sent.")
        case .browserStopped:
            return L10n.string("certificate.browserStopped", "The sign-in was not finished. If the browser refused the certificate, open the server’s page there once and allow it, then try again.")
        }
    }

    static func describe(_ problems: [ServerCertificate.Problem]) -> String {
        problems.map { problem in
            switch problem {
            case .selfSigned:
                L10n.string("certificate.selfSigned", "It is self-signed: no authority confirms whose certificate it is.")
            case .unknownAuthority:
                L10n.string("certificate.unknownAuthority", "It was issued by an authority this device does not know.")
            case .wrongName:
                L10n.string("certificate.wrongName", "It was issued for a different name or address.")
            case .expired:
                L10n.string("certificate.expired", "It has expired.")
            case .notYetValid:
                L10n.string("certificate.notYetValid", "It is not valid yet.")
            case .other:
                L10n.string("certificate.other", "The system does not accept it.")
            }
        }.joined(separator: " ")
    }
}

extension SignInConnection {
    /// Makes sure the server's certificate is fine before anything secret is sent: system
    /// validation first; only when it fails, one question to the user. Sends no credentials.
    ///
    /// - Parameters:
    ///   - previousFingerprint: accepted before for this very origin. The same certificate again needs no question.
    ///   - confirm: shows the dialog; `true` accepts exactly the certificate shown.
    /// - Throws: ``CertificateError``, or ``SyncAPIError`` when the server cannot be reached.
    public func establish(previousFingerprint: String? = nil, isSignIn: Bool,
                          confirm: @MainActor @Sendable (CertificatePrompt) async -> Bool) async throws {
        guard let refused = try await check() else { return }
        let host = ServerURL.displayHost(server)
        guard ServerURL.mayAcceptCertificate(host: server.host(percentEncoded: false) ?? "") else {
            throw CertificateError.notSupported(host: host, problems: refused.problems)
        }
        if refused.fingerprint != previousFingerprint {
            let prompt = CertificatePrompt(host: host, certificate: refused, previousFingerprint: previousFingerprint,
                                           isSignIn: isSignIn)
            guard await confirm(prompt) else { throw CertificateError.declined }
            try Task.checkCancellation()
        }
        // Exactly the certificate shown, whatever the server presented since.
        accept(refused)
        do {
            if try await check() != nil { throw CertificateError.changedMeanwhile }
        } catch let error as SyncAPIError where error.isCertificateFailure {
            // Accepted, and refused all the same: App Transport Security.
            throw CertificateError.notSupported(host: host, problems: refused.problems)
        }
    }
}

/// Holds the open question until the user answers it (both apps' dialogs).
@MainActor
@Observable
public final class CertificateConfirmation {
    public private(set) var prompt: CertificatePrompt?
    @ObservationIgnored private var continuation: CheckedContinuation<Bool, Never>?

    public init() {}

    /// Shows the question. An open one stays as it is, never replaced under the user's finger;
    /// the later one counts as declined.
    public func ask(_ prompt: CertificatePrompt) async -> Bool {
        guard self.prompt == nil else { return false }
        return await withCheckedContinuation { continuation in
            self.continuation = continuation
            self.prompt = prompt
        }
    }

    /// The user's answer; closing the dialog in any other way is `false`.
    /// - Parameter shown: what the answering dialog displayed; an answer to another question than the open one is ignored.
    public func answer(_ accepted: Bool, to shown: CertificatePrompt? = nil) {
        if let shown, shown != prompt { return }
        prompt = nil
        continuation?.resume(returning: accepted)
        continuation = nil
    }
}
