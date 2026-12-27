import Foundation

/// One line of the error log (macOS: "Recent Problems" in the menu; iOS: "Sync Problems").
public struct ErrorLogEntry: Codable, Equatable, Hashable, Identifiable, Sendable {
    public var date: Date
    /// `StoredAccount.key` (`<serverId>:<userId>`).
    public var accountKey: String
    public var fileName: String
    /// User-facing text, localized (de/en) by the extension when it was written.
    public var message: String
    /// `SyncProblem.Code` raw value: `too_large`, `insufficient_storage`, `invalid_name`,
    /// `permission`, `conflict_copy`, `download_failed`, `attachment_failed`.
    public var code: String
    /// File Provider item to reveal in Finder (optional).
    public var itemIdentifier: String?
    /// Extra text of the message (a conflict copy's name).
    public var detail: String?
    /// ``StateFormat/version`` (absent in lines of earlier builds).
    public var v: Int? = StateFormat.version

    public init(date: Date, accountKey: String, fileName: String, message: String, code: String,
                itemIdentifier: String? = nil, detail: String? = nil) {
        self.date = date
        self.accountKey = accountKey
        self.fileName = fileName
        self.message = message
        self.code = code
        self.itemIdentifier = itemIdentifier
        self.detail = detail
    }

    public var id: String { "\(date.timeIntervalSince1970)|\(accountKey)|\(code)|\(fileName)" }
    /// A conflict copy is information, not an error.
    public var isInfo: Bool { code == "conflict_copy" }

    /// The message in the reader's language (the app's), rebuilt from `code`; the stored
    /// `message` (the writer's language) only for codes this build does not know.
    public var localizedMessage: String {
        guard let known = SyncProblem.Code(rawValue: code) else { return message }
        return SyncProblem(code: known, fileName: fileName, itemIdentifier: itemIdentifier, detail: detail).message()
    }
}

/// The last ``capacity`` user-visible problems, shared by the File Provider extension
/// (writer) and the app (reader) as JSON lines in the app group:
/// `<container>/error-log.jsonl`.
///
/// Appends take an exclusive `flock` on
/// `error-log.jsonl.lock` (several extension processes, one per domain, may write at once)
/// and replace the file atomically, so a reader never sees a partial line. Lines that do not
/// decode are skipped. An entry for the same account, file and code replaces the older one,
/// so the system's retries of a failing upload do not flood the list. After a change the
/// writer posts the Darwin notification ``notificationName``.
public struct ErrorLog: Sendable {
    public static let capacity = 20
    public static let fileName = "error-log.jsonl"
    public static let notificationName = "tech.jensk.synclet.errorLogChanged"

    public let url: URL
    private var lockURL: URL { url.appendingPathExtension("lock") }

    /// `container`: root of the app group container (parent of `accounts/`).
    public init(container: URL) {
        url = container.appending(path: Self.fileName, directoryHint: .notDirectory)
    }

    // MARK: - Reading

    /// Oldest first.
    public func entries() -> [ErrorLogEntry] {
        guard let data = try? Data(contentsOf: url) else { return [] }
        return Self.decode(data)
    }

    static func decode(_ data: Data) -> [ErrorLogEntry] {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return data.split(separator: UInt8(ascii: "\n")).compactMap { line in
            try? decoder.decode(ErrorLogEntry.self, from: Data(line))
        }
    }

    // MARK: - Writing

    /// Extension: records a problem of the domain `key16` and returns the entry (`nil`: the
    /// account was signed out meanwhile).
    @discardableResult
    public static func record(_ problem: SyncProblem, key16: String, accounts: AccountStore, date: Date = Date(),
                              post: Bool = true) -> ErrorLogEntry? {
        guard let account = accounts.account(key16: key16) else { return nil }
        let entry = ErrorLogEntry(date: date, accountKey: account.key, fileName: problem.fileName, message: problem.message(),
                                  code: problem.code.rawValue, itemIdentifier: problem.itemIdentifier, detail: problem.detail)
        ErrorLog(container: accounts.directory).append(entry, post: post)
        return entry
    }

    /// Appends an entry (replacing one with the same account, file and code) and keeps the
    /// newest ``capacity``.
    public func append(_ entry: ErrorLogEntry, post: Bool = true) {
        update(post: post) { entries in
            entries.removeAll { $0.accountKey == entry.accountKey && $0.fileName == entry.fileName && $0.code == entry.code }
            entries.append(entry)
        }
    }

    /// Removes the entries of an account (sign-out).
    public func remove(accountKey: String, post: Bool = true) {
        update(post: post) { $0.removeAll { $0.accountKey == accountKey } }
    }

    public func clear(post: Bool = true) {
        update(post: post) { $0.removeAll() }
    }

    private func update(post: Bool, _ change: (inout [ErrorLogEntry]) -> Void) {
        let changed = withLock { () -> Bool in
            var entries = self.entries()
            let before = entries
            change(&entries)
            if entries.count > Self.capacity { entries.removeFirst(entries.count - Self.capacity) }
            guard entries != before else { return false }
            let encoder = JSONEncoder()
            encoder.dateEncodingStrategy = .iso8601
            encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
            var data = Data()
            for entry in entries {
                guard let line = try? encoder.encode(entry) else { continue }
                data.append(line)
                data.append(UInt8(ascii: "\n"))
            }
            do {
                try data.write(to: url, options: .atomic)
                return true
            } catch {
                return false
            }
        }
        if changed && post { Self.postNotification() }
    }

    /// Runs `body` under an exclusive `flock` (blocking) on the lock file. Without a lock
    /// file (directory missing) the body runs unlocked and its write fails the same way.
    private func withLock<T>(_ body: () -> T) -> T {
        try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        let fd = open(lockURL.path, O_RDWR | O_CREAT | O_CLOEXEC, 0o644)
        guard fd >= 0 else { return body() }
        defer { close(fd) }
        while flock(fd, LOCK_EX) != 0 && errno == EINTR {}
        defer { flock(fd, LOCK_UN) }
        return body()
    }

    static func postNotification() {
        CFNotificationCenterPostNotification(
            CFNotificationCenterGetDarwinNotifyCenter(),
            CFNotificationName(notificationName as CFString), nil, nil, true
        )
    }
}
