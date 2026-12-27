import FileProvider
import XCTest
@testable import SyncletKit

final class MockDomains: FileProviderDomainControlling, @unchecked Sendable {
    private let lock = NSLock()
    var failAdd = false
    var failRemove = false
    /// Where the "system" kept changes that were not uploaded.
    var preservedLocation: URL?
    private(set) var preservingRemovals: [Bool] = []
    private var domains: [String: String] = [:]
    private(set) var addCalls = 0

    var all: [String: String] { lock.withLock { domains } }

    func addDomain(identifier: String, displayName: String) async throws {
        if failAdd { throw CocoaError(.featureUnsupported) }
        lock.withLock {
            addCalls += 1
            domains[identifier] = displayName
        }
    }
    func removeDomain(identifier: String, _ removal: DomainRemoval) async throws -> URL? {
        if failRemove { throw CocoaError(.fileWriteUnknown) }
        return lock.withLock {
            domains.removeValue(forKey: identifier)
            guard case .preservingChanges = removal else {
                preservingRemovals.append(false)
                return nil
            }
            preservingRemovals.append(true)
            return preservedLocation
        }
    }
    func domainIdentifiers() async throws -> [String] {
        lock.withLock { Array(domains.keys) }
    }
    func signalEnumerator(domainIdentifier: String, container: NSFileProviderItemIdentifier) async {}
}

final class AccountStoreTests: XCTestCase {
    var directory: URL!

    override func setUp() { directory = Fixtures.tempDirectory() }
    override func tearDown() { try? FileManager.default.removeItem(at: directory) }

    private func account(key: String = "srv1:u1", server: String = "https://synclet.dw83.de", username: String = "jens",
                         displayName: String = "Jens", addedAt: Date = Date(timeIntervalSince1970: 1_000)) -> StoredAccount {
        StoredAccount(key: key, serverURL: URL(string: server)!, userId: "u1", username: username,
                      displayName: displayName, spaces: [Fixtures.personal], addedAt: addedAt, deviceName: "Mac")
    }

    func testKey16() {
        XCTAssertEqual(AccountStore.key16(for: "srv1:u1").count, 16)
        XCTAssertEqual(AccountStore.key16(for: "srv1:u1"), AccountStore.key16(for: "srv1:u1"))
        XCTAssertNotEqual(AccountStore.key16(for: "srv1:u1"), AccountStore.key16(for: "srv2:u1"))
        XCTAssertTrue(AccountStore.key16(for: "x").allSatisfy(\.isHexDigit))
    }

    func testUpsertWritesJSONPerAccount() throws {
        let store = AccountStore(directory: directory)
        let stored = try store.upsert(account())
        let file = directory.appending(path: "accounts/\(stored.key16)/account.json")
        XCTAssertTrue(FileManager.default.fileExists(atPath: file.path))
        let json = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        XCTAssertEqual(json["key"] as? String, "srv1:u1")
        XCTAssertEqual(json["serverURL"] as? String, "https://synclet.dw83.de")
        XCTAssertEqual(json["username"] as? String, "jens")
        XCTAssertNotNil(json["spaces"])
        XCTAssertNotNil(json["addedAt"])
        XCTAssertEqual(store.all(), [stored])
        XCTAssertEqual(store.account(key16: stored.key16), stored)
        XCTAssertEqual(store.account(key: "srv1:u1"), stored)
    }

    func testUpsertByKeyReplacesAndKeepsAddedAtAndState() throws {
        let store = AccountStore(directory: directory)
        try store.upsert(account(addedAt: Date(timeIntervalSince1970: 1_000)))
        let stateDir = try store.spaceStateDirectory(key: "srv1:u1", spaceId: "personal")
        try Data("pins".utf8).write(to: stateDir.appending(path: "pins.json"))

        let replaced = try store.upsert(account(displayName: "Jens K.", addedAt: Date(timeIntervalSince1970: 9_999)))
        XCTAssertEqual(store.all().count, 1)
        XCTAssertEqual(store.all().first?.displayName, "Jens K.")
        XCTAssertEqual(replaced.addedAt, Date(timeIntervalSince1970: 1_000))
        XCTAssertTrue(FileManager.default.fileExists(atPath: stateDir.appending(path: "pins.json").path))
    }

