import Foundation
import Observation
import os
import PhotosUI
import SwiftUI
import SyncletKit
import UIKit

/// What ``UploadCenter`` needs of a ``BackgroundUploader`` (replaced in tests).
@MainActor
protocol UploadDriving: AnyObject {
    func pump() async
    func cancel(id: String) async
    func handleBackgroundEvents(completion: @escaping @Sendable () -> Void)
    /// Gives the session up once its running tasks finished (drain-only share uploader).
    func relinquish()
    var isInvalidated: Bool { get }
    /// Starts nothing until ``resume()``.
    func pause()
    func resume()
    /// Pauses and hands running entries back to `waiting` for the other uploader.
    func yieldRunning(onlyUnstarted: Bool) async
}

extension BackgroundUploader: UploadDriving {}

/// The app's side of the upload queue (spec §2.6): enqueues picked files and photos, drives
/// the app's ``BackgroundUploader`` (`tech.jensk.synclet.upload.app`) and publishes the
/// entries for the uploads list and the badges.
///
/// While the app is active, uploads run in a foreground session (`foregroundUploader`, owner
/// `tech.jensk.synclet.upload.app.foreground`): the system may hold a background session's
/// tasks for minutes before it starts them, also while the app is open. Going to the background,
/// the foreground uploader yields its uploads to the background session (tus continues at the
/// server's offset); becoming active again, the background uploader yields the uploads the
/// system has not started yet. The paused uploader starts nothing but records completions.
///
/// The list is re-read on every change the uploader reports and on the Share extension's
/// Darwin notification (``UploadSignal/notificationName``). An entry that turns `done` signals
/// its account's working set once and reloads visible folders of that account.
///
/// The Share extension's session (`tech.jensk.synclet.upload.share`) is attached only for a
/// while, through a drain-only ``BackgroundUploader``: when the system hands the app its events
/// (the extension is gone), and to cancel a share-owned upload ("Cancel", sign-out). The
/// drain-only uploader records final results and hands every next step to the app's uploader;
/// afterwards the session is relinquished, so the extension can use it again.
@MainActor
@Observable
final class UploadCenter {
    static let shared = UploadCenter.live()

    /// `UserDefaults` key of the setting "Upload Photos as JPEG".
    static let photosAsJPEGKey = "uploadPhotosAsJPEG"

    /// Newest first.
    private(set) var entries: [UploadEntry] = []
    /// Bytes sent per `uploading` entry (from the uploader's progress).
    private(set) var bytesSent: [String: Int64] = [:]
    /// Problem of the last enqueue (some sources could not be read); shown once.
    var notice: String?

    var activeCount: Int { entries.filter { $0.status == .waiting || $0.status == .uploading }.count }
    var failedCount: Int { entries.filter { $0.status == .failed }.count }

    /// Running plus failed uploads (badge); `nil` counts all accounts.
    func badgeCount(accountKey: String? = nil) -> Int {
        entries.filter { entry in
            (accountKey == nil || entry.accountKey == accountKey) && entry.status != .done
        }.count
    }

    /// Progress of an entry in `0…1`; `nil` while unknown (waiting, or a tus upload being created).
    func fraction(for entry: UploadEntry) -> Double? {
        switch entry.status {
        case .done: return 1
        case .failed, .waiting: return nil
        case .uploading:
            let sent = max(bytesSent[entry.id] ?? 0, entry.tusOffset)
            guard entry.size > 0 else { return nil }
            return min(1, Double(sent) / Double(entry.size))
        }
    }

