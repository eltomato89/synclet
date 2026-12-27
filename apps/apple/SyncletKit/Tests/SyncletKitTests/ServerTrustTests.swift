import FileProvider
import XCTest
@testable import SyncletKit

/// The certificate rules against a real local TLS server with certificates made on the spot.
@MainActor
final class ServerTrustTests: XCTestCase {
    private var directory: URL!
    private var accounts: AccountStore!
    private var servers: [TLSServer] = []
    private let key = "srv1:u1"

    override func setUp() async throws {
        directory = Fixtures.tempDirectory()
        accounts = AccountStore(directory: directory.appending(path: "group"))
    }

    override func tearDown() async throws {
        servers.forEach { $0.stop() }
        servers = []
        try? FileManager.default.removeItem(at: directory)
    }

    // MARK: Helpers

    private func certificate(names: [String] = ["IP:127.0.0.1", "DNS:localhost"], expired: Bool = false) throws -> TestCertificate {
        try .selfSigned(in: directory, names: names, expired: expired)
    }

    private func start(_ certificate: TestCertificate, port: Int = 0,
                       responses: [String: TLSServer.Response] = [:]) throws -> TLSServer {
        let server = try TLSServer(certificate, port: port, responses: responses, in: directory)
        servers.append(server)
        return server
    }

    private static func hex(_ certificate: TestCertificate) -> String {
        certificate.fingerprint.replacingOccurrences(of: ":", with: "").lowercased()
    }

    @discardableResult
    private func store(_ url: URL, key: String? = nil, pin: TestCertificate? = nil) throws -> StoredAccount {
        try accounts.upsert(StoredAccount(key: key ?? self.key, serverURL: url, userId: "u1", username: "jens", displayName: "Jens",
                                          spaces: [Fixtures.personal], pinnedCertificate: pin.map(Self.hex)))
    }

    private func client(key: String? = nil) throws -> SyncAPIClient {
        let key = key ?? self.key
        return SyncAPIClient(baseURL: try XCTUnwrap(accounts.account(key: key)).serverURL, token: "syd_secret",
                             session: AccountSessions.session(for: key, in: accounts))
    }

    private static let account = ["GET /api/sync/v1/account": TLSServer.Response(body: Fixtures.accountJSON())]

    private func assertRefused(_ what: String, file: StaticString = #filePath, line: UInt = #line,
                               _ operation: () async throws -> Void) async {
        do {
            try await operation()
            XCTFail("\(what): accepted", file: file, line: line)
        } catch let error as SyncAPIError {
            XCTAssertTrue(error.isCertificateFailure, "\(what): \(error)", file: file, line: line)
            XCTAssertTrue(error.isTransient, "\(what): must not count as a final failure", file: file, line: line)
        } catch {
            XCTFail("\(what): \(error)", file: file, line: line)
        }
    }

    private func firstSignal(_ session: URLSession, _ url: URL) async throws -> StreamSignal? {
        let stream = EventStream(url: EventStream.url(origin: url), token: { "syd_secret" }, session: session)
        for try await signal in stream.events() { return signal }
        return nil
    }

    // MARK: Refused by default, accepted when pinned

    func testSelfSignedIsRefusedOnEveryPathAndNothingIsSent() async throws {
        let server = try start(try certificate(), responses: Self.account)
        try store(server.url())
        let api = try client()
        let file = Fixtures.tempFile("x")
        await assertRefused("account") { _ = try await api.account() }
        await assertRefused("thumbnail") { _ = try await api.thumbnail(itemID: "f_1") }
        await assertRefused("download") {
            _ = try await RangeDownloader(api: api, maxAttempts: 1).download(itemID: "f_1", to: self.directory.appending(path: "out"))
        }
        await assertRefused("upload") {
            _ = try await api.replaceContent(itemID: "f_1", from: file, ifMatch: "v1")
        }
        await assertRefused("login") {
            _ = try await AuthAPI(session: api.session).exchangeCode(server: server.url(), code: "c", verifier: "v")
        }
        let signal = try await firstSignal(AccountSessions.session(for: key, in: accounts, .events), server.url())
        XCTAssertEqual(signal, .disconnected(reason: .network(.serverCertificateUntrusted)))
        XCTAssertEqual(server.requests.count, 0, "no request may reach a server with an untrusted certificate")
        XCTAssertTrue(CertificateSignal.isPending(accounts: accounts, key: key))
        XCTAssertNotNil(accounts.account(key: key))
    }