    /// M2: an operation still in flight at sign-out left files behind; the next sign-in of
    /// the same account starts clean.
    func testUpsertOfANewAccountClearsLeftoversOfAnEarlierSignIn() throws {
        let store = AccountStore(directory: directory)
        try store.upsert(account())
        try store.remove(key: "srv1:u1")
        // Late writes of the extension after the sign-out.
        try store.saveSyncState(SpaceSyncState(cursor: "99"), key: "srv1:u1", spaceId: "personal")
        let ledger = store.accountDirectory(key: "srv1:u1").appending(path: "pinned-content.json")
        try Data(#"{"f_1":"v3"}"#.utf8).write(to: ledger)
        XCTAssertTrue(store.all().isEmpty, "no account.json, no account")

        try store.upsert(account())
        XCTAssertNil(store.syncState(key: "srv1:u1", spaceId: "personal"))
        XCTAssertFalse(FileManager.default.fileExists(atPath: ledger.path))
        XCTAssertEqual(store.all().count, 1)
    }

    func testDifferentServersSameUsernameAreTwoAccounts() throws {
        let store = AccountStore(directory: directory)
        try store.upsert(account(key: "srvA:u1", server: "https://a.example.com"))
        try store.upsert(account(key: "srvB:u1", server: "https://b.example.com", addedAt: Date(timeIntervalSince1970: 2_000)))
        XCTAssertEqual(store.all().map(\.key), ["srvA:u1", "srvB:u1"])
        XCTAssertNotEqual(store.all()[0].key16, store.all()[1].key16)
    }

    func testRemoveDeletesAccountAndState() throws {
        let store = AccountStore(directory: directory)
        try store.upsert(account())
        let stateDir = try store.spaceStateDirectory(key: "srv1:u1", spaceId: "personal")
        XCTAssertTrue(stateDir.path.hasSuffix("accounts/\(AccountStore.key16(for: "srv1:u1"))/spaces/personal"))
        try store.remove(key: "srv1:u1")
        XCTAssertTrue(store.all().isEmpty)
        XCTAssertFalse(FileManager.default.fileExists(atPath: stateDir.path))
        try store.remove(key: "srv1:u1") // idempotent
    }

    func testSyncStatePerSpace() throws {
        let store = AccountStore(directory: directory)
        try store.saveSyncState(SpaceSyncState(cursor: "42", updatedAt: Date(timeIntervalSince1970: 5)), key: "k", spaceId: "personal")
        try store.saveSyncState(SpaceSyncState(cursor: "7"), key: "k", spaceId: "s/../x")
        XCTAssertEqual(store.syncState(key: "k", spaceId: "personal")?.cursor, "42")
        XCTAssertEqual(store.syncState(key: "k", spaceId: "s/../x")?.cursor, "7")
        XCTAssertNil(store.syncState(key: "k", spaceId: "other"))
        XCTAssertEqual(AccountStore.safeComponent(".."), "%2E%2E")
    }

    func testDomainDisplayName() {
        XCTAssertEqual(account().domainDisplayName, "Synclet – jens@synclet.dw83.de")
        XCTAssertEqual(account(server: "http://localhost:8080").domainDisplayName, "Synclet – jens@localhost:8080")
    }
}

final class CredentialStoreTests: XCTestCase {
    func testSaveReadDelete() throws {
        let store = CredentialStore(storage: InMemorySecureStorage())
        XCTAssertNil(store.token(for: "srv1:u1"))
        try store.save(token: "syd_1", for: "srv1:u1")
        try store.save(token: "syd_2", for: "srv2:u1")
        XCTAssertEqual(store.token(for: "srv1:u1"), "syd_1")
        try store.save(token: "syd_1b", for: "srv1:u1")
        XCTAssertEqual(store.token(for: "srv1:u1"), "syd_1b")
        store.delete(for: "srv1:u1")
        XCTAssertNil(store.token(for: "srv1:u1"))
        XCTAssertEqual(store.token(for: "srv2:u1"), "syd_2")
    }

    func testFailingStorageThrows() {
        struct Failing: SecureStorage {
            func read(account: String) -> String? { nil }
            func write(_ value: String, account: String) -> OSStatus { errSecMissingEntitlement }
            func remove(account: String) {}
        }
        XCTAssertThrowsError(try CredentialStore(storage: Failing()).save(token: "t", for: "k")) {
            XCTAssertEqual($0 as? CredentialStoreError, .saveFailed(errSecMissingEntitlement))
        }
    }

