import SyncletKit
import XCTest
@testable import Synclet

@MainActor
final class LoginModelTests: XCTestCase {
    private var harness: Harness!

    override func setUp() async throws {
        harness = Harness()
    }

    override func tearDown() async throws {
        harness.cleanUp()
    }

    private func makeModel(_ input: String, browser: FakeBrowser) -> LoginModel {
        let model = LoginModel(accounts: harness.accounts, session: MockURLProtocol.session(), browser: browser)
        model.serverInput = input
        return model
    }

    func testNonSyncletServerIsRejectedBeforeTheBrowser() async {
        // A web server that answers everything with HTML.
        MockURLProtocol.reset { _ in .html(200) }
        let browser = FakeBrowser(redirect: FakeBrowser.echo)
        let model = makeModel("www.example.test", browser: browser)
        await model.signIn()
        XCTAssertEqual(model.errorMessage, LoginError.notSynclet(host: "www.example.test").errorDescription)
        XCTAssertEqual(model.errorMessage, String(localized: "No Synclet server at \("www.example.test")"))
        XCTAssertTrue(browser.openedURLs.isEmpty)
        XCTAssertEqual(model.step, .server)
        XCTAssertFalse(model.isBusy)
    }

    func testHealthWithoutSyncAPIIsRejected() async {
        // Health is JSON, but the capabilities route is an HTML 500 ⇒ not Synclet.
        MockURLProtocol.reset { request in
            request.path == "/api/health" ? .json(200, #"{"ok":true}"#) : .html(500)
        }
        let browser = FakeBrowser(redirect: FakeBrowser.echo)
        let model = makeModel("https://files.example.test", browser: browser)
        await model.signIn()
        XCTAssertEqual(model.errorMessage, LoginError.notSynclet(host: "files.example.test").errorDescription)
        XCTAssertTrue(browser.openedURLs.isEmpty)
    }

    func testOlderSyncletWithoutCapabilitiesIsAccepted() async throws {
        MockURLProtocol.reset { request in
            request.path == "/api/health" ? .json(200, #"{"ok":true}"#) : .json(404, #"{"statusCode":404,"message":"Not Found"}"#)
        }
        let model = makeModel("files.example.test", browser: FakeBrowser(redirect: FakeBrowser.echo))
        let connection = try await model.checkServer("files.example.test")
        XCTAssertEqual(connection.server.absoluteString, "https://files.example.test")
    }

    func testInvalidAddressAndUnreachableServer() async {
        MockURLProtocol.reset { _ in .html(200) }
        let model = makeModel("ftp://x", browser: FakeBrowser(redirect: FakeBrowser.echo))
        await model.signIn()
        XCTAssertEqual(model.errorMessage, LoginError.invalidAddress.errorDescription)

        let session = URLSession(configuration: .ephemeral)
        let offline = LoginModel(accounts: harness.accounts, session: session, browser: FakeBrowser(redirect: FakeBrowser.echo))
        offline.serverInput = "http://127.0.0.1:1"
        await offline.signIn()
        XCTAssertEqual(offline.errorMessage, LoginError.unreachable(host: "127.0.0.1:1").errorDescription)
    }

    func testStateMismatchExchangesNothing() async {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let browser = FakeBrowser { _ in URL(string: "synclet://oauth?code=c0de&state=forged")! }
        let model = makeModel("files.example.test", browser: browser)
        await model.signIn()
        XCTAssertEqual(model.errorMessage, LoginError.stateMismatch.errorDescription)
        XCTAssertEqual(browser.openedURLs.count, 1)
        XCTAssertFalse(MockURLProtocol.requests.contains { $0.path == "/api/auth/app/token" })
        XCTAssertFalse(MockURLProtocol.requests.contains { $0.path == "/api/sync/v1/devices" })
        XCTAssertTrue(harness.accounts.entries.isEmpty)
    }

    func testCancelledBrowserShowsNoError() async {
        Harness.serve(["files.example.test": FakeSynclet(serverId: "srv1")])
        let model = makeModel("files.example.test", browser: FakeBrowser { _ in throw BrowserLoginError.cancelled })
        await model.signIn()
        XCTAssertNil(model.errorMessage)
        XCTAssertEqual(model.step, .server)
    }

    func testSuccessfulLoginUpsertsTheAccount() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["localhost": server])
        let browser = FakeBrowser(redirect: FakeBrowser.echo)
        let model = makeModel("http://localhost:18140", browser: browser)
        await model.signIn()

        XCTAssertNil(model.errorMessage)
        XCTAssertEqual(model.step, .done(title: "jens@localhost:18140"))

        // Browser opened at /app-login with the exact OAuth parameters.
        let opened = try XCTUnwrap(browser.openedURLs.first)
        XCTAssertEqual(opened.scheme, "http")
        XCTAssertEqual(opened.host(), "localhost")
        XCTAssertEqual(opened.port, 18140)
        XCTAssertEqual(opened.path(), "/app-login")
        let query = FakeBrowser.query(opened)
        XCTAssertEqual(query["client_id"], "ios")
        XCTAssertEqual(query["redirect_uri"], "synclet://oauth")
        XCTAssertEqual(query["code_challenge_method"], "S256")
        XCTAssertEqual(query["code_challenge"]?.count, 43)
        XCTAssertFalse(query["state"]?.isEmpty ?? true)

        // Code exchanged with the verifier that belongs to the challenge.
        let exchange = try XCTUnwrap(MockURLProtocol.requests.first { $0.path == "/api/auth/app/token" }?.json)
        XCTAssertEqual(exchange["code"] as? String, "c0de")
        XCTAssertEqual(exchange["clientId"] as? String, "ios")
        XCTAssertEqual(exchange["redirectUri"] as? String, "synclet://oauth")
        let verifier = try XCTUnwrap(exchange["codeVerifier"] as? String)
        XCTAssertEqual(PKCE.challenge(for: verifier), query["code_challenge"])

        // Account stored, token saved, one domain added.
        XCTAssertEqual(harness.accounts.entries.map(\.id), ["srv1:u1"])
        XCTAssertEqual(harness.accounts.entries.first?.status, .ok)
        XCTAssertEqual(harness.manager.credentials.token(for: "srv1:u1"), "syd_srv1_1")
        XCTAssertEqual(harness.domains.addCalls.map(\.displayName), ["Synclet – jens@localhost:18140"])
        XCTAssertEqual(harness.domains.addCalls.map(\.identifier), [AccountStore.key16(for: "srv1:u1")])
        // Registered as this iOS device.
        let registration = try XCTUnwrap(MockURLProtocol.requests.first { $0.path == "/api/sync/v1/devices" }?.json)
        XCTAssertEqual(registration["platform"] as? String, "ios")
        XCTAssertEqual(registration["name"] as? String, "Test iPhone")
        // The new account is the one the browser shows.
        XCTAssertEqual(harness.accounts.selectedKey, "srv1:u1")
    }

