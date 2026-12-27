import Foundation
import SyncletKit

/// What became of the attachments of one share. Compiled into the app (tests) and the extension.
struct ShareOutcome: Equatable, Sendable {
    var added = 0
    /// Names of the attachments that could not be loaded or copied (web links and other
    /// attachments without a file do not count).
    var failed: [String] = []

    enum Next: Equatable {
        /// Nothing was added: say so and stay.
        case nothingAdded
        /// Everything was added: close.
        case close
        /// Tell the user what is missing before closing.
        case showFailed(String)
    }

    var next: Next {
        if added == 0 { return .nothingAdded }
        if failed.isEmpty { return .close }
        let count = String(localized: "\(added) of \(added + failed.count) added.")
        let names = String(localized: "Couldn’t add: \(failed.joined(separator: ", "))")
        return .showFailed(count + " " + names)
    }

    /// Adds the failed attachments to the account's "Sync Problems" in the app.
    func recordFailed(accountKey: String, accounts: AccountStore) {
        for name in failed {
            ErrorLog.record(SyncProblem(code: .attachmentFailed, fileName: name, itemIdentifier: nil),
                            key16: AccountStore.key16(for: accountKey), accounts: accounts)
        }
    }
}
