import FileProvider
import Foundation

/// Control of the File Provider domains (replaceable in tests).
public protocol FileProviderDomainControlling: Sendable {
    func addDomain(identifier: String, displayName: String) async throws
    /// Returns where preserved changes are, if there were any. Throws when the domain was not removed.
    func removeDomain(identifier: String, _ removal: DomainRemoval) async throws -> URL?
    func domainIdentifiers() async throws -> [String]
    /// Lets the system re-enumerate a container (`.workingSet`, `.rootContainer`, …).
    func signalEnumerator(domainIdentifier: String, container: NSFileProviderItemIdentifier) async
}

/// Default: `NSFileProviderManager`.
public struct SystemFileProviderDomains: FileProviderDomainControlling {
    public init() {}

    private func domain(_ identifier: String, displayName: String = "") -> NSFileProviderDomain {
        NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier(identifier), displayName: displayName)
    }

    public func addDomain(identifier: String, displayName: String) async throws {
        try await NSFileProviderManager.add(domain(identifier, displayName: displayName))
    }

    public func removeDomain(identifier: String, _ removal: DomainRemoval) async throws -> URL? {
        let existing: [NSFileProviderDomain]
        do {
            existing = try await NSFileProviderManager.domains()
        } catch let error as NSFileProviderError where error.code == .providerNotFound {
            return nil // no extension, no domains
        }
        guard let match = existing.first(where: { $0.identifier.rawValue == identifier }) else { return nil }
        guard case .preservingChanges(let folder) = removal else {
            try await NSFileProviderManager.remove(match, mode: .removeAll)
            return nil
        }
        #if os(macOS)
        _ = folder
        return try await NSFileProviderManager.remove(match, mode: .preserveDirtyUserData)
        #else
        // `.preserveDirtyUserData` does not exist on iOS.
        guard let manager = NSFileProviderManager(for: match) else { throw PendingChangesUnreadable() }
        let enumerator = manager.enumeratorForPendingItems()
        guard let pending = await PendingItems.read(enumerator, timeout: .seconds(10)),
              !enumerator.isMaximumSizeReached else { throw PendingChangesUnreadable() }
        let root = pending.isEmpty ? nil : try? await manager.getUserVisibleURL(for: .rootContainer)
        try await PendingChangesExporter(root: root) { try await manager.getUserVisibleURL(for: $0) }
            .export(pending, into: folder)
        try await NSFileProviderManager.remove(match, mode: .removeAll)
        return folder.exists ? folder.url : nil
        #endif
    }

    public func domainIdentifiers() async throws -> [String] {
        try await NSFileProviderManager.domains().map(\.identifier.rawValue)
    }

    public func signalEnumerator(domainIdentifier: String, container: NSFileProviderItemIdentifier) async {
        guard let manager = NSFileProviderManager(for: domain(domainIdentifier)) else { return }
        try? await manager.signalEnumerator(for: container)
    }
}

/// The server says it is the server of an account stored with another address.
public struct AccountAddressConflict: Error, Sendable, Equatable, LocalizedError {
    /// `<username>@<host[:port]>` of the stored account.
    public var account: String

    public init(account: String) { self.account = account }

    public var errorDescription: String? {
        String(format: L10n.string("account.otherAddress", "This account is already set up as “%@”. If the server’s address has changed, choose “Sign In Again” for it under “Accounts” and enter the new address."), account)
    }
}

/// Adds and removes Synclet accounts: device registration, token, metadata and the
/// File Provider domain (one per account). Shared by the macOS and iOS apps.
///
/// - Account key = `SyncAccount.organizationId` (`<serverId>:<userId>`).
/// - Domain identifier = ``AccountStore/key16(for:)`` of the key, display name
///   `Synclet – <username>@<host>`.
/// - Signing in again with the same key replaces the token and metadata and keeps the
///   existing domain (no second domain, no re-download of pinned content). Another address for
///   a stored account needs the user's "Sign In Again" for exactly this account.
public final class AccountManager: Sendable {
    public let credentials: CredentialStore
    public let accounts: AccountStore
    private let domains: FileProviderDomainControlling
    /// Replaces the network in tests; `nil`: ``AccountSessions``.
    private let session: URLSession?
    private let deviceName: String
    private let installationID: @Sendable () async -> String?

    /// - Parameters:
    ///   - deviceName: name registered at the server (default: the computer name).
    ///   - installationID: hashed installation id (default: ``InstallationID/current()``).
    public init(credentials: CredentialStore, accounts: AccountStore,
                domains: FileProviderDomainControlling = SystemFileProviderDomains(),
                session: URLSession? = nil,
                deviceName: String = AccountManager.defaultDeviceName(),
                installationID: @escaping @Sendable () async -> String? = { await MainActor.run { InstallationID.current() } }) {
        self.credentials = credentials
        self.accounts = accounts
        self.domains = domains
        self.session = session
        self.deviceName = deviceName
        self.installationID = installationID
    }