    func testKeychainStorageConfiguration() {
        let storage = KeychainStorage(service: CredentialStore.defaultService, accessGroup: "JC32M95WLZ.tech.jensk.synclet.shared")
        XCTAssertEqual(storage.service, "tech.jensk.synclet.sync")
        XCTAssertEqual(storage.accessGroup, "JC32M95WLZ.tech.jensk.synclet.shared")
    }

    func testSharedConfigurationIgnoresMissingValues() {
        let config = SharedConfiguration.fromInfoPlist(Bundle(for: CredentialStoreTests.self))
        XCTAssertNil(config.appGroup)
        XCTAssertNil(config.keychainAccessGroup)
        XCTAssertEqual(SharedConfiguration.appGroupInfoKey, "SyncletAppGroup")
        XCTAssertEqual(SharedConfiguration.keychainAccessGroupInfoKey, "SyncletKeychainAccessGroup")
    }
}

final class AccountManagerTests: XCTestCase {
    var directory: URL!

    override func setUp() { directory = Fixtures.tempDirectory() }
    override func tearDown() { try? FileManager.default.removeItem(at: directory) }

    private func makeManager() -> (AccountManager, MockDomains, CredentialStore, AccountStore) {
        let credentials = CredentialStore(storage: InMemorySecureStorage())
        let accounts = AccountStore(directory: directory)
        let domains = MockDomains()
        let manager = AccountManager(credentials: credentials, accounts: accounts, domains: domains,
                                     session: MockURLProtocol.session(), deviceName: "Jens' MacBook",
                                     installationID: { "inst-hash" })
        return (manager, domains, credentials, accounts)
    }

    private let tokens = AppTokens(accessToken: "jwt.access", refreshToken: "syr_refresh",
                                   user: PublicUser(id: "u1", username: "jens", displayName: "Jens"))

    /// Stub of a server: registration, account (optionally without spaces), logout, revoke.
    private func serve(token: String = "syd_1", serverId: String = "srv1", accountJSON: String? = nil) {
        MockURLProtocol.reset { request in
            switch (request.method, request.path) {
            case ("POST", "/api/sync/v1/devices"):
                return .json(201, Fixtures.registrationJSON(serverId: serverId, token: token))
            case ("GET", "/api/sync/v1/account"):
                return .json(200, accountJSON ?? Fixtures.accountJSON(serverId: serverId))
            case ("POST", "/api/auth/logout"), ("DELETE", "/api/sync/v1/devices/current"):
                return .empty(204)
            default:
                return .empty(500)
            }
        }
    }

    func testAddRegistersStoresAndAddsDomain() async throws {
        let (manager, domains, credentials, accounts) = makeManager()
        serve()
        let stored = try await manager.add(server: URL(string: "https://synclet.dw83.de")!, tokens: tokens)

        XCTAssertEqual(stored.key, "srv1:u1")
        XCTAssertEqual(stored.username, "jens")
        XCTAssertEqual(stored.deviceName, "Jens' MacBook")
        XCTAssertEqual(stored.spaces, [Fixtures.personal])
        XCTAssertEqual(credentials.token(for: "srv1:u1"), "syd_1")
        XCTAssertEqual(accounts.all(), [stored])
        XCTAssertEqual(domains.all, [stored.key16: "Synclet – jens@synclet.dw83.de"])

        let requests = MockURLProtocol.requests
        XCTAssertEqual(requests.map(\.path), ["/api/sync/v1/devices", "/api/sync/v1/account", "/api/auth/logout"])
        XCTAssertEqual(requests[0].header("Authorization"), "Bearer jwt.access")
        XCTAssertEqual(requests[0].json?["name"] as? String, "Jens' MacBook")
        XCTAssertEqual(requests[0].json?["platform"] as? String, SyncPlatform.current.rawValue)
        XCTAssertEqual(requests[0].json?["installationId"] as? String, "inst-hash")
        XCTAssertEqual(requests[1].header("Authorization"), "Bearer syd_1")
        XCTAssertEqual(requests[2].header("Cookie"), "synclet_refresh=syr_refresh")
    }

