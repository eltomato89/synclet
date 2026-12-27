import FileProvider
import XCTest
@testable import SyncletKit

final class PreservedFolderTests: XCTestCase {
    private var directory: URL!

    override func setUp() { directory = Fixtures.tempDirectory() }
    override func tearDown() { try? FileManager.default.removeItem(at: directory) }

    private func files(_ folder: PreservedFolder) -> [String: String] {
        let paths = (try? FileManager.default.subpathsOfDirectory(atPath: folder.url.path)) ?? []
        return paths.reduce(into: [:]) { result, path in
            if let data = try? Data(contentsOf: folder.url.appending(path: path)) { result[path] = String(decoding: data, as: UTF8.self) }
        }
    }

    func testNamesNeverCollide() throws {
        let date = Date(timeIntervalSince1970: 1_800_000_000)
        let folder = PreservedFolder(in: directory, date: date)
        XCTAssertFalse(folder.exists, "created with the first file only")
        try folder.add(Fixtures.tempFile("1"), path: ["a.txt"])
        try folder.add(Fixtures.tempFile("2"), path: ["a.txt"])
        try folder.add(Fixtures.tempFile("3"), path: ["..", "sub", "a.txt"])
        XCTAssertEqual(files(folder), ["a.txt": "1", "a (2).txt": "2", "sub/a.txt": "3"])
        XCTAssertNotEqual(PreservedFolder(in: directory, date: date).url.lastPathComponent, folder.url.lastPathComponent)
    }

    func testExporterCopiesChangedFilesWithTheirPaths() async throws {
        let root = directory.appending(path: "root", directoryHint: .isDirectory)
        let sub = root.appending(path: "My Files/sub", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: sub, withIntermediateDirectories: true)
        try Data("edit".utf8).write(to: sub.appending(path: "a.txt"))
        let urls = ["f": sub.appending(path: "a.txt"), "d": sub]
        let exporter = PendingChangesExporter(root: root) { id in
            guard let url = urls[id.rawValue] else { throw NSFileProviderError(.noSuchItem) }
            return url
        }
        let folder = PreservedFolder(in: directory)
        try await exporter.export(["f", "d", "deleted"].map { NSFileProviderItemIdentifier($0) }, into: folder)
        XCTAssertEqual(files(folder), ["My Files/sub/a.txt": "edit"])
    }

    func testExporterFailsWhenAFileCannotBeCopied() async throws {
        let missing = directory.appending(path: "missing.txt")
        let exporter = PendingChangesExporter(root: directory) { _ in missing }
        do {
            try await exporter.export([NSFileProviderItemIdentifier("f")], into: PreservedFolder(in: directory))
            XCTFail("error expected")
        } catch {}
    }

    func testUnfinishedUploadsAreCopied() throws {
        let queue = UploadQueue(directory: directory.appending(path: "uploads"))
        func enqueue(_ text: String, _ account: String) throws -> UploadEntry {
            try queue.enqueue(source: Fixtures.tempFile(text), name: "a.txt", accountKey: account, parentId: "root", parentName: "M")
        }
        _ = try enqueue("waiting", "k1")
        let failed = try enqueue("failed", "k1"), done = try enqueue("done", "k1")
        _ = try enqueue("other", "k2")
        queue.update(id: failed.id) { $0.status = .failed }
        queue.update(id: done.id) { $0.status = .done; $0.finishedAt = Date() }
        let folder = PreservedFolder(in: directory)
        try queue.copyUnfinished(accountKey: "k1", into: folder)
        XCTAssertEqual(files(folder), ["a.txt": "waiting", "a (2).txt": "failed"])
        XCTAssertEqual(queue.all().count, 4, "the queue itself is unchanged")
    }
}
