import Foundation
import Synchronization

/// Drives the ``UploadQueue`` with a background `URLSession` (SYNC_API.md §6.4, §7):
/// up to ``UploadRequestBuilder/threshold`` one `POST /items/upload?onConflict=rename`,
/// above that tus with ``UploadRequestBuilder/chunkSize`` chunks.
///
/// - Every request is an upload task from a file (single: the queue's copy; tus `PATCH`:
///   a chunk file `<queue>/chunks/<id>-<offset>`) or a download task (tus `POST` create and
///   `HEAD`, which have no body). Deliberately not data tasks (as first planned): background
///   sessions only run upload and download tasks while the app is suspended. The task's `taskDescription` holds ``TaskTag`` JSON, so
///   completions delivered after a relaunch are routed to their entry and step.
/// - At most ``maxConcurrent`` entries per process are in flight. An entry is claimed
///   (`waiting` → `uploading`) under the queue's file lock, so the app and the Share
///   extension never start the same entry twice.
/// - The device token is read from the ``CredentialStore`` for every request.
/// - A claim records `owner` (this session's identifier) and `leaseUntil`. Every task start
///   sets the lease to now + ``leaseDuration`` = ``resourceTimeout`` + a margin, and the
///   session's `timeoutIntervalForResource` is ``resourceTimeout``: no task outlives the claim
///   it was started under, even when nobody renews it (the Share extension is gone, the app
///   suspended, the task waits offline). After a launch only abandoned `uploading` entries go
///   back to `waiting`: our own without a live task, or any whose lease expired – never one
///   whose owner's task may still be running.
/// - Before a request that publishes the file (single `POST`, last `PATCH`) the entry is marked
///   ``UploadEntry/maybePublished``. When such an upload would start over, the target folder is
///   searched first (size, sha256 and name), so a lost answer never produces `"<name> (2)"`.
/// - Chunk files carry the session identifier, so the two processes never share one.
/// - `drainOnly` (the app's uploader for the Share extension's session): it receives that
///   session's completions and records final results, but starts nothing – a step that needs
///   a next request goes back to `waiting` for the app's own uploader. ``relinquish()`` then
///   gives the session back (only one process may use a background session at a time).
/// - ``pause()`` / ``resume()``: a paused uploader starts nothing (it still recovers after a
///   launch and records completions). ``yieldRunning(onlyUnstarted:)`` also hands entries it
///   runs back to `waiting` for another uploader of the same process: the iOS app uploads
///   through a foreground session while it is active (a background session's tasks may wait
///   minutes before the system starts them) and through its background session otherwise.
public final class BackgroundUploader: NSObject, Sendable {
    /// In-flight entries per process.
    public static let maxConcurrent = 2
    /// Attempts until an entry fails with ``UploadFailure/network``. Tries without a connection
    /// (``isOffline(_:)``) do not count: the upload waits as long as it takes.
    public static let maxAttempts = 10
    /// Upper bound of the retry delay (seconds).
    public static let maxBackoff: TimeInterval = 300
    /// `timeoutIntervalForResource` of the session: the longest any task may live, including
    /// waiting for connectivity. A tus upload is many tasks (one per chunk), each bounded by it.
    public static let resourceTimeout: TimeInterval = 6 * 3600
    /// How long a claim (`owner` + `leaseUntil`) holds after a task start: the task's whole
    /// possible lifetime plus a margin for delivering its completion.
    public static let leaseDuration: TimeInterval = resourceTimeout + 10 * 60

    /// `taskDescription` of every task: which entry and which step it belongs to.
    struct TaskTag: Codable, Hashable {
        var entryId: String
        var step: UploadStep

        var encoded: String? {
            (try? JSONEncoder().encode(self)).map { String(decoding: $0, as: UTF8.self) }
        }

        init(entryId: String, step: UploadStep) {
            self.entryId = entryId
            self.step = step
        }

        init?(_ text: String?) {
            guard let text, let tag = try? JSONDecoder().decode(TaskTag.self, from: Data(text.utf8)) else { return nil }
            self = tag
        }
    }