    func testAddAgainWithSameKeyReplacesTokenAndKeepsDomain() async throws {
        let (manager, domains, credentials, accounts) = makeManager()
        serve(token: "syd_1")
        let first = try await manager.add(server: URL(string: "https://synclet.dw83.de")!, tokens: tokens)
        serve(token: "syd_2")
        let second = try await manager.add(server: URL(string: "https://synclet.dw83.de")!, tokens: tokens)

        XCTAssertEqual(first.key16, second.key16)
        XCTAssertEqual(accounts.all().count, 1)
        XCTAssertEqual(credentials.token(for: "srv1:u1"), "syd_2")
        XCTAssertEqual(domains.all.count, 1)
        XCTAssertEqual(domains.addCalls, 1)
        XCTAssertEqual(second.addedAt, first.addedAt)
        // The time the new token was stored marks older auth failures as stale; it survives
        // the JSON round trip with sub-second precision.
        let signedInAt = try XCTUnwrap(accounts.account(key: "srv1:u1")?.signedInAt)
        XCTAssertEqual(signedInAt, second.signedInAt)
        XCTAssertGreaterThan(signedInAt, try XCTUnwrap(first.signedInAt))
    }

    func testReLoginRevokesPreviousDeviceTokenAfterStoringTheNewOne() async throws {
        let (manager, _, credentials, _) = makeManager()
        serve(token: "syd_1")
        _ = try await manager.add(server: Fixtures.server, tokens: tokens)
        XCTAssertFalse(MockURLProtocol.requests.contains { $0.method == "DELETE" }, "nothing to revoke on the first login")

        serve(token: "syd_2")
        _ = try await manager.add(server: Fixtures.server, tokens: tokens)
        let revokes = MockURLProtocol.requests.filter { $0.method == "DELETE" }
        XCTAssertEqual(revokes.map(\.path), ["/api/sync/v1/devices/current"])
        XCTAssertEqual(revokes.first?.header("Authorization"), "Bearer syd_1")
        XCTAssertEqual(credentials.token(for: "srv1:u1"), "syd_2")
    }

    func testReLoginSucceedsWhenRevokingThePreviousTokenFails() async throws {
        let (manager, domains, credentials, _) = makeManager()
        serve(token: "syd_1")
        _ = try await manager.add(server: Fixtures.server, tokens: tokens)
        MockURLProtocol.reset { request in
            switch (request.method, request.path) {
            case ("POST", "/api/sync/v1/devices"): return .json(201, Fixtures.registrationJSON(token: "syd_2"))
            case ("GET", "/api/sync/v1/account"): return .json(200, Fixtures.accountJSON())
            case ("POST", "/api/auth/logout"): return .empty(204)
            case ("DELETE", _): return .error(401, "device_revoked") // already revoked by the server
            default: return .empty(500)
            }
        }
        _ = try await manager.add(server: Fixtures.server, tokens: tokens)
        XCTAssertEqual(credentials.token(for: "srv1:u1"), "syd_2")
        XCTAssertEqual(domains.all.count, 1)
        XCTAssertTrue(MockURLProtocol.requests.contains { $0.method == "DELETE" && $0.header("Authorization") == "Bearer syd_1" })
    }

    func testTwoServersSameUserAreTwoAccounts() async throws {
        let (manager, domains, _, accounts) = makeManager()
        serve(serverId: "srvA")
        _ = try await manager.add(server: URL(string: "https://a.example.com")!, tokens: tokens)
        serve(serverId: "srvB")
        _ = try await manager.add(server: URL(string: "https://b.example.com")!, tokens: tokens)
        XCTAssertEqual(Set(accounts.all().map(\.key)), ["srvA:u1", "srvB:u1"])
        XCTAssertEqual(Set(domains.all.values), ["Synclet – jens@a.example.com", "Synclet – jens@b.example.com"])
    }

    // MARK: - Another address

    private let oldServer = URL(string: "http://192.168.1.10:3000")!
    private let newServer = URL(string: "https://files.example.com")!

    /// Hosts and tokens of the requests since the last ``serve(token:serverId:accountJSON:)``.
    private var sentTokens: [String: Set<String>] {
        Dictionary(grouping: MockURLProtocol.requests, by: { $0.request.url?.host() ?? "" })
            .mapValues { Set($0.compactMap { $0.header("Authorization") }) }
    }

