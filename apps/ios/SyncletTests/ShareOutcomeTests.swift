import SyncletKit
import XCTest
@testable import Synclet

@MainActor
final class ShareOutcomeTests: XCTestCase {
    func testClosesOnlyWhenEverythingWasAdded() {
        XCTAssertEqual(ShareOutcome(added: 5).next, .close)
        XCTAssertEqual(ShareOutcome().next, .nothingAdded)
        XCTAssertEqual(ShareOutcome(added: 0, failed: ["a.jpg"]).next, .nothingAdded)
        guard case .showFailed(let message) = ShareOutcome(added: 3, failed: ["a.jpg", "b.jpg"]).next else {
            return XCTFail("the missing files must be shown")
        }
        XCTAssertTrue(message.contains("3") && message.contains("5"), message)
        XCTAssertTrue(message.contains("a.jpg, b.jpg"), message)
    }

    func testFailedAttachmentsAppearInTheAppsProblems() async throws {
        let harness = Harness()
        defer { harness.cleanUp() }
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let stored = try await harness.accounts.add(server: URL(string: "https://files.example.test")!, tokens: harness.tokens(server))

        ShareOutcome(added: 1, failed: ["a.jpg", "b.jpg"]).recordFailed(accountKey: stored.key, accounts: harness.manager.accounts)

        let model = ProblemsModel(container: harness.accounts.container, defaults: harness.defaults)
        XCTAssertEqual(Set(model.entries(accountKey: stored.key).map(\.fileName)), ["a.jpg", "b.jpg"])
        XCTAssertEqual(model.unseenCount(), 2)
        XCTAssertEqual(model.entries.first?.isInfo, false)
    }
}