    func testPinnedCertificateIsAcceptedOnEveryPath() async throws {
        let certificate = try certificate()
        let server = try start(certificate, responses: [
            "GET /api/sync/v1/account": .init(body: Fixtures.accountJSON()),
            "GET /api/sync/v1/items/f_1/content": .init(body: "content", headers: ["ETag": "\"v1\""]),
            "PUT /api/sync/v1/items/f_1/content": .init(body: Fixtures.itemJSON(id: "f_1")),
            "POST /api/auth/app/token": .init(body: #"{"accessToken":"a","refreshToken":"r"}"#),
            "GET /api/sync/v1/events": .init(status: 404),
        ])
        try store(server.url(), pin: certificate)
        let api = try client()
        let account = try await api.account()
        XCTAssertEqual(account.userId, "u1")
        let target = directory.appending(path: "out")
        _ = try await RangeDownloader(api: api, maxAttempts: 1).download(itemID: "f_1", to: target)
        XCTAssertEqual(try String(contentsOf: target, encoding: .utf8), "content")
        _ = try await api.replaceContent(itemID: "f_1", from: Fixtures.tempFile("x"), ifMatch: "v1")
        _ = try? await AuthAPI(session: api.session).exchangeCode(server: server.url(), code: "c", verifier: "v")
        let signal = try await firstSignal(AccountSessions.session(for: key, in: accounts, .events), server.url())
        XCTAssertEqual(signal, .disconnected(reason: .unavailable(status: 404)))
        XCTAssertEqual(server.requests.map(\.path), [
            "/api/sync/v1/account", "/api/sync/v1/items/f_1/content", "/api/sync/v1/items/f_1/content",
            "/api/auth/app/token", "/api/sync/v1/events"])
        XCTAssertFalse(CertificateSignal.isPending(accounts: accounts, key: key))
    }

    // MARK: Exactly this certificate, host and port

    func testAnotherCertificateOnTheSameHostIsRefusedAndKeepsTheAccount() async throws {
        let first = try certificate()
        let server = try start(first, responses: Self.account)
        try store(server.url(), pin: first)
        _ = try await client().account()
        let before = accounts.account(key: key)
        server.stop()

        let second = try start(try certificate(), port: server.port, responses: Self.account)
        await assertRefused("changed certificate") { _ = try await self.client().account() }
        XCTAssertEqual(second.requests.count, 0)
        XCTAssertEqual(accounts.account(key: key), before, "account and pin stay as they are")
        XCTAssertTrue(CertificateSignal.isPending(accounts: accounts, key: key))
        second.stop()

        // The accepted certificate is back: everything goes on by itself.
        _ = try start(first, port: server.port, responses: Self.account)
        _ = try await client().account()
        XCTAssertFalse(CertificateSignal.isPending(accounts: accounts, key: key))
    }

    func testPinCountsForItsHostAndPortOnly() async throws {
        let certificate = try certificate()
        let server = try start(certificate), other = try start(certificate)
        try store(server.url(), pin: certificate)
        let session = AccountSessions.session(for: key, in: accounts)
        await assertRefused("other port") { _ = try await SyncAPIClient(baseURL: other.url(), token: "t", session: session).account() }
        await assertRefused("other host") {
            _ = try await SyncAPIClient(baseURL: server.url("localhost"), token: "t", session: session).account()
        }
        XCTAssertEqual(server.requests.count, 0)
        XCTAssertEqual(other.requests.count, 0)
        XCTAssertFalse(CertificateSignal.isPending(accounts: accounts, key: key), "another server's certificate is not the account's problem")
    }

    func testPinOfOneAccountDoesNotHelpAnother() async throws {
        let certificate = try certificate()
        let server = try start(certificate, responses: Self.account)
        try store(server.url(), pin: certificate)
        try store(server.url(), key: "srv1:u2")
        _ = try await client().account()
        await assertRefused("unpinned account") { _ = try await self.client(key: "srv1:u2").account() }
        // Neither a fresh sign-in: it asks, although this process has an open, accepted connection.
        let refused = try await SignInConnection(server: server.url()).check()
        XCTAssertEqual(refused?.fingerprint, Self.hex(certificate))
        XCTAssertEqual(server.requests.count, 1)
    }

    func testRedirectToAnotherServerGetsNormalValidation() async throws {
        let certificate = try certificate()
        let target = try start(certificate, responses: Self.account)
        let server = try start(certificate, responses: [
            "GET /api/sync/v1/account": .init(status: 307, headers: ["Location": "https://127.0.0.1:\(target.port)/api/sync/v1/account"]),
            "GET /api/sync/v1/devices": .init(status: 307, headers: ["Location": "http://127.0.0.1:\(target.port)/api/sync/v1/devices"]),
        ])
        try store(server.url(), pin: certificate)
        let api = try client()
        await assertRefused("redirect") { _ = try await api.account() }
        do {
            _ = try await api.devices()
            XCTFail("followed a redirect to http")
        } catch SyncAPIError.http(let status, _, _) {
            XCTAssertEqual(status, 307)
        }
        XCTAssertEqual(target.requests.count, 0)
        XCTAssertEqual(server.requests.count, 2)
    }

    func testRedirectRules() throws {
        let from = URL(string: "https://files.example.test/a")!
        func redirect(_ url: String) -> URLRequest? {
            var request = URLRequest(url: URL(string: url)!)
            request.setValue("Bearer t", forHTTPHeaderField: "Authorization")
            return ServerTrust.redirect(from: from, to: request)
        }
        XCTAssertEqual(redirect("https://files.example.test:443/b")?.value(forHTTPHeaderField: "Authorization"), "Bearer t")
        let other = try XCTUnwrap(redirect("https://cdn.example.test/b"))
        XCTAssertNil(other.value(forHTTPHeaderField: "Authorization"))
        XCTAssertNil(redirect("http://files.example.test/b"))
    }

    // MARK: Sign-in dialog

    func testSignInAsksOnceAndSendsNoCredentialsBefore() async throws {
        let certificate = try certificate()
        let server = try start(certificate)
        let declined = SignInConnection(server: server.url())
        do {
            try await declined.establish(isSignIn: true) { _ in false }
            XCTFail("must not go on")
        } catch CertificateError.declined {}
        XCTAssertNil(declined.pin)
        XCTAssertEqual(server.requests.count, 0)

        var prompts: [CertificatePrompt] = []
        let connection = SignInConnection(server: server.url())
        try await connection.establish(isSignIn: true) { prompt in
            prompts.append(prompt)
            XCTAssertEqual(server.requests.count, 0)
            return true
        }
        XCTAssertEqual(prompts.count, 1)
        XCTAssertEqual(prompts.first?.host, "127.0.0.1:\(server.port)")
        XCTAssertEqual(ServerCertificate.grouped(prompts.first?.certificate.fingerprint ?? ""), certificate.fingerprint)
        XCTAssertEqual(prompts.first?.certificate.problems, [.selfSigned])
        let validUntil = try XCTUnwrap(prompts.first?.certificate.validUntil)
        XCTAssertEqual(validUntil.timeIntervalSinceNow, 90 * 86_400, accuracy: 86_400)
        XCTAssertEqual(connection.pin?.fingerprint, Self.hex(certificate))
        XCTAssertEqual(server.requests.map(\.path), ["/api/health"])
        XCTAssertNil(server.requests.first?.authorization)
        XCTAssertNil(server.requests.first?.headers["cookie"])
    }

    func testExpiredAndWrongNameAreExplained() async throws {
        let expired = try start(try certificate(expired: true))
        let first = try await SignInConnection(server: expired.url()).check()
        XCTAssertEqual(first?.problems, [.selfSigned, .expired])
        XCTAssertLessThan(try XCTUnwrap(first?.validUntil), Date())
        let wrongName = try start(try certificate(names: ["DNS:other.example.test"]))
        let second = try await SignInConnection(server: wrongName.url()).check()
        XCTAssertEqual(second?.problems, [.selfSigned, .wrongName])
        // Exactly the accepted certificate counts, also with these problems.
        for server in [expired, wrongName] {
            let connection = SignInConnection(server: server.url())
            try await connection.establish(isSignIn: true) { _ in true }
            XCTAssertEqual(server.requests.count, 1)
        }
    }

    func testCertificateSwappedWhileTheDialogIsOpenIsRefused() async throws {
        let server = try start(try certificate())
        let replacement = try certificate()
        let connection = SignInConnection(server: server.url())
        do {
            try await connection.establish(isSignIn: true) { _ in
                server.stop()
                _ = try? self.start(replacement, port: server.port)
                return true
            }
            XCTFail("accepted another certificate")
        } catch CertificateError.changedMeanwhile {}
        XCTAssertEqual(servers.last?.requests.count, 0)
        XCTAssertNotEqual(connection.pin?.fingerprint, Self.hex(replacement))
    }

    /// "Certificate has changed": the server changes it once more while the dialog is open.
    func testCertificateSwappedDuringTheCheckOfAnAccountIsNotStored() async throws {
        let old = try certificate(), shown = try certificate(), newer = try certificate()
        let server = try start(shown)
        try store(server.url(), pin: old)
        let manager = AccountManager(credentials: CredentialStore(storage: InMemorySecureStorage()), accounts: accounts, domains: MockDomains())
        var prompts: [CertificatePrompt] = []
        do {
            try await manager.checkCertificate(key: key) { prompt in
                prompts.append(prompt)
                server.stop()
                _ = try? self.start(newer, port: server.port)
                // Another connection of the account meets the newer certificate meanwhile.
                _ = try? await self.client().account()
                return true
            }
            XCTFail("accepted another certificate")
        } catch CertificateError.changedMeanwhile {}
        XCTAssertEqual(prompts.map(\.certificate.fingerprint), [Self.hex(shown)])
        XCTAssertEqual(accounts.account(key: key)?.pinnedCertificate, Self.hex(old))
        XCTAssertTrue(CertificateSignal.isPending(accounts: accounts, key: key))
        XCTAssertEqual(servers.last?.requests.count, 0)
    }

    func testAnOpenQuestionIsNotReplacedAndAnswersCountOnlyForWhatWasShown() async {
        let confirmation = CertificateConfirmation()
        func prompt(_ fingerprint: String) -> CertificatePrompt {
            CertificatePrompt(host: "nas", certificate: ServerCertificate(fingerprint: fingerprint, validUntil: nil, problems: [.selfSigned]))
        }
        let first = prompt("ab"), newer = prompt("cd")
        async let answer = confirmation.ask(first)
        while confirmation.prompt == nil { await Task.yield() }
        let second = await confirmation.ask(newer)
        XCTAssertFalse(second)
        XCTAssertEqual(confirmation.prompt, first)
        confirmation.answer(true, to: newer)
        XCTAssertEqual(confirmation.prompt, first, "still open")
        confirmation.answer(true, to: first)
        let accepted = await answer
        XCTAssertTrue(accepted)
    }

    func testUnreachableServerIsNoCertificateQuestion() async {
        do {
            _ = try await SignInConnection(server: URL(string: "https://127.0.0.1:1")!).check()
            XCTFail("nothing listens there")
        } catch let error as SyncAPIError {
            XCTAssertFalse(error.isCertificateFailure)
        } catch {
            XCTFail("\(error)")
        }
    }

    func testSigningInAgainWithTheAcceptedCertificateDoesNotAsk() async throws {
        let certificate = try certificate()
        let server = try start(certificate)
        let connection = SignInConnection(server: server.url())
        try await connection.establish(previousFingerprint: Self.hex(certificate), isSignIn: true) { _ in
            XCTFail("asked about an unchanged certificate")
            return false
        }
        XCTAssertEqual(connection.pin?.fingerprint, Self.hex(certificate))
        XCTAssertEqual(server.requests.map(\.path), ["/api/health"])
    }

    // MARK: Accounts

    func testFileProviderUsesTheAccountsPin() async throws {
        let certificate = try certificate()
        let server = try start(certificate, responses: Self.account)
        let stored = try store(server.url())
        let storage = InMemorySecureStorage()
        storage.write("syd_secret", account: key)
        let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier(stored.key16), displayName: "x")
        let provider = SyncletReplicatedExtension.makeContextProvider(domain: domain, accounts: accounts,
                                                                     credentials: CredentialStore(storage: storage))
        let client = try XCTUnwrap(try provider()).client
        await assertRefused("extension") { _ = try await client.account() }
        XCTAssertEqual(server.requests.count, 0)
        XCTAssertTrue(CertificateSignal.isPending(accounts: accounts, key: key), "the app learns about it")

        // Accepted in the app: the running extension goes on without a restart.
        try store(server.url(), pin: certificate)
        _ = try await client.account()
        XCTAssertEqual(server.requests.map(\.authorization), ["Bearer syd_secret"])
        XCTAssertFalse(CertificateSignal.isPending(accounts: accounts, key: key))
    }