    private struct State {
        /// Entries holding one of the ``maxConcurrent`` slots.
        var inFlight: Set<String> = []
        /// Current task per entry (for cancel and for dropping stale completions).
        var tasks: [String: URLSessionTask] = [:]
        /// Started tasks whose completion was not handled yet, and scheduled pumps (``isIdle``).
        var running: Set<URLSessionTask> = []
        var pendingPumps = 0
        /// Response bodies per task identifier.
        var bodies: [Int: Data] = [:]
        /// Entries cancelled while in flight; their completions are dropped.
        var cancelled: Set<String> = []
        var recovered = false
        /// Records completions only, starts nothing (see the type's documentation).
        var drainOnly = false
        /// Starts nothing (``pause()``).
        var paused = false
        var invalidated = false
        var backgroundCompletion: (@Sendable () -> Void)?
        /// `urlSessionDidFinishEvents` fired before a completion handler was handed over.
        var eventsFinished = false
        var session: URLSession?
    }

    public let identifier: String
    private let queue: UploadQueue
    private let accounts: AccountStore
    private let credentials: CredentialStore
    private let now: @Sendable () -> Date
    private let onChange: @Sendable (UploadEntry) -> Void
    private let onProgress: @Sendable (_ entryId: String, _ bytesSent: Int64) -> Void
    private let onInvalidated: @Sendable () -> Void
    private let state = Mutex(State())

    /// - Parameters:
    ///   - identifier: `tech.jensk.synclet.upload.app` (app) or `tech.jensk.synclet.upload.share` (extension).
    ///   - appGroup: `sharedContainerIdentifier` of the background session.
    ///   - sessionConfiguration: replaces the background configuration (tests: `.ephemeral` + a `URLProtocol`).
    ///     Its `timeoutIntervalForResource` is set to ``resourceTimeout`` either way.
    ///   - drainOnly: only receive the session's completions, never start a request (the app
    ///     attached to the Share extension's session).
    ///   - onProgress: bytes of the entry's file sent so far (tus: offset of the chunk + its sent bytes);
    ///     called on the session's delegate queue, often.
    ///   - onInvalidated: the session became invalid (after ``relinquish()``).
    public init(identifier: String, queue: UploadQueue, appGroup: String?, accounts: AccountStore, credentials: CredentialStore,
                sessionConfiguration: URLSessionConfiguration? = nil,
                drainOnly: Bool = false,
                now: @escaping @Sendable () -> Date = { Date() },
                onChange: @escaping @Sendable (UploadEntry) -> Void = { _ in },
                onProgress: @escaping @Sendable (_ entryId: String, _ bytesSent: Int64) -> Void = { _, _ in },
                onInvalidated: @escaping @Sendable () -> Void = {}) {
        self.identifier = identifier
        self.queue = queue
        self.accounts = accounts
        self.credentials = credentials
        self.now = now
        self.onChange = onChange
        self.onProgress = onProgress
        self.onInvalidated = onInvalidated
        super.init()
        state.withLock { $0.drainOnly = drainOnly }
        let configuration = (sessionConfiguration?.copy() as? URLSessionConfiguration) ?? {
            let configuration = URLSessionConfiguration.background(withIdentifier: identifier)
            configuration.sharedContainerIdentifier = appGroup
            configuration.sessionSendsLaunchEvents = true
            configuration.isDiscretionary = false
            return configuration
        }()
        // Bounds every task's lifetime, so a lease set at its start outlives it (``leaseDuration``).
        configuration.timeoutIntervalForResource = Self.resourceTimeout
        // The foreground session waits for the network like a background session always does.
        configuration.waitsForConnectivity = true
        let delegateQueue = OperationQueue()
        delegateQueue.maxConcurrentOperationCount = 1
        delegateQueue.name = "tech.jensk.synclet.upload.delegate"
        let session = URLSession(configuration: configuration, delegate: self, delegateQueue: delegateQueue)
        state.withLock { $0.session = session }
    }

    private var session: URLSession {
        state.withLock { $0.session! }
    }

    /// Cancels all tasks and breaks the session's strong reference to its delegate (tests).
    func invalidate() {
        session.invalidateAndCancel()
    }

    /// Every started request was handled to its end and no pump is scheduled (tests).
    var isIdle: Bool { state.withLock { $0.running.isEmpty && $0.pendingPumps == 0 } }

    /// Started requests whose completion was not handled yet (tests).
    var runningTaskCount: Int { state.withLock { $0.running.count } }

    /// `timeoutIntervalForResource` of the session (tests).
    var sessionResourceTimeout: TimeInterval {
        session.configuration.timeoutIntervalForResource
    }

    /// `waitsForConnectivity` of the session (tests).
    var sessionWaitsForConnectivity: Bool { session.configuration.waitsForConnectivity }

