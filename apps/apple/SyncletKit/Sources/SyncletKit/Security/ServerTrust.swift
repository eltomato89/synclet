import Foundation
import Security
import Synchronization

/// Answers the server trust challenges of a session: a connection is accepted when the system
/// trusts the certificate, or when it is exactly the certificate pinned for this host and port.
///
/// The only place that accepts more than the system does is ``answer(_:pin:)``. Everything
/// else goes to the system's own validation, which refuses the connection before a request
/// (and with it a token) is sent.
public final class ServerTrust: NSObject, URLSessionTaskDelegate, Sendable {
    /// Read for every connection, so a certificate accepted meanwhile (also by another process) counts at once.
    private let pin: @Sendable () -> PinnedCertificate?
    /// Whether a connection to `host`:`port` was fine (`nil`) or which certificate is refused.
    private let observe: @Sendable (_ host: String, _ port: Int, _ refused: ServerCertificate?) -> Void

    init(pin: @escaping @Sendable () -> PinnedCertificate?,
         observe: @escaping @Sendable (_ host: String, _ port: Int, _ refused: ServerCertificate?) -> Void) {
        self.pin = pin
        self.observe = observe
    }

    /// Connections of a stored account; a refused certificate is reported through ``CertificateSignal``.
    convenience init(accounts: AccountStore, key: String) {
        self.init(pin: { accounts.account(key: key)?.pin },
                  observe: { CertificateSignal.record(accounts: accounts, key: key, host: $0, port: $1, refused: $2) })
    }

    typealias Answer = (disposition: URLSession.AuthChallengeDisposition, credential: URLCredential?)

    /// The exact pinned certificate ⇒ accepted; anything else ⇒ the system's validation.
    static func answer(_ challenge: URLAuthenticationChallenge, pin: PinnedCertificate?) -> Answer {
        let space = challenge.protectionSpace
        guard space.authenticationMethod == NSURLAuthenticationMethodServerTrust, !space.isProxy(),
              let pin, let trust = space.serverTrust, let leaf = ServerCertificate.leaf(of: trust),
              pin.matches(host: space.host, port: space.port, leaf: leaf) else {
            return (.performDefaultHandling, nil)
        }
        return (.useCredential, URLCredential(trust: trust))
    }

    func answer(_ challenge: URLAuthenticationChallenge) -> Answer {
        let space = challenge.protectionSpace
        let answer = Self.answer(challenge, pin: pin())
        guard space.authenticationMethod == NSURLAuthenticationMethodServerTrust, !space.isProxy(),
              let trust = space.serverTrust else { return answer }
        // Only looks at what the system will decide; the answer stays as it is.
        let refused = answer.disposition == .useCredential || SecTrustEvaluateWithError(trust, nil)
            ? nil : ServerCertificate(refused: trust, host: space.host)
        observe(space.host, space.port, refused)
        return answer
    }

    public func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                           completionHandler: @escaping @Sendable (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let answer = answer(challenge)
        completionHandler(answer.disposition, answer.credential)
    }

    /// Never from https down to http, and no credentials to another origin.
    public func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                           newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
        completionHandler(Self.redirect(from: response.url, to: request))
    }

    static func redirect(from: URL?, to request: URLRequest) -> URLRequest? {
        guard let from, let target = request.url else { return nil }
        if from.scheme?.lowercased() == "https", target.scheme?.lowercased() != "https" { return nil }
        guard !UploadRequestBuilder.isSameOrigin(from, target) else { return request }
        var request = request
        request.setValue(nil, forHTTPHeaderField: "Authorization")
        request.setValue(nil, forHTTPHeaderField: "Cookie")
        return request
    }
}

/// The sessions of the stored accounts: one per account and purpose for the life of the process,
/// so an accepted certificate (and an open connection) is never shared between accounts.
public enum AccountSessions {
    public enum Purpose: String, Sendable {
        case api
        /// Event streams: no cache, fails fast while offline.
        case events

        var configuration: URLSessionConfiguration {
            let configuration = URLSessionConfiguration.default
            if self == .events {
                configuration.requestCachePolicy = .reloadIgnoringLocalAndRemoteCacheData
                configuration.urlCache = nil
                configuration.waitsForConnectivity = false
            }
            return configuration
        }
    }

    private static let sessions = Mutex<[String: URLSession]>([:])

    public static func session(for key: String, in accounts: AccountStore, _ purpose: Purpose = .api) -> URLSession {
        sessions.withLock { sessions in
            let id = [accounts.directory.path, key, purpose.rawValue].joined(separator: "\n")
            if let session = sessions[id] { return session }
            let session = URLSession(configuration: purpose.configuration,
                                     delegate: ServerTrust(accounts: accounts, key: key), delegateQueue: nil)
            sessions[id] = session
            return session
        }
    }
}