    @ObservationIgnored let queue: UploadQueue
    @ObservationIgnored private(set) var uploader: UploadDriving!
    /// Runs the uploads while the app is active (`nil`: the background uploader does everything).
    @ObservationIgnored private(set) var foregroundUploader: UploadDriving?
    @ObservationIgnored private let signal: (String) async -> Void
    @ObservationIgnored private let defaults: UserDefaults
    @ObservationIgnored private let makeShareUploader: ((UploadCenter) -> UploadDriving)?
    /// Attached to the Share extension's session while its events are handled or a share-owned
    /// upload is cancelled; dropped once the session is invalid.
    @ObservationIgnored private(set) var shareUploader: UploadDriving?
    /// The system's handler for the share session's events is outstanding (do not relinquish yet).
    @ObservationIgnored private var shareEventsPending = false
    /// Last seen status per entry (finished uploads are signalled on the transition).
    @ObservationIgnored private var knownStatus: [String: UploadStatus] = [:]
    @ObservationIgnored private let startedAt = Date()
    @ObservationIgnored private var scheduledPump: Task<Void, Never>?
    @ObservationIgnored private var observingDarwin = false
    @ObservationIgnored private var sessionSwitch: Task<Void, Never>?

    nonisolated private static let log = Logger(subsystem: "tech.jensk.synclet", category: "uploads")

    /// - Parameters:
    ///   - signal: called once per account when an upload finished (working set + visible folders).
    ///   - uploader: builds the app's background uploader (it reports back to the center).
    ///   - foregroundUploader: builds the uploader of the foreground session (see the type's documentation).
    ///   - shareUploader: builds a drain-only uploader for the Share extension's session; it reports
    ///     changes through ``shareUploaderChanged(_:)`` and its end through ``shareUploaderInvalidated()``.
    init(queue: UploadQueue, defaults: UserDefaults = .standard, signal: @escaping (String) async -> Void,
         shareUploader: ((UploadCenter) -> UploadDriving)? = nil,
         foregroundUploader: ((UploadCenter) -> UploadDriving)? = nil,
         uploader: (UploadCenter) -> UploadDriving) {
        self.queue = queue
        self.defaults = defaults
        self.signal = signal
        makeShareUploader = shareUploader
        self.uploader = uploader(self)
        self.foregroundUploader = foregroundUploader?(self)
        // Until the app is active (``didBecomeActive()``) the background uploader runs everything.
        self.foregroundUploader?.pause()
        reload()
    }

    /// The process-wide center over the app group's queue.
    private static func live() -> UploadCenter {
        let environment = AppEnvironment.shared
        let appGroup = environment.configuration.appGroup
        let queue = UploadQueue(appGroup: appGroup ?? "group.tech.jensk.synclet")
        func uploaderFactory(_ identifier: String, drainOnly: Bool, foreground: Bool = false) -> (UploadCenter) -> UploadDriving {
            { center in
                BackgroundUploader(
                    identifier: identifier, queue: queue, appGroup: appGroup,
                    accounts: environment.accountStore, credentials: environment.credentials,
                    // No background session inside the test host.
                    sessionConfiguration: AppEnvironment.isRunningTests ? .ephemeral : foreground ? .default : nil,
                    drainOnly: drainOnly,
                    onChange: { [weak center] entry in
                        Task { @MainActor in
                            if drainOnly { center?.shareUploaderChanged(entry) } else { center?.uploaderChanged(entry) }
                        }
                    },
                    onProgress: { [weak center] id, sent in
                        Task { @MainActor in center?.uploaderProgress(entryId: id, bytesSent: sent) }
                    },
                    onInvalidated: { [weak center] in
                        guard drainOnly else { return }
                        Task { @MainActor in center?.shareUploaderInvalidated() }
                    })
            }
        }
        return UploadCenter(
            queue: queue,
            signal: { key in
                await environment.signalWorkingSet(accountKey: key)
                environment.accounts.notifyChange(key)
            },
            shareUploader: uploaderFactory(UploadSignal.shareSessionIdentifier, drainOnly: true),
            foregroundUploader: uploaderFactory(UploadSignal.appForegroundIdentifier, drainOnly: false, foreground: true),
            uploader: uploaderFactory(UploadSignal.appSessionIdentifier, drainOnly: false))
    }

    // MARK: - Lifecycle