    /// Switches a running uploader to drain-only (tests: a task started earlier completes while draining).
    func enterDrainOnly() {
        state.withLock { $0.drainOnly = true }
    }

    /// The session became invalid; this uploader receives nothing any more.
    public var isInvalidated: Bool {
        state.withLock { $0.invalidated }
    }

    /// Gives the session up: running tasks finish (their completions still arrive here while
    /// the process lives), then the session is invalidated and `onInvalidated` called. For the
    /// app's drain-only uploader of the Share extension's session once its events are handled.
    public func relinquish() {
        session.finishTasksAndInvalidate()
    }

    // MARK: - API

    /// Starts runnable entries (max ``maxConcurrent`` per process) that are not already in
    /// flight in this session. The first call after a launch first returns `uploading`
    /// entries without a live task to `waiting`.
    public func pump() async {
        // Draining another process' session: starting work there is the owner's (or the app uploader's) job.
        guard !state.withLock({ $0.drainOnly || $0.invalidated }) else { return }
        await recoverIfNeeded()
        guard !state.withLock({ $0.paused }) else { return }
        let candidates = queue.runnable()
        let picked: [UploadEntry] = state.withLock { s in
            var picked: [UploadEntry] = []
            for entry in candidates where s.inFlight.count < Self.maxConcurrent && !s.inFlight.contains(entry.id) {
                s.inFlight.insert(entry.id)
                picked.append(entry)
            }
            return picked
        }
        for entry in picked { begin(entry) }
    }

    /// From now on ``pump()`` starts nothing; running tasks go on and their completions are recorded.
    public func pause() {
        state.withLock { $0.paused = true }
    }

    /// ``pump()`` starts entries again (the caller pumps).
    public func resume() {
        state.withLock { $0.paused = false }
    }

    /// Pauses, then hands the entries this uploader runs back to `waiting` (tus URL and offset
    /// kept, no attempt counted) and cancels their tasks, so another uploader takes them over.
    /// `onlyUnstarted`: only entries whose task has not sent a byte yet. A completion that
    /// arrives anyway is recorded only when it published the file (see ``isOwned(_:)``).
    public func yieldRunning(onlyUnstarted: Bool) async {
        pause()
        let identifier = identifier
        for task in await session.allTasks where task.state == .running || task.state == .suspended {
            guard let tag = TaskTag(task.taskDescription), !onlyUnstarted || task.countOfBytesSent == 0 else { continue }
            var changed = false
            let updated = queue.update(id: tag.entryId) { e in
                guard e.status == .uploading, e.owner == identifier else { return }
                e.status = .waiting
                e.nextAttemptAt = nil
                e.owner = nil
                e.leaseUntil = nil
                changed = true
            }
            guard changed else { continue }
            task.cancel()
            Log.upload.info("upload handed to another uploader")
            if let updated { onChange(updated) }
        }
    }

    /// Cancels the in-flight task (if any) and removes the entry (and its copy).
    public func cancel(id: String) async {
        let task = state.withLock { s -> URLSessionTask? in
            if s.inFlight.contains(id) { s.cancelled.insert(id) }
            return s.tasks[id]
        }
        task?.cancel()
        // Tasks of an earlier launch (or, draining, of the Share extension) this process has not seen yet.
        for task in await session.allTasks where TaskTag(task.taskDescription)?.entryId == id {
            state.withLock { _ = $0.cancelled.insert(id) }
            task.cancel()
        }
        queue.remove(id: id)
        removeChunks(of: id)
        Log.upload.info("upload cancelled")
    }

    /// From `application(_:handleEventsForBackgroundURLSession:completionHandler:)`; called
    /// once the session has delivered all pending events.
    ///
    /// The session may deliver its events (and `urlSessionDidFinishEvents`) before the app
    /// delegate hands the handler over; then it is called right away instead of being lost.
    public func handleBackgroundEvents(completion: @escaping @Sendable () -> Void) {
        let callNow = state.withLock { s -> Bool in
            if s.eventsFinished {
                s.eventsFinished = false
                return true
            }
            s.backgroundCompletion = completion
            return false
        }
        if callNow { DispatchQueue.main.async { completion() } }
    }

    // MARK: - Starting