    /// Signing in again at another address: each token goes only to its own server, each with its own certificate.
    func testPreviousTokenGoesOnlyToThePreviousServer() async throws {
        let old = try certificate(), new = try certificate()
        let previous = try start(old, responses: ["DELETE /api/sync/v1/devices/current": .init(status: 204)])
        let server = try start(new, responses: [
            "POST /api/sync/v1/devices": .init(status: 201, body: Fixtures.registrationJSON()),
            "GET /api/sync/v1/account": .init(body: Fixtures.accountJSON()),
        ])
        try store(previous.url(), pin: old)
        let credentials = CredentialStore(storage: InMemorySecureStorage())
        try credentials.save(token: "syd_previous", for: key)
        let manager = AccountManager(credentials: credentials, accounts: accounts, domains: MockDomains(),
                                     deviceName: "Mac", installationID: { nil })
        try await manager.add(server: server.url(), tokens: AppTokens(
            accessToken: "access", refreshToken: "refresh", user: PublicUser(id: "u1", username: "jens", displayName: "Jens")),
                              pin: PinnedCertificate(server: server.url(), fingerprint: Self.hex(new)), signInAgainKey: key)
        XCTAssertEqual(accounts.account(key: key)?.serverURL, server.url())
        XCTAssertEqual(accounts.account(key: key)?.pinnedCertificate, Self.hex(new))
        XCTAssertEqual(previous.requests.map(\.authorization), ["Bearer syd_previous"])
        XCTAssertFalse(server.requests.contains { $0.authorization == "Bearer syd_previous" })
    }

