import FileProvider
import SyncletKit
import XCTest
@testable import Synclet

/// Time that only moves with ``advance(by:)``. A cancelled wait ends at once, so ``pending``
/// always shows exactly the timers that can still fire.
final class ManualClock: @unchecked Sendable {
    private let lock = NSLock()
    private var time: Duration = .zero
    private var sleepers: [UUID: (wait: Duration, due: Duration, continuation: CheckedContinuation<Void, Error>)] = [:]

    var now: Duration { lock.withLock { time } }
    /// Lengths of the running waits.
    var pending: [Duration] { lock.withLock { sleepers.values.map(\.wait) } }

    func sleep(_ wait: Duration) async throws {
        let id = UUID()
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
                let cancelled = lock.withLock { () -> Bool in
                    if Task.isCancelled { return true }
                    sleepers[id] = (wait, time + wait, continuation)
                    return false
                }
                if cancelled { continuation.resume(throwing: CancellationError()) }
            }
        } onCancel: {
            lock.withLock { sleepers.removeValue(forKey: id) }?.continuation.resume(throwing: CancellationError())
        }
    }

    func advance(by duration: Duration) {
        let due = lock.withLock { () -> [CheckedContinuation<Void, Error>] in
            time += duration
            let ids = sleepers.filter { $0.value.due <= time }.map(\.key)
            return ids.compactMap { sleepers.removeValue(forKey: $0)?.continuation }
        }
        due.forEach { $0.resume() }
    }
}

/// Scripted event streams, signals and account answers for a ``ChangeMonitor``.
final class FakeMonitorWorld: @unchecked Sendable {
    private let lock = NSLock()
    private var streams: [AsyncThrowingStream<StreamSignal, Error>.Continuation] = []
    private var signals: [NSFileProviderItemIdentifier] = []
    private var wakeContinuation: AsyncStream<Void>.Continuation?
    var spaces: [SyncSpace] = [SyncSpace(id: "personal", kind: .personal, name: "Meine Dateien", rootId: "root", canWrite: true)]
    private(set) var accountFetches = 0
    /// `GET /account` is answered only by ``releaseFetches()``.
    var holdFetches = false
    private var heldFetches: [CheckedContinuation<Void, Never>] = []
    private var wakeWaits = 0
    /// How often the monitor asked for a wake-up: one more than the wake-ups it handled.
    var wakeRequests: Int { lock.withLock { wakeWaits } }
    private var terminated: Set<Int> = []
    /// Indices of streams the monitor dropped (cancelled or finished).
    var terminatedStreams: Set<Int> { lock.withLock { terminated } }

    var streamCount: Int { lock.withLock { streams.count } }
    var signalled: [NSFileProviderItemIdentifier] { lock.withLock { signals } }
    var workingSetSignals: Int { signalled.filter { $0 == .workingSet }.count }
    var rootSignals: Int { signalled.filter { $0 == .rootContainer }.count }

    /// Sends a signal on the newest stream.
    func send(_ signal: StreamSignal) {
        _ = lock.withLock { streams.last }?.yield(signal)
    }

    /// Sends a signal on a specific (possibly replaced) stream.
    /// - Returns: whether anybody still listens to it.
    func send(_ signal: StreamSignal, onStream index: Int) -> Bool {
        if case .terminated = lock.withLock({ streams[index] }).yield(signal) { return false }
        return true
    }

    func releaseFetches() {
        let held = lock.withLock { () -> [CheckedContinuation<Void, Never>] in
            defer { heldFetches = [] }
            return heldFetches
        }
        held.forEach { $0.resume() }
    }

    /// Ends the newest stream without an error.
    func finish() {
        lock.withLock { streams.last }?.finish()
    }

    func fail(_ error: Error) {
        lock.withLock { streams.last }?.finish(throwing: error)
    }

    func wake() {
        _ = lock.withLock { wakeContinuation }?.yield()
    }