    private func recoverIfNeeded() async {
        let first = state.withLock { s -> Bool in
            defer { s.recovered = true }
            return !s.recovered
        }
        guard first else { return }
        var live: [String: URLSessionTask] = [:]
        for task in await session.allTasks where task.state == .running || task.state == .suspended {
            if let tag = TaskTag(task.taskDescription) { live[tag.entryId] = task }
        }
        state.withLock { s in
            for (id, task) in live {
                s.inFlight.insert(id)
                s.tasks[id] = s.tasks[id] ?? task
            }
        }
        let at = now()
        for entry in queue.all() where entry.status == .uploading {
            guard !state.withLock({ $0.inFlight.contains(entry.id) }) else { continue }
            var reset = false
            let updated = queue.update(id: entry.id) { e in
                // Re-checked under the queue lock: a concurrent pump may have claimed it meanwhile.
                guard e.status == .uploading, !self.state.withLock({ $0.inFlight.contains(e.id) }),
                      self.isAbandoned(e, at: at) else { return }
                e.status = .waiting
                e.nextAttemptAt = nil
                e.owner = nil
                e.leaseUntil = nil
                reset = true
            }
            if reset, let updated {
                Log.upload.info("upload without a live task or lease after launch; back to waiting")
                onChange(updated)
            }
        }
    }

    /// `uploading` and claimed by this uploader.
    private func isOwned(_ entry: UploadEntry?) -> Bool {
        entry?.status == .uploading && entry?.owner == identifier
    }

    /// An `uploading` entry nobody runs any more: ours without a live task in this session
    /// (the caller checked that), or one whose lease ran out (no task started under it can
    /// still be alive). An entry of another process (the Share extension) with a valid lease
    /// is left alone, even when that process is gone: its task may still run in the system.
    private func isAbandoned(_ entry: UploadEntry, at date: Date) -> Bool {
        if entry.owner == identifier { return true }
        guard let lease = entry.leaseUntil else { return true }
        return lease < date
    }

    /// Claims a picked entry (`waiting` → `uploading`) and starts its first step.
    private func begin(_ candidate: UploadEntry) {
        var claimed = false
        let at = now()
        let entry = queue.update(id: candidate.id) { e in
            guard e.status == .waiting else { return }
            e.status = .uploading
            e.failure = nil
            e.failureMessage = nil
            e.owner = identifier
            e.leaseUntil = at.addingTimeInterval(Self.leaseDuration)
            claimed = true
        }
        guard claimed, let entry else {
            release(candidate.id)
            return
        }
        onChange(entry)
        start(entry, entry.tusURL != nil ? .tusHead : Self.firstStep(entry))
    }

    /// The step that starts an upload from the beginning.
    private static func firstStep(_ entry: UploadEntry) -> UploadStep {
        if entry.maybePublished == true { return .lookup(pageToken: nil) }
        return UploadRequestBuilder.plan(size: entry.size) == .tus ? .tusCreate : .single
    }

    /// Whether the request of `step` publishes the file when it succeeds.
    private static func publishes(_ step: UploadStep, _ entry: UploadEntry) -> Bool {
        switch step {
        case .single: true
        case .tusPatch(let offset, let length): offset + length >= entry.size
        case .tusCreate, .tusHead, .lookup: false
        }
    }