    /// App launch: old entries pruned, the extension's notification observed, sign-outs
    /// clear their uploads, and waiting uploads start.
    func launch(accounts: AccountsModel) {
        queue.prune()
        observeShareExtension()
        bind(to: accounts)
        reload()
        Task { await pump() }
    }

    /// Scene active: catch up with what changed meanwhile; uploads move to the foreground session.
    func didBecomeActive() {
        reload()
        switchSession(foreground: true)
    }

    /// Scene in the background: the foreground session's uploads move to the background session
    /// (a background task keeps the app running until they are handed over).
    func didEnterBackground() {
        guard foregroundUploader != nil else { return }
        let application = UIApplication.shared
        var backgroundTask = UIBackgroundTaskIdentifier.invalid
        let end = { @MainActor in
            guard backgroundTask != .invalid else { return }
            application.endBackgroundTask(backgroundTask)
            backgroundTask = .invalid
        }
        // Without giving it back in time the system ends the app.
        backgroundTask = application.beginBackgroundTask(withName: "Hand over uploads") { end() }
        switchSession(foreground: false, then: end)
    }

    /// One switch after the other (quick scene changes must not leave both uploaders running).
    private func switchSession(foreground: Bool, then done: @escaping @MainActor () -> Void = {}) {
        let previous = sessionSwitch
        sessionSwitch = Task {
            await previous?.value
            if let foregroundUploader {
                let (from, to) = foreground ? (uploader!, foregroundUploader) : (foregroundUploader, uploader!)
                // Leaving the foreground everything moves; entering it only what the system has not started.
                await from.yieldRunning(onlyUnstarted: foreground)
                to.resume()
            }
            await pump()
            done()
        }
    }

    /// Both app uploaders (the paused one only recovers after a launch, see ``BackgroundUploader/pump()``).
    private func pump() async {
        await uploader.pump()
        await foregroundUploader?.pump()
    }

    /// Removes an account's uploads when it signs out; unfinished ones are copied away before.
    func bind(to accounts: AccountsModel) {
        accounts.onSignOut = { [weak self] key in await self?.accountSignedOut(key) }
        accounts.onSignIn = { [weak self] key in await self?.retrySignedOut(accountKey: key) }
        accounts.onCertificateAccepted = { [weak self] key in await self?.retryWaiting(accountKey: key) }
        accounts.preserveChanges = { [queue] key, folder in try queue.copyUnfinished(accountKey: key, into: folder) }
    }

    /// `application(_:handleEventsForBackgroundURLSession:completionHandler:)`. The Share
    /// extension's events are drained when the extension is gone (spec §2.6); then its session
    /// is relinquished.
    func handleBackgroundEvents(identifier: String, completion: @escaping @Sendable () -> Void) {
        switch identifier {
        case UploadSignal.appSessionIdentifier:
            uploader.handleBackgroundEvents(completion: completion)
        case UploadSignal.shareSessionIdentifier:
            guard let shareUploader = attachShareSession() else { return completion() }
            shareEventsPending = true
            shareUploader.handleBackgroundEvents { [weak self] in
                Task { @MainActor in
                    self?.shareEventsDone()
                    completion()
                }
            }
        default:
            Self.log.error("events for an unknown session \(identifier, privacy: .public)")
            completion()
        }
    }

    // MARK: - Enqueue

