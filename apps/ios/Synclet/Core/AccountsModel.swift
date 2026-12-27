import FileProvider
import Foundation
import Observation
import os
import SyncletKit

/// State of an account in the account list.
enum AccountStatus: Equatable, Sendable {
    case ok
    /// The server rejected the device token (or none is stored) ⇒ "Sign In Again" (keeps the domain).
    case signInRequired
    /// The server's certificate is not (any more) trusted: nothing is sent until the user
    /// accepts it or the server has a trusted one. `changed`: another one was accepted before.
    case certificateRefused(changed: Bool)

    var label: String {
        switch self {
        case .ok: return String(localized: "Signed in")
        case .signInRequired: return String(localized: "Sign-in required")
        case .certificateRefused(true): return String(localized: "The server’s certificate has changed")
        case .certificateRefused(false): return String(localized: "The server’s certificate is not trusted")
        }
    }
}

/// An account of the app.
struct AccountEntry: Identifiable, Equatable, Sendable {
    var account: StoredAccount
    var status: AccountStatus

    var id: String { account.key }
    /// `<username>@<host[:port]>`.
    var title: String {
        #if DEBUG
        if let host = TestLogin.displayHost { return "\(account.username)@\(host)" }
        #endif
        return "\(account.username)@\(ServerURL.displayHost(account.serverURL))"
    }
}

/// Lifting the system's throttling of failed File Provider operations (replaceable in tests).
protocol FileProviderResolving: Sendable {
    /// After a new sign-in: `.notAuthenticated` resolved, working set signalled.
    func resolveAuthentication(domain: NSFileProviderDomain) async
    /// The server is reachable again: `.serverUnreachable` and `.insufficientQuota` resolved.
    func resolveTransientErrors(domain: NSFileProviderDomain) async
}

struct SystemFileProviderResolver: FileProviderResolving {
    func resolveAuthentication(domain: NSFileProviderDomain) async {
        guard let manager = NSFileProviderManager(for: domain) else { return }
        do {
            try await manager.signalErrorResolved(NSFileProviderError(.notAuthenticated))
        } catch {
            Logger.app.error("signalErrorResolved failed: \(String(describing: error), privacy: .public)")
        }
        try? await manager.signalEnumerator(for: .workingSet)
    }

    func resolveTransientErrors(domain: NSFileProviderDomain) async {
        guard let manager = NSFileProviderManager(for: domain) else { return }
        for code in [NSFileProviderError.Code.serverUnreachable, .insufficientQuota] {
            do {
                try await manager.signalErrorResolved(NSFileProviderError(code))
            } catch {
                Logger.app.error("signalErrorResolved(\(code.rawValue, privacy: .public)) failed: \(String(describing: error), privacy: .public)")
            }
        }
    }
}

/// Accounts, their status, the selected account and the foreground monitors.
@MainActor
@Observable
final class AccountsModel {
    /// `UserDefaults` key of ``selectedKey``.
    static let selectedAccountKey = "selectedAccount"

    private(set) var entries: [AccountEntry] = []
    /// The question about an account's changed certificate (dialog of the account list).
    let certificateConfirmation = CertificateConfirmation()
    /// Why a certificate check failed; shown once.
    var certificateError: String?
    /// Called with the key after a certificate check succeeded (waiting uploads start at once).
    @ObservationIgnored var onCertificateAccepted: ((String) async -> Void)?
    /// The account the browser shows; persisted. Always one of ``entries`` (or `nil` without accounts).
    var selectedKey: String? {
        didSet {
            guard selectedKey != oldValue else { return }
            defaults.set(selectedKey, forKey: Self.selectedAccountKey)
        }
    }
    /// One monitor per signed-in account while the app is active (empty in the background).
    private(set) var monitors: [String: ForegroundMonitor] = [:]
    /// The address each monitor's stream goes to.
    @ObservationIgnored private var monitoredServers: [String: URL] = [:]