    /// Creates and resumes the task of `step` (or applies the result that makes it unnecessary).
    private func start(_ entry: UploadEntry, _ step: UploadStep) {
        guard let account = accounts.account(key: entry.accountKey) else {
            return apply(.fail(.signedOut, message: nil), entryId: entry.id, step: step)
        }
        let token: String
        switch credentials.lookupToken(for: entry.accountKey, origin: account.serverURL, in: accounts) {
        case .found(let value): token = value
        case .notFound: return apply(.fail(.signedOut, message: nil), entryId: entry.id, step: step)
        case .failed(let status):
            Log.upload.error("keychain read failed (\(status)); retrying later")
            return apply(.retry, entryId: entry.id, step: step)
        case .otherOrigin:
            return apply(.retry, entryId: entry.id, step: step) // a sign-in is just being stored
        }
        let api = SyncAPIClient(baseURL: account.serverURL, token: token)
        let fm = FileManager.default
        let task: URLSessionTask
        var chunk: URL?
        do {
            switch step {
            case .single:
                let copy = queue.fileURL(for: entry.id)
                guard fm.fileExists(atPath: copy.path) else {
                    return apply(.fail(.sourceUnreadable, message: nil), entryId: entry.id, step: step)
                }
                task = session.uploadTask(with: try UploadRequestBuilder.singleUpload(api: api, entry: entry, token: token),
                                          fromFile: copy)
            case .tusCreate:
                task = session.downloadTask(with: try UploadRequestBuilder.tusCreate(api: api, entry: entry, token: token))
            case .lookup(let pageToken):
                task = session.downloadTask(with: try UploadRequestBuilder.lookup(api: api, entry: entry, pageToken: pageToken,
                                                                                  token: token))
            case .tusHead:
                // A stored URL must not carry the token to another host.
                guard let url = entry.tusURL, UploadRequestBuilder.isSameOrigin(url, account.serverURL) else {
                    return apply(.restartTus, entryId: entry.id, step: step)
                }
                task = session.downloadTask(with: UploadRequestBuilder.tusHead(url: url, token: token))
            case .tusPatch(let offset, let length):
                guard let url = entry.tusURL, UploadRequestBuilder.isSameOrigin(url, account.serverURL) else {
                    return apply(.restartTus, entryId: entry.id, step: step)
                }
                guard let file = writeChunk(of: entry.id, offset: offset, length: length) else {
                    return apply(.fail(.sourceUnreadable, message: nil), entryId: entry.id, step: step)
                }
                chunk = file
                task = session.uploadTask(with: UploadRequestBuilder.tusPatch(url: url, offset: offset, token: token),
                                          fromFile: file)
            }
        } catch {
            return apply(.fail(.other, message: String(describing: error)), entryId: entry.id, step: step)
        }
        task.taskDescription = TaskTag(entryId: entry.id, step: step).encoded
        let proceed = state.withLock { s -> Bool in
            guard !s.cancelled.contains(entry.id) else { return false }
            s.inFlight.insert(entry.id)
            s.tasks[entry.id] = task
            return true
        }
        guard proceed else {
            task.cancel()
            if let chunk { try? fm.removeItem(at: chunk) }
            release(entry.id)
            return
        }
        if Self.publishes(step, entry), entry.maybePublished != true {
            queue.update(id: entry.id) { $0.maybePublished = true }
        }
        state.withLock { _ = $0.running.insert(task) }
        task.resume()
    }

    // MARK: - Completion

    private func complete(_ task: URLSessionTask, error: Error?) {
        let body = state.withLock { s -> Data? in
            // A new delivery started: an earlier `urlSessionDidFinishEvents` no longer stands for it.
            s.eventsFinished = false
            return s.bodies.removeValue(forKey: task.taskIdentifier)
        } ?? Data()
        guard let tag = TaskTag(task.taskDescription) else {
            Log.upload.error("finished task without a tag")
            return
        }
        if case .tusPatch(let offset, _) = tag.step {
            try? FileManager.default.removeItem(at: chunkURL(of: tag.entryId, offset: offset))
        }
        let answer = error == nil ? interpret(task, tag.step, body) : nil
        // Another task of this entry is current (this is a stale event of an earlier launch):
        // drop it, unless it published the file; then the current one is pointless.
        let (current, superseded) = state.withLock { s -> (Bool, URLSessionTask?) in
            let known = s.tasks[tag.entryId]
            if let known, known !== task {
                guard case .finished = answer else { return (false, nil) }
            }
            s.tasks.removeValue(forKey: tag.entryId)
            s.inFlight.insert(tag.entryId)
            return (true, known === task ? nil : known)
        }
        guard current else { return }
        superseded?.cancel()

        let result: UploadStepResult
        if let error {
            if (error as? URLError)?.code == .cancelled {
                if state.withLock({ $0.cancelled.contains(tag.entryId) }) {
                    release(tag.entryId)
                    pumpLater()
                    return
                }
                // Cancelled by the system (session invalidated): try again later without counting.
                var changed = false
                let identifier = identifier
                let updated = queue.update(id: tag.entryId) { e in
                    guard e.status == .uploading, e.owner == identifier else { return }
                    e.status = .waiting; e.owner = nil; e.leaseUntil = nil
                    changed = true
                }
                release(tag.entryId)
                if changed, let updated { onChange(updated) }
                return
            }
            Log.upload.info("upload request failed: \(error.localizedDescription, privacy: .public)")
            result = Self.isOffline(error) ? .offline : .retry
        } else if let answer {
            result = answer
            if case .tusPatch(let offset, let length) = tag.step, case .tusOffset(let next) = result, length == 0 || next <= offset {
                // An empty PATCH (publish retry) that did not publish, or a chunk that did not
                // arrive: back off instead of looping.
                return apply(.retry, entryId: tag.entryId, step: tag.step)
            }
        } else {
            result = .retry
        }
        // Only the current owner drives an entry. A completion for an entry that went back to
        // `waiting` (relaunch recovery ran first) or was taken over by another process after
        // our lease expired is only recorded when it published the file; otherwise it is
        // dropped and the owner (or the next attempt) carries on.
        if case .finished = result {} else if !isOwned(queue.entry(id: tag.entryId)) {
            Log.upload.info("dropping a completion for an entry this uploader no longer owns")
            release(tag.entryId)
            pumpLater()
            return
        }
        apply(result, entryId: tag.entryId, step: tag.step)
    }