    func testClientsOfThePreviousAddressNeverSendTheNewToken() async throws {
        let (manager, domains, credentials, accounts) = makeManager()
        serve(token: "syd_old")
        let stored = try await manager.add(server: oldServer, tokens: tokens)
        let appClient = try XCTUnwrap(manager.client(for: stored.key))
        let context = SyncletReplicatedExtension.makeContextProvider(domain: manager.domain(for: stored.key),
                                                                     accounts: accounts, credentials: credentials)
        XCTAssertNotNil(try context())

        serve(token: "syd_new")
        try await manager.add(server: newServer, tokens: tokens, signInAgainKey: stored.key)
        do {
            _ = try await appClient.account()
            XCTFail("error expected")
        } catch let error as SyncAPIError {
            XCTAssertTrue(error.isTransient, "not a reason to ask for another sign-in")
        }
        _ = try await XCTUnwrap(manager.client(for: stored.key)).account()
        XCTAssertEqual(sentTokens["192.168.1.10"], ["Bearer syd_old"], "only to sign the previous device out")
        XCTAssertEqual(sentTokens["files.example.com"], ["Bearer jwt.access", "Bearer syd_new"])
        XCTAssertEqual(try context()?.client.baseURL, newServer)
        XCTAssertEqual(domains.all.count, 1)
        XCTAssertEqual(domains.addCalls, 1, "the domain and what is not uploaded in it stay")
        XCTAssertEqual(domains.preservingRemovals, [])
    }

    /// Whatever another process reads at any moment of the sign-in, address and token belong together.
    func testTokenAndAddressNeverMixWhileStoring() throws {
        let storage = InMemorySecureStorage()
        let credentials = CredentialStore(storage: storage)
        let accounts = AccountStore(directory: directory)
        var account = StoredAccount(key: "k", serverURL: oldServer, userId: "u1", username: "jens", displayName: "Jens", spaces: [])
        try accounts.upsert(account) // of an earlier version: no hash
        storage.write("syd_old", account: "k")
        XCTAssertEqual(credentials.lookupToken(for: "k", origin: oldServer, in: accounts), .found("syd_old"))
        XCTAssertEqual(credentials.lookupToken(for: "k", origin: newServer, in: accounts), .otherOrigin)

        account.serverURL = newServer
        account.tokenHash = StoredAccount.hash(ofToken: "syd_new")
        try accounts.upsert(account)
        XCTAssertEqual(credentials.lookupToken(for: "k", origin: oldServer, in: accounts), .otherOrigin)
        XCTAssertEqual(credentials.lookupToken(for: "k", origin: newServer, in: accounts), .otherOrigin, "still the old token")
        try accounts.update(key: "k") { $0.spaces = [Fixtures.personal] }
        storage.write("syd_new", account: "k")
        XCTAssertEqual(credentials.lookupToken(for: "k", origin: oldServer, in: accounts), .otherOrigin)
        XCTAssertEqual(credentials.lookupToken(for: "k", origin: newServer, in: accounts), .found("syd_new"))
        XCTAssertEqual(credentials.lookupToken(for: "other", origin: newServer, in: accounts), .notFound)
    }

    func testFailingTokenStorageKeepsThePreviousSignIn() async throws {
        final class Full: SecureStorage, @unchecked Sendable {
            let base = InMemorySecureStorage()
            var fails = false
            func read(account: String) -> String? { base.read(account: account) }
            func write(_ value: String, account: String) -> OSStatus { fails ? errSecIO : base.write(value, account: account) }
            func remove(account: String) { base.remove(account: account) }
        }
        let storage = Full()
        let accounts = AccountStore(directory: directory)
        let manager = AccountManager(credentials: CredentialStore(storage: storage), accounts: accounts, domains: MockDomains(),
                                     session: MockURLProtocol.session(), deviceName: "Mac", installationID: { nil })
        storage.fails = true
        serve(token: "syd_1")
        do {
            _ = try await manager.add(server: oldServer, tokens: tokens)
            XCTFail("error expected")
        } catch {}
        XCTAssertEqual(accounts.all(), [])

        storage.fails = false
        let stored = try await manager.add(server: oldServer, tokens: tokens)
        storage.fails = true
        serve(token: "syd_2")
        do {
            _ = try await manager.add(server: newServer, tokens: tokens, signInAgainKey: stored.key)
            XCTFail("error expected")
        } catch {}
        XCTAssertEqual(accounts.all(), [stored])
        XCTAssertEqual(manager.credentials.lookupToken(for: stored.key, origin: oldServer, in: accounts), .found("syd_1"))
        let revoked = MockURLProtocol.requests.filter { $0.method == "DELETE" }
        XCTAssertEqual(revoked.map { $0.header("Authorization") }, ["Bearer syd_2"], "only the new device is signed out")
    }