    @ObservationIgnored let manager: AccountManager
    @ObservationIgnored let resolver: FileProviderResolving
    @ObservationIgnored private let defaults: UserDefaults
    /// Builds an account's monitor; set by ``startMonitoring(factory:)``, `nil` in the background.
    @ObservationIgnored private var makeMonitor: ((StoredAccount) -> ForegroundMonitor)?
    @ObservationIgnored private var subscribers: [UUID: AsyncStream<String>.Continuation] = [:]
    /// Called with the key after a sign-in (uploads refused with the previous token go on).
    @ObservationIgnored var onSignIn: ((String) async -> Void)?
    /// Called with the key after an account was signed out (the upload center drops its uploads).
    @ObservationIgnored var onSignOut: ((String) async -> Void)?
    /// Called before a sign-out that preserves changes: copies what is not uploaded yet (the
    /// upload center's files) into the folder, or throws to stop the sign-out.
    @ObservationIgnored var preserveChanges: ((String, PreservedFolder) throws -> Void)?
    /// Folder with the changes a sign-out (or the clean-up at launch) kept; shown until dismissed.
    var savedChanges: URL?
    /// Removes opened files and thumbnails on sign-out (spec §2.2: the account's data goes;
    /// the caches are not keyed for a per-account sweep, so all of them are cleared).
    @ObservationIgnored private let clearCaches: () async -> Void

    init(manager: AccountManager, resolver: FileProviderResolving = SystemFileProviderResolver(),
         defaults: UserDefaults = .standard,
         clearCaches: (() async -> Void)? = nil) {
        self.manager = manager
        self.resolver = resolver
        self.defaults = defaults
        self.clearCaches = clearCaches ?? {
            await FileCache.shared.clear()
            await ThumbnailCache.shared.clear()
        }
        selectedKey = defaults.string(forKey: Self.selectedAccountKey)
        reload()
    }

    /// Root of the app group container (parent of `accounts/`), where the extension's signals live.
    var container: URL { manager.accounts.directory }

    func entry(key: String) -> AccountEntry? { entries.first { $0.id == key } }

    var selectedEntry: AccountEntry? { selectedKey.flatMap(entry(key:)) }

    // MARK: - List

    /// Reads the accounts and the extension's auth-failure markers; keeps the selection valid.
    func reload() {
        entries = manager.accounts.all().map { account in
            let failed = AuthFailureSignal.pending(container: container, key16: account.key16) != nil
            // Only a missing token asks for a sign-in; a keychain read error is transient.
            // One of another address is as good as none (a sign-in that was interrupted while it was stored).
            let token = manager.credentials.lookupToken(for: account.key, origin: account.serverURL, in: manager.accounts)
            let missingToken = token == .notFound || token == .otherOrigin
            let refused = CertificateSignal.isPending(accounts: manager.accounts, key: account.key)
            return AccountEntry(account: account, status: failed || missingToken ? .signInRequired
                                : refused ? .certificateRefused(changed: account.pin != nil) : .ok)
        }
        if selectedKey.flatMap(entry(key:)) == nil {
            selectedKey = entries.first?.id
        }
        syncMonitors()
    }

    /// Darwin notification of the extension (or scene activation): re-read the markers.
    func processAuthFailures() {
        reload()
    }

    // MARK: - Add / sign out

    /// Adds (or replaces) the account of a finished browser login and selects it. Signing in
    /// again clears the auth-failure marker and keeps the domain.
    @discardableResult
    func add(server: URL, tokens: AppTokens, pin: PinnedCertificate? = nil,
             signInAgainKey: String? = nil) async throws -> StoredAccount {
        let stored = try await manager.add(server: server, tokens: tokens, pin: pin, signInAgainKey: signInAgainKey)
        await didSignIn(stored)
        return stored
    }

    /// Shared tail of every sign-in (also the DEBUG test login).
    func didSignIn(_ stored: StoredAccount) async {
        AuthFailureSignal.clear(container: container, key16: stored.key16)
        let existingMonitor = monitors[stored.key]
        reload()
        selectedKey = stored.key
        // A monitor from before the sign-in reconnects with the new token (also out of `.authFailed`).
        if let existingMonitor, monitors[stored.key] === existingMonitor { existingMonitor.restart() }
        // Let the system retry what failed while the token was rejected.
        await resolver.resolveAuthentication(domain: manager.domain(for: stored.key))
        // Requests during the sign-in, or still to a previous address, failed as "not reachable".
        await resolver.resolveTransientErrors(domain: manager.domain(for: stored.key))
        await onSignIn?(stored.key)
    }