    private func interpret(_ task: URLSessionTask, _ step: UploadStep, _ body: Data) -> UploadStepResult? {
        guard let http = task.response as? HTTPURLResponse else { return nil }
        var headers: [String: String] = [:]
        for (key, value) in http.allHeaderFields {
            if let key = key as? String { headers[key] = "\(value)" }
        }
        return UploadRequestBuilder.interpret(status: http.statusCode, headers: headers, body: body,
                                              for: step, requestURL: task.originalRequest?.url)
    }

    /// Records `result` and either starts the entry's next step or frees its slot.
    private func apply(_ result: UploadStepResult, entryId: String, step: UploadStep) {
        if state.withLock({ $0.cancelled.contains(entryId) }) {
            release(entryId)
            pumpLater()
            return
        }
        var next: UploadStep?
        // Set by every non-final update closure that found the entry still ours; a closure that
        // finds another owner changes nothing (never take an entry over from here).
        var mine = false
        let at = now()
        let lease = at.addingTimeInterval(Self.leaseDuration)
        let identifier = identifier
        let updated: UploadEntry?
        switch result {
        case .finished(let itemId, let name):
            updated = queue.update(id: entryId) { e in
                e.status = .done
                e.itemId = itemId
                if !name.isEmpty { e.name = name }
                e.finishedAt = now()
                e.failure = nil
                e.failureMessage = nil
                e.nextAttemptAt = nil
                e.tusURL = nil
                e.tusOffset = e.size
                e.owner = nil
                e.leaseUntil = nil
            }
            // Only once `done` is stored: an entry whose write failed keeps its copy for the next attempt.
            if updated != nil {
                try? FileManager.default.removeItem(at: queue.fileURL(for: entryId))
                removeChunks(of: entryId)
                Log.upload.info("upload finished")
            }
        case .tusCreated(let url):
            updated = queue.update(id: entryId) { e in
                guard e.status == .uploading, e.owner == identifier else { return }
                mine = true
                e.tusURL = url
                e.tusOffset = 0
                e.leaseUntil = lease
            }
            if let updated { next = Self.patch(from: 0, size: updated.size) }
        case .tusOffset(let offset):
            updated = queue.update(id: entryId) { e in
                guard e.status == .uploading, e.owner == identifier else { return }
                mine = true
                e.offlineAttempts = nil
                if offset <= e.size {
                    e.tusOffset = offset
                    e.leaseUntil = lease
                } else {
                    e.status = .failed
                    e.failure = .other
                    e.failureMessage = "tus: offset beyond the file"
                    e.tusURL = nil
                    e.tusOffset = 0
                    e.owner = nil
                    e.leaseUntil = nil
                }
            }
            if let updated, updated.status == .uploading { next = Self.patch(from: offset, size: updated.size) }
        case .restartTus:
            updated = queue.update(id: entryId) { e in
                guard e.status == .uploading, e.owner == identifier else { return }
                mine = true
                e.tusURL = nil
                e.tusOffset = 0
                e.leaseUntil = lease
            }
            next = updated.map(Self.firstStep)
        case .listed(let page):
            let entries = queue.all()
            if let entry = entries.first(where: { $0.id == entryId }),
               let item = UploadRequestBuilder.published(
                   entry, in: page.items, excluding: Set(entries.compactMap { $0.id == entryId ? nil : $0.itemId }),
                   hash: { try? TransferEngine.sha256(of: self.queue.fileURL(for: entryId)) }) {
                Log.upload.info("an earlier attempt had published the file")
                return apply(.finished(itemId: item.id, name: item.name), entryId: entryId, step: step)
            }
            updated = queue.update(id: entryId) { e in
                guard e.status == .uploading, e.owner == identifier else { return }
                mine = true
                e.leaseUntil = lease
                if page.nextPageToken == nil { e.maybePublished = nil }
            }
            next = page.nextPageToken.map { .lookup(pageToken: $0) } ?? updated.map(Self.firstStep)
        case .retry:
            updated = queue.update(id: entryId) { e in
                guard e.status == .uploading, e.owner == identifier else { return }
                mine = true
                // Delay 2 s · 2^n, n = retries before this one (2, 4, 8 … 300 s).
                let delay = Self.backoff(retriesBefore: e.attempts)
                e.attempts += 1
                e.offlineAttempts = nil
                e.owner = nil
                e.leaseUntil = nil
                if e.attempts >= Self.maxAttempts {
                    e.status = .failed
                    e.failure = .network
                    e.nextAttemptAt = nil
                } else {
                    e.status = .waiting
                    e.nextAttemptAt = at.addingTimeInterval(delay)
                }
            }
        case .offline:
            updated = queue.update(id: entryId) { e in
                guard e.status == .uploading, e.owner == identifier else { return }
                mine = true
                let tries = e.offlineAttempts ?? 0
                e.offlineAttempts = tries + 1
                e.status = .waiting
                e.nextAttemptAt = at.addingTimeInterval(Self.backoff(retriesBefore: e.attempts + tries))
                e.owner = nil
                e.leaseUntil = nil
            }
        case .fail(let failure, let message):
            updated = queue.update(id: entryId) { e in
                guard e.status == .uploading, e.owner == identifier else { return }
                mine = true
                e.status = .failed
                e.failure = failure
                e.failureMessage = message
                e.nextAttemptAt = nil
                e.owner = nil
                e.leaseUntil = nil
            }
            Log.upload.error("upload failed: \(failure.rawValue, privacy: .public)")
        }
        if case .finished = result { mine = true }
        guard let updated, mine else {
            // Removed meanwhile (cancel, sign-out, the other process), or no longer ours.
            release(entryId)
            pumpLater()
            return
        }
        onChange(updated)
        if let next, updated.status == .uploading {
            if state.withLock({ $0.drainOnly }) {
                handBack(entryId)
            } else {
                start(updated, next)
            }
        } else {
            release(entryId)
            pumpLater()
        }
    }