    /// The computer name (macOS), else a generic name.
    public static func defaultDeviceName() -> String {
        #if os(macOS)
        if let name = Host.current().localizedName, !name.isEmpty { return name }
        return "Mac"
        #else
        return ProcessInfo.processInfo.hostName
        #endif
    }

    /// Registers this device with the login's access token, fetches `/account`, stores
    /// token and metadata (upsert by account key) and adds the domain unless it exists.
    /// Finally ends the login session (the refresh token is not needed any more).
    ///
    /// - Parameters:
    ///   - pin: the certificate the user accepted for `server` (`nil`: the system trusts it).
    ///   - signInAgainKey: the account the user chose "Sign In Again" for; only its address may change.
    /// - Throws: ``AccountAddressConflict`` when `server` names a stored account of another address.
    @discardableResult
    public func add(server: URL, tokens: AppTokens, pin: PinnedCertificate? = nil,
                    signInAgainKey: String? = nil) async throws -> StoredAccount {
        let connection = SignInConnection(server: server, pin: pin, session: session)
        // Its session ends with it; `auth` needs it until the end.
        defer { withExtendedLifetime(connection) {} }
        let auth = AuthAPI(session: connection.session)
        // Before the registration: that ends the stored account's own sign-in when it is the same server.
        if accounts.all().contains(where: { isConflict($0, server: server, signInAgainKey: signInAgainKey) }),
           let account = try? await SyncAPIClient(baseURL: server, token: tokens.accessToken, session: connection.session).account() {
            do {
                try checkAddress(key: account.organizationId, server: server, signInAgainKey: signInAgainKey)
            } catch {
                await auth.endSession(server: server, refreshToken: tokens.refreshToken)
                throw error
            }
        }
        let registration = try await auth.registerDevice(server: server, accessToken: tokens.accessToken,
                                                         name: deviceName, installationId: await installationID())
        // The login session is not needed after the registration – end it whatever happens next.
        do {
            let stored = try await activate(registration: registration, connection: connection, signInAgainKey: signInAgainKey)
            await auth.endSession(server: server, refreshToken: tokens.refreshToken)
            return stored
        } catch {
            await auth.endSession(server: server, refreshToken: tokens.refreshToken)
            Log.account.error("adding the account failed: \(String(describing: error), privacy: .public)")
            throw error
        }
    }

    private func isConflict(_ account: StoredAccount, server: URL, signInAgainKey: String?) -> Bool {
        account.key != signInAgainKey && !UploadRequestBuilder.isSameOrigin(account.serverURL, server)
    }

    /// The key is the server's own claim: it does not get the account of another address.
    private func checkAddress(key: String, server: URL, signInAgainKey: String?) throws {
        guard let existing = accounts.account(key: key),
              isConflict(existing, server: server, signInAgainKey: signInAgainKey) else { return }
        throw AccountAddressConflict(account: "\(existing.username)@\(ServerURL.displayHost(existing.serverURL))")
    }

    /// Stores account and token of a sign-in. The account first: until its token follows, app and
    /// extensions find no usable one (``CredentialStore/lookupToken(for:origin:in:)``), and never
    /// send the new token to the previous address. If the token cannot be stored, nothing changes.
    private func store(_ account: StoredAccount, token: String) throws -> StoredAccount {
        let previous = accounts.account(key: account.key)
        var account = account
        account.tokenHash = StoredAccount.hash(ofToken: token)
        let stored = try accounts.upsert(account)
        do {
            try credentials.save(token: token, for: account.key)
        } catch {
            if let previous { try? accounts.upsert(previous) } else { try? accounts.remove(key: account.key) }
            throw error
        }
        return stored
    }