    /// Signs out: removes the domain, revokes the device (best effort), removes token and state,
    /// and clears the opened-file and thumbnail caches. Changes that are not uploaded yet are
    /// copied to ``savedChanges`` first, unless `discardingChanges`. Throws when that or the
    /// removal of the domain fails; the account then stays. The selection moves to the next account in
    /// the list (the previous one for the last).
    func signOut(key: String, discardingChanges: Bool = false, savingIn parent: URL = .documentsDirectory) async throws {
        let key16 = AccountStore.key16(for: key)
        let wasSelected = selectedKey == key
        let index = entries.firstIndex { $0.id == key }
        monitors[key]?.stop()
        monitors[key] = nil
        let folder = PreservedFolder(in: parent)
        do {
            if discardingChanges {
                try await manager.remove(key: key, .discardingChanges)
            } else {
                try preserveChanges?(key, folder)
                try await manager.remove(key: key, .preservingChanges(folder))
            }
        } catch {
            folder.discard()
            reload()
            throw error
        }
        if folder.exists { savedChanges = folder.url }
        AuthFailureSignal.clear(container: container, key16: key16)
        ErrorLog(container: container).remove(accountKey: key)
        await clearCaches()
        if wasSelected { selectedKey = nil }
        reload()
        if wasSelected, let index, !entries.isEmpty {
            selectedKey = entries[min(index, entries.count - 1)].id
        }
        await onSignOut?(key)
    }

    // MARK: - Server certificate

    /// "Check Certificate": asks the user when the certificate is still not trusted; accepting it
    /// lets the account go on. Errors end up in ``certificateError``.
    func checkCertificate(key: String) async {
        do {
            try await manager.checkCertificate(key: key) { [certificateConfirmation] in await certificateConfirmation.ask($0) }
        } catch CertificateError.declined {
            return
        } catch is CancellationError {
            return
        } catch {
            certificateError = error.localizedDescription
            return
        }
        reload()
        monitors[key]?.restart()
        await resolver.resolveTransientErrors(domain: manager.domain(for: key))
        await onCertificateAccepted?(key)
    }

    // MARK: - Foreground monitors

    /// App active: one ``ForegroundMonitor`` per signed-in account (tests pass a factory).
    func startMonitoring(factory: ((StoredAccount) -> ForegroundMonitor)? = nil) {
        makeMonitor = factory ?? { [weak self, manager, resolver] account in
            ForegroundMonitor.live(account: account, manager: manager, resolver: resolver) {
                self?.processAuthFailures()
            }
        }
        syncMonitors()
    }

    /// App in the background: all streams and polling stop.
    func stopMonitoring() {
        for monitor in monitors.values { monitor.stop() }
        monitors = [:]
        makeMonitor = nil
    }

    /// New accounts get a monitor, removed ones lose theirs, accounts that need a sign-in
    /// suspend. Leaving `.authFailed` is explicit (``didSignIn(_:)``), so a rejected token
    /// never reconnects in a loop.
    private func syncMonitors() {
        guard let makeMonitor else { return }
        let keys = Set(entries.map(\.id))
        for (key, monitor) in monitors where !keys.contains(key) {
            monitor.stop()
            monitors[key] = nil
        }
        for entry in entries {
            let monitor: ForegroundMonitor
            if let existing = monitors[entry.id], monitoredServers[entry.id] != entry.account.serverURL {
                existing.stop() // its stream goes to the previous address
                monitors[entry.id] = nil
            }
            if let existing = monitors[entry.id] {
                monitor = existing
            } else {
                monitor = makeMonitor(entry.account)
                monitor.onChange = { [weak self] key in self?.publishChange(key) }
                // New or lost spaces, changed rights: the browser and the sidebar follow.
                monitor.onSpacesChanged = { [weak self] in self?.reload() }
                monitors[entry.id] = monitor
                monitoredServers[entry.id] = entry.account.serverURL
                // A refused certificate goes on trying: it recovers by itself when the server's is fine again.
                if entry.status != .signInRequired { monitor.start() }
            }
            if entry.status == .signInRequired, monitor.state != .authFailed {
                monitor.suspendForSignIn()
            }
        }
    }

    // MARK: - Change events

    /// The account key each time a monitor sees a change. Every access returns a new
    /// subscriber; each one receives every change (broadcast).
    var changeEvents: AsyncStream<String> {
        let id = UUID()
        let (stream, continuation) = AsyncStream.makeStream(of: String.self, bufferingPolicy: .bufferingNewest(16))
        continuation.onTermination = { [weak self] _ in
            Task { @MainActor in self?.subscribers[id] = nil }
        }
        subscribers[id] = continuation
        return stream
    }

    /// Number of live ``changeEvents`` subscribers (tests).
    var subscriberCount: Int { subscribers.count }

    /// A change made by the app itself (a finished upload): visible folders of the account reload.
    func notifyChange(_ key: String) {
        publishChange(key)
    }

    private func publishChange(_ key: String) {
        for continuation in subscribers.values { continuation.yield(key) }
    }
}