    /// The device is offline or the server cannot be reached; nothing is wrong with the upload.
    static func isOffline(_ error: Error) -> Bool {
        switch (error as? URLError)?.code {
        case .notConnectedToInternet, .networkConnectionLost, .timedOut, .cannotConnectToHost, .cannotFindHost,
             .dnsLookupFailed, .dataNotAllowed, .internationalRoamingOff, .callIsActive,
             // The server's certificate is refused: the upload waits until the user accepted it.
             .secureConnectionFailed, .serverCertificateUntrusted, .serverCertificateHasBadDate,
             .serverCertificateHasUnknownRoot, .serverCertificateNotYetValid: return true
        default: return false
        }
    }

    /// `min(2 s · 2^n, 300 s)`, `n` = retries already done before this one.
    static func backoff(retriesBefore n: Int) -> TimeInterval {
        min(2 * pow(2, Double(n)), maxBackoff)
    }

    /// Draining: the entry's next request is the app uploader's – back to `waiting` (no attempt
    /// counted, tus URL and offset kept) and the slot freed.
    private func handBack(_ entryId: String) {
        let identifier = identifier
        var changed = false
        let updated = queue.update(id: entryId) { e in
            guard e.status == .uploading, e.owner == identifier else { return }
            e.status = .waiting
            e.nextAttemptAt = nil
            e.owner = nil
            e.leaseUntil = nil
            changed = true
        }
        release(entryId)
        if changed, let updated {
            Log.upload.info("drained step handed back to the app's uploader")
            onChange(updated)
        }
    }

    private static func patch(from offset: Int64, size: Int64) -> UploadStep {
        .tusPatch(offset: offset, length: max(0, min(UploadRequestBuilder.chunkSize, size - offset)))
    }

    private func release(_ entryId: String) {
        state.withLock { s in
            s.inFlight.remove(entryId)
            s.tasks.removeValue(forKey: entryId)
            s.cancelled.remove(entryId)
        }
    }

    private func pumpLater() {
        state.withLock { $0.pendingPumps += 1 }
        Task {
            await self.pump()
            self.state.withLock { $0.pendingPumps -= 1 }
        }
    }

    // MARK: - Chunk files

    private var chunksDirectory: URL {
        queue.filesDirectory.deletingLastPathComponent().appending(path: "chunks", directoryHint: .isDirectory)
    }