    @MainActor
    func dependencies(storedSpaces: SpacesBox, authFailures: Counter) -> ChangeMonitor.Dependencies {
        ChangeMonitor.Dependencies(
            events: {
                AsyncThrowingStream { continuation in
                    let index = self.lock.withLock { () -> Int in
                        self.streams.append(continuation)
                        return self.streams.count - 1
                    }
                    continuation.onTermination = { _ in _ = self.lock.withLock { self.terminated.insert(index) } }
                }
            },
            signal: { container in self.lock.withLock { self.signals.append(container) } },
            fetchAccount: {
                // Counted when the request starts, so a test can act while it is in flight.
                let (spaces, hold) = self.lock.withLock { () -> ([SyncSpace], Bool) in
                    if !self.holdFetches { self.accountFetches += 1 }
                    return (self.spaces, self.holdFetches)
                }
                if hold {
                    // Ignores cancellation (like a response already on its way), so only the
                    // monitor's own guard can keep a late answer from being applied.
                    await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
                        self.lock.withLock {
                            self.heldFetches.append(continuation)
                            self.accountFetches += 1
                        }
                    }
                }
                return SyncAccount(userId: "u1", email: nil, displayName: "Jens", organizationId: "srv1:u1",
                                   slug: "jens", cursor: "7", spaces: spaces)
            },
            updateSpaces: { spaces in
                guard storedSpaces.value != spaces else { return false }
                storedSpaces.value = spaces
                return true
            },
            reportAuthFailure: { authFailures.increment() },
            wakeUps: {
                let (wakes, continuation) = AsyncStream<Void>.makeStream()
                self.lock.withLock { self.wakeContinuation = continuation }
                let iterator = LockedIterator(wakes.makeAsyncIterator())
                return AsyncStream(unfolding: {
                    self.lock.withLock { self.wakeWaits += 1 }
                    return await iterator.next()
                })
            }
        )
    }
}

/// Lets a `@Sendable` closure use an iterator; only one consumer calls it.
private final class LockedIterator: @unchecked Sendable {
    private var iterator: AsyncStream<Void>.Iterator
    init(_ iterator: AsyncStream<Void>.Iterator) { self.iterator = iterator }
    func next() async -> Void? { await iterator.next() }
}

@MainActor
final class SpacesBox {
    var value: [SyncSpace]
    init(_ value: [SyncSpace]) { self.value = value }
}

@MainActor
final class Counter {
    private(set) var value = 0
    func increment() { value += 1 }
}

/// Polls `condition` until it holds or `timeout` passes.
@MainActor
func eventually(timeout: Duration = .seconds(3), _ condition: () -> Bool) async -> Bool {
    let deadline = ContinuousClock.now + timeout
    while ContinuousClock.now < deadline {
        if condition() { return true }
        try? await Task.sleep(for: .milliseconds(10))
    }
    return condition()
}

@MainActor
final class ChangeMonitorTests: XCTestCase {
    private var world: FakeMonitorWorld!
    private var stored: SpacesBox!
    private var authFailures: Counter!

    override func setUp() async throws {
        world = FakeMonitorWorld()
        stored = SpacesBox(world.spaces)
        authFailures = Counter()
    }

    private func monitor(coalesce: Duration = .milliseconds(300), fallback: Duration = .seconds(60),
                         refresh: Duration = .seconds(3600), reconnectBase: Duration = .seconds(1),
                         finder: FakeFinder? = nil, clock: ManualClock? = nil, spacesChanged: (@MainActor () -> Void)? = nil) -> ChangeMonitor {
        var dependencies = world.dependencies(storedSpaces: stored, authFailures: authFailures)
        if let clock {
            dependencies.uptime = { clock.now }
            dependencies.sleep = { try await clock.sleep($0) }
        }
        if let spacesChanged { dependencies.spacesChanged = spacesChanged }
        if let finder {
            dependencies.resolveErrors = {
                await finder.resolveTransientErrors(domain: NSFileProviderDomain(
                    identifier: NSFileProviderDomainIdentifier("0123456789abcdef"), displayName: "x"))
            }
        }
        return ChangeMonitor(accountKey: "srv1:u1", dependencies: dependencies,
                             timing: ChangeMonitor.Timing(coalesce: coalesce, fallback: fallback, accountRefresh: refresh,
                                                          reconnectBase: reconnectBase))
    }