    /// Second half of ``add(server:tokens:)``. If `addDomain` fails, token and metadata
    /// stay stored; ``restoreMissingDomains()`` (called at app start) adds the domain later.
    private func activate(registration: SyncDeviceRegistration, connection: SignInConnection,
                          signInAgainKey: String?) async throws -> StoredAccount {
        let server = connection.server
        let deviceClient = SyncAPIClient(baseURL: server, token: registration.token, session: connection.session)
        // `/account` with the new device token (authoritative for `spaces`); the
        // registration's copy is the fallback.
        let account = (try? await deviceClient.account()) ?? registration.account
        let key = account.organizationId
        // Re-login of a known account: remember the previous device token to revoke it.
        let previous = accounts.account(key: key)
        var previousToken: String?
        if let previous, case .found(let token) = credentials.lookupToken(for: key, origin: previous.serverURL, in: accounts) {
            previousToken = token
        }

        let stored: StoredAccount
        do {
            try checkAddress(key: key, server: server, signInAgainKey: signInAgainKey)
            // Every operation that started before this moment may still hold the previous token.
            let tokenStoredAt = Date()
            stored = try store(StoredAccount(
                key: key, serverURL: server, userId: account.userId, username: account.slug,
                displayName: account.displayName, spaces: account.spaces,
                deviceName: registration.device.name, deviceId: registration.device.id, email: account.email,
                signedInAt: tokenStoredAt, pinnedCertificate: connection.pin?.fingerprint), token: registration.token)
        } catch {
            // Nothing was stored ⇒ sign the device out again.
            await Self.bestEffort(timeout: .seconds(3)) { try? await deviceClient.revokeCurrentDevice() }
            throw error
        }
        if let pin = connection.pin { try accept(pin, server: server) }
        CertificateSignal.clear(accounts: accounts, key: key)

        // Sign the previous device out (best effort, bounded).
        // The server may already have revoked it (same installationId, §2.2) – that is fine.
        if let previousToken, previousToken != registration.token {
            // At the previous address only the previously accepted certificate counts.
            let previousConnection = previous.flatMap {
                UploadRequestBuilder.isSameOrigin($0.serverURL, server) ? nil
                    : SignInConnection(server: $0.serverURL, pin: $0.pin, session: session)
            } ?? connection
            let previousClient = SyncAPIClient(baseURL: previousConnection.server, token: previousToken,
                                               session: previousConnection.session)
            await Self.bestEffort(timeout: .seconds(3)) {
                try? await previousClient.revokeCurrentDevice()
                withExtendedLifetime(previousConnection) {}
            }
        }

        try await ensureDomain(stored)
        return stored
    }

    // MARK: - Server certificate

    /// The session of an account's connections: system-trusted certificates and the account's own pinned one.
    public func session(for key: String, _ purpose: AccountSessions.Purpose = .api) -> URLSession {
        session ?? AccountSessions.session(for: key, in: accounts, purpose)
    }

    /// After a refused certificate: connects without credentials and, when the certificate is
    /// still neither trusted nor the accepted one, asks the user. Accepting stores it; syncing goes
    /// on with the next connection. Only for the app, on the user's request.
    /// - Throws: ``CertificateError``, or ``SyncAPIError`` when the server cannot be reached.
    public func checkCertificate(key: String, connection: SignInConnection? = nil,
                                 confirm: @MainActor @Sendable (CertificatePrompt) async -> Bool) async throws {
        guard let account = accounts.account(key: key) else { return }
        let connection = connection ?? SignInConnection(server: account.serverURL, pin: account.pin, session: session)
        try await connection.establish(previousFingerprint: account.pin?.fingerprint, isSignIn: false, confirm: confirm)
        if let pin = connection.pin, pin != account.pin { try accept(pin, server: account.serverURL) }
        CertificateSignal.clear(accounts: accounts, key: key)
    }

    /// Stores the accepted certificate with every account of this origin.
    private func accept(_ pin: PinnedCertificate, server: URL) throws {
        for account in accounts.all() where UploadRequestBuilder.isSameOrigin(account.serverURL, server) {
            try accounts.update(key: account.key) {
                guard $0.serverURL == account.serverURL else { return }
                $0.pinnedCertificate = pin.fingerprint
            }
            CertificateSignal.clear(accounts: accounts, key: account.key)
        }
    }

    /// Stores an account whose device token was registered elsewhere (the iOS app's DEBUG
    /// test login with `-SyncletTestToken`): `GET /account` with the token, then token,
    /// metadata (upsert by account key) and the domain unless it exists. Nothing is
    /// registered or revoked; a rejected token stores nothing.
    @discardableResult
    public func addRegistered(server: URL, deviceToken: String) async throws -> StoredAccount {
        let account = try await SyncAPIClient(baseURL: server, token: deviceToken, session: session ?? .shared).account()
        let key = account.organizationId
        let tokenStoredAt = Date()
        let stored = try store(StoredAccount(
            key: key, serverURL: server, userId: account.userId, username: account.slug,
            displayName: account.displayName, spaces: account.spaces, deviceName: deviceName,
            email: account.email, signedInAt: tokenStoredAt), token: deviceToken)
        try await ensureDomain(stored)
        return stored
    }

