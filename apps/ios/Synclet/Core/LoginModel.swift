import Foundation
import Observation
import os
import SyncletKit

/// Errors of the login flow, shown inline in the login sheet.
enum LoginError: Error, Equatable, LocalizedError {
    case invalidAddress
    /// Health or capabilities check failed: not a Synclet server.
    case notSynclet(host: String)
    case unreachable(host: String)
    /// `state` of the redirect differs – nothing was exchanged.
    case stateMismatch
    case denied(String)

    var errorDescription: String? {
        switch self {
        case .invalidAddress:
            return String(localized: "Please enter a valid server address, e.g. files.example.com.")
        case .notSynclet(let host):
            return String(localized: "No Synclet server at \(host)")
        case .unreachable(let host):
            return String(localized: "\(host) cannot be reached. Check the address and your connection.")
        case .stateMismatch:
            return String(localized: "The sign-in could not be verified. Please try again.")
        case .denied(let reason):
            return String(localized: "The sign-in was refused (\(reason)).")
        }
    }
}

/// "Add account":
/// 1. Server field → ``ServerURL/normalize(_:)`` → the server's certificate (``SignInConnection``: a
///    dialog only when the system does not trust it) → `GET /api/health` (200 JSON) →
///    `GET /api/sync/v1/capabilities` (200, 401/403 with a Sync API error body, or 404 for an
///    older Synclet); anything else ⇒ "No Synclet server at <host>".
/// 2. ``PKCE/make()`` → `ASWebAuthenticationSession` on `<server>/app-login` (`client_id=ios`,
///    `redirect_uri=synclet://oauth`, S256, `state`).
/// 3. Check `state` → ``AuthAPI/exchangeCode(server:code:verifier:)`` → ``AccountsModel/add(server:tokens:)``
///    (device registration, token, domain – an existing account with the same key is replaced).
@MainActor
@Observable
final class LoginModel {
    /// OAuth client of the iOS app (server allow-list: `macos`, `ios`, `android`).
    static let clientID = "ios"

    enum Step: Equatable {
        case server
        case done(title: String)
    }

    var serverInput: String
    /// Hint at the top (e.g. "sign in again").
    let notice: String?
    private(set) var step: Step = .server
    private(set) var isBusy = false
    var errorMessage: String?

    @ObservationIgnored private let accounts: AccountsModel
    /// The question about a certificate the system does not trust.
    let certificateConfirmation = CertificateConfirmation()
    @ObservationIgnored private let connect: (URL) -> SignInConnection
    @ObservationIgnored private let browser: WebAuthenticating
    @ObservationIgnored private let loginHint: String?
    /// The account to sign in to again: only this one may get another address.
    @ObservationIgnored private let signInAgainKey: String?
    /// Accepted before (sign in again).
    @ObservationIgnored private let previousPin: PinnedCertificate?
    /// The running sign-in (``start()``); cancelled when the window closes.
    @ObservationIgnored private var task: Task<Void, Never>?

    init(accounts: AccountsModel, prefill: StoredAccount? = nil, session: URLSession? = nil,
         browser: WebAuthenticating? = nil, connect: ((URL) -> SignInConnection)? = nil) {
        self.accounts = accounts
        self.connect = connect ?? { SignInConnection(server: $0, session: session) }
        previousPin = prefill?.pin
        self.browser = browser ?? BrowserLogin()
        serverInput = prefill.map { Self.input(for: $0.serverURL) } ?? ""
        loginHint = prefill?.username
        signInAgainKey = prefill?.key
        notice = prefill.map { account in
            let title = "\(account.username)@\(ServerURL.displayHost(account.serverURL))"
            return String(localized: "Sign in again to reconnect \(title).")
        }
    }

    /// Server field text for a stored origin. An http address of another device becomes one without
    /// a scheme: signing in again needs https.
    static func input(for url: URL) -> String {
        let host = ServerURL.displayHost(url)
        return url.scheme == "https" || !ServerURL.isThisDevice(url.host() ?? "") ? host : "\(url.scheme ?? "http")://\(host)"
    }

    /// Starts ``signIn()`` as a task that ``cancel()`` can stop (buttons of the login sheet).
    func start() {
        guard !isBusy else { return }
        task = Task { await signIn() }
    }

    /// Sheet closed or "Cancel": stops the browser login. A login finished in the browser
    /// after this point is not added.
    func cancel() {
        task?.cancel()
        task = nil
        certificateConfirmation.answer(false)
    }

