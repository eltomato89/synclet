import SyncletKit
import XCTest
@testable import Synclet

@MainActor
final class ProblemsModelTests: XCTestCase {
    private var harness: Harness!

    override func setUp() async throws { harness = Harness() }
    override func tearDown() async throws { harness.cleanUp() }

    /// The extension's writer and the app's model share the store in the app group.
    func testShowsWhatTheExtensionRecorded() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let stored = try await harness.accounts.add(server: URL(string: "https://files.example.test")!, tokens: harness.tokens(server))
        let model = ProblemsModel(container: harness.accounts.container, defaults: harness.defaults)
        XCTAssertTrue(model.entries.isEmpty)

        let start = Date(timeIntervalSince1970: 1_791_000_000)
        func record(_ code: SyncProblem.Code, _ name: String, after seconds: TimeInterval) {
            ErrorLog.record(SyncProblem(code: code, fileName: name, itemIdentifier: "f_1", detail: "copy"), key16: stored.key16,
                            accounts: harness.manager.accounts, date: start.addingTimeInterval(seconds), post: false)
        }
        record(.tooLarge, "Film.mov", after: 0)
        record(.conflictCopy, "a.txt", after: 1)
        model.reload()
        XCTAssertEqual(model.entries(accountKey: stored.key).map(\.fileName), ["a.txt", "Film.mov"])
        XCTAssertEqual(model.entries(accountKey: "other"), [])
        XCTAssertEqual(model.unseenCount(), 2)

        model.markSeen(accountKey: stored.key)
        XCTAssertEqual(model.unseenCount(accountKey: stored.key), 0)
        record(.permission, "b.txt", after: 2)
        let relaunched = ProblemsModel(container: harness.accounts.container, defaults: harness.defaults)
        XCTAssertEqual(relaunched.unseenCount(accountKey: stored.key), 1)

        relaunched.clear(accountKey: stored.key)
        XCTAssertTrue(relaunched.entries.isEmpty)

        record(.permission, "c.txt", after: 3)
        try await harness.accounts.signOut(key: stored.key)
        relaunched.reload()
        XCTAssertTrue(relaunched.entries.isEmpty, "a sign-out removes the account's problems")
    }
}