    /// Adds the account's domain unless the system already has it.
    private func ensureDomain(_ stored: StoredAccount) async throws {
        let existing = (try? await domains.domainIdentifiers()) ?? []
        if !existing.contains(stored.key16) {
            try await domains.addDomain(identifier: stored.key16, displayName: stored.domainDisplayName)
        }
    }

    /// Signs an account out: removes the domain, then `DELETE /devices/current` (best effort,
    /// at most `timeout`), the token and the account's state directory (spaces, pins).
    ///
    /// Returns where changes that were not uploaded yet were kept (`nil`: there were none).
    /// Throws when the domain could not be removed; the account then stays signed in.
    @discardableResult
    public func remove(key: String, _ removal: DomainRemoval = .preservingChanges(PreservedFolder()),
                       timeout: Duration = .seconds(3)) async throws -> URL? {
        let preserved: URL?
        do {
            preserved = try await domains.removeDomain(identifier: AccountStore.key16(for: key), removal)
        } catch {
            Log.account.error("domain not removed; account kept: \(String(describing: error), privacy: .public)")
            throw error
        }
        if let account = accounts.account(key: key),
           case .found(let token) = credentials.lookupToken(for: key, origin: account.serverURL, in: accounts) {
            let client = SyncAPIClient(baseURL: account.serverURL, token: token, session: session(for: key))
            await Self.bestEffort(timeout: timeout) { try? await client.revokeCurrentDevice() }
        }
        credentials.delete(for: key)
        try? accounts.remove(key: key)
        return preserved
    }

    /// Removes domains without a stored account (left behind by a sign-out whose domain
    /// removal failed). Changes in them are preserved; returns where. A domain that cannot be
    /// removed is tried again with the next call.
    @discardableResult
    public func removeOrphanDomains() async throws -> [URL] {
        var preserved: [URL] = []
        for identifier in try await domains.domainIdentifiers() where accounts.hasNoAccount(key16: identifier) {
            let folder = PreservedFolder()
            do {
                if let url = try await domains.removeDomain(identifier: identifier, .preservingChanges(folder)) {
                    preserved.append(url)
                }
                Log.account.info("removed a domain without an account")
            } catch {
                folder.discard()
                Log.account.error("orphan domain not removed: \(String(describing: error), privacy: .public)")
            }
        }
        return preserved
    }

    /// Runs `operation`, giving up after `timeout`.
    private static func bestEffort(timeout: Duration, _ operation: @escaping @Sendable () async -> Void) async {
        await withTaskGroup(of: Void.self) { group in
            group.addTask { await operation() }
            group.addTask { try? await Task.sleep(for: timeout) }
            await group.next()
            group.cancelAll()
        }
    }

    /// The File Provider domain of an account.
    public func domain(for key: String) -> NSFileProviderDomain {
        let displayName = accounts.account(key: key)?.domainDisplayName ?? "Synclet"
        return NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier(AccountStore.key16(for: key)),
                                    displayName: displayName)
    }

    /// API client of an account; reads the token from the keychain on every request.
    public func client(for key: String) -> SyncAPIClient? {
        guard let account = accounts.account(key: key) else { return nil }
        let (credentials, accounts, server) = (credentials, accounts, account.serverURL)
        return SyncAPIClient(baseURL: server, token: { try credentials.requestToken(for: key, origin: server, in: accounts) },
                             session: session(for: key))
    }

    /// Re-adds domains of stored accounts that the system lost. Returns the keys restored.
    @discardableResult
    public func restoreMissingDomains() async throws -> [String] {
        let existing = Set(try await domains.domainIdentifiers())
        var restored: [String] = []
        for account in accounts.all() where !existing.contains(account.key16) {
            try await domains.addDomain(identifier: account.key16, displayName: account.domainDisplayName)
            restored.append(account.key)
        }
        return restored
    }

    /// Updates the stored spaces of an account; returns `true` when they changed
    /// (the caller then signals the root container).
    @discardableResult
    public func updateSpaces(key: String, spaces: [SyncSpace]) throws -> Bool {
        var changed = false
        try accounts.update(key: key) { account in
            changed = account.spaces != spaces
            account.spaces = spaces
        }
        return changed
    }
}

#if os(iOS)
import UIKit

extension AccountManager {
    /// The device name shown in the web's device list ("Jens' iPhone"). The iOS app passes
    /// it into `init(deviceName:)`.
    @MainActor public static func iOSDeviceName() -> String {
        let name = UIDevice.current.name
        if !name.isEmpty { return name }
        return UIDevice.current.userInterfaceIdiom == .pad ? "iPad" : "iPhone"
    }
}
#endif