    /// Runs the whole flow; errors end up in ``errorMessage``.
    func signIn() async {
        guard !isBusy else { return }
        isBusy = true
        errorMessage = nil
        defer { isBusy = false }
        do {
            let connection = try await checkServer(serverInput)
            let server = connection.server
            let pkce = PKCE.make()
            let auth = AuthAPI(session: connection.session, clientID: Self.clientID)
            let url = auth.authorizeURL(server: server, challenge: pkce.challenge, state: pkce.state, loginHint: loginHint)
            let redirect: URL
            do {
                redirect = try await browser.authenticate(url: url, callbackScheme: AuthAPI.callbackScheme)
            } catch BrowserLoginError.cancelled where connection.pin != nil && !Task.isCancelled {
                // The browser does not know the accepted certificate; it asks on its own.
                throw CertificateError.browserStopped
            }
            let code: String
            do {
                code = try AuthAPI.code(fromRedirect: redirect, expectedState: pkce.state)
            } catch AuthError.stateMismatch {
                throw LoginError.stateMismatch
            } catch AuthError.denied(let reason) {
                throw LoginError.denied(reason)
            }
            let tokens = try await auth.exchangeCode(server: server, code: code, verifier: pkce.verifier)
            try Task.checkCancellation()
            let stored = try await accounts.add(server: server, tokens: tokens, pin: connection.pin,
                                                signInAgainKey: signInAgainKey)
            step = .done(title: "\(stored.username)@\(ServerURL.displayHost(stored.serverURL))")
        } catch BrowserLoginError.cancelled {
            // Browser sheet closed by the user: no message.
        } catch CertificateError.declined {
            // "Cancel" in the certificate dialog: nothing was sent.
        } catch is CancellationError {
            // Login sheet closed meanwhile.
        } catch {
            Logger.app.error("sign-in failed: \(String(describing: error), privacy: .public)")
            errorMessage = Self.describe(error)
        }
    }

    /// Normalizes the input, checks the server's certificate and that a Synclet server answers
    /// there (no request carries credentials). Returns the connection for the rest of the sign-in.
    func checkServer(_ input: String) async throws -> SignInConnection {
        let server: URL
        do {
            server = try ServerURL.normalize(input)
        } catch ServerURLError.httpNotAllowed {
            throw ServerURLError.httpNotAllowed
        } catch {
            throw LoginError.invalidAddress
        }
        let host = ServerURL.displayHost(server)
        let connection = connect(server)
        do {
            let previous = previousPin.flatMap { PinnedCertificate(server: server, fingerprint: $0.fingerprint) == $0 ? $0 : nil }
            try await connection.establish(previousFingerprint: previous?.fingerprint, isSignIn: true) { [certificateConfirmation] in
                await certificateConfirmation.ask($0)
            }
        } catch is SyncAPIError {
            throw LoginError.unreachable(host: host)
        }

        let (healthStatus, healthBody) = try await get(server.appending(path: "api/health"), host: host, session: connection.session)
        guard healthStatus == 200,
              (try? JSONSerialization.jsonObject(with: healthBody)) as? [String: Any] != nil else {
            throw LoginError.notSynclet(host: host)
        }

        let (capStatus, capBody) = try await get(server.appending(path: "api/sync/v1/capabilities"), host: host,
                                                session: connection.session)
        switch capStatus {
        case 200:
            guard (try? JSONSerialization.jsonObject(with: capBody)) as? [String: Any] != nil else {
                throw LoginError.notSynclet(host: host)
            }
        case 404:
            break   // older Synclet without the route
        case 401, 403:
            // The route needs a device token: a Sync API error body proves it is Synclet.
            guard let body = try? JSONDecoder().decode(SyncErrorBody.self, from: capBody), body.code != nil else {
                throw LoginError.notSynclet(host: host)
            }
        default:
            throw LoginError.notSynclet(host: host)
        }
        return connection
    }

    private func get(_ url: URL, host: String, session: URLSession) async throws -> (Int, Data) {
        var request = URLRequest(url: url)
        request.timeoutInterval = 15
        request.httpShouldHandleCookies = false
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        do {
            let (data, response) = try await session.data(for: request)
            guard let http = response as? HTTPURLResponse else { throw LoginError.notSynclet(host: host) }
            // A redirect to another origin is not a Synclet server *at this address*.
            guard let final = http.url, Self.sameOrigin(final, url) else { throw LoginError.notSynclet(host: host) }
            return (http.statusCode, data)
        } catch let error as LoginError {
            throw error
        } catch is URLError {
            throw LoginError.unreachable(host: host)
        }
    }

    static func sameOrigin(_ a: URL, _ b: URL) -> Bool {
        a.scheme?.lowercased() == b.scheme?.lowercased() && a.host()?.lowercased() == b.host()?.lowercased()
            && (a.port ?? Self.defaultPort(a)) == (b.port ?? Self.defaultPort(b))
    }

    private static func defaultPort(_ url: URL) -> Int { url.scheme?.lowercased() == "https" ? 443 : 80 }

    static func describe(_ error: Error) -> String {
        if let error = error as? LocalizedError, let text = error.errorDescription { return text }
        return error.localizedDescription
    }
}