    func testCapabilities401WithoutSyncAPIBodyIsRejected() async {
        // A proxy's HTML login wall in front of /api: 401, but no Sync API error body.
        MockURLProtocol.reset { request in
            request.path == "/api/health" ? .json(200, #"{"ok":true}"#) : .html(401)
        }
        let browser = FakeBrowser(redirect: FakeBrowser.echo)
        let model = makeModel("files.example.test", browser: browser)
        await model.signIn()
        XCTAssertEqual(model.errorMessage, LoginError.notSynclet(host: "files.example.test").errorDescription)
        XCTAssertTrue(browser.openedURLs.isEmpty)
    }

    func testDeniedRedirectShowsTheReasonAndExchangesNothing() async {
        Harness.serve(["files.example.test": FakeSynclet(serverId: "srv1")])
        let browser = FakeBrowser { url in
            URL(string: "synclet://oauth?error=access_denied&state=\(FakeBrowser.query(url)["state"] ?? "")")!
        }
        let model = makeModel("files.example.test", browser: browser)
        await model.signIn()
        XCTAssertEqual(model.errorMessage, LoginError.denied("access_denied").errorDescription)
        XCTAssertFalse(MockURLProtocol.requests.contains { $0.path == "/api/auth/app/token" })
        XCTAssertTrue(harness.accounts.entries.isEmpty)
    }

    func testBrowserFailureShowsItsMessage() async {
        Harness.serve(["files.example.test": FakeSynclet(serverId: "srv1")])
        let model = makeModel("files.example.test", browser: FakeBrowser { _ in throw BrowserLoginError.failed("kaputt") })
        await model.signIn()
        XCTAssertEqual(model.errorMessage, "kaputt")
    }

    func testCancelledLoginAddsNoAccountEvenIfTheBrowserCompletes() async {
        Harness.serve(["files.example.test": FakeSynclet(serverId: "srv1")])
        var model: LoginModel!
        // The window is closed while the browser page is open; the user still finishes it.
        let browser = FakeBrowser { url in
            model.cancel()
            return try FakeBrowser.echo(url)
        }
        model = makeModel("files.example.test", browser: browser)
        model.start()
        for _ in 0..<200 where model.isBusy || browser.openedURLs.isEmpty {
            try? await Task.sleep(for: .milliseconds(10))
        }
        XCTAssertEqual(browser.openedURLs.count, 1)
        XCTAssertFalse(model.isBusy)
        XCTAssertNil(model.errorMessage)
        XCTAssertTrue(harness.accounts.entries.isEmpty)
        XCTAssertFalse(MockURLProtocol.requests.contains { $0.path == "/api/sync/v1/devices" })
    }

    // MARK: - Certificate

    private static let certificate = ServerCertificate(fingerprint: String(repeating: "ab", count: 32), validUntil: nil,
                                                       problems: [.selfSigned])

    /// A server whose certificate the system refuses until the user accepted it (the certificate
    /// rules themselves are tested against a real TLS server in SyncletKit).
    private func untrusted(_ input: String, browser: FakeBrowser) -> (LoginModel, () -> Void) {
        let server = FakeSynclet(serverId: "srv1")
        nonisolated(unsafe) var trusted = false
        MockURLProtocol.reset { trusted ? server.respond($0) : .failure(.serverCertificateUntrusted) }
        let model = LoginModel(accounts: harness.accounts, browser: browser, connect: {
            SignInConnection(server: $0, session: MockURLProtocol.session(), refused: Self.certificate)
        })
        model.serverInput = input
        return (model, { trusted = true })
    }

    private func waitForPrompt(_ model: LoginModel) async -> CertificatePrompt? {
        for _ in 0..<3000 where model.certificateConfirmation.prompt == nil { try? await Task.sleep(for: .milliseconds(10)) }
        return model.certificateConfirmation.prompt
    }

    func testUntrustedCertificateAsksAndCancelSendsNothing() async throws {
        let browser = FakeBrowser(redirect: FakeBrowser.echo)
        let (model, _) = untrusted("nas.local:8443", browser: browser)
        model.start()
        let prompt = await waitForPrompt(model)
        XCTAssertEqual(prompt?.host, "nas.local:8443")
        XCTAssertEqual(prompt?.certificate, Self.certificate)
        model.certificateConfirmation.answer(false)
        for _ in 0..<3000 where model.isBusy { try? await Task.sleep(for: .milliseconds(10)) }
        XCTAssertFalse(model.isBusy)
        XCTAssertNil(model.errorMessage)
        XCTAssertTrue(browser.openedURLs.isEmpty)
        XCTAssertEqual(MockURLProtocol.requests.map(\.path), ["/api/health"])
        XCTAssertNil(MockURLProtocol.requests.first?.request.value(forHTTPHeaderField: "Authorization"))
        XCTAssertTrue(harness.accounts.entries.isEmpty)
    }

    func testAcceptedCertificateIsStoredWithTheAccount() async throws {
        let (model, trust) = untrusted("nas.local:8443", browser: FakeBrowser(redirect: FakeBrowser.echo))
        model.start()
        _ = await waitForPrompt(model)
        trust()
        model.certificateConfirmation.answer(true)
        for _ in 0..<3000 where model.isBusy { try? await Task.sleep(for: .milliseconds(10)) }
        XCTAssertNil(model.errorMessage)
        XCTAssertEqual(model.step, .done(title: "jens@nas.local:8443"))
        XCTAssertEqual(harness.accounts.entries.first?.account.pinnedCertificate, Self.certificate.fingerprint)
    }

    func testClosingTheWindowDeclinesTheCertificate() async {
        let browser = FakeBrowser(redirect: FakeBrowser.echo)
        let (model, trust) = untrusted("nas.local", browser: browser)
        model.start()
        _ = await waitForPrompt(model)
        trust()
        model.cancel()
        for _ in 0..<3000 where model.isBusy { try? await Task.sleep(for: .milliseconds(10)) }
        XCTAssertFalse(model.isBusy)
        XCTAssertNil(model.certificateConfirmation.prompt)
        XCTAssertTrue(browser.openedURLs.isEmpty)
    }

    func testPublicNameWithUntrustedCertificateExplainsTheLimit() async {
        let (model, _) = untrusted("files.example.test", browser: FakeBrowser(redirect: FakeBrowser.echo))
        await model.signIn()
        XCTAssertNil(model.certificateConfirmation.prompt)
        XCTAssertEqual(model.errorMessage,
                       CertificateError.notSupported(host: "files.example.test", problems: [.selfSigned]).errorDescription)
    }

    func testTrustedCertificateIsNeitherAskedNorPinned() async {
        Harness.serve(["files.example.test": FakeSynclet(serverId: "srv1")])
        let model = makeModel("files.example.test", browser: FakeBrowser(redirect: FakeBrowser.echo))
        await model.signIn()
        XCTAssertNil(model.errorMessage)
        XCTAssertNotNil(harness.accounts.entries.first)
        XCTAssertNil(harness.accounts.entries.first?.account.pinnedCertificate)
    }

    func testOnlySigningInAgainChangesTheAddressOfAnAccount() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["nas.local": server, "files.example.test": server])
        let stored = try await harness.accounts.add(server: URL(string: "https://nas.local")!, tokens: harness.tokens(server))

