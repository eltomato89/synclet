import FileProvider
import Foundation
import SyncletKit
@testable import Synclet

/// Recorded request (body from `httpBody` or `httpBodyStream`).
struct RecordedRequest {
    let request: URLRequest
    let body: Data

    var method: String { request.httpMethod ?? "" }
    var path: String { request.url?.path(percentEncoded: false) ?? "" }
    var host: String { request.url?.host() ?? "" }
    var json: [String: Any]? { try? JSONSerialization.jsonObject(with: body) as? [String: Any] }
}

struct MockResponse {
    var status: Int
    var body: Data
    var contentType: String
    /// Extra response headers (`ETag` …).
    var headers: [String: String] = [:]
    /// Fails the request with this transport error instead of answering.
    var failure: URLError.Code?

    /// A transport failure (no HTTP response).
    static func failure(_ code: URLError.Code) -> MockResponse {
        MockResponse(status: 0, body: Data(), contentType: "", failure: code)
    }

    static func data(_ status: Int, _ body: Data, contentType: String = "application/octet-stream",
                     headers: [String: String] = [:]) -> MockResponse {
        MockResponse(status: status, body: body, contentType: contentType, headers: headers)
    }

    static func json(_ status: Int, _ text: String) -> MockResponse {
        MockResponse(status: status, body: Data(text.utf8), contentType: "application/json")
    }

    static func html(_ status: Int, _ text: String = "<html><body>hello</body></html>") -> MockResponse {
        MockResponse(status: status, body: Data(text.utf8), contentType: "text/html")
    }

    static func empty(_ status: Int = 204) -> MockResponse {
        MockResponse(status: status, body: Data(), contentType: "text/plain")
    }
}

/// `URLProtocol` stub: answers through a handler and records every request.
final class MockURLProtocol: URLProtocol, @unchecked Sendable {
    nonisolated(unsafe) private static var handler: ((RecordedRequest) -> MockResponse)?
    nonisolated(unsafe) private static var recorded: [RecordedRequest] = []
    private static let lock = NSLock()

    static func reset(_ handler: @escaping (RecordedRequest) -> MockResponse) {
        lock.withLock {
            self.handler = handler
            recorded = []
        }
    }

    static var requests: [RecordedRequest] { lock.withLock { recorded } }

    static func session() -> URLSession {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [MockURLProtocol.self]
        return URLSession(configuration: configuration)
    }

    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        var body = request.httpBody ?? Data()
        if body.isEmpty, let stream = request.httpBodyStream {
            stream.open()
            var buffer = [UInt8](repeating: 0, count: 4096)
            while stream.hasBytesAvailable {
                let count = stream.read(&buffer, maxLength: buffer.count)
                if count <= 0 { break }
                body.append(buffer, count: count)
            }
            stream.close()
        }
        let recordedRequest = RecordedRequest(request: request, body: body)
        let handler = Self.lock.withLock { () -> ((RecordedRequest) -> MockResponse)? in
            Self.recorded.append(recordedRequest)
            return Self.handler
        }
        guard let handler else {
            client?.urlProtocol(self, didFailWithError: URLError(.cannotConnectToHost))
            return
        }
        let mock = handler(recordedRequest)
        if let failure = mock.failure {
            client?.urlProtocol(self, didFailWithError: URLError(failure))
            return
        }
        let headers = mock.headers.merging(["Content-Type": mock.contentType]) { current, _ in current }
        let response = HTTPURLResponse(url: request.url!, statusCode: mock.status, httpVersion: "HTTP/1.1",
                                       headerFields: headers)!
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: mock.body)
        client?.urlProtocolDidFinishLoading(self)
    }

    override func stopLoading() {}
}

/// A fake Synclet server: one per host, with its own server id. Device tokens count up, so a
/// second login yields a different token.
final class FakeSynclet: @unchecked Sendable {
    let serverId: String
    let userId: String
    let username: String
    private(set) var issuedTokens = 0
    private let lock = NSLock()

    init(serverId: String, userId: String = "u1", username: String = "jens") {
        self.serverId = serverId
        self.userId = userId
        self.username = username
    }

    var accountJSON: String {
        """
        {"userId":"\(userId)","email":null,"displayName":"Jens","organizationId":"\(serverId):\(userId)",
         "organizationName":"Synclet","slug":"\(username)","canWrite":true,
         "spaces":[{"id":"personal","kind":"personal","name":"Meine Dateien","rootId":"root","canWrite":true}],
         "quotaBytes":0,"usedBytes":0,"maxUploadBytes":10737418240,"cursor":"7"}
        """
    }

