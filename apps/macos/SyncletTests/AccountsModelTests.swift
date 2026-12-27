import SyncletKit
import XCTest
@testable import Synclet

@MainActor
final class AccountsModelTests: XCTestCase {
    private var harness: Harness!

    override func setUp() async throws {
        harness = Harness()
    }

    override func tearDown() async throws {
        harness.cleanUp()
    }

    func testSameKeyTwiceReplacesTheTokenAndKeepsOneAccountAndDomain() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let origin = URL(string: "https://files.example.test")!
        var firstAccountCalls = 0
        harness.accounts.onFirstAccountAdded = { firstAccountCalls += 1 }

        let first = try await harness.accounts.add(server: origin, tokens: harness.tokens(server))
        XCTAssertEqual(harness.manager.credentials.token(for: first.key), "syd_srv1_1")
        let second = try await harness.accounts.add(server: origin, tokens: harness.tokens(server))

        XCTAssertEqual(first.key, second.key)
        XCTAssertEqual(harness.accounts.entries.count, 1)
        XCTAssertEqual(harness.manager.accounts.all().count, 1)
        XCTAssertEqual(harness.manager.credentials.token(for: first.key), "syd_srv1_2")
        XCTAssertEqual(harness.domains.addCalls.count, 1)
        XCTAssertEqual(harness.domains.current, [first.key16])
        XCTAssertEqual(firstAccountCalls, 1)
    }

    func testTwoHostsWithTheSameUsernameAreTwoAccounts() async throws {
        let a = FakeSynclet(serverId: "srvA")
        let b = FakeSynclet(serverId: "srvB")
        Harness.serve(["a.example.test": a, "b.example.test": b])

        try await harness.accounts.add(server: URL(string: "https://a.example.test")!, tokens: harness.tokens(a))
        try await harness.accounts.add(server: URL(string: "https://b.example.test")!, tokens: harness.tokens(b))

        XCTAssertEqual(harness.accounts.entries.map(\.id), ["srvA:u1", "srvB:u1"])
        XCTAssertEqual(harness.accounts.entries.map(\.title), ["jens@a.example.test", "jens@b.example.test"])
        XCTAssertEqual(Set(harness.domains.current).count, 2)
        XCTAssertEqual(harness.domains.addCalls.map(\.displayName),
                       ["Synclet – jens@a.example.test", "Synclet – jens@b.example.test"])
        XCTAssertEqual(harness.manager.credentials.token(for: "srvA:u1"), "syd_srvA_1")
        XCTAssertEqual(harness.manager.credentials.token(for: "srvB:u1"), "syd_srvB_1")
    }

    func testAuthFailureMarksTheAccountAndReLoginClearsItKeepingTheDomain() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let origin = URL(string: "https://files.example.test")!
        let stored = try await harness.accounts.add(server: origin, tokens: harness.tokens(server))
        XCTAssertEqual(harness.accounts.entries.first?.status, .ok)
        XCTAssertFalse(harness.accounts.hasProblem)

        // The extension reports a rejected token.
        XCTAssertTrue(AuthFailureSignal.report(container: harness.accounts.container, key16: stored.key16, post: false))
        harness.accounts.processAuthFailures()
        XCTAssertEqual(harness.accounts.entries.first?.status, .needsLogin)
        XCTAssertTrue(harness.accounts.hasProblem)

        // Signing in again clears the marker, reuses the domain and lifts the `.notAuthenticated`
        // throttling (signalErrorResolved + working set) – once per add.
        try await harness.accounts.add(server: origin, tokens: harness.tokens(server))
        XCTAssertEqual(harness.accounts.entries.first?.status, .ok)
        XCTAssertNil(AuthFailureSignal.pending(container: harness.accounts.container, key16: stored.key16))
        XCTAssertEqual(harness.domains.addCalls.count, 1)
        XCTAssertEqual(harness.domains.removeCalls, [])
        XCTAssertEqual(harness.finder.resolvedAuthentication, [stored.key16, stored.key16])
    }

    /// The registration already ends the previous device: what still runs with its token is refused
    /// before the new one is stored. That only suspends; nothing is signed out or removed.
    func testRefusalsOfThePreviousTokenDuringASignInAreHarmless() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let origin = URL(string: "https://files.example.test")!
        let stored = try await harness.accounts.add(server: origin, tokens: harness.tokens(server))
        let accounts = harness.accounts, manager = harness.manager

        nonisolated(unsafe) var refused = 0
        MockURLProtocol.reset { request in
            let response = server.respond(request)
            // The new token is asked for the account; the stored one is still the previous one.
            guard request.method == "GET", request.path == "/api/sync/v1/account" else { return response }
            DispatchQueue.main.sync {
                MainActor.assumeIsolated {
                    XCTAssertEqual(manager.credentials.token(for: stored.key), "syd_srv1_1")
                    AuthFailureSignal.report(container: accounts.container, key16: stored.key16, post: false)
                    accounts.processAuthFailures()
                    XCTAssertEqual(accounts.entries.map(\.status), [.needsLogin])
                    refused += 1
                }
            }
            return response
        }
        try await harness.accounts.add(server: origin, tokens: harness.tokens(server))
        XCTAssertEqual(refused, 1)
        XCTAssertEqual(harness.accounts.entries.map(\.status), [.ok])
        XCTAssertEqual(harness.manager.credentials.token(for: stored.key), "syd_srv1_2")
        XCTAssertEqual(harness.domains.removeCalls, [])
    }

    func testRefusedCertificateKeepsTheAccountAndRecoversAfterTheCheck() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["nas.local": server])
        let pin = PinnedCertificate(server: URL(string: "https://nas.local")!, fingerprint: String(repeating: "ab", count: 32))
        let stored = try await harness.accounts.add(server: URL(string: "https://nas.local")!, tokens: harness.tokens(server), pin: pin)
        // What any process (also an extension) leaves behind when it refuses the certificate.
        let marker = harness.accounts.container.appending(path: "accounts/\(stored.key16)/certificate-refused")
        try Data("cd".utf8).write(to: marker)
        harness.accounts.processAuthFailures()
        XCTAssertEqual(harness.accounts.entries.first?.status, .certificateRefused(changed: true))
        XCTAssertNotNil(harness.manager.credentials.token(for: stored.key))

        await harness.accounts.checkCertificate(key: stored.key)
        XCTAssertEqual(harness.accounts.entries.first?.status, .ok)
        XCTAssertEqual(harness.accounts.entries.first?.account.pin, pin)
        XCTAssertTrue(harness.finder.resolvedTransient.contains(stored.key16))
    }

    func testMissingTokenNeedsLogin() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let stored = try await harness.accounts.add(server: URL(string: "https://files.example.test")!, tokens: harness.tokens(server))
        harness.manager.credentials.delete(for: stored.key)
        harness.accounts.reload()
        XCTAssertEqual(harness.accounts.entries.first?.status, .needsLogin)
    }

    func testSignOutRemovesAccountDomainTokenAndMarker() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let stored = try await harness.accounts.add(server: URL(string: "https://files.example.test")!, tokens: harness.tokens(server))
        AuthFailureSignal.report(container: harness.accounts.container, key16: stored.key16, post: false)

        try await harness.accounts.signOut(key: stored.key)

        XCTAssertTrue(harness.accounts.isEmpty)
        XCTAssertEqual(harness.domains.removeCalls, [stored.key16])
        XCTAssertNil(harness.manager.credentials.token(for: stored.key))
        XCTAssertNil(AuthFailureSignal.pending(container: harness.accounts.container, key16: stored.key16))
        XCTAssertTrue(MockURLProtocol.requests.contains { $0.method == "DELETE" && $0.path == "/api/sync/v1/devices/current" })
    }

    func testSignOutReportsWhereChangesWereKept() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let stored = try await harness.accounts.add(server: URL(string: "https://files.example.test")!, tokens: harness.tokens(server))
        harness.domains.preservedLocation = URL(filePath: "/tmp/kept")
        let kept = try await harness.accounts.signOut(key: stored.key)
        XCTAssertEqual(kept?.path, "/tmp/kept")
    }

    func testFailedSignOutKeepsTheAccount() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let stored = try await harness.accounts.add(server: URL(string: "https://files.example.test")!, tokens: harness.tokens(server))
        harness.domains.failRemove = true
        do {
            try await harness.accounts.signOut(key: stored.key)
            XCTFail("error expected")
        } catch {}
        XCTAssertEqual(harness.accounts.entries.map(\.id), [stored.key])
        XCTAssertEqual(harness.accounts.entries.first?.status, .ok)
    }

    func testPendingChangesForTheSignOutWarning() async {
        harness.finder.pending = nil
        let unknown = await harness.accounts.pendingChanges(key: "srv1:u1")
        XCTAssertEqual(unknown, .unknown)
        harness.finder.pending = 0
        let none = await harness.accounts.pendingChanges(key: "srv1:u1")
        XCTAssertEqual(none, PendingChanges.none)
        harness.finder.pending = 3
        let some = await harness.accounts.pendingChanges(key: "srv1:u1")
        XCTAssertEqual(some, .some(3))
    }

    func testOpenWebOpensTheServer() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let stored = try await harness.accounts.add(server: URL(string: "https://files.example.test")!, tokens: harness.tokens(server))
        var opened: [URL] = []
        harness.accounts.openURL = { opened.append($0) }
        harness.accounts.openWeb(key: stored.key)
        await harness.accounts.openInFinder(key: stored.key)
        XCTAssertEqual(opened.map(\.absoluteString),
                       ["https://files.example.test", "file:///tmp/CloudStorage/\(stored.key16)"])
    }
}