    func testSignInStoresThePinAndAChangeIsAcceptedOnlyByTheUser() async throws {
        let responses: [String: TLSServer.Response] = [
            "POST /api/sync/v1/devices": .init(status: 201, body: Fixtures.registrationJSON()),
            "GET /api/sync/v1/account": .init(body: Fixtures.accountJSON()),
        ]
        let certificate = try certificate()
        let server = try start(certificate, responses: responses)
        let manager = AccountManager(credentials: CredentialStore(storage: InMemorySecureStorage()), accounts: accounts,
                                     domains: MockDomains(), deviceName: "Mac", installationID: { nil })
        let connection = SignInConnection(server: server.url())
        try await connection.establish(isSignIn: true) { _ in true }
        let stored = try await manager.add(server: server.url(), tokens: AppTokens(
            accessToken: "access", refreshToken: "refresh", user: PublicUser(id: "u1", username: "jens", displayName: "Jens")),
                                           pin: connection.pin)
        XCTAssertEqual(stored.pinnedCertificate, Self.hex(certificate))
        XCTAssertEqual(accounts.account(key: key)?.pin, connection.pin)
        let api = try XCTUnwrap(manager.client(for: key))
        _ = try await api.account()
        server.stop()

        let replacement = try self.certificate()
        let second = try start(replacement, port: server.port, responses: responses)
        await assertRefused("new certificate") { _ = try await api.account() }
        do {
            try await manager.checkCertificate(key: key) { _ in false }
            XCTFail("declined")
        } catch CertificateError.declined {}
        XCTAssertEqual(accounts.account(key: key)?.pinnedCertificate, Self.hex(certificate))
        XCTAssertTrue(CertificateSignal.isPending(accounts: accounts, key: key))
        XCTAssertEqual(second.requests.count, 0)

        var prompt: CertificatePrompt?
        try await manager.checkCertificate(key: key) { prompt = $0; return true }
        XCTAssertEqual(prompt?.previousFingerprint, Self.hex(certificate))
        XCTAssertEqual(prompt?.certificate.fingerprint, Self.hex(replacement))
        XCTAssertEqual(accounts.account(key: key)?.pinnedCertificate, Self.hex(replacement))
        XCTAssertFalse(CertificateSignal.isPending(accounts: accounts, key: key))
        XCTAssertNil(second.requests.first?.authorization, "the check carries no token")
        _ = try await api.account()
        // Nothing to ask any more.
        try await manager.checkCertificate(key: key) { _ in XCTFail("asked again"); return false }
    }

