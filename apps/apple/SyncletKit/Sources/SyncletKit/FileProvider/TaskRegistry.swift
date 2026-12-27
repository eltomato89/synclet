import Foundation
import Synchronization

/// The running tasks of an extension or enumerator, so that `invalidate()` can cancel them.
/// Finished tasks are forgotten.
final class TaskRegistry: Sendable {
    private let tasks = Mutex<[UUID: Task<Void, Never>]>([:])

    @discardableResult
    func run(_ operation: @escaping @Sendable () async -> Void) -> Task<Void, Never> {
        let id = UUID()
        return tasks.withLock { tasks in
            let task = Task { [weak self] in
                await operation()
                self?.finish(id)
            }
            tasks[id] = task
            return task
        }
    }

    private func finish(_ id: UUID) {
        tasks.withLock { _ = $0.removeValue(forKey: id) }
    }

    func cancelAll() {
        let running = tasks.withLock { tasks in
            defer { tasks.removeAll() }
            return Array(tasks.values)
        }
        running.forEach { $0.cancel() }
    }

    var count: Int { tasks.withLock { $0.count } }
}