    /// Waits until the monitor has handled every signal and account request it started.
    private func settle(_ monitor: ChangeMonitor, file: StaticString = #filePath, line: UInt = #line) async {
        let settled = await eventually { monitor.callsInFlight == 0 }
        XCTAssertTrue(settled, "\(monitor.callsInFlight) calls in flight", file: file, line: line)
    }

    // MARK: - Resolved errors (I2)

    /// `hello` lifts `.serverUnreachable` / `.insufficientQuota` throttling once per
    /// connection: not again for its own `/account` refresh or for later `changes`, but
    /// again after the stream dropped and reconnected.
    func testHelloResolvesTransientErrorsOncePerConnection() async throws {
        let finder = FakeFinder()
        let monitor = monitor(coalesce: .milliseconds(1), reconnectBase: .milliseconds(20), finder: finder)
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }
        XCTAssertEqual(finder.resolvedTransient, [], "nothing before the server answered")

        world.send(.connected(cursor: "1"))
        let resolved = await eventually { finder.resolvedTransient.count == 1 }
        XCTAssertTrue(resolved)
        _ = await eventually { self.world.accountFetches == 1 }
        world.send(.changes(space: "personal", cursor: "2"))
        world.send(.connected(cursor: "2"))
        _ = await eventually { self.world.accountFetches == 2 }   // both events were handled
        await settle(monitor)
        XCTAssertEqual(finder.resolvedTransient, ["0123456789abcdef"], "coalesced within one connection")

