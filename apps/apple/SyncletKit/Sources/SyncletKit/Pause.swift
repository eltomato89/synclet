import Foundation

/// The default of every replaceable `sleep` parameter.
///
/// `{ try await Task.sleep(for: $0) }` as such a default aborts in debug builds with Xcode 26.6 ("freed
/// pointer was not the last allocation"). The clock is the same: time asleep counts.
public enum Pause {
    public static let sleep: @Sendable (Duration) async throws -> Void = { duration in
        try await ContinuousClock().sleep(until: .now + duration, tolerance: nil)
    }
}