        let added = makeModel("files.example.test", browser: FakeBrowser(redirect: FakeBrowser.echo))
        await added.signIn()
        XCTAssertEqual(added.errorMessage, AccountAddressConflict(account: "jens@nas.local").errorDescription)
        XCTAssertEqual(harness.accounts.entries.map(\.title), ["jens@nas.local"])
        XCTAssertEqual(harness.accounts.entries.first?.status, .ok)
        XCTAssertEqual(harness.manager.credentials.token(for: stored.key), "syd_srv1_1")

        let again = LoginModel(accounts: harness.accounts, prefill: stored, session: MockURLProtocol.session(),
                               browser: FakeBrowser(redirect: FakeBrowser.echo))
        again.serverInput = "files.example.test"
        await again.signIn()
        XCTAssertNil(again.errorMessage)
        XCTAssertEqual(harness.accounts.entries.map(\.title), ["jens@files.example.test"])
        XCTAssertEqual(harness.manager.credentials.token(for: stored.key), "syd_srv1_2")
        XCTAssertEqual(harness.domains.removeCalls, [], "changes that are not uploaded stay")
        XCTAssertEqual(harness.resolver.resolvedTransient.last, stored.key16)
    }

    func testHTTPToAnotherDeviceIsRefused() async {
        MockURLProtocol.reset { _ in .html(200) }
        let model = makeModel("http://192.168.1.10:3000", browser: FakeBrowser(redirect: FakeBrowser.echo))
        await model.signIn()
        XCTAssertEqual(model.errorMessage, ServerURLError.httpNotAllowed.errorDescription)
        XCTAssertTrue(MockURLProtocol.requests.isEmpty)
    }

    func testSameOrigin() {
        let base = URL(string: "https://files.example.test")!
        XCTAssertTrue(LoginModel.sameOrigin(URL(string: "https://files.example.test:443/api/health")!, base))
        XCTAssertFalse(LoginModel.sameOrigin(URL(string: "https://evil.example.test/api/health")!, base))
        XCTAssertFalse(LoginModel.sameOrigin(URL(string: "http://files.example.test/api/health")!, base))
    }

    func testPrefillForSigningInAgain() {
        let account = StoredAccount(key: "srv1:u1", serverURL: URL(string: "http://localhost:18140")!, userId: "u1",
                                    username: "jens", displayName: "Jens", spaces: [.personal()])
        let model = LoginModel(accounts: harness.accounts, prefill: account, session: MockURLProtocol.session(),
                               browser: FakeBrowser(redirect: FakeBrowser.echo))
        XCTAssertEqual(model.serverInput, "http://localhost:18140")
        XCTAssertNotNil(model.notice)
        XCTAssertEqual(LoginModel.input(for: URL(string: "https://files.example.test")!), "files.example.test")
        // An http account of an earlier version signs in again with https.
        XCTAssertEqual(LoginModel.input(for: URL(string: "http://192.168.1.10:3000")!), "192.168.1.10:3000")
    }
}