        world.fail(URLError(.networkConnectionLost))
        _ = await eventually { self.world.streamCount == 2 }
        world.send(.connected(cursor: "3"))
        let again = await eventually { finder.resolvedTransient.count == 2 }
        XCTAssertTrue(again, "a new connection is a new transition")
    }

    /// A full disk can be freed while the stream stays open: the periodic `/account`
    /// refresh lifts the throttling too (also without a stream).
    func testPeriodicAccountRefreshResolvesTransientErrors() async throws {
        let finder = FakeFinder()
        let monitor = monitor(refresh: .milliseconds(100), finder: finder)
        monitor.start()
        defer { monitor.stop() }
        let resolved = await eventually { finder.resolvedTransient.count >= 1 }
        XCTAssertTrue(resolved)
        XCTAssertGreaterThanOrEqual(world.accountFetches, 1)
    }

    func testStreamEndingByItselfReconnectsWithBackoffAndPolls() async throws {
        let monitor = monitor(coalesce: .milliseconds(1), fallback: .milliseconds(40), reconnectBase: .milliseconds(300))
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }
        world.send(.connected(cursor: "1"))
        _ = await eventually { monitor.state == .connected }
        let connectedSignals = world.workingSetSignals

        // Clean end (no error, not cancelled by us): offline, polling, reconnect after 300 ms.
        world.finish()
        let offline = await eventually { monitor.state == .offline }
        XCTAssertTrue(offline)
        let polled = await eventually(timeout: .milliseconds(250)) { self.world.workingSetSignals >= connectedSignals + 2 }
        XCTAssertTrue(polled, "fallback polling while the stream is down")
        XCTAssertEqual(world.streamCount, 1, "not before the backoff")
        let reopened = await eventually { self.world.streamCount == 2 }
        XCTAssertTrue(reopened)
        XCTAssertEqual(monitor.state, .connecting)

        // Second clean end without a hello in between: the delay doubles (600 ms).
        world.finish()
        let started = ContinuousClock.now
        let again = await eventually { self.world.streamCount == 3 }
        XCTAssertTrue(again)
        XCTAssertGreaterThanOrEqual(ContinuousClock.now - started, .milliseconds(550))

        // `hello` resets the backoff.
        world.send(.connected(cursor: "2"))
        _ = await eventually { monitor.state == .connected }
        world.finish()
        let quick = ContinuousClock.now
        let reset = await eventually { self.world.streamCount == 4 }
        XCTAssertTrue(reset)
        XCTAssertLessThan(ContinuousClock.now - quick, .milliseconds(550))
    }

    func testUnexpectedStreamErrorReconnectsWithoutMarker() async throws {
        let monitor = monitor(reconnectBase: .milliseconds(50))
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }
        world.fail(URLError(.networkConnectionLost))
        let reopened = await eventually { self.world.streamCount == 2 }
        XCTAssertTrue(reopened)
        XCTAssertEqual(authFailures.value, 0)
    }

    func testUnreadableTokenIsOfflineNotAuthFailed() async throws {
        let monitor = monitor()
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }
        world.send(.disconnected(reason: .tokenUnavailable))
        let offline = await eventually { monitor.state == .offline }
        XCTAssertTrue(offline)
        XCTAssertEqual(authFailures.value, 0, "no persistent sign-in marker for a keychain hiccup")
    }

    func testNoAccountRefreshAfterStop() async throws {
        world.holdFetches = true
        world.spaces = []   // would signal the root if applied
        let monitor = monitor(coalesce: .milliseconds(1))
        monitor.start()
        _ = await eventually { self.world.streamCount == 1 }
        world.send(.connected(cursor: "1"))
        let inFlight = await eventually { self.world.accountFetches == 1 }
        XCTAssertTrue(inFlight)
        monitor.stop()   // the answer is still on its way
        world.releaseFetches()
        await settle(monitor)
        XCTAssertEqual(world.accountFetches, 1)
        XCTAssertEqual(world.rootSignals, 0)
        XCTAssertEqual(stored.value.map(\.id), ["personal"])
    }

    func testConnectedAndChangesSignalTheWorkingSet() async throws {
        let monitor = monitor(coalesce: .milliseconds(1))
        monitor.start()
        defer { monitor.stop() }
        XCTAssertEqual(monitor.state, .connecting)
        XCTAssertNil(monitor.lastSync)
        let ready = await eventually { self.world.streamCount == 1 }
        XCTAssertTrue(ready)

        world.send(.connected(cursor: "1"))
        let connected = await eventually { monitor.state == .connected && self.world.workingSetSignals == 1 }
        XCTAssertTrue(connected)
        XCTAssertNotNil(monitor.lastSync)

        world.send(.changes(space: "personal", cursor: "2"))
        let changed = await eventually { self.world.workingSetSignals == 2 }
        XCTAssertTrue(changed)
    }

    func testSignalsAreCoalescedToOnePer500ms() async throws {
        let clock = ManualClock()
        let monitor = monitor(coalesce: .milliseconds(500), clock: clock)
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }

        world.send(.connected(cursor: "1"))
        for index in 0..<10 { world.send(.changes(space: "personal", cursor: "\(index)")) }
        world.send(.disconnected(reason: .ended))
        _ = await eventually { monitor.state == .offline }   // everything before it was handled
        await settle(monitor)
        // Leading signal at once …
        XCTAssertEqual(world.workingSetSignals, 1, "no second signal inside the window")
        // … and exactly one trailing signal when the window ends.
        let scheduled = await eventually { clock.pending.contains(.milliseconds(500)) }
        XCTAssertTrue(scheduled)
        XCTAssertEqual(clock.pending.filter { $0 == .milliseconds(500) }.count, 1)
        clock.advance(by: .milliseconds(499))
        XCTAssertTrue(clock.pending.contains(.milliseconds(500)), "not before the window ends")
        clock.advance(by: .milliseconds(1))
        let trailing = await eventually { self.world.workingSetSignals == 2 }
        XCTAssertTrue(trailing)
        XCTAssertFalse(clock.pending.contains(.milliseconds(500)), "no further one")
    }

    func testFallbackTimerRunsOnlyWhileDisconnected() async throws {
        let clock = ManualClock(), interval = Duration.seconds(60)
        let monitor = monitor(coalesce: .zero, fallback: interval, clock: clock)
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }
        world.send(.connected(cursor: "1"))
        _ = await eventually { monitor.state == .connected }

        // Connected: no polling.
        await settle(monitor)
        let afterConnect = world.workingSetSignals
        XCTAssertFalse(clock.pending.contains(interval))
        clock.advance(by: interval * 5)
        await settle(monitor)
        XCTAssertEqual(world.workingSetSignals, afterConnect)

        // Disconnected: polls every interval.
        world.send(.disconnected(reason: .network(.notConnectedToInternet)))
        let offline = await eventually { monitor.state == .offline }
        XCTAssertTrue(offline)
        for round in 1...3 {
            _ = await eventually { clock.pending.contains(interval) }
            clock.advance(by: interval)
            let polled = await eventually { self.world.workingSetSignals == afterConnect + round }
            XCTAssertTrue(polled, "round \(round)")
        }

        // Connected again: polling stops.
        world.send(.connected(cursor: "2"))
        _ = await eventually { monitor.state == .connected }
        await settle(monitor)
        let reconnected = world.workingSetSignals
        XCTAssertFalse(clock.pending.contains(interval))
        clock.advance(by: interval * 5)
        await settle(monitor)
        XCTAssertEqual(world.workingSetSignals, reconnected)
    }

    func testFallbackPollingDoesNotCountAsSync() async throws {
        let monitor = monitor(coalesce: .milliseconds(1), fallback: .milliseconds(50))
        monitor.start()
        defer { monitor.stop() }
        let polled = await eventually { self.world.workingSetSignals >= 2 }
        XCTAssertTrue(polled, "the timer also runs while the first connection is pending")
        XCTAssertNil(monitor.lastSync)
    }

    func testSpacesChangeSignalsTheRootContainer() async throws {
        let monitor = monitor(coalesce: .milliseconds(1))
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }

        world.send(.connected(cursor: "1"))
        _ = await eventually { self.world.accountFetches == 1 }
        await settle(monitor)
        XCTAssertEqual(world.rootSignals, 0, "unchanged spaces")

        world.spaces.append(SyncSpace(id: "s1", kind: .shared, name: "Team", rootId: "f1", canWrite: true))
        world.send(.disconnected(reason: .ended))
        world.send(.connected(cursor: "2"))
        let signalled = await eventually { self.world.rootSignals == 1 }
        XCTAssertTrue(signalled)
        XCTAssertEqual(stored.value.map(\.id), ["personal", "s1"])
    }

    /// SSE `account`: `/account` is reloaded, the spaces stored, and the root container and
    /// the working set are signalled (new feeds join, lost spaces are deleted).
    func testAccountEventRefreshesSpacesAndSignalsRootAndWorkingSet() async throws {
        let changes = Counter()
        let monitor = monitor(coalesce: .milliseconds(1), spacesChanged: { changes.increment() })
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }
        world.send(.connected(cursor: "1", cursors: ["personal": "1"]))
        _ = await eventually { self.world.accountFetches == 1 && self.world.workingSetSignals == 1 }
        await settle(monitor)
        XCTAssertEqual(world.rootSignals, 0)
        XCTAssertEqual(changes.value, 0)

        let team = SyncSpace(id: "6f1c", kind: .shared, name: "Marketing", rootId: "r_6f1c", canWrite: true)
        world.spaces.append(team)
        world.send(.account)
        let refreshed = await eventually {
            self.world.accountFetches == 2 && self.world.rootSignals == 1 && self.world.workingSetSignals == 2
        }
        XCTAssertTrue(refreshed, "fetches \(world.accountFetches), signals \(world.signalled)")
        XCTAssertEqual(stored.value, world.spaces)
        XCTAssertEqual(changes.value, 1)
        XCTAssertEqual(monitor.state, .connected)

        // Lost membership: the space disappears again.
        world.spaces.removeLast()
        world.send(.account)
        let lost = await eventually { self.world.rootSignals == 2 && self.world.workingSetSignals == 3 }
        XCTAssertTrue(lost)
        XCTAssertEqual(stored.value.map(\.id), ["personal"])
        XCTAssertEqual(changes.value, 2)
    }

    func testAccountIsRefreshedPeriodically() async throws {
        let monitor = monitor(refresh: .milliseconds(100))
        monitor.start()
        defer { monitor.stop() }
        world.spaces = []
        let refreshed = await eventually { self.world.rootSignals == 1 }
        XCTAssertTrue(refreshed, "refresh without a connection")
        XCTAssertGreaterThanOrEqual(world.accountFetches, 1)
    }

    func testAuthFailureStopsEverything() async throws {
        let clock = ManualClock(), interval = Duration.seconds(60)
        let monitor = monitor(coalesce: .zero, fallback: interval, clock: clock)
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }

        world.fail(SyncAPIError.deviceRevoked)
        let failed = await eventually { monitor.state == .authFailed }
        XCTAssertTrue(failed)
        XCTAssertEqual(authFailures.value, 1)
        await settle(monitor)
        let signals = world.workingSetSignals
        XCTAssertFalse(clock.pending.contains(interval))
        clock.advance(by: interval * 5)
        await settle(monitor)
        XCTAssertEqual(world.workingSetSignals, signals, "no polling while sign-in is required")

        // Waking does not reconnect a rejected token.
        world.wake()
        let handled = await eventually { self.world.wakeRequests == 2 }
        XCTAssertTrue(handled)
        XCTAssertEqual(monitor.state, .authFailed)
        XCTAssertEqual(world.streamCount, 1)

        // A new sign-in restarts it.
        monitor.restart()
        let restarted = await eventually { self.world.streamCount == 2 && monitor.state == .connecting }
        XCTAssertTrue(restarted)
    }

    func testForbiddenIsAnAuthFailure() async throws {
        let monitor = monitor()
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }
        world.fail(SyncAPIError.forbidden(message: nil))
        let failed = await eventually { monitor.state == .authFailed }
        XCTAssertTrue(failed)
        XCTAssertEqual(authFailures.value, 1)
    }

    func testWakeReconnectsAtOnceAndSignals() async throws {
        let monitor = monitor(coalesce: .milliseconds(1))
        monitor.start()
        defer { monitor.stop() }
        _ = await eventually { self.world.streamCount == 1 }
        world.send(.connected(cursor: "1"))
        _ = await eventually { monitor.state == .connected }
        await settle(monitor)
        let before = world.workingSetSignals

        world.wake()
        let reconnected = await eventually { self.world.streamCount == 2 }
        XCTAssertTrue(reconnected)
        XCTAssertEqual(monitor.state, .connecting)
        let signalled = await eventually { self.world.workingSetSignals == before + 1 }
        XCTAssertTrue(signalled)

        // The replaced stream was dropped, and its late signals are ignored.
        let dropped = await eventually { self.world.terminatedStreams.contains(0) }
        XCTAssertTrue(dropped)
        let signals = world.workingSetSignals
        XCTAssertFalse(world.send(.connected(cursor: "old"), onStream: 0), "nobody listens")
        await settle(monitor)
        XCTAssertEqual(monitor.state, .connecting)
        XCTAssertEqual(world.workingSetSignals, signals)

        // The new stream's hello counts.
        XCTAssertTrue(world.send(.connected(cursor: "2"), onStream: 1))
        let connected = await eventually { monitor.state == .connected }
        XCTAssertTrue(connected)
    }

    func testStopEndsTheStreamAndTheTimers() async throws {
        let clock = ManualClock()
        let monitor = monitor(coalesce: .zero, clock: clock)
        monitor.start()
        _ = await eventually { self.world.streamCount == 1 && clock.pending.count == 2 }
        monitor.stop()
        XCTAssertEqual(clock.pending, [], "no timer left")
        let ended = await eventually { self.world.terminatedStreams == [0] }
        XCTAssertTrue(ended)
        let signals = world.workingSetSignals
        clock.advance(by: .seconds(7200))
        await settle(monitor)
        XCTAssertEqual(world.workingSetSignals, signals)
    }
}

