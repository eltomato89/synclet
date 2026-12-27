import CryptoKit
import Foundation
import Security

/// A certificate the user accepted for one server origin: the SHA-256 of exactly this leaf
/// certificate (DER), valid for this host and port only.
public struct PinnedCertificate: Sendable, Hashable {
    /// Lowercase, IPv6 without brackets.
    public let host: String
    public let port: Int
    /// SHA-256 of the DER bytes, 64 lowercase hex digits.
    public let fingerprint: String

    /// `nil` unless `server` is an https origin and `fingerprint` a SHA-256.
    public init?(server: URL, fingerprint: String?) {
        guard server.scheme?.lowercased() == "https", let host = server.host(percentEncoded: false), !host.isEmpty,
              let fingerprint, fingerprint.count == 64,
              fingerprint.allSatisfy({ $0.isASCII && $0.isHexDigit && !$0.isUppercase }) else { return nil }
        self.host = Self.normalized(host)
        port = server.port ?? 443
        self.fingerprint = fingerprint
    }

    static func normalized(_ host: String) -> String {
        host.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
    }

    /// Whether `leaf`, presented at `host`:`port`, is exactly this certificate.
    func matches(host: String, port: Int, leaf: SecCertificate) -> Bool {
        Self.normalized(host) == self.host && port == self.port && ServerCertificate.fingerprint(of: leaf) == fingerprint
    }
}

/// A certificate the system does not trust, as shown to the user.
public struct ServerCertificate: Sendable, Hashable {
    public enum Problem: Sendable, Hashable, CaseIterable {
        case selfSigned
        /// Issued by an authority this device does not know.
        case unknownAuthority
        case wrongName
        case expired
        case notYetValid
        /// Any other reason the system gives.
        case other
    }

    /// SHA-256 of the DER bytes, 64 lowercase hex digits.
    public var fingerprint: String
    public var validUntil: Date?
    /// Why the system refuses it, at least one entry.
    public var problems: [Problem]

    public init(fingerprint: String, validUntil: Date?, problems: [Problem]) {
        self.fingerprint = fingerprint
        self.validUntil = validUntil
        self.problems = problems
    }

    /// `AB:CD:…`, as `openssl x509 -fingerprint -sha256` prints it.
    public static func grouped(_ fingerprint: String) -> String {
        let digits = Array(fingerprint.uppercased())
        return stride(from: 0, to: digits.count, by: 2)
            .map { String(digits[$0..<min($0 + 2, digits.count)]) }
            .joined(separator: ":")
    }

    static func fingerprint(of certificate: SecCertificate) -> String {
        SHA256.hash(data: SecCertificateCopyData(certificate) as Data).map { String(format: "%02x", $0) }.joined()
    }

    static func leaf(of trust: SecTrust) -> SecCertificate? {
        (SecTrustCopyCertificateChain(trust) as? [SecCertificate])?.first
    }

    /// Describes a trust the system refused.
    init?(refused trust: SecTrust, host: String, now: Date = Date()) {
        guard let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate], let leaf = chain.first else { return nil }
        let start = SecCertificateCopyNotValidBeforeDate(leaf) as Date?
        let end = SecCertificateCopyNotValidAfterDate(leaf) as Date?
        var problems: [Problem] = []
        // Each question on its own, at a time inside the certificate's validity.
        let inside = start.flatMap { start in end.map { start.addingTimeInterval($0.timeIntervalSince(start) / 2) } } ?? now
        if !Self.evaluates(chain, policy: SecPolicyCreateBasicX509(), at: inside) {
            let subject = SecCertificateCopyNormalizedSubjectSequence(leaf) as Data?
            let issuer = SecCertificateCopyNormalizedIssuerSequence(leaf) as Data?
            problems.append(subject != nil && subject == issuer ? .selfSigned : .unknownAuthority)
        }
        if Self.error(chain, policy: SecPolicyCreateSSL(true, PinnedCertificate.normalized(host) as CFString), at: inside,
                      anchor: leaf) == errSecHostNameMismatch {
            problems.append(.wrongName)
        }
        if let end, end < now { problems.append(.expired) }
        if let start, start > now { problems.append(.notYetValid) }
        self.init(fingerprint: Self.fingerprint(of: leaf), validUntil: end, problems: problems.isEmpty ? [.other] : problems)
    }

    private static func evaluates(_ chain: [SecCertificate], policy: SecPolicy, at date: Date) -> Bool {
        error(chain, policy: policy, at: date, anchor: nil) == errSecSuccess
    }

    /// Only for the explanation in the dialog; never decides about a connection.
    private static func error(_ chain: [SecCertificate], policy: SecPolicy, at date: Date, anchor: SecCertificate?) -> OSStatus {
        var trust: SecTrust?
        guard SecTrustCreateWithCertificates(chain as CFArray, policy, &trust) == errSecSuccess, let trust else { return errSecParam }
        SecTrustSetVerifyDate(trust, date as CFDate)
        SecTrustSetNetworkFetchAllowed(trust, false)
        if let anchor { SecTrustSetAnchorCertificates(trust, [anchor] as CFArray) }
        var error: CFError?
        if SecTrustEvaluateWithError(trust, &error) { return errSecSuccess }
        return error.map { OSStatus(CFErrorGetCode($0)) } ?? errSecNotTrusted
    }
}

extension URLError {
    /// The server's certificate was refused; no request was sent. App Transport Security reports
    /// this as `secureConnectionFailed`, with the refused trust attached.
    var isCertificateFailure: Bool {
        switch code {
        case .serverCertificateUntrusted, .serverCertificateHasBadDate, .serverCertificateHasUnknownRoot,
             .serverCertificateNotYetValid:
            return true
        case .secureConnectionFailed:
            return userInfo[NSURLErrorFailingURLPeerTrustErrorKey] != nil
        default:
            return false
        }
    }
}
