import Foundation
import Observation
import SyncletKit

/// Problems the File Provider extension recorded (``ErrorLog``): changes made in the Files app
/// that were not synced, and conflict copies. Re-read on ``ErrorLog/notificationName``.
@MainActor
@Observable
final class ProblemsModel {
    /// `UserDefaults` key: until when the user has seen the problems, per account.
    static let seenKey = "problemsSeen"

    /// Newest first.
    private(set) var entries: [ErrorLogEntry] = []
    private var seen: [String: Date]

    @ObservationIgnored private let log: ErrorLog
    @ObservationIgnored private let defaults: UserDefaults

    init(container: URL, defaults: UserDefaults = .standard) {
        log = ErrorLog(container: container)
        self.defaults = defaults
        seen = defaults.dictionary(forKey: Self.seenKey) as? [String: Date] ?? [:]
        reload()
    }

    func reload() {
        entries = log.entries().reversed()
    }

    func entries(accountKey: String) -> [ErrorLogEntry] {
        entries.filter { $0.accountKey == accountKey }
    }

    /// Problems since the list was last open (badge); `nil` counts all accounts.
    func unseenCount(accountKey: String? = nil) -> Int {
        entries.filter { entry in
            (accountKey == nil || entry.accountKey == accountKey) && entry.date > (seen[entry.accountKey] ?? .distantPast)
        }.count
    }

    /// The list of the account is on screen.
    func markSeen(accountKey: String) {
        guard let newest = entries(accountKey: accountKey).first?.date, newest != seen[accountKey] else { return }
        seen[accountKey] = newest
        defaults.set(seen, forKey: Self.seenKey)
    }

    func clear(accountKey: String) {
        log.remove(accountKey: accountKey)
        reload()
    }
}