@MainActor
final class AccountsMonitoringTests: XCTestCase {
    private var harness: Harness!
    private var created: [String: ChangeMonitor] = [:]
    private var world: FakeMonitorWorld!

    override func setUp() async throws {
        harness = Harness()
        world = FakeMonitorWorld()
        created = [:]
    }

    override func tearDown() async throws {
        harness.accounts.stopMonitoring()
        harness.cleanUp()
    }

    private func startMonitoring() {
        let world = world!
        harness.accounts.startMonitoring { [unowned self] account in
            let monitor = ChangeMonitor(accountKey: account.key,
                                        dependencies: world.dependencies(storedSpaces: SpacesBox([]), authFailures: Counter()))
            created[account.key] = monitor
            return monitor
        }
    }

    func testOneMonitorPerAccountAndSignOutStopsIt() async throws {
        let a = FakeSynclet(serverId: "srvA")
        let b = FakeSynclet(serverId: "srvB")
        Harness.serve(["a.example.test": a, "b.example.test": b])
        try await harness.accounts.add(server: URL(string: "https://a.example.test")!, tokens: harness.tokens(a))
        XCTAssertTrue(harness.accounts.monitors.isEmpty, "no monitors before startMonitoring")

        startMonitoring()
        XCTAssertEqual(Set(harness.accounts.monitors.keys), ["srvA:u1"])
        try await harness.accounts.add(server: URL(string: "https://b.example.test")!, tokens: harness.tokens(b))
        XCTAssertEqual(Set(harness.accounts.monitors.keys), ["srvA:u1", "srvB:u1"])
        let streams = await eventually { self.world.streamCount == 2 }
        XCTAssertTrue(streams)

        try await harness.accounts.signOut(key: "srvA:u1")
        XCTAssertEqual(Set(harness.accounts.monitors.keys), ["srvB:u1"])
        // srvA's stream (the first one opened) was ended; srvB's keeps running.
        let ended = await eventually { self.world.terminatedStreams == [0] }
        XCTAssertTrue(ended, "\(world.terminatedStreams)")
        XCTAssertNotNil(harness.accounts.monitor(key: "srvB:u1"))
    }