    func testAnotherAddressNeedsSigningInAgainForThatAccount() async throws {
        let (manager, _, credentials, accounts) = makeManager()
        serve(token: "syd_1")
        let stored = try await manager.add(server: oldServer, tokens: tokens)
        for signInAgainKey in [nil, "srv9:u9"] {
            serve(token: "syd_2")
            do {
                _ = try await manager.add(server: newServer, tokens: tokens, signInAgainKey: signInAgainKey)
                XCTFail("error expected")
            } catch {
                XCTAssertEqual(error as? AccountAddressConflict, AccountAddressConflict(account: "jens@192.168.1.10:3000"))
            }
            // Registering would already end the stored sign-in when it is the same server.
            XCTAssertEqual(MockURLProtocol.requests.map(\.path), ["/api/sync/v1/account", "/api/auth/logout"])
        }
        XCTAssertEqual(accounts.all(), [stored])
        XCTAssertEqual(credentials.token(for: stored.key), "syd_1")
    }

    /// The key only turns up with the registration.
    func testAnotherAddressIsAlsoRefusedAfterTheRegistration() async throws {
        let (manager, _, credentials, accounts) = makeManager()
        serve(token: "syd_1")
        let stored = try await manager.add(server: oldServer, tokens: tokens)
        MockURLProtocol.reset { request in
            switch (request.method, request.path) {
            case ("POST", "/api/sync/v1/devices"): .json(201, Fixtures.registrationJSON(token: "syd_2"))
            case ("GET", "/api/sync/v1/account"): .empty(503)
            default: .empty(204)
            }
        }
        do {
            _ = try await manager.add(server: newServer, tokens: tokens)
            XCTFail("error expected")
        } catch {
            XCTAssertTrue(error is AccountAddressConflict)
        }
        XCTAssertEqual(accounts.all(), [stored])
        XCTAssertEqual(credentials.token(for: stored.key), "syd_1")
        XCTAssertNil(sentTokens["192.168.1.10"], "the stored sign-in is not ended")
        XCTAssertTrue(MockURLProtocol.requests.contains { $0.method == "DELETE" && $0.header("Authorization") == "Bearer syd_2" })
    }

    func testAddWithPhase1cServerSynthesizesPersonalSpace() async throws {
        let (manager, _, _, _) = makeManager()
        serve(accountJSON: Fixtures.phase1cAccountJSON)
        let stored = try await manager.add(server: URL(string: "http://localhost:8080")!, tokens: tokens)
        XCTAssertEqual(stored.spaces.map(\.id), ["personal"])
        XCTAssertEqual(stored.spaces.first?.rootId, "root")
        XCTAssertEqual(stored.domainDisplayName, "Synclet – jens@localhost:8080")
    }

    func testAddFailsWhenRegistrationFails() async {
        let (manager, domains, _, accounts) = makeManager()
        MockURLProtocol.reset { _ in .error(401, "unauthorized") }
        await assertThrows(.unauthorized(message: "unauthorized")) {
            _ = try await manager.add(server: Fixtures.server, tokens: self.tokens)
        }
        XCTAssertTrue(accounts.all().isEmpty)
        XCTAssertTrue(domains.all.isEmpty)
    }

    func testFailingDomainStillEndsSessionAndRestoreRepairs() async throws {
        let (manager, domains, credentials, _) = makeManager()
        domains.failAdd = true
        serve()
        do {
            _ = try await manager.add(server: Fixtures.server, tokens: tokens)
            XCTFail("error expected")
        } catch {}
        XCTAssertTrue(MockURLProtocol.requests.contains { $0.path == "/api/auth/logout" })
        XCTAssertEqual(credentials.token(for: "srv1:u1"), "syd_1")
        domains.failAdd = false
        let restored = try await manager.restoreMissingDomains()
        XCTAssertEqual(restored, ["srv1:u1"])
    }

