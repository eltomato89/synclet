import CryptoKit
import Foundation
import os

/// Metadata of a signed-in account, stored as JSON in the app group
/// (`accounts/<key16>/account.json`). The device token lives in the ``CredentialStore``.
public struct StoredAccount: Codable, Sendable, Hashable, Identifiable {
    /// Account key = `SyncAccount.organizationId` (`<serverId>:<userId>`).
    public var key: String
    /// Server origin.
    public var serverURL: URL
    public var userId: String
    /// `SyncAccount.slug`.
    public var username: String
    public var displayName: String
    /// Spaces in display order (refreshed by the app).
    public var spaces: [SyncSpace]
    public var addedAt: Date
    /// Name of this device at the server (also used for conflict copies).
    public var deviceName: String?
    public var deviceId: String?
    public var email: String?
    /// When the current device token was stored (JSON: seconds since 2001-01-01, the
    /// `Date` reference, so it round-trips exactly). An auth failure of an operation that started before it may have used the
    /// previous token and is ignored (it must not mark the fresh sign-in as rejected).
    public var signedInAt: Date?
    /// SHA-256 (hex) of the server certificate the user accepted although the system does not trust
    /// it; `nil` for a server with a trusted certificate. Counts for ``serverURL`` only (``pin``).
    public var pinnedCertificate: String?
    /// SHA-256 (hex) of the device token issued by ``serverURL``. A token that does not match is
    /// never sent (``CredentialStore/lookupToken(for:origin:in:)``); `nil` in files of earlier versions.
    var tokenHash: String?

    public init(key: String, serverURL: URL, userId: String, username: String, displayName: String,
                spaces: [SyncSpace], addedAt: Date = Date(), deviceName: String? = nil,
                deviceId: String? = nil, email: String? = nil, signedInAt: Date? = nil,
                pinnedCertificate: String? = nil) {
        self.key = key
        self.serverURL = serverURL
        self.userId = userId
        self.username = username
        self.displayName = displayName
        self.spaces = spaces
        self.addedAt = addedAt
        self.deviceName = deviceName
        self.deviceId = deviceId
        self.email = email
        self.signedInAt = signedInAt
        self.pinnedCertificate = pinnedCertificate
    }

    public var id: String { key }

    /// Directory name and File Provider domain identifier (see ``AccountStore/key16(for:)``).
    public var key16: String { AccountStore.key16(for: key) }

    /// The accepted certificate, bound to host and port of ``serverURL``.
    public var pin: PinnedCertificate? { PinnedCertificate(server: serverURL, fingerprint: pinnedCertificate) }

    /// An account of an earlier version that still talks http to a server in the local network.
    /// It keeps working; the app advises to sign in again with https.
    public var isUnencrypted: Bool {
        serverURL.scheme?.lowercased() != "https" && !ServerURL.isThisDevice(serverURL.host(percentEncoded: false) ?? "")
    }

    /// `Synclet – <username>@<host>`.
    public var domainDisplayName: String {
        "Synclet – \(username)@\(ServerURL.displayHost(serverURL))"
    }

    private enum CodingKeys: String, CodingKey {
        case v, key, serverURL, userId, username, displayName, spaces, addedAt, deviceName, deviceId, email, signedInAt, pinnedCertificate, tokenHash
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        key = try c.decode(String.self, forKey: .key)
        serverURL = try c.decode(URL.self, forKey: .serverURL)
        userId = try c.decode(String.self, forKey: .userId)
        username = try c.decode(String.self, forKey: .username)
        displayName = try c.decode(String.self, forKey: .displayName)
        spaces = try c.decodeIfPresent([SyncSpace].self, forKey: .spaces) ?? [.personal()]
        addedAt = try c.decodeIfPresent(Date.self, forKey: .addedAt) ?? Date(timeIntervalSince1970: 0)
        deviceName = try c.decodeIfPresent(String.self, forKey: .deviceName)
        deviceId = try c.decodeIfPresent(String.self, forKey: .deviceId)
        email = try c.decodeIfPresent(String.self, forKey: .email)
        signedInAt = try c.decodeIfPresent(Double.self, forKey: .signedInAt).map(Date.init(timeIntervalSinceReferenceDate:))
        pinnedCertificate = try c.decodeIfPresent(String.self, forKey: .pinnedCertificate)
        tokenHash = try c.decodeIfPresent(String.self, forKey: .tokenHash)
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(StateFormat.version, forKey: .v)
        try c.encode(key, forKey: .key)
        try c.encode(serverURL, forKey: .serverURL)
        try c.encode(userId, forKey: .userId)
        try c.encode(username, forKey: .username)
        try c.encode(displayName, forKey: .displayName)
        try c.encode(spaces, forKey: .spaces)
        try c.encode(addedAt, forKey: .addedAt)
        try c.encodeIfPresent(deviceName, forKey: .deviceName)
        try c.encodeIfPresent(deviceId, forKey: .deviceId)
        try c.encodeIfPresent(email, forKey: .email)
        // Sub-second precision (the ISO 8601 dates of this file have whole seconds only).
        try c.encodeIfPresent(signedInAt?.timeIntervalSinceReferenceDate, forKey: .signedInAt)
        try c.encodeIfPresent(pinnedCertificate, forKey: .pinnedCertificate)
        try c.encodeIfPresent(tokenHash, forKey: .tokenHash)
    }
}