    /// `<entry>-<offset>@<session>`: per session, so a takeover never touches the other process' file.
    func chunkURL(of entryId: String, offset: Int64) -> URL {
        chunksDirectory.appending(path: "\(AccountStore.safeComponent(entryId))-\(offset)@\(chunkSuffix)",
                                  directoryHint: .notDirectory)
    }

    private var chunkSuffix: String { AccountStore.safeComponent(identifier) }

    /// Bytes `[offset, offset + length)` of the copy, in their own file (upload tasks need a file).
    private func writeChunk(of entryId: String, offset: Int64, length: Int64) -> URL? {
        let fm = FileManager.default
        let target = chunkURL(of: entryId, offset: offset)
        do {
            try fm.createDirectory(at: chunksDirectory, withIntermediateDirectories: true)
            try FileBlocks.copy(queue.fileURL(for: entryId), offset: offset, length: length, to: target)
            return target
        } catch {
            Log.upload.error("chunk not written: \(error.localizedDescription, privacy: .public)")
            return nil
        }
    }

    private func removeChunks(of entryId: String) {
        let fm = FileManager.default
        let prefix = AccountStore.safeComponent(entryId) + "-"
        let suffix = "@" + chunkSuffix
        for name in (try? fm.contentsOfDirectory(atPath: chunksDirectory.path)) ?? []
        where name.hasPrefix(prefix) && name.hasSuffix(suffix) {
            try? fm.removeItem(at: chunksDirectory.appending(path: name, directoryHint: .notDirectory))
        }
    }
}

// MARK: - URLSession delegate

extension BackgroundUploader: URLSessionDataDelegate, URLSessionDownloadDelegate {
    /// More of a response is not kept (a proxy's error page can be of any size, the Share extension's
    /// memory is small). The largest real answer is a page of 500 items.
    static let maxBody = 4 << 20

    /// Background upload tasks deliver their response body here.
    public func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        state.withLock { s in
            let have = s.bodies[dataTask.taskIdentifier]?.count ?? 0
            s.bodies[dataTask.taskIdentifier, default: Data()].append(data.prefix(Self.maxBody - have))
        }
    }

    /// tus create and `HEAD` run as download tasks; their (small) body is read before the file goes away.
    public func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
        let size = (try? location.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0
        let data = size > Self.maxBody ? Data() : (try? Data(contentsOf: location)) ?? Data()
        state.withLock { $0.bodies[downloadTask.taskIdentifier] = data }
    }

    /// Progress is reported through `onProgress` (the lease needs no renewal: it covers the task).
    public func urlSession(_ session: URLSession, task: URLSessionTask, didSendBodyData bytesSent: Int64,
                           totalBytesSent: Int64, totalBytesExpectedToSend: Int64) {
        guard let tag = TaskTag(task.taskDescription) else { return }
        switch tag.step {
        case .single: onProgress(tag.entryId, totalBytesSent)
        case .tusPatch(let offset, _): onProgress(tag.entryId, offset + totalBytesSent)
        case .tusCreate, .tusHead, .lookup: break
        }
    }

    public func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: (any Error)?) {
        complete(task, error: error)
        state.withLock { _ = $0.running.remove(task) }
    }

    /// The session serves all accounts, so the certificate is judged per task: accepted when it is
    /// the one pinned for the account of the task's entry, otherwise the system decides.
    public func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                           completionHandler: @escaping @Sendable (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        guard let tag = TaskTag(task.taskDescription), let entry = queue.entry(id: tag.entryId) else {
            return completionHandler(.performDefaultHandling, nil)
        }
        let answer = ServerTrust(accounts: accounts, key: entry.accountKey).answer(challenge)
        completionHandler(answer.disposition, answer.credential)
    }

    public func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                           newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
        completionHandler(ServerTrust.redirect(from: response.url, to: request))
    }

    public func urlSessionDidFinishEvents(forBackgroundURLSession session: URLSession) {
        let completion = state.withLock { s -> (@Sendable () -> Void)? in
            guard let completion = s.backgroundCompletion else {
                s.eventsFinished = true
                return nil
            }
            s.backgroundCompletion = nil
            return completion
        }
        if let completion { DispatchQueue.main.async { completion() } }
    }

    public func urlSession(_ session: URLSession, didBecomeInvalidWithError error: (any Error)?) {
        state.withLock { $0.invalidated = true }
        onInvalidated()
    }
}