    func testRemoveRevokesAndCleansUp() async throws {
        let (manager, domains, credentials, accounts) = makeManager()
        serve()
        let stored = try await manager.add(server: Fixtures.server, tokens: tokens)
        _ = try accounts.spaceStateDirectory(key: stored.key, spaceId: "personal")

        try await manager.remove(key: stored.key)
        let revoke = MockURLProtocol.requests.first { $0.method == "DELETE" }
        XCTAssertEqual(revoke?.path, "/api/sync/v1/devices/current")
        XCTAssertEqual(revoke?.header("Authorization"), "Bearer syd_1")
        XCTAssertTrue(domains.all.isEmpty)
        XCTAssertNil(credentials.token(for: stored.key))
        XCTAssertTrue(accounts.all().isEmpty)
        XCTAssertFalse(FileManager.default.fileExists(atPath: accounts.accountDirectory(key: stored.key).path))
    }

    func testRemoveSucceedsOffline() async throws {
        let (manager, domains, credentials, accounts) = makeManager()
        serve()
        let stored = try await manager.add(server: Fixtures.server, tokens: tokens)
        MockURLProtocol.reset { _ in throw URLError(.notConnectedToInternet) }
        try await manager.remove(key: stored.key)
        XCTAssertTrue(domains.all.isEmpty)
        XCTAssertNil(credentials.token(for: stored.key))
        XCTAssertTrue(accounts.all().isEmpty)
    }

    func testRemovePreservesChangesAndReturnsTheirLocation() async throws {
        let (manager, domains, _, _) = makeManager()
        domains.preservedLocation = URL(filePath: "/tmp/preserved")
        serve()
        let stored = try await manager.add(server: Fixtures.server, tokens: tokens)
        let location = try await manager.remove(key: stored.key)
        XCTAssertEqual(location?.path, "/tmp/preserved")
        XCTAssertEqual(domains.preservingRemovals, [true])

        _ = try await manager.add(server: Fixtures.server, tokens: tokens)
        let discarded = try await manager.remove(key: stored.key, .discardingChanges)
        XCTAssertNil(discarded)
        XCTAssertEqual(domains.preservingRemovals, [true, false])
    }

    func testFailingDomainRemovalKeepsTheAccountSignedIn() async throws {
        let (manager, domains, credentials, accounts) = makeManager()
        serve()
        let stored = try await manager.add(server: Fixtures.server, tokens: tokens)
        domains.failRemove = true
        do {
            try await manager.remove(key: stored.key)
            XCTFail("error expected")
        } catch {}
        XCTAssertEqual(accounts.all(), [stored])
        XCTAssertEqual(credentials.token(for: stored.key), "syd_1")
        XCTAssertFalse(MockURLProtocol.requests.contains { $0.method == "DELETE" }, "the device is still in use")

        domains.failRemove = false
        try await manager.remove(key: stored.key)
        XCTAssertTrue(accounts.all().isEmpty)
        XCTAssertTrue(domains.all.isEmpty)
    }

    func testOrphanDomainsAreRemovedPreservingChanges() async throws {
        let (manager, domains, _, accounts) = makeManager()
        try await domains.addDomain(identifier: "0123456789abcdef", displayName: "Synclet – gone@example.test")
        // Nothing is known without a readable store.
        var preserved = try await manager.removeOrphanDomains()
        XCTAssertEqual(preserved, [])
        XCTAssertEqual(domains.all.count, 1)

        serve(serverId: "srvA")
        let good = try await manager.add(server: Fixtures.server, tokens: tokens)
        serve(serverId: "srvB")
        let damaged = try await manager.add(server: Fixtures.server, tokens: tokens)
        try Data("garbage".utf8).write(to: accounts.accountDirectory(key: damaged.key).appending(path: "account.json"))
        domains.preservedLocation = URL(filePath: "/tmp/preserved")
        preserved = try await manager.removeOrphanDomains()
        XCTAssertEqual(preserved.map(\.path), ["/tmp/preserved"])
        XCTAssertEqual(Set(domains.all.keys), [good.key16, damaged.key16], "an unreadable account is not gone")
        XCTAssertEqual(domains.preservingRemovals, [true])
    }

