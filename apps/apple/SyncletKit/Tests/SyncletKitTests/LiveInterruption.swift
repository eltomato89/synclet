#if os(macOS)
import Foundation
import XCTest

/// The shell command `SYNCLET_LIVE_INTERRUPT`, which takes the server of a live test down. It
/// must return as soon as the server is down and start it again in the background:
/// `docker kill <container>; (sleep 5; docker start <container>) &`.
enum LiveInterruption {
    static func command(_ env: [String: String]) -> String? {
        env["SYNCLET_LIVE_INTERRUPT"].flatMap { $0.isEmpty ? nil : $0 }
    }

    /// Returns when the command does, so the caller continues against a stopped server.
    static func run(_ command: String) throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        process.arguments = ["-c", command]
        let done = DispatchSemaphore(value: 0)
        process.terminationHandler = { _ in done.signal() }
        try process.run()
        done.wait()
        guard process.terminationStatus == 0 else {
            throw CocoaError(.executableLoad, userInfo: [NSLocalizedDescriptionKey: "exit \(process.terminationStatus): \(command)"])
        }
    }
}

final class LiveInterruptionTests: XCTestCase {
    func testWaitsForTheCommandButNotForItsBackgroundPart() throws {
        let directory = Fixtures.tempDirectory()
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let down = directory.appending(path: "down").path, up = directory.appending(path: "up").path
        try LiveInterruption.run("sleep 0.2; touch '\(down)'; (sleep 2; touch '\(up)') >/dev/null 2>&1 &")
        XCTAssertTrue(FileManager.default.fileExists(atPath: down))
        XCTAssertFalse(FileManager.default.fileExists(atPath: up))
        XCTAssertThrowsError(try LiveInterruption.run("exit 3"))
    }
}
#endif