    func respond(_ request: RecordedRequest) -> MockResponse {
        switch (request.method, request.path) {
        case ("GET", "/api/health"):
            return .json(200, #"{"ok":true}"#)
        case ("GET", "/api/sync/v1/capabilities"):
            return .json(401, #"{"statusCode":401,"message":"unauthorized","code":"unauthorized"}"#)
        case ("POST", "/api/auth/app/token"):
            return .json(200, """
                {"accessToken":"jwt-\(serverId)","refreshToken":"refresh-\(serverId)",
                 "user":{"id":"\(userId)","username":"\(username)","displayName":"Jens","email":null,"role":"admin"}}
                """)
        case ("POST", "/api/sync/v1/devices"):
            let token = lock.withLock { () -> String in
                issuedTokens += 1
                return "syd_\(serverId)_\(issuedTokens)"
            }
            return .json(201, """
                {"device":{"id":"dev-\(issuedTokens)","name":"Test iPhone","platform":"ios","appVersion":"0.1.0",
                           "createdAt":"2026-10-15T10:00:00.000Z","lastSeenAt":null},
                 "token":"\(token)","account":\(accountJSON)}
                """)
        case ("GET", "/api/sync/v1/account"):
            return .json(200, accountJSON)
        case ("POST", "/api/auth/logout"), ("DELETE", "/api/sync/v1/devices/current"):
            return .empty()
        default:
            return .json(404, #"{"statusCode":404,"message":"not found","code":"not_found"}"#)
        }
    }
}

/// Records domain changes and signals instead of touching the system.
final class FakeDomains: FileProviderDomainControlling, @unchecked Sendable {
    private let lock = NSLock()
    private var identifiers: [String] = []
    private var adds: [(identifier: String, displayName: String)] = []
    private var removes: [String] = []
    private var signals: [(domain: String, container: NSFileProviderItemIdentifier)] = []

    var current: [String] { lock.withLock { identifiers } }
    var addCalls: [(identifier: String, displayName: String)] { lock.withLock { adds } }
    var removeCalls: [String] { lock.withLock { removes } }
    var signalled: [(domain: String, container: NSFileProviderItemIdentifier)] { lock.withLock { signals } }

    func addDomain(identifier: String, displayName: String) async throws {
        lock.withLock {
            adds.append((identifier, displayName))
            identifiers.append(identifier)
        }
    }

    var failRemove = false

    func removeDomain(identifier: String, _ removal: DomainRemoval) async throws -> URL? {
        if failRemove { throw CocoaError(.fileWriteUnknown) }
        lock.withLock {
            removes.append(identifier)
            identifiers.removeAll { $0 == identifier }
        }
        return nil
    }

    func domainIdentifiers() async throws -> [String] { current }

    func signalEnumerator(domainIdentifier: String, container: NSFileProviderItemIdentifier) async {
        lock.withLock { signals.append((domainIdentifier, container)) }
    }
}

/// Records which domains had their throttled errors lifted.
final class FakeResolver: FileProviderResolving, @unchecked Sendable {
    private let lock = NSLock()
    private var authentication: [String] = []
    private var transient: [String] = []

    /// Domains whose `.notAuthenticated` throttling was lifted.
    var resolvedAuthentication: [String] { lock.withLock { authentication } }
    var resolvedTransient: [String] { lock.withLock { transient } }

    func resolveAuthentication(domain: NSFileProviderDomain) async {
        lock.withLock { authentication.append(domain.identifier.rawValue) }
    }

    func resolveTransientErrors(domain: NSFileProviderDomain) async {
        lock.withLock { transient.append(domain.identifier.rawValue) }
    }
}

/// Returns a prepared redirect instead of opening a browser.
@MainActor
final class FakeBrowser: WebAuthenticating {
    /// Builds the redirect from the authorize URL (whose `state` it can echo).
    var redirect: (URL) throws -> URL
    private(set) var openedURLs: [URL] = []

    init(redirect: @escaping (URL) throws -> URL) {
        self.redirect = redirect
    }

    func authenticate(url: URL, callbackScheme: String) async throws -> URL {
        openedURLs.append(url)
        return try redirect(url)
    }

    static func query(_ url: URL) -> [String: String] {
        let items = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems ?? []
        return Dictionary(items.map { ($0.name, $0.value ?? "") }, uniquingKeysWith: { $1 })
    }

    /// Echoes the state with a code, like the server's `/app-login`.
    static let echo: (URL) throws -> URL = { url in
        URL(string: "synclet://oauth?code=c0de&state=\(query(url)["state"] ?? "")")!
    }
}

@MainActor
final class CacheClearCounter {
    var count = 0
}

/// A fresh app-group stand-in plus the account machinery wired to fakes (in-memory keychain,
/// private `UserDefaults` suite).
@MainActor
struct Harness {
    let directory: URL
    let storage = InMemorySecureStorage()
    let domains = FakeDomains()
    let resolver = FakeResolver()
    let defaultsSuite = "synclet-tests-\(UUID().uuidString)"
    /// Sign-outs that cleared the opened-file and thumbnail caches.
    let cacheClears = CacheClearCounter()
    let defaults: UserDefaults
    let manager: AccountManager
    let accounts: AccountsModel

    init() {
        directory = FileManager.default.temporaryDirectory.appending(path: "synclet-app-tests-\(UUID().uuidString)")
        try! FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defaults = UserDefaults(suiteName: defaultsSuite)!
        manager = AccountManager(credentials: CredentialStore(storage: storage), accounts: AccountStore(directory: directory),
                                 domains: domains, session: MockURLProtocol.session(), deviceName: "Test iPhone",
                                 installationID: { "installation" })
        let cacheClears = cacheClears
        accounts = AccountsModel(manager: manager, resolver: resolver, defaults: defaults,
                                 clearCaches: { @MainActor in cacheClears.count += 1 })
    }

    /// Another model over the same store and defaults (an app relaunch).
    func relaunch() -> AccountsModel {
        let cacheClears = cacheClears
        return AccountsModel(manager: manager, resolver: resolver, defaults: defaults,
                             clearCaches: { @MainActor in cacheClears.count += 1 })
    }

    func cleanUp() {
        try? FileManager.default.removeItem(at: directory)
        UserDefaults().removePersistentDomain(forName: defaultsSuite)
    }

    /// Routes each host to its fake server.
    static func serve(_ servers: [String: FakeSynclet]) {
        MockURLProtocol.reset { request in
            guard let server = servers[request.host] else { return .html(404) }
            return server.respond(request)
        }
    }

    func tokens(_ server: FakeSynclet) -> AppTokens {
        AppTokens(accessToken: "jwt-\(server.serverId)", refreshToken: "refresh-\(server.serverId)",
                  user: PublicUser(id: server.userId, username: server.username, displayName: "Jens", email: nil, role: "admin"))
    }
}

/// Polls `condition` until it holds or `timeout` passes.
@MainActor
func eventually(timeout: Duration = .seconds(3), _ condition: () -> Bool) async -> Bool {
    let deadline = ContinuousClock.now + timeout
    while ContinuousClock.now < deadline {
        if condition() { return true }
        try? await Task.sleep(for: .milliseconds(10))
    }
    return condition()
}

// MARK: - Browser

/// Builds `SyncItem`s for the browser tests.
enum Items {
    static func file(_ name: String, id: String? = nil, parent: String = "root", size: Int64 = 3,
                     version: Int = 1, etag: String? = nil, modified: String = "2026-10-01T10:00:00.000Z",
                     thumbnail: Bool = false) -> SyncItem {
        let id = id ?? "f-\(name)"
        return SyncItem(id: id, parentId: parent, type: .file, kind: .file, name: name, size: size,
                        mime: "text/plain", version: version, etag: etag ?? "e-\(id)-\(version)",
                        contentEtag: "v\(version)", createdAt: modified, modifiedAt: modified, documentId: id,
                        capabilities: SyncCapabilities(read: true, write: true, rename: true, move: true, delete: true),
                        preview: SyncPreview(kind: "image", thumbnail: thumbnail))
    }

    static func folder(_ name: String, id: String? = nil, parent: String = "root",
                       modified: String = "2026-10-01T10:00:00.000Z") -> SyncItem {
        let id = id ?? "d-\(name)"
        return SyncItem(id: id, parentId: parent, type: .folder, kind: .folder, name: name, etag: "e-\(id)",
                        createdAt: modified, modifiedAt: modified,
                        capabilities: SyncCapabilities(read: true, write: true, rename: true, move: true,
                                                       delete: true, addChildren: true))
    }

    static func json(_ value: some Encodable) -> Data {
        try! JSONEncoder().encode(value)
    }

    static func error(_ status: Int, _ code: String, item: SyncItem? = nil) -> MockResponse {
        var body: [String: Any] = ["statusCode": status, "message": "\(code) message", "code": code]
        if let item { body["item"] = try! JSONSerialization.jsonObject(with: json(item)) }
        return .json(status, String(data: try! JSONSerialization.data(withJSONObject: body), encoding: .utf8)!)
    }
}

/// A fake Sync API for the folder tests: children per folder (paginated). Mutations change them
/// under the server's rules (device token, `If-Match`, name collisions: SYNC_API.md §8);
/// `override` answers first (`nil` falls through).
final class FakeFolderServer: @unchecked Sendable {
    private let lock = NSLock()
    private var storage: [String: [SyncItem]]
    private var overrideHandler: ((RecordedRequest) -> MockResponse?)?
    /// Items per children page (`nil` = all in one page).
    var pageSize: Int?

    init(_ children: [String: [SyncItem]]) {
        storage = children
    }

    var children: [String: [SyncItem]] {
        get { lock.withLock { storage } }
        set { lock.withLock { storage = newValue } }
    }

    var override: ((RecordedRequest) -> MockResponse?)? {
        get { lock.withLock { overrideHandler } }
        set { lock.withLock { overrideHandler = newValue } }
    }

    static let base = URL(string: "https://files.test")!

    func client() -> SyncAPIClient {
        SyncAPIClient(baseURL: Self.base, token: "syd_test", session: MockURLProtocol.session())
    }

    func install() {
        MockURLProtocol.reset { [self] request in respond(request) }
    }

    func respond(_ request: RecordedRequest) -> MockResponse {
        if let override, let response = override(request) { return response }
        guard request.request.value(forHTTPHeaderField: "Authorization") == "Bearer syd_test" else {
            return Items.error(401, "unauthorized")
        }
        let parts = request.path.split(separator: "/").map(String.init)
        // api sync v1 items <id> [children]
        guard parts.count >= 4, parts[0] == "api", parts[1] == "sync", parts[2] == "v1", parts[3] == "items" else {
            return Items.error(404, "not_found")
        }
        switch (request.method, parts.count) {
        case ("GET", 6) where parts[5] == "children":
            guard let all = children[parts[4]] else { return Items.error(404, "not_found") }
            let items = URLComponents(url: request.request.url!, resolvingAgainstBaseURL: false)?.queryItems ?? []
            let query = Dictionary(items.map { ($0.name, $0.value ?? "") }, uniquingKeysWith: { $1 })
            let start = Int(query["pageToken"] ?? "") ?? 0
            let end = pageSize.map { min(all.count, start + $0) } ?? all.count
            let next = end < all.count ? String(end) : nil
            return .data(200, Items.json(SyncChildrenPage(items: Array(all[start..<end]), nextPageToken: next, cursor: "1")),
                         contentType: "application/json")
        case ("POST", 4):
            guard let name = request.json?["name"] as? String else { return Items.error(400, "invalid_request") }
            let parent = request.json?["parentId"] as? String ?? "root"
            return lock.withLock {
                if let taken = sibling(named: name, in: parent) { return Items.error(409, "name_conflict", item: taken) }
                let folder = Items.folder(name, parent: parent)
                storage[parent, default: []].append(folder)
                return .data(201, Items.json(folder), contentType: "application/json")
            }
        case ("PATCH", 5):
            return lock.withLock {
                guard var item = find(parts[4]) else { return Items.error(404, "not_found") }
                if isStale(request, item) { return Items.error(412, "conflict", item: item) }
                let name = request.json?["name"] as? String ?? item.name
                let parent = request.json?["parentId"] as? String ?? item.parentId ?? "root"
                if let taken = sibling(named: name, in: parent), taken.id != item.id {
                    return Items.error(409, "name_conflict", item: taken)
                }
                remove(item.id)
                item.name = name
                item.parentId = parent
                storage[parent, default: []].append(item)
                return .data(200, Items.json(item), contentType: "application/json")
            }
        case ("DELETE", 5):
            return lock.withLock {
                guard let item = find(parts[4]) else { return Items.error(404, "not_found") }
                if isStale(request, item) { return Items.error(412, "conflict", item: item) }
                remove(item.id)
                return .empty(204)
            }
        default:
            return Items.error(404, "not_found")
        }
    }

    /// Another device deletes the item.
    func deleteElsewhere(_ id: String) { lock.withLock { remove(id) } }

    /// Another device changes the item: it gets a new etag.
    func changeElsewhere(_ id: String) {
        lock.withLock {
            for (parent, items) in storage {
                storage[parent] = items.map { item in
                    var item = item
                    if item.id == id { item.etag += "-changed" }
                    return item
                }
            }
        }
    }

    // Callers hold the lock.

    private func find(_ id: String) -> SyncItem? { storage.values.joined().first { $0.id == id } }

    private func remove(_ id: String) {
        for parent in storage.keys { storage[parent]?.removeAll { $0.id == id } }
    }

    private func sibling(named name: String, in parent: String) -> SyncItem? {
        storage[parent]?.first { $0.name.lowercased() == name.lowercased() }
    }

    private func isStale(_ request: RecordedRequest, _ item: SyncItem) -> Bool {
        guard let ifMatch = request.request.value(forHTTPHeaderField: "If-Match"), ifMatch != "*" else { return false }
        return ifMatch != "\"\(item.etag)\""
    }
}

/// Records `signal(accountKey)` calls.
@MainActor
final class SignalRecorder {
    private(set) var keys: [String] = []

    var callback: (String) async -> Void {
        { [weak self] key in self?.keys.append(key) }
    }
}

// MARK: - Uploads

/// Records what ``UploadCenter`` asks of the uploader.
@MainActor
final class FakeUploadDriver: UploadDriving {
    private(set) var pumps = 0
    private(set) var cancelled: [String] = []
    private(set) var relinquished = 0
    var isInvalidated = false
    /// Keeps the events handler instead of calling it right away (see ``finishEvents()``).
    var holdEvents = false
    private var pendingEvents: [@Sendable () -> Void] = []

    func pump() async { pumps += 1 }
    func cancel(id: String) async { cancelled.append(id) }
    func handleBackgroundEvents(completion: @escaping @Sendable () -> Void) {
        if holdEvents { pendingEvents.append(completion) } else { completion() }
    }
    func relinquish() { relinquished += 1 }
    private(set) var paused = false
    private(set) var yields: [Bool] = []
    func pause() { paused = true }
    func resume() { paused = false }
    func yieldRunning(onlyUnstarted: Bool) async {
        paused = true
        yields.append(onlyUnstarted)
    }

    /// The session delivered its events (`urlSessionDidFinishEvents`).
    func finishEvents() {
        let pending = pendingEvents
        pendingEvents = []
        for completion in pending { completion() }
    }
}

// MARK: - Search, recent, trash, share links

/// Fixtures for the search, recent, trash and share link tests (Task 8).
enum AppFixtures {
    static let base = URL(string: "https://files.test")!

    static func client() -> SyncAPIClient {
        SyncAPIClient(baseURL: base, token: "syd_test", session: MockURLProtocol.session())
    }

    static func query(_ request: RecordedRequest) -> [String: String] {
        let items = URLComponents(url: request.request.url!, resolvingAgainstBaseURL: false)?.queryItems ?? []
        return Dictionary(items.map { ($0.name, $0.value ?? "") }, uniquingKeysWith: { $1 })
    }

    static func ok(_ value: some Encodable, status: Int = 200) -> MockResponse {
        .data(status, Items.json(value), contentType: "application/json")
    }

    static func hit(_ name: String, snippet: String? = nil) -> SyncSearchHit {
        SyncSearchHit(item: Items.file(name), path: "/\(name)", snippet: snippet, matched: "name")
    }

    static func trashEntry(_ name: String, id: String? = nil) -> TrashEntry {
        TrashEntry(id: id ?? "t-\(name)", itemId: "f-\(name)", type: .file, name: name, originalPath: "/Docs/\(name)",
                   size: 3, deletedAt: "2026-10-10T10:00:00.000Z", expiresAt: nil, itemCount: 1)
    }

    static func share(id: String = "s1", item: SyncItem, url: String = "/s/tok", hasPassword: Bool = false,
                      expiresAt: String? = nil, allowDownload: Bool = true, allowUpload: Bool = false,
                      createdAt: String = "2026-10-10T10:00:00.000Z", revokedAt: String? = nil,
                      itemTrashed: Bool = false) -> ShareLink {
        ShareLink(id: id, itemId: item.id, itemName: item.name, itemType: item.type, url: url,
                  hasPassword: hasPassword, expiresAt: expiresAt, allowDownload: allowDownload,
                  allowUpload: allowUpload, createdAt: createdAt, revokedAt: revokedAt, hits: 0,
                  itemTrashed: itemTrashed)
    }
}

/// A value shared between a test and the `MockURLProtocol` handler (which runs off the main actor).
final class LockedBox<Value>: @unchecked Sendable {
    private let lock = NSLock()
    private var stored: Value

    init(_ value: Value) { stored = value }

    var value: Value {
        get { lock.withLock { stored } }
        set { lock.withLock { stored = newValue } }
    }
}