/// The connection of a sign-in or of a certificate check, before anything is stored: system
/// validation only, until the user accepted the certificate it ran into.
public final class SignInConnection: Sendable {
    private struct State {
        var pin: PinnedCertificate?
        var refused: ServerCertificate?
    }

    public let server: URL
    public let session: URLSession
    private let ownsSession: Bool
    private let state: SharedState

    private final class SharedState: Sendable {
        let value: Mutex<State>
        init(_ state: State) { value = Mutex(state) }
    }

    /// - Parameters:
    ///   - pin: accepted before (a certificate check of a stored account).
    ///   - session, refused: replace the network in tests.
    public init(server: URL, pin: PinnedCertificate? = nil, session: URLSession? = nil, refused: ServerCertificate? = nil) {
        self.server = server
        let shared = SharedState(State(pin: pin, refused: refused))
        state = shared
        ownsSession = session == nil
        self.session = session ?? URLSession(configuration: .ephemeral, delegate: ServerTrust(
            pin: { shared.value.withLock { $0.pin } },
            observe: { host, port, refused in
                // A redirect target's certificate is not the server's.
                guard PinnedCertificate.normalized(host) == PinnedCertificate.normalized(server.host(percentEncoded: false) ?? ""),
                      port == server.port ?? 443 else { return }
                shared.value.withLock { $0.refused = refused }
            }), delegateQueue: nil)
    }

    deinit {
        if ownsSession { session.finishTasksAndInvalidate() }
    }

    /// The server's certificate, when the last connection was refused because of it.
    public var refused: ServerCertificate? { state.value.withLock { $0.refused } }

    /// The certificate the user accepted (`nil`: the system trusts the server).
    public var pin: PinnedCertificate? { state.value.withLock { $0.pin } }

    /// The user compared the fingerprint and accepted exactly this certificate.
    public func accept(_ certificate: ServerCertificate) {
        state.value.withLock { $0.pin = PinnedCertificate(server: server, fingerprint: certificate.fingerprint) }
    }

    /// `GET /api/health` without any credentials. `nil`: the connection is fine (whatever the
    /// server answered); otherwise the certificate it was refused for.
    public func check() async throws -> ServerCertificate? {
        var request = URLRequest(url: server.appending(path: "api/health"))
        request.timeoutInterval = 15
        request.httpShouldHandleCookies = false
        do {
            _ = try await session.data(for: request)
            return nil
        } catch let error as URLError {
            if error.code == .cancelled { throw CancellationError() }
            if error.isCertificateFailure, let refused { return refused }
            throw SyncAPIError(error)
        }
    }
}

/// "The server's certificate is refused" of an account, from every process (app, extensions,
/// background transfers) to the app: a marker file next to the account, holding the refused
/// fingerprint. Only the app asks the user. A connection that works again removes it.
public enum CertificateSignal {
    static let markerName = "certificate-refused"

    private static func marker(_ accounts: AccountStore, _ key: String) -> URL {
        accounts.accountDirectory(key: key).appending(path: markerName, directoryHint: .notDirectory)
    }

    static func record(accounts: AccountStore, key: String, host: String, port: Int, refused: ServerCertificate?) {
        // Only the account's own server, not the target of a redirect.
        guard let server = accounts.account(key: key)?.serverURL,
              PinnedCertificate.normalized(server.host(percentEncoded: false) ?? "") == PinnedCertificate.normalized(host),
              (server.port ?? 443) == port else { return }
        guard let refused else { return clear(accounts: accounts, key: key) }
        let file = marker(accounts, key)
        let content = Data(refused.fingerprint.utf8)
        guard (try? Data(contentsOf: file)) != content else { return }
        Log.account.error("server certificate refused")
        try? content.write(to: file, options: .atomic)
        AuthFailureSignal.postNotification()
    }

    /// Whether the account's connections are refused because of the certificate.
    public static func isPending(accounts: AccountStore, key: String) -> Bool {
        FileManager.default.fileExists(atPath: marker(accounts, key).path)
    }

    /// The user accepted the certificate, signed in again, or a connection worked.
    public static func clear(accounts: AccountStore, key: String) {
        let file = marker(accounts, key)
        guard FileManager.default.fileExists(atPath: file.path) else { return }
        try? FileManager.default.removeItem(at: file)
        AuthFailureSignal.postNotification()
    }
}