    func testUpdatingSpacesKeepsThePin() throws {
        let certificate = try certificate()
        try store(URL(string: "https://127.0.0.1:8443")!, pin: certificate)
        let manager = AccountManager(credentials: CredentialStore(storage: InMemorySecureStorage()), accounts: accounts, domains: MockDomains())
        XCTAssertTrue(try manager.updateSpaces(key: key, spaces: []))
        XCTAssertFalse(try manager.updateSpaces(key: key, spaces: []))
        XCTAssertEqual(accounts.account(key: key)?.pinnedCertificate, Self.hex(certificate))
    }

    // MARK: Uploads

    func testUploadWaitsWhileTheCertificateIsRefusedAndContinuesOnceAccepted() async throws {
        let certificate = try certificate()
        let server = try start(certificate, responses: [
            "POST /api/sync/v1/items/upload": .init(status: 201, body: Fixtures.itemJSON(id: "f_1", parentId: "d_1", name: "a.txt")),
            // The first attempt may have been published as far as the queue knows: it looks first.
            "GET /api/sync/v1/items/d_1/children": .init(body: #"{"items":[],"nextPageToken":null,"cursor":"1"}"#),
        ])
        try store(server.url())
        let credentials = CredentialStore(storage: InMemorySecureStorage())
        try credentials.save(token: "syd_secret", for: key)
        let clock = PushedClock()
        let queue = UploadQueue(directory: directory.appending(path: "uploads"), now: { clock.now })
        let uploader = BackgroundUploader(identifier: "test", queue: queue, appGroup: nil, accounts: accounts, credentials: credentials,
                                          sessionConfiguration: .ephemeral, now: { clock.now })
        defer { uploader.invalidate() }
        let entry = try queue.enqueue(source: Fixtures.tempFile("hello"), name: "a.txt", accountKey: key, parentId: "d_1", parentName: "Docs")
        for _ in 0..<(BackgroundUploader.maxAttempts + 2) {
            await uploader.pump()
            await wait { uploader.isIdle && queue.entry(id: entry.id)?.status != .uploading }
            clock.advance(BackgroundUploader.maxBackoff + 1)
        }
        XCTAssertEqual(queue.entry(id: entry.id)?.status, .waiting)
        XCTAssertTrue(FileManager.default.fileExists(atPath: queue.fileURL(for: entry.id).path))
        XCTAssertEqual(server.requests.count, 0)
        XCTAssertTrue(CertificateSignal.isPending(accounts: accounts, key: key))

        try store(server.url(), pin: certificate)
        await uploader.pump()
        await wait { queue.entry(id: entry.id)?.status == .done }
        XCTAssertEqual(server.requests.last?.authorization, "Bearer syd_secret")
        XCTAssertFalse(CertificateSignal.isPending(accounts: accounts, key: key))
    }

    private func wait(_ condition: () -> Bool) async {
        for _ in 0..<1000 where !condition() { try? await Task.sleep(for: .milliseconds(10)) }
        XCTAssertTrue(condition())
    }

    // MARK: Values

    func testPinnedCertificateNeedsHTTPSAndAFingerprint() {
        let fingerprint = String(repeating: "ab", count: 32)
        XCTAssertNotNil(PinnedCertificate(server: URL(string: "https://nas.local")!, fingerprint: fingerprint))
        XCTAssertEqual(PinnedCertificate(server: URL(string: "https://nas.local")!, fingerprint: fingerprint)?.port, 443)
        XCTAssertNil(PinnedCertificate(server: URL(string: "http://nas.local")!, fingerprint: fingerprint))
        XCTAssertNil(PinnedCertificate(server: URL(string: "https://nas.local")!, fingerprint: nil))
        XCTAssertNil(PinnedCertificate(server: URL(string: "https://nas.local")!, fingerprint: ""))
        XCTAssertNil(PinnedCertificate(server: URL(string: "https://nas.local")!, fingerprint: "abcd"))
    }

    func testWhereTheSystemAllowsPinning() {
        for host in ["localhost", "nas", "nas.local", "127.0.0.1", "10.0.0.5", "192.168.1.10", "172.16.0.1", "[fd00::1]", "::1"] {
            XCTAssertTrue(ServerURL.mayAcceptCertificate(host: host), host)
        }
        for host in ["files.example.com", "nas.fritz.box", "192.168.1.10.nip.io", "8.8.8.8", "172.32.0.1", ""] {
            XCTAssertFalse(ServerURL.mayAcceptCertificate(host: host), host)
        }
    }

    func testConfirmationAnswersOnce() async {
        let confirmation = CertificateConfirmation()
        let prompt = CertificatePrompt(host: "nas", certificate: ServerCertificate(fingerprint: "ab", validUntil: nil, problems: [.selfSigned]))
        async let first = confirmation.ask(prompt)
        while confirmation.prompt == nil { await Task.yield() }
        confirmation.answer(false)
        confirmation.answer(true)
        let accepted = await first
        XCTAssertFalse(accepted)
        XCTAssertNil(confirmation.prompt)
    }

    func testTextsInBothLanguages() {
        let en = TestBundles.lproj("en"), de = TestBundles.lproj("de")
        for key in ["error.certificate", "error.httpNotAllowed", "certificate.title", "certificate.changed", "certificate.compare",
                    "certificate.accept", "certificate.notSupported"] {
            let texts = [en, de].map { $0.localizedString(forKey: key, value: "missing", table: nil) }
            XCTAssertFalse(texts.contains("missing"), key)
            XCTAssertNotEqual(texts[0], texts[1], key)
        }
    }
}

private final class PushedClock: @unchecked Sendable {
    private let lock = NSLock()
    private var value = Date()
    var now: Date { lock.withLock { value } }
    func advance(_ seconds: TimeInterval) { lock.withLock { value += seconds } }
}
