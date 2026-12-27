import Foundation

/// Error of ``ServerURL/normalize(_:)``.
public enum ServerURLError: Error, Sendable, Equatable, LocalizedError {
    case invalid
    /// `http://` to another device.
    case httpNotAllowed

    public var errorDescription: String? {
        switch self {
        case .invalid:
            return L10n.string("error.invalidAddress", "Please enter a valid server address, e.g. files.example.com.")
        case .httpNotAllowed:
            return L10n.string("error.httpNotAllowed", "Only https:// addresses are allowed. A self-signed certificate works too: Synclet asks before it accepts one.")
        }
    }
}

/// Normalizes what the user types as server address into an origin URL.
public enum ServerURL {
    /// - Adds `https://` when no scheme is given.
    /// - Keeps scheme, host (lowercased) and port; drops user info, path, query, fragment
    ///   and the trailing slash.
    /// - `http://` only for this device itself (``isThisDevice(_:)``), otherwise ``ServerURLError/httpNotAllowed``.
    /// - Throws: ``ServerURLError/invalid`` for anything else.
    public static func normalize(_ input: String) throws -> URL {
        var text = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty, !text.contains(where: \.isWhitespace) else { throw ServerURLError.invalid }
        if !text.contains("://") { text = "https://" + text }

        guard let parsed = URLComponents(string: text),
              let scheme = parsed.scheme?.lowercased(),
              let rawHost = parsed.host, !rawHost.isEmpty else {
            throw ServerURLError.invalid
        }
        let host = rawHost.lowercased()
        switch scheme {
        case "https":
            break
        case "http":
            guard isThisDevice(host) else { throw ServerURLError.httpNotAllowed }
        default:
            throw ServerURLError.invalid
        }
        if let port = parsed.port, !(1...65535).contains(port) { throw ServerURLError.invalid }

        var components = URLComponents()
        components.scheme = scheme
        components.host = host
        components.port = parsed.port
        guard let url = components.url else { throw ServerURLError.invalid }
        return url
    }

    /// `localhost`, `127.0.0.0/8` and `::1`.
    public static func isThisDevice(_ host: String) -> Bool {
        let host = PinnedCertificate.normalized(host)
        return host == "localhost" || host == "::1" || octets(host)?.first == 127
    }

    /// Whether the system lets an app accept an untrusted certificate for `host`. App Transport
    /// Security (`NSAllowsLocalNetworking`) does so for names without dots, `.local` names and
    /// addresses in the local network, never for other names, even if they resolve to a local address.
    /// An IPv6 address may still be refused (``SignInConnection/establish(previousFingerprint:isSignIn:confirm:)``).
    static func mayAcceptCertificate(host: String) -> Bool {
        let host = PinnedCertificate.normalized(host)
        if host.contains(":") { return true }
        if let octets = octets(host) {
            switch (octets[0], octets[1]) {
            case (127, _), (10, _), (192, 168), (169, 254), (172, 16...31), (100, 64...127): return true
            default: return false
            }
        }
        return !host.isEmpty && (!host.contains(".") || host.hasSuffix(".local"))
    }

    /// The four numbers of an IPv4 address.
    private static func octets(_ host: String) -> [Int]? {
        let parts = host.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 4 else { return nil }
        let octets = parts.compactMap { part -> Int? in
            guard !part.isEmpty, part.count <= 3, part.allSatisfy({ $0.isASCII && $0.isNumber }), let value = Int(part),
                  (0...255).contains(value) else { return nil }
            return value
        }
        return octets.count == 4 ? octets : nil
    }

    /// `host` or `host:port` of an origin – used in the domain display name.
    public static func displayHost(_ url: URL) -> String {
        let host = url.host(percentEncoded: false) ?? url.absoluteString
        if let port = url.port { return "\(host):\(port)" }
        return host
    }
}
