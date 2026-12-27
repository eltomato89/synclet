import CryptoKit
import Darwin
import XCTest
@testable import SyncletKit

/// Extensions have a small memory budget: a large file must never be in memory as a whole.
final class FileBlocksTests: XCTestCase {
    private var directory: URL!

    override func setUpWithError() throws {
        directory = Fixtures.tempDirectory()
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: directory) }

    func testHashingALargeFileKeepsMemoryFlat() async throws {
        let file = TransferFixtures.sparseFile(size: 256 << 20)
        defer { try? FileManager.default.removeItem(at: file) }
        let sync = try await growth { _ = try TransferEngine.sha256(of: file) }
        XCTAssertLessThan(sync, 64, "MiB")
        let cancellable = try await growth { _ = try await TransferEngine.sha256Cancellable(of: file) }
        XCTAssertLessThan(cancellable, 64, "MiB")
    }

    func testCopiesASliceAndReportsAShortSource() throws {
        let source = TransferFixtures.patternFile(size: 3 << 20)
        defer { try? FileManager.default.removeItem(at: source) }
        let content = try Data(contentsOf: source)
        let target = directory.appending(path: "chunk")
        try FileBlocks.copy(source, offset: 1000, length: 2 << 20, to: target)
        XCTAssertEqual(try Data(contentsOf: target), content.subdata(in: 1000..<(1000 + 2 << 20)))
        try FileBlocks.copy(source, offset: 5, length: 7, to: target)
        XCTAssertEqual(try Data(contentsOf: target), content.subdata(in: 5..<12), "replaces the previous chunk")
        try FileBlocks.copy(source, offset: 3 << 20, length: 0, to: target)
        XCTAssertEqual(try Data(contentsOf: target), Data())
        XCTAssertThrowsError(try FileBlocks.copy(source, offset: 0, length: 4 << 20, to: target))
        XCTAssertFalse(FileManager.default.fileExists(atPath: target.path))
    }

    func testCopyingALargeSliceKeepsMemoryFlat() async throws {
        let file = TransferFixtures.sparseFile(size: 256 << 20)
        defer { try? FileManager.default.removeItem(at: file) }
        let target = directory.appending(path: "chunk")
        let grown = try await growth { try FileBlocks.copy(file, offset: 0, length: 256 << 20, to: target) }
        XCTAssertLessThan(grown, 64, "MiB")
    }

    /// A killed process leaves its chunk; a chunk another engine is sending stays.
    func testPurgesOldChunkFilesOnly() throws {
        let store = UploadStateStore(directory: directory)
        let old = try store.newChunkFile(), recent = try store.newChunkFile()
        for url in [old, recent] { try Data("x".utf8).write(to: url) }
        try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -25 * 3600)], ofItemAtPath: old.path)
        store.purgeExpired()
        XCTAssertFalse(FileManager.default.fileExists(atPath: old.path))
        XCTAssertTrue(FileManager.default.fileExists(atPath: recent.path))
    }

    /// Highest growth of the process's memory footprint during `work`, in MiB.
    private func growth(_ work: () async throws -> Void) async throws -> Int64 {
        let start = Self.footprint()
        let sampler = Sampler(Self.footprint)
        defer { sampler.stop() }
        try await work()
        return (sampler.stop() - start) >> 20
    }

    /// Reads a value every 2 ms on its own queue and keeps the highest.
    private final class Sampler: @unchecked Sendable {
        private let queue = DispatchQueue(label: "sampler")
        private let timer: DispatchSourceTimer
        private var highest: Int64 = 0   // on `queue`

        init(_ read: @escaping @Sendable () -> Int64) {
            timer = DispatchSource.makeTimerSource(queue: queue)
            timer.schedule(deadline: .now(), repeating: .milliseconds(2))
            timer.setEventHandler { [weak self] in
                guard let self else { return }
                highest = max(highest, read())
            }
            timer.resume()
        }

        @discardableResult
        func stop() -> Int64 {
            timer.cancel()
            return queue.sync { highest }
        }
    }

    @Sendable private static func footprint() -> Int64 {
        var info = task_vm_info_data_t()
        var count = mach_msg_type_number_t(MemoryLayout<task_vm_info_data_t>.size / MemoryLayout<integer_t>.size)
        _ = withUnsafeMutablePointer(to: &info) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(count)) {
                task_info(mach_task_self_, task_flavor_t(TASK_VM_INFO), $0, &count)
            }
        }
        return Int64(info.phys_footprint)
    }
}