/// Sync state of one space (informational; the File Provider anchor is authoritative).
public struct SpaceSyncState: Codable, Sendable, Hashable {
    /// Last change cursor the extension reported to the system.
    public var cursor: String
    public var updatedAt: Date
    /// ``StateFormat/version`` (absent in files of earlier builds).
    public var v: Int? = StateFormat.version

    public init(cursor: String, updatedAt: Date = Date()) {
        self.cursor = cursor
        self.updatedAt = updatedAt
    }
}

/// Account metadata and per-space state in the app group container:
///
/// ```
/// accounts/<key16>/account.json
/// accounts/<key16>/spaces/<spaceId>/        (cursor state, pins, upload state …)
/// ```
///
/// `<key16>` = the first 16 hex characters of `sha256(accountKey)`.
public final class AccountStore: Sendable {
    /// Root of the shared container (parent of `accounts/`).
    public let directory: URL

    /// The app group container (`FileManager.containerURL(forSecurityApplicationGroupIdentifier:)`).
    /// Falls back to `Application Support/tech.jensk.synclet` when the group is not available
    /// (unsigned builds, tests).
    public convenience init(appGroup: String) {
        if let container = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: appGroup) {
            self.init(directory: container)
        } else {
            // App and extension would no longer share state – a signing/entitlement problem.
            Log.account.fault("app group \(appGroup, privacy: .public) unavailable; falling back to Application Support")
            self.init(directory: FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
                .appending(path: "tech.jensk.synclet", directoryHint: .isDirectory))
        }
    }

    /// Any directory (tests).
    public init(directory: URL) {
        self.directory = directory
    }

    /// `sha256(accountKey)` as hex, first 16 characters.
    public static func key16(for accountKey: String) -> String {
        SHA256.hash(data: Data(accountKey.utf8)).map { String(format: "%02x", $0) }.joined().prefix(16).description
    }

    private var accountsDirectory: URL { directory.appending(path: "accounts", directoryHint: .isDirectory) }

    /// `accounts/<key16>/`.
    public func accountDirectory(key: String) -> URL {
        accountDirectory(key16: Self.key16(for: key))
    }

    public func accountDirectory(key16: String) -> URL {
        accountsDirectory.appending(path: key16, directoryHint: .isDirectory)
    }

    private func accountFile(key16: String) -> URL {
        accountDirectory(key16: key16).appending(path: "account.json", directoryHint: .notDirectory)
    }

    private static let encoder: JSONEncoder = {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        return encoder
    }()

    private static func decoder() -> JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return decoder
    }

    // MARK: Accounts

    /// All stored accounts, oldest first.
    public func all() -> [StoredAccount] {
        let entries = (try? FileManager.default.contentsOfDirectory(
            at: accountsDirectory, includingPropertiesForKeys: nil, options: [.skipsHiddenFiles])) ?? []
        return entries
            .compactMap { account(key16: $0.lastPathComponent) }
            .sorted { ($0.addedAt, $0.key) < ($1.addedAt, $1.key) }
    }

    /// The account with this account key.
    public func account(key: String) -> StoredAccount? {
        account(key16: Self.key16(for: key)).flatMap { $0.key == key ? $0 : nil }
    }

    /// The account of a File Provider domain (identifier = key16).
    public func account(key16: String) -> StoredAccount? {
        guard let data = try? Data(contentsOf: accountFile(key16: key16)) else { return nil }
        return try? Self.decoder().decode(StoredAccount.self, from: data)
    }

    /// Whether there certainly is no account for this domain. `false` when the store cannot be
    /// read or holds an account file that does not decode: that account is not gone.
    func hasNoAccount(key16: String) -> Bool {
        guard let names = try? FileManager.default.contentsOfDirectory(atPath: accountsDirectory.path) else { return false }
        return !names.contains(key16) || !FileManager.default.fileExists(atPath: accountFile(key16: key16).path)
    }

    /// Inserts or replaces the account with the same key. A replaced account keeps its
    /// `addedAt` and its state directory (spaces, pins); a new one starts with an empty
    /// directory (leftovers of an earlier sign-in are removed).
    @discardableResult
    public func upsert(_ account: StoredAccount) throws -> StoredAccount {
        try Self.writing.withLock { try store(account) }
    }

    /// Changes a stored account; `nil` when it does not exist (any more). Without a change nothing is written.
    @discardableResult
    func update(key: String, _ change: (inout StoredAccount) -> Void) throws -> StoredAccount? {
        try Self.writing.withLock {
            guard let existing = account(key: key) else { return nil }
            var changed = existing
            change(&changed)
            return changed == existing ? existing : try store(changed)
        }
    }

    /// Accounts are only written by the app; its read-modify-writes must not undo each other.
    private static let writing = NSLock()

    private func store(_ account: StoredAccount) throws -> StoredAccount {
        var stored = account
        // Whole seconds: the JSON stores ISO 8601 without fractions.
        stored.addedAt = Date(timeIntervalSince1970: account.addedAt.timeIntervalSince1970.rounded(.down))
        let directory = accountDirectory(key: account.key)
        if let existing = self.account(key: account.key) {
            stored.addedAt = existing.addedAt
        } else if FileManager.default.fileExists(atPath: directory.path) {
            // A new account: whatever is left in its directory (an extension operation still
            // in flight at sign-out wrote a cursor, ledger or queue) must not be inherited.
            Log.account.info("clearing leftover state of a previous sign-in")
            try FileManager.default.removeItem(at: directory)
        }
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        try Self.encoder.encode(stored).write(to: accountFile(key16: stored.key16), options: .atomic)
        return stored
    }

    /// Removes the account and its whole state directory (spaces, pins, upload state).
    public func remove(key: String) throws {
        let directory = accountDirectory(key: key)
        guard FileManager.default.fileExists(atPath: directory.path) else { return }
        try FileManager.default.removeItem(at: directory)
    }

    // MARK: Per-space state

    /// `accounts/<key16>/spaces/<spaceId>/`, created on demand.
    public func spaceStateDirectory(key: String, spaceId: String) throws -> URL {
        let url = accountDirectory(key: key)
            .appending(path: "spaces", directoryHint: .isDirectory)
            .appending(path: Self.safeComponent(spaceId), directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    /// Stores the last cursor of a space (`spaces/<spaceId>/sync-state.json`).
    public func saveSyncState(_ state: SpaceSyncState, key: String, spaceId: String) throws {
        let file = try spaceStateDirectory(key: key, spaceId: spaceId).appending(path: "sync-state.json")
        try Self.encoder.encode(state).write(to: file, options: .atomic)
    }

    public func syncState(key: String, spaceId: String) -> SpaceSyncState? {
        guard let directory = try? spaceStateDirectory(key: key, spaceId: spaceId),
              let data = try? Data(contentsOf: directory.appending(path: "sync-state.json")) else { return nil }
        return try? Self.decoder().decode(SpaceSyncState.self, from: data)
    }

    /// A file system safe directory name for a space id.
    static func safeComponent(_ id: String) -> String {
        var allowed = CharacterSet.alphanumerics
        allowed.insert(charactersIn: "-_")
        let encoded = id.addingPercentEncoding(withAllowedCharacters: allowed) ?? id
        return encoded.isEmpty ? "_" : encoded
    }
}
