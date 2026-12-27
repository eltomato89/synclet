import Foundation

public enum UploadStatus: String, Codable, Sendable, Hashable {
    case waiting, uploading, done, failed

    /// Unknown values decode as ``failed``: the entry stays visible and can be retried.
    public init(from decoder: Decoder) throws {
        let raw = try decoder.singleValueContainer().decode(String.self)
        self = UploadStatus(rawValue: raw) ?? .failed
    }
}

public enum UploadFailure: String, Codable, Sendable, Hashable {
    case insufficientStorage, targetGone, signedOut, tooLarge, invalidName, network, sourceUnreadable, other
    /// `403`: the target space is (now) read-only (Phase 4).
    case readOnly
    /// `503 space_unavailable`: the target space's storage is missing (Phase 4).
    case spaceUnavailable

    /// Unknown values (a queue written by a newer app) decode as ``other``.
    public init(from decoder: Decoder) throws {
        let raw = try decoder.singleValueContainer().decode(String.self)
        self = UploadFailure(rawValue: raw) ?? .other
    }
}

public struct UploadEntry: Codable, Sendable, Hashable, Identifiable {
    public var id: String
    public var accountKey: String
    public var parentId: String
    public var parentName: String
    public var name: String
    public var size: Int64
    public var status: UploadStatus
    public var failure: UploadFailure?
    public var failureMessage: String?
    public var attempts: Int
    public var nextAttemptAt: Date?
    public var tusURL: URL?
    public var tusOffset: Int64
    public var itemId: String?
    public var createdAt: Date
    public var finishedAt: Date?
    /// Session identifier of the ``BackgroundUploader`` running this entry (only while `uploading`).
    public var owner: String?
    /// Until when the owner's claim holds; it renews it while the upload makes progress.
    /// An `uploading` entry with an expired lease may be taken over (its process died).
    public var leaseUntil: Date?
    /// A request that publishes the file was sent and its answer is not known (yet): before the
    /// upload starts over, the target folder is searched for the published file.
    public var maybePublished: Bool?
    /// Content modification time of the source file (`nil`: entry of an earlier build).
    public var modifiedAt: Date?
    /// Tries in a row that ended without a connection; they only lengthen the backoff.
    public var offlineAttempts: Int?

    public init(id: String = UUID().uuidString, accountKey: String, parentId: String, parentName: String,
                name: String, size: Int64, status: UploadStatus = .waiting, failure: UploadFailure? = nil,
                failureMessage: String? = nil, attempts: Int = 0, nextAttemptAt: Date? = nil, tusURL: URL? = nil,
                tusOffset: Int64 = 0, itemId: String? = nil, createdAt: Date = Date(), finishedAt: Date? = nil,
                owner: String? = nil, leaseUntil: Date? = nil, modifiedAt: Date? = nil) {
        self.id = id; self.accountKey = accountKey; self.parentId = parentId; self.parentName = parentName
        self.name = name; self.size = size; self.status = status; self.failure = failure
        self.failureMessage = failureMessage; self.attempts = attempts; self.nextAttemptAt = nextAttemptAt
        self.tusURL = tusURL; self.tusOffset = tusOffset; self.itemId = itemId
        self.createdAt = createdAt; self.finishedAt = finishedAt
        self.owner = owner; self.leaseUntil = leaseUntil; self.modifiedAt = modifiedAt
    }
}

/// Persistent upload queue shared by the app and the Share extension:
///
/// ```
/// <dir>/queue.json    {"v":1,"entries":[…]}  atomic writes under flock(LOCK_EX) on queue.lock
/// <dir>/queue.lock
/// <dir>/files/<id>    private copy of the source
/// <dir>/staging/<id>/ a copy being made; removed after 24 h if its process died
/// ```
///
/// Reads take `LOCK_SH`. A corrupt file is moved to `queue.json.corrupt-<timestamp>` and the
/// queue starts empty; when only some entries are damaged, a copy goes there and the others
/// stay. While such a file exists, copies no entry refers to are kept: they may be the only
/// ones left. A file of a newer version is left alone (the queue is unavailable until then).
public final class UploadQueue: Sendable {
    public static let currentVersion = 1
    static let doneRetention: TimeInterval = 24 * 3600

