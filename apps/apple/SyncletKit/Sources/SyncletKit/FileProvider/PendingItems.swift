import FileProvider
import Foundation

/// Reads the items of a domain with local changes the extension has not uploaded yet (all pages).
public final class PendingItems: NSObject, NSFileProviderEnumerationObserver, @unchecked Sendable {
    private let enumerator: NSFileProviderEnumerator
    private let lock = NSLock()
    // Guarded by `lock`.
    private var items: [NSFileProviderItemIdentifier] = []
    private var finished = false
    private var continuation: CheckedContinuation<[NSFileProviderItemIdentifier]?, Never>?
    private var timeoutTask: Task<Void, Never>?

    private init(enumerator: NSFileProviderEnumerator) {
        self.enumerator = enumerator
    }

    /// `nil` on error or timeout.
    public static func read(_ enumerator: NSFileProviderEnumerator, timeout: Duration) async -> [NSFileProviderItemIdentifier]? {
        let reader = PendingItems(enumerator: enumerator)
        let result = await withCheckedContinuation { continuation in
            let timeoutTask = Task {
                try? await Task.sleep(for: timeout)
                if !Task.isCancelled { reader.finish(nil) }
            }
            reader.lock.withLock {
                reader.continuation = continuation
                reader.timeoutTask = timeoutTask
            }
            enumerator.enumerateItems(for: reader, startingAt: NSFileProviderPage.initialPageSortedByName as NSFileProviderPage)
        }
        enumerator.invalidate()
        return result
    }

    /// Resumes once (enumeration end or timeout, whichever comes first); later calls are ignored.
    private func finish(_ value: [NSFileProviderItemIdentifier]?) {
        let (continuation, timeoutTask) = lock.withLock {
            () -> (CheckedContinuation<[NSFileProviderItemIdentifier]?, Never>?, Task<Void, Never>?) in
            guard !finished else { return (nil, nil) }
            finished = true
            defer {
                self.continuation = nil
                self.timeoutTask = nil
            }
            return (self.continuation, self.timeoutTask)
        }
        timeoutTask?.cancel()
        continuation?.resume(returning: value)
    }

    public func didEnumerate(_ updatedItems: [NSFileProviderItemProtocol]) {
        let identifiers = updatedItems.map(\.itemIdentifier)
        lock.withLock { items += identifiers }
    }

    public func finishEnumerating(upTo nextPage: NSFileProviderPage?) {
        let (done, found) = lock.withLock { (self.finished, self.items) }
        guard !done else { return }   // timed out: the enumerator is (being) invalidated, stop paging
        if let nextPage {
            enumerator.enumerateItems(for: self, startingAt: nextPage)
        } else {
            finish(found)
        }
    }

    public func finishEnumeratingWithError(_ error: Error) {
        finish(nil)
    }
}