    func testDomainForKeyAndClient() async throws {
        let (manager, _, _, _) = makeManager()
        serve()
        let stored = try await manager.add(server: Fixtures.server, tokens: tokens)
        let domain = manager.domain(for: stored.key)
        XCTAssertEqual(domain.identifier.rawValue, stored.key16)
        XCTAssertEqual(domain.displayName, "Synclet – jens@synclet.example.test")

        MockURLProtocol.reset { _ in .json(200, #"{"cursor":"3"}"#) }
        let cursor = try await XCTUnwrap(manager.client(for: stored.key)).cursor()
        XCTAssertEqual(cursor, "3")
        XCTAssertEqual(MockURLProtocol.requests.first?.header("Authorization"), "Bearer syd_1")
        XCTAssertNil(manager.client(for: "unknown"))
    }

    func testRestoreMissingDomainsAndUpdateSpaces() async throws {
        let (manager, domains, _, _) = makeManager()
        serve()
        let stored = try await manager.add(server: Fixtures.server, tokens: tokens)
        _ = try await domains.removeDomain(identifier: stored.key16, .discardingChanges)
        let restored = try await manager.restoreMissingDomains()
        XCTAssertEqual(restored, [stored.key])
        XCTAssertNotNil(domains.all[stored.key16])

        XCTAssertFalse(try manager.updateSpaces(key: stored.key, spaces: [Fixtures.personal]))
        let more = [Fixtures.personal, SyncSpace(id: "s", kind: .shared, name: "S", rootId: "d_s", canWrite: true)]
        XCTAssertTrue(try manager.updateSpaces(key: stored.key, spaces: more))
        XCTAssertEqual(manager.accounts.account(key: stored.key)?.spaces, more)
    }

    // MARK: - addRegistered (DEBUG test login of the iOS app)

    func testAddRegisteredStoresTokenAccountAndDomainWithoutRegistering() async throws {
        let (manager, domains, credentials, accounts) = makeManager()
        serve()
        let stored = try await manager.addRegistered(server: Fixtures.server, deviceToken: "syd_given")

        XCTAssertEqual(stored.key, "srv1:u1")
        XCTAssertEqual(stored.username, "jens")
        XCTAssertEqual(stored.spaces, [Fixtures.personal])
        XCTAssertNotNil(stored.signedInAt)
        XCTAssertEqual(credentials.token(for: "srv1:u1"), "syd_given")
        XCTAssertEqual(accounts.all(), [stored])
        XCTAssertEqual(domains.all, [stored.key16: "Synclet – jens@synclet.example.test"])
        // Only `/account` with the given token: no registration, no login session to end.
        let requests = MockURLProtocol.requests
        XCTAssertEqual(requests.map(\.path), ["/api/sync/v1/account"])
        XCTAssertEqual(requests[0].header("Authorization"), "Bearer syd_given")
    }

    func testAddRegisteredAgainKeepsTheDomainAndReplacesTheToken() async throws {
        let (manager, domains, credentials, accounts) = makeManager()
        serve()
        _ = try await manager.addRegistered(server: Fixtures.server, deviceToken: "syd_a")
        _ = try await manager.addRegistered(server: Fixtures.server, deviceToken: "syd_b")
        XCTAssertEqual(accounts.all().count, 1)
        XCTAssertEqual(domains.addCalls, 1)
        XCTAssertEqual(credentials.token(for: "srv1:u1"), "syd_b")
    }

    func testAddRegisteredWithARejectedTokenStoresNothing() async {
        let (manager, domains, credentials, accounts) = makeManager()
        MockURLProtocol.reset { _ in .json(401, #"{"statusCode":401,"message":"unauthorized","code":"unauthorized"}"#) }
        do {
            _ = try await manager.addRegistered(server: Fixtures.server, deviceToken: "syd_bad")
            XCTFail("expected an error")
        } catch {}
        XCTAssertTrue(accounts.all().isEmpty)
        XCTAssertTrue(domains.all.isEmpty)
        XCTAssertNil(credentials.token(for: "srv1:u1"))
    }
}

final class InstallationIDTests: XCTestCase {
    func testHashIsStableAndHidesRawValue() {
        let a = InstallationID.hashed("ABC-123")
        XCTAssertEqual(a, InstallationID.hashed("ABC-123"))
        XCTAssertNotEqual(a, InstallationID.hashed("ABC-124"))
        XCTAssertEqual(a.count, 64)
        XCTAssertFalse(a.contains("ABC"))
    }

    @MainActor
    func testCurrentOnThisMachine() {
        // `swift test` on a Mac has a hardware UUID.
        let id = InstallationID.current()
        XCTAssertNotNil(id)
        XCTAssertEqual(id, InstallationID.current())
    }
}