    /// Copies picked files into the queue (security-scoped access around each copy) and starts
    /// the uploads. Folders and unreadable files are skipped and reported in ``notice``.
    func enqueue(urls: [URL], accountKey: String, parentId: String, parentName: String) async {
        let queue = queue
        let skipped = await Task.detached(priority: .userInitiated) { () -> [String] in
            var skipped: [String] = []
            for url in urls {
                let scoped = url.startAccessingSecurityScopedResource()
                defer { if scoped { url.stopAccessingSecurityScopedResource() } }
                var isDirectory: ObjCBool = false
                guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDirectory), !isDirectory.boolValue else {
                    skipped.append(url.lastPathComponent)
                    continue
                }
                do {
                    try queue.enqueue(source: url, name: url.lastPathComponent, accountKey: accountKey,
                                      parentId: parentId, parentName: parentName)
                } catch {
                    Self.log.error("enqueue failed: \(String(describing: error), privacy: .public)")
                    skipped.append(url.lastPathComponent)
                }
            }
            return skipped
        }.value
        report(skipped)
        reload()
        await pump()
    }

    /// Exports picked photos (original, or JPEG per the setting) and enqueues them.
    func enqueue(photos: [PhotosPickerItem], accountKey: String, parentId: String, parentName: String) async {
        let asJPEG = defaults.bool(forKey: Self.photosAsJPEGKey)
        let directory = FileManager.default.temporaryDirectory.appending(path: "photo-import-\(UUID().uuidString)",
                                                                         directoryHint: .isDirectory)
        defer { try? FileManager.default.removeItem(at: directory) }
        let queue = queue
        var skipped: [String] = []
        for (index, item) in photos.enumerated() {
            do {
                let file = try await PhotoImport.export(item, asJPEG: asJPEG, to: directory)
                try await Task.detached(priority: .userInitiated) {
                    try queue.enqueue(source: file, name: file.lastPathComponent, accountKey: accountKey,
                                      parentId: parentId, parentName: parentName)
                    try? FileManager.default.removeItem(at: file)
                }.value
                reload()
                if index == 0 { Task { await pump() } }
            } catch {
                Self.log.error("photo export failed: \(String(describing: error), privacy: .public)")
                skipped.append(String(localized: "Photo \(index + 1)"))
            }
        }
        report(skipped)
        reload()
        await pump()
    }

    private func report(_ skipped: [String]) {
        guard !skipped.isEmpty else { return }
        notice = String(localized: "Couldn’t add: \(skipped.joined(separator: ", "))")
    }

    // MARK: - Entry actions

    /// "Try Again" for a failed upload.
    func retry(_ id: String) {
        queue.retry(id: id)
        reload()
        Task { await pump() }
    }

    /// "Cancel" (running) and "Remove" (failed): stops the transfer and drops the entry.
    /// A Share extension upload is cancelled in the extension's session (attached for that).
    func cancel(_ id: String) async {
        if let entry = queue.entry(id: id), Self.isShareOwned(entry) {
            await cancelInShareSession([id])
        }
        await uploader.cancel(id: id)
        await foregroundUploader?.cancel(id: id)
        reload()
    }

    /// Clears finished uploads from the list.
    func removeFinished() {
        for entry in entries where entry.status == .done { queue.remove(id: entry.id) }
        reload()
    }

    /// The server accepts connections again: waiting uploads do not sit out their delay.
    func retryWaiting(accountKey: String) async {
        for entry in queue.all() where entry.accountKey == accountKey && entry.status == .waiting {
            queue.update(id: entry.id) { if $0.status == .waiting { $0.nextAttemptAt = nil } }
        }
        reload()
        await pump()
    }

    /// Signed in again: uploads the server refused with the previous token go on.
    func retrySignedOut(accountKey: String) async {
        for entry in queue.all() where entry.accountKey == accountKey && entry.failure == .signedOut { queue.retry(id: entry.id) }
        reload()
        await pump()
    }

    /// After a sign-out: running transfers stop (also the Share extension's), all of the
    /// account's entries go.
    func accountSignedOut(_ key: String) async {
        let running = queue.all().filter { $0.accountKey == key && $0.status == .uploading }
        let shareOwned = running.filter(Self.isShareOwned).map(\.id)
        if !shareOwned.isEmpty { await cancelInShareSession(shareOwned) }
        for entry in running {
            await uploader.cancel(id: entry.id)
            await foregroundUploader?.cancel(id: entry.id)
        }
        queue.removeAll(accountKey: key)
        reload()
    }

    // MARK: - Share extension session

    private static func isShareOwned(_ entry: UploadEntry) -> Bool {
        entry.status == .uploading && entry.owner == UploadSignal.shareSessionIdentifier
    }

    /// The drain-only uploader on the Share extension's session (a new one once the last is invalid).
    private func attachShareSession() -> UploadDriving? {
        if let shareUploader, !shareUploader.isInvalidated { return shareUploader }
        shareUploader = makeShareUploader?(self)
        return shareUploader
    }

    /// Cancels the tasks of `ids` in the Share extension's session, then gives it back
    /// (unless the system's event handler is still outstanding; that path gives it back).
    private func cancelInShareSession(_ ids: [String]) async {
        guard let share = attachShareSession() else { return }
        for id in ids { await share.cancel(id: id) }
        if !shareEventsPending { share.relinquish() }
    }

    private func shareEventsDone() {
        shareEventsPending = false
        shareUploader?.relinquish()
    }

    /// `onChange` of the drain-only share uploader: a handed-back step waits for the app's uploader.
    func shareUploaderChanged(_ entry: UploadEntry) {
        reload()
        Task { await pump() }
    }

    /// The share session is invalid: the next events or cancel attach anew.
    func shareUploaderInvalidated() {
        if shareUploader?.isInvalidated ?? false { shareUploader = nil }
    }

    // MARK: - Uploader reports

    /// `onChange` of an uploader (any entry changed).
    func uploaderChanged(_ entry: UploadEntry) {
        reload()
    }

    /// `onProgress` of an uploader; coalesced to whole percents.
    func uploaderProgress(entryId: String, bytesSent sent: Int64) {
        guard let entry = entries.first(where: { $0.id == entryId }), entry.size > 0 else { return }
        let before = (bytesSent[entryId] ?? 0) * 100 / entry.size
        if sent * 100 / entry.size != before || sent >= entry.size { bytesSent[entryId] = sent }
    }

    /// Re-reads the queue; signals uploads that finished since the last read.
    func reload() {
        let all = queue.all()
        var finishedKeys: [String] = []
        for entry in all where entry.status == .done {
            let wasRunning = knownStatus[entry.id].map { $0 != .done }
            // Unknown entries count when they finished after launch (the Share extension's).
            let finishedSinceLaunch = (entry.finishedAt ?? .distantPast) > startedAt
            if wasRunning ?? finishedSinceLaunch, !finishedKeys.contains(entry.accountKey) {
                finishedKeys.append(entry.accountKey)
            }
        }
        knownStatus = Dictionary(all.map { ($0.id, $0.status) }, uniquingKeysWith: { $1 })
        if all != entries { entries = all }
        let uploading = Set(all.filter { $0.status == .uploading }.map(\.id))
        if bytesSent.keys.contains(where: { !uploading.contains($0) }) {
            bytesSent = bytesSent.filter { uploading.contains($0.key) }
        }
        for key in finishedKeys {
            Task { await signal(key) }
        }
        scheduleRetryPump(all)
    }

    /// The uploader only starts entries whose backoff has passed; wake it when the next one is due.
    private func scheduleRetryPump(_ all: [UploadEntry]) {
        scheduledPump?.cancel()
        scheduledPump = nil
        let now = Date()
        guard let next = all.filter({ $0.status == .waiting }).compactMap(\.nextAttemptAt).filter({ $0 > now }).min() else {
            return
        }
        scheduledPump = Task { [weak self] in
            try? await Task.sleep(for: .seconds(next.timeIntervalSince(now) + 0.5))
            guard !Task.isCancelled, let self else { return }
            await self.pump()
        }
    }

    // MARK: - Share extension

    private func observeShareExtension() {
        guard !observingDarwin else { return }
        observingDarwin = true
        CFNotificationCenterAddObserver(
            CFNotificationCenterGetDarwinNotifyCenter(), nil,
            { _, _, _, _, _ in
                Task { @MainActor in UploadCenter.shared.reload() }
            },
            UploadSignal.notificationName as CFString, nil, .deliverImmediately
        )
    }
}