    func testAnotherAddressGetsAnotherMonitor() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["nas.local": server, "files.example.test": server])
        let stored = try await harness.accounts.add(server: URL(string: "https://nas.local")!, tokens: harness.tokens(server))
        startMonitoring()
        let monitor = try XCTUnwrap(harness.accounts.monitor(key: stored.key))
        _ = await eventually { self.world.streamCount == 1 }

        // Also when a notification reloads the list before the sign-in has returned.
        var moved = stored
        moved.serverURL = URL(string: "https://files.example.test")!
        try harness.manager.accounts.upsert(moved)
        harness.accounts.processAuthFailures()
        let replacement = try XCTUnwrap(harness.accounts.monitor(key: stored.key))
        XCTAssertFalse(replacement === monitor)
        let ended = await eventually { self.world.terminatedStreams == [0] }
        XCTAssertTrue(ended, "\(world.terminatedStreams)")

        try await harness.accounts.add(server: moved.serverURL, tokens: harness.tokens(server))
        XCTAssertTrue(harness.accounts.monitor(key: stored.key) === replacement)
        XCTAssertNotEqual(replacement.state, .authFailed)
    }

    func testNeedsLoginSuspendsAndReLoginRestarts() async throws {
        let server = FakeSynclet(serverId: "srv1")
        Harness.serve(["files.example.test": server])
        let origin = URL(string: "https://files.example.test")!
        let stored = try await harness.accounts.add(server: origin, tokens: harness.tokens(server))
        startMonitoring()
        let monitor = try XCTUnwrap(harness.accounts.monitor(key: stored.key))
        _ = await eventually { self.world.streamCount == 1 }

        AuthFailureSignal.report(container: harness.accounts.container, key16: stored.key16, post: false)
        harness.accounts.processAuthFailures()
        XCTAssertEqual(monitor.state, .authFailed)
        harness.accounts.reload()
        XCTAssertEqual(monitor.state, .authFailed, "a reload never restarts a rejected token")

        try await harness.accounts.add(server: origin, tokens: harness.tokens(server))
        XCTAssertTrue(harness.accounts.monitor(key: stored.key) === monitor, "same monitor kept")
        XCTAssertEqual(monitor.state, .connecting)
        let reconnected = await eventually { self.world.streamCount == 2 }
        XCTAssertTrue(reconnected)
    }
}