    private let directory: URL
    private let now: @Sendable () -> Date

    public init(directory: URL, now: @escaping @Sendable () -> Date = { Date() }) {
        self.directory = directory
        self.now = now
    }

    public convenience init(appGroup: String) {
        let base: URL
        if let container = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: appGroup) {
            base = container
        } else {
            Log.transfer.fault("app group \(appGroup, privacy: .public) unavailable; falling back to Application Support")
            base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
                .appending(path: "tech.jensk.synclet", directoryHint: .isDirectory)
        }
        self.init(directory: base.appending(path: "uploads", directoryHint: .isDirectory))
    }

    public var filesDirectory: URL { directory.appending(path: "files", directoryHint: .isDirectory) }

    public func fileURL(for id: String) -> URL {
        filesDirectory.appending(path: AccountStore.safeComponent(id), directoryHint: .notDirectory)
    }

    // MARK: API

    @discardableResult
    public func enqueue(source: URL, name: String, accountKey: String, parentId: String, parentName: String) throws -> UploadEntry {
        let fm = FileManager.default
        let id = UUID().uuidString
        let dest = fileURL(for: id)
        // The (possibly multi-GB, cross-volume) copy runs outside the lock into staging, which
        // prune only touches when stale; just the cheap move + append happens under the lock.
        let staged = try stage(source, id: id)
        do {
            let info = try TransferEngine.fileInfo(staged) // the copy keeps the source's modification time
            return try locked(exclusive: true) {
                var entries = try loadSettingAside()
                try fm.createDirectory(at: filesDirectory, withIntermediateDirectories: true)
                try fm.moveItem(at: staged, to: dest)
                try? fm.removeItem(at: staged.deletingLastPathComponent())
                let entry = UploadEntry(id: id, accountKey: accountKey, parentId: parentId, parentName: parentName,
                                        name: name, size: info.size,
                                        createdAt: Date(timeIntervalSince1970: (now().timeIntervalSince1970 * 1000).rounded() / 1000),
                                        modifiedAt: info.mtime)
                entries.append(entry)
                do { try write(entries) } catch { try? fm.removeItem(at: dest); throw error }
                return entry
            }
        } catch {
            try? fm.removeItem(at: staged.deletingLastPathComponent())
            throw error
        }
    }

    /// Newest first, after pruning.
    public func all() -> [UploadEntry] {
        let entries = (try? locked(exclusive: true) { () -> [UploadEntry] in
            var entries = try loadSettingAside()
            pruneLocked(&entries)
            return entries
        }) ?? []
        return entries.reversed()
    }

    public func entry(id: String) -> UploadEntry? {
        readEntries().first { $0.id == id }
    }

    /// Applies `change` under the exclusive lock and returns the stored entry; `nil` when the
    /// entry is gone or the queue could not be read or written (then nothing changed; logged).
    @discardableResult
    public func update(id: String, _ change: (inout UploadEntry) -> Void) -> UploadEntry? {
        do {
            return try locked(exclusive: true) { () -> UploadEntry? in
                var entries = try loadSettingAside()
                guard let i = entries.firstIndex(where: { $0.id == id }) else { return nil }
                let before = entries[i]
                change(&entries[i])
                entries[i].id = id
                if entries[i] != before { try write(entries) }
                return entries[i]
            }
        } catch {
            Log.transfer.error("upload queue not updated: \(error.localizedDescription, privacy: .public)")
            return nil
        }
    }

    public func runnable() -> [UploadEntry] {
        let t = now()
        let ready = readEntries().filter { $0.status == .waiting && ($0.nextAttemptAt.map { $0 <= t } ?? true) }
        return ready.enumerated()
            .sorted { ($0.element.createdAt, $0.offset) < ($1.element.createdAt, $1.offset) }
            .map(\.element)
    }

    public func retry(id: String) {
        update(id: id) { e in
            guard e.status == .failed else { return }
            e.status = .waiting; e.attempts = 0; e.failure = nil; e.failureMessage = nil; e.nextAttemptAt = nil
            e.owner = nil; e.leaseUntil = nil; e.offlineAttempts = nil
        }
    }

    public func remove(id: String) {
        removeWhere { $0.id == id }
    }

    public func removeAll(accountKey: String) {
        removeWhere { $0.accountKey == accountKey }
    }

    /// Copies the files of the account's unfinished uploads into `folder` (before a sign-out,
    /// which removes them). Throws when that is not possible for all of them.
    public func copyUnfinished(accountKey: String, into folder: PreservedFolder) throws {
        try locked(exclusive: true) {
            for entry in try loadSettingAside() where entry.accountKey == accountKey && entry.status != .done {
                let copy = fileURL(for: entry.id)
                guard FileManager.default.fileExists(atPath: copy.path) else { continue }
                try folder.add(copy, path: [entry.name])
            }
        }
    }

    public func prune() {
        _ = try? locked(exclusive: true) {
            var entries = try loadSettingAside()
            pruneLocked(&entries)
        }
    }

    // MARK: Internals

    /// Copies `source` into its own folder in staging. The copy keeps the source's modification
    /// time; the folder has the time of the staging, which ``pruneLocked(_:)`` goes by.
    func stage(_ source: URL, id: String) throws -> URL {
        let fm = FileManager.default
        let folder = stagingDirectory.appending(path: AccountStore.safeComponent(id), directoryHint: .isDirectory)
        let staged = folder.appending(path: "copy", directoryHint: .notDirectory)
        do {
            try fm.createDirectory(at: folder, withIntermediateDirectories: true)
            try fm.copyItem(at: source, to: staged)
            return staged
        } catch {
            try? fm.removeItem(at: folder)
            throw error
        }
    }

    private var stagingDirectory: URL { directory.appending(path: "staging", directoryHint: .isDirectory) }
    static let stagingMaxAge: TimeInterval = 24 * 3600

    private var queueURL: URL { directory.appending(path: "queue.json", directoryHint: .notDirectory) }

    private func removeWhere(_ match: (UploadEntry) -> Bool) {
        _ = try? locked(exclusive: true) {
            let entries = try loadSettingAside()
            let (gone, kept) = (entries.filter(match), entries.filter { !match($0) })
            guard !gone.isEmpty else { return }
            // Copies go only once the entries are gone from the file (never an entry without its copy).
            do {
                try write(kept)
            } catch {
                Log.transfer.error("upload queue not written; entries kept: \(error.localizedDescription, privacy: .public)")
                return
            }
            for e in gone { try? FileManager.default.removeItem(at: fileURL(for: e.id)) }
        }
    }

    /// Caller holds the exclusive lock. Persists when entries were dropped.
    private func pruneLocked(_ entries: inout [UploadEntry]) {
        let fm = FileManager.default
        let cutoff = now().addingTimeInterval(-Self.doneRetention)
        let finished = Set(entries.filter { $0.status == .done }.map { AccountStore.safeComponent($0.id) })
        let before = entries.count
        entries.removeAll { $0.status == .done && ($0.finishedAt ?? $0.createdAt) < cutoff }
        if entries.count != before { try? write(entries) }
        let staleBefore = now().addingTimeInterval(-Self.stagingMaxAge)
        for name in (try? fm.contentsOfDirectory(atPath: stagingDirectory.path)) ?? [] {
            let url = stagingDirectory.appending(path: name, directoryHint: .notDirectory)
            let modified = (try? fm.attributesOfItem(atPath: url.path)[.modificationDate] as? Date) ?? .distantPast
            if modified < staleBefore { try? fm.removeItem(at: url) }
        }
        let keep = Set(entries.filter { $0.status != .done }.map { AccountStore.safeComponent($0.id) })
        let keepUnknown = mayHaveLostEntries
        for name in (try? fm.contentsOfDirectory(atPath: filesDirectory.path)) ?? []
        where !keep.contains(name) && (!keepUnknown || finished.contains(name)) {
            try? fm.removeItem(at: filesDirectory.appending(path: name, directoryHint: .notDirectory))
        }
    }

    private static let setAsidePrefix = "queue.json.corrupt-"

    /// A queue file was set aside at some time (or that cannot be told): files without an
    /// entry may belong to entries that were lost with it.
    private var mayHaveLostEntries: Bool {
        guard let names = try? FileManager.default.contentsOfDirectory(atPath: directory.path) else { return true }
        return names.contains { $0.hasPrefix(Self.setAsidePrefix) }
    }

    /// `damaged`: the entries that could be decoded, of a file with others that could not.
    private enum Loaded { case entries([UploadEntry]), damaged([UploadEntry]), corrupt, unavailable }

    private struct QueueUnavailable: Error {}

    private func load() -> Loaded {
        guard FileManager.default.fileExists(atPath: queueURL.path) else { return .entries([]) }
        // A read error (permissions, data protection, EMFILE, EIO) is transient: never treat it as corruption.
        guard let data = try? Data(contentsOf: queueURL) else { return .unavailable }
        guard let version = try? Self.decoder.decode(QueueVersion.self, from: data).v else { return .corrupt }
        // Written by a newer app; that one can still read it.
        guard version <= Self.currentVersion else { return .unavailable }
        guard let file = try? Self.decoder.decode(LenientQueueFile.self, from: data) else { return .corrupt }
        let entries = file.entries.compactMap(\.entry)
        return entries.count == file.entries.count ? .entries(entries) : .damaged(entries)
    }

    /// Caller holds the exclusive lock. Throws when the file exists but cannot be read right
    /// now, or cannot be set aside (it must not be overwritten then).
    private func loadSettingAside() throws -> [UploadEntry] {
        switch load() {
        case .entries(let e): return e
        case .unavailable:
            Log.transfer.error("upload queue unreadable right now; left untouched")
            throw QueueUnavailable()
        case .damaged(let e):
            try FileManager.default.copyItem(at: queueURL, to: setAsideURL())
            try write(e)
            Log.transfer.error("upload queue has damaged entries; original set aside")
            return e
        case .corrupt:
            try FileManager.default.moveItem(at: queueURL, to: setAsideURL())
            Log.transfer.error("upload queue corrupt; set aside")
            return []
        }
    }

    private func setAsideURL() -> URL {
        let stamp = ISO8601DateFormatter().string(from: now()).replacingOccurrences(of: ":", with: "-")
        return directory.appending(path: "\(Self.setAsidePrefix)\(stamp)-\(UUID().uuidString.prefix(8))")
    }

    private func readEntries() -> [UploadEntry] {
        let shared = try? locked(exclusive: false) { load() }
        switch shared {
        case .entries(let e): return e
        case .damaged, .corrupt: return (try? locked(exclusive: true) { try loadSettingAside() }) ?? []
        case .unavailable, nil: return []
        }
    }

    private func write(_ entries: [UploadEntry]) throws {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        try Self.encoder.encode(QueueFile(v: Self.currentVersion, entries: entries)).write(to: queueURL, options: .atomic)
    }

    private func locked<T>(exclusive: Bool, _ body: () throws -> T) throws -> T {
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let fd = open(directory.appending(path: "queue.lock").path, O_CREAT | O_RDWR | O_CLOEXEC, 0o644)
        guard fd >= 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        defer { close(fd) }
        while flock(fd, exclusive ? LOCK_EX : LOCK_SH) != 0 {
            guard errno == EINTR else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        }
        defer { flock(fd, LOCK_UN) }
        return try body()
    }

    private struct QueueFile: Codable { var v: Int; var entries: [UploadEntry] }
    private struct QueueVersion: Decodable { var v: Int }

    private struct LenientQueueFile: Decodable {
        struct Entry: Decodable {
            var entry: UploadEntry?
            init(from decoder: Decoder) throws { entry = try? UploadEntry(from: decoder) }
        }
        var entries: [Entry]
    }

    private static func formatter() -> ISO8601DateFormatter {
        let f = ISO8601DateFormatter(); f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]; return f
    }

    private static var encoder: JSONEncoder {
        let e = JSONEncoder()
        e.outputFormatting = [.sortedKeys]
        e.dateEncodingStrategy = .custom { date, enc in
            var c = enc.singleValueContainer(); try c.encode(formatter().string(from: date))
        }
        return e
    }

    private static var decoder: JSONDecoder {
        let d = JSONDecoder()
        d.dateDecodingStrategy = .custom { dec in
            let s = try dec.singleValueContainer().decode(String.self)
            if let date = formatter().date(from: s) ?? ISO8601DateFormatter().date(from: s) { return date }
            throw DecodingError.dataCorrupted(.init(codingPath: dec.codingPath, debugDescription: "bad date \(s)"))
        }
        return d
    }
}
