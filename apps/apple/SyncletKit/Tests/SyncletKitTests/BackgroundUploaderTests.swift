import XCTest
@testable import SyncletKit

/// Drives the uploader through an ephemeral session with ``MockURLProtocol`` (background
/// sessions do not run under `swift test`; the real background behaviour is the live test).
final class BackgroundUploaderTests: XCTestCase {
    private final class Clock: @unchecked Sendable {
        private let lock = NSLock()
        private var t = Date(timeIntervalSince1970: 1_800_000_000)
        var now: Date { lock.withLock { t } }
        func advance(_ s: TimeInterval) { lock.withLock { t = t.addingTimeInterval(s) } }
    }

    private final class Changes: @unchecked Sendable {
        private let lock = NSLock()
        private var list: [UploadEntry] = []
        func add(_ e: UploadEntry) { lock.withLock { list.append(e) } }
        var all: [UploadEntry] { lock.withLock { list } }
    }

    private let accountKey = "srv1:u1"
    private var dir: URL!
    private var queue: UploadQueue!
    private var credentials: CredentialStore!
    private var clock: Clock!
    private var changes: Changes!
    private var uploader: BackgroundUploader!

    override func setUpWithError() throws {
        dir = Fixtures.tempDirectory()
        clock = Clock()
        changes = Changes()
        let clock = clock!
        queue = UploadQueue(directory: dir.appending(path: "uploads"), now: { clock.now })
        let accounts = AccountStore(directory: dir)
        try accounts.upsert(StoredAccount(key: accountKey, serverURL: Fixtures.server, userId: "u1", username: "jens",
                                          displayName: "Jens", spaces: [Fixtures.personal]))
        self.accounts = accounts
        credentials = CredentialStore(storage: InMemorySecureStorage())
        try credentials.save(token: "syd_t", for: accountKey)
        uploader = makeUploader(MockURLProtocol.self)
    }

    private var accounts: AccountStore!

    private static let shareIdentifier = "tech.jensk.synclet.upload.share"

    private func makeUploader(_ protocolClass: AnyClass, identifier: String = "tech.jensk.synclet.upload.test",
                              drainOnly: Bool = false,
                              onInvalidated: @escaping @Sendable () -> Void = {}) -> BackgroundUploader {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [protocolClass]
        let changes = changes!, clock = clock!
        return BackgroundUploader(identifier: identifier, queue: queue, appGroup: nil,
                                  accounts: accounts, credentials: credentials,
                                  sessionConfiguration: configuration, drainOnly: drainOnly, now: { clock.now },
                                  onChange: { changes.add($0) }, onInvalidated: onInvalidated)
    }

    /// Switches to ``HoldingURLProtocol`` (requests stay open until released).
    private func useHoldingProtocol() {
        uploader.invalidate()
        HoldingURLProtocol.reset()
        uploader = makeUploader(HoldingURLProtocol.self)
    }

    override func tearDown() {
        uploader?.invalidate()
        uploader = nil
        if let dir { try? FileManager.default.removeItem(at: dir) }
    }

    // MARK: Helpers

    private func enqueueSmall(_ text: String = "hello", name: String = "a.txt") throws -> UploadEntry {
        try queue.enqueue(source: Fixtures.tempFile(text), name: name, accountKey: accountKey, parentId: "d_1", parentName: "Docs")
    }

    private func enqueueSparse(size: Int64) throws -> UploadEntry {
        let source = FileManager.default.temporaryDirectory.appending(path: "synclet-test-\(UUID().uuidString)")
        XCTAssertTrue(FileManager.default.createFile(atPath: source.path, contents: nil))
        let handle = try FileHandle(forWritingTo: source)
        try handle.truncate(atOffset: UInt64(size))
        try handle.close()
        defer { try? FileManager.default.removeItem(at: source) }
        return try queue.enqueue(source: source, name: "Film.mov", accountKey: accountKey, parentId: "d_1", parentName: "Docs")
    }

    private func waitUntil(_ what: String = "condition", timeout: TimeInterval = 10,
                           file: StaticString = #filePath, line: UInt = #line,
                           _ condition: () -> Bool) async {
        let deadline = Date().addingTimeInterval(timeout)
        while !condition() {
            if Date() > deadline { XCTFail("timed out waiting for \(what)", file: file, line: line); return }
            try? await Task.sleep(for: .milliseconds(10))
        }
    }

    private func status(_ id: String) -> UploadStatus? { queue.entry(id: id)?.status }

    private var chunksDirectory: URL { dir.appending(path: "uploads").appending(path: "chunks") }

    private func chunkFiles() -> [String] {
        (try? FileManager.default.contentsOfDirectory(atPath: chunksDirectory.path)) ?? []
    }

    /// tus server: create → `Location` `/api/sync/v1/uploads/<id>`; PATCH answers
    /// `Upload-Offset = offset + body length`, the completing one `200` + item JSON.
    private func tusHandler(size: Int64, uploadId: String = "abc", headOffset: Int64? = nil,
                            headStatus: Int = 200) -> (RecordedRequest) throws -> MockResponse {
        { request in
            switch request.method {
            case "POST":
                return .empty(201, headers: ["Location": "/api/sync/v1/uploads/\(uploadId)", "Tus-Resumable": "1.0.0"])
            case "HEAD":
                guard headStatus == 200, let headOffset else { return .data(headStatus, Data("gone".utf8)) }
                return .empty(200, headers: ["Upload-Offset": String(headOffset), "Upload-Length": String(size)])
            case "PATCH":
                let offset = Int64(request.header("Upload-Offset") ?? "") ?? -1
                let newOffset = offset + Int64(request.body.count)
                if newOffset == size {
                    return .json(200, Fixtures.itemJSON(id: "f_big", parentId: "d_1", name: "Film (2).mov"),
                                 headers: ["X-Synclet-Item": "f_big"])
                }
                return .empty(204, headers: ["Upload-Offset": String(newOffset)])
            default:
                return .error(400, "invalid_request")
            }
        }
    }

    /// A server that stores uploads like the real one (`onConflict=rename`) and lists them in
    /// pages of two; the response of a publishing request can get lost.
    private final class RenamingServer: @unchecked Sendable {
        private let lock = NSLock()
        private var items: [(id: String, name: String, data: Data)] = []
        private var uploads: [String: Data] = [:]
        private var lost = 0

        init(losing responses: Int = 0) { lost = responses }

        var names: [String] { lock.withLock { items.map(\.name) } }
        func add(_ name: String, _ data: Data) { lock.withLock { _ = store(name, data) } }

        private func store(_ name: String, _ data: Data) -> String {
            let (base, ext) = ConflictNaming.split(name)
            var free = name, n = 2
            while items.contains(where: { $0.name == free }) {
                free = "\(base) (\(n))" + (ext.map { ".\($0)" } ?? "")
                n += 1
            }
            items.append((id: "f_\(items.count + 1)", name: free, data: data))
            return json(items.count - 1)
        }

        private func json(_ i: Int) -> String {
            FakeTusServer.itemJSON(id: items[i].id, parentId: "d_1", name: items[i].name, data: items[i].data, modifiedAt: nil, version: 1)
        }

        private func published(_ status: Int, _ json: String) throws -> MockResponse {
            if lost > 0 { lost -= 1; throw URLError(.networkConnectionLost) }
            return .json(status, json)
        }

        func handle(_ request: RecordedRequest) throws -> MockResponse {
            try lock.withLock {
                switch (request.method, request.path) {
                case ("GET", "/api/sync/v1/items/d_1/children"):
                    let start = Int(request.query["pageToken"] ?? "0") ?? 0
                    let end = min(start + 2, items.count)
                    let next = end < items.count ? "\"\(end)\"" : "null"
                    let page = (start..<end).map(json).joined(separator: ",")
                    return .json(200, #"{"items":[\#(page)],"nextPageToken":\#(next),"cursor":"1"}"#)
                case ("POST", "/api/sync/v1/items/upload"):
                    return try published(201, store(request.query["name"] ?? "", request.body))
                case ("POST", "/api/sync/v1/uploads"):
                    let id = "u\(uploads.count)\(items.count)"
                    uploads[id] = Data()
                    return .empty(201, headers: ["Location": "/api/sync/v1/uploads/\(id)"])
                case ("HEAD", _), ("PATCH", _):
                    let id = request.path.components(separatedBy: "/").last ?? ""
                    guard var data = uploads[id] else { return .data(404, Data("gone".utf8)) }
                    data.append(request.body)
                    uploads[id] = data
                    guard request.method == "PATCH", data.count == 40 << 20 else {
                        return .empty(request.method == "HEAD" ? 200 : 204, headers: ["Upload-Offset": String(data.count)])
                    }
                    uploads[id] = nil
                    return try published(200, store("Film.mov", data))
                default:
                    return .error(400, "invalid_request")
                }
            }
        }
    }

    // MARK: Tests

    /// The server stored the file, but the connection dropped before the `201`.
    func testLostResponseOfASingleUploadIsNotUploadedAgain() async throws {
        let server = RenamingServer(losing: 1)
        // An unrelated file has the name, so ours was published as "a (2).txt" (on the second page).
        server.add("x.txt", Data("x".utf8))
        server.add("a.txt", Data("other".utf8))
        MockURLProtocol.reset(server.handle)
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("first attempt lost") { status(entry.id) == .waiting }
        clock.advance(2)
        await uploader.pump()
        await waitUntil("done") { status(entry.id) == .done }
        XCTAssertEqual(server.names, ["x.txt", "a.txt", "a (2).txt"])
        XCTAssertEqual(queue.entry(id: entry.id)?.itemId, "f_3")
        XCTAssertEqual(queue.entry(id: entry.id)?.name, "a (2).txt")
        XCTAssertFalse(FileManager.default.fileExists(atPath: queue.fileURL(for: entry.id).path))
    }

    /// The final PATCH published the file and its response got lost: `HEAD` then answers `404`.
    func testLostResponseOfTheFinalPatchIsNotUploadedAgain() async throws {
        let server = RenamingServer(losing: 1)
        MockURLProtocol.reset(server.handle)
        let entry = try enqueueSparse(size: 40 << 20)
        await uploader.pump()
        await waitUntil("final PATCH lost", timeout: 30) { status(entry.id) == .waiting }
        clock.advance(2)
        await uploader.pump()
        await waitUntil("done", timeout: 30) { status(entry.id) == .done }
        XCTAssertEqual(server.names, ["Film.mov"])
        XCTAssertEqual(queue.entry(id: entry.id)?.itemId, "f_1")
    }

    /// Nothing was stored: the lookup finds nothing (a file of the same name and size differs)
    /// and the upload starts again.
    func testFailedUploadStartsAgainWhenTheServerDoesNotHaveIt() async throws {
        let server = RenamingServer()
        server.add("a.txt", Data("HELLO".utf8))
        MockURLProtocol.reset { request in
            if request.method == "POST" { throw URLError(.networkConnectionLost) }
            return try server.handle(request)
        }
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("first attempt failed") { status(entry.id) == .waiting }
        MockURLProtocol.reset(server.handle)
        clock.advance(2)
        await uploader.pump()
        await waitUntil("done") { status(entry.id) == .done }
        XCTAssertEqual(server.names, ["a.txt", "a (2).txt"])
    }

    /// The same content queued twice: the item of the first upload is not taken for the second.
    func testLookupIgnoresItemsOfOtherEntries() async throws {
        let server = RenamingServer()
        MockURLProtocol.reset(server.handle)
        let first = try enqueueSmall()
        await uploader.pump()
        await waitUntil("first done") { status(first.id) == .done }
        let second = try enqueueSmall()
        queue.update(id: second.id) { $0.maybePublished = true }
        await uploader.pump()
        await waitUntil("second done") { status(second.id) == .done }
        XCTAssertEqual(server.names, ["a.txt", "a (2).txt"])
    }

    /// The `201` of an earlier task arrives after the entry was started again: it counts.
    func testStaleFinishedCompletionIsRecorded() async throws {
        useHoldingProtocol()
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("upload sent") { HoldingURLProtocol.count == 1 }
        let body = Fixtures.itemJSON(id: "f_early", parentId: "d_1", name: "a.txt")
        MockURLProtocol.reset { _ in .json(201, body) }
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [MockURLProtocol.self]
        let session = URLSession(configuration: configuration, delegate: uploader, delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        let early = session.dataTask(with: Fixtures.server)
        early.taskDescription = BackgroundUploader.TaskTag(entryId: entry.id, step: .single).encoded
        early.resume()
        await waitUntil("done") { status(entry.id) == .done }
        XCTAssertEqual(queue.entry(id: entry.id)?.itemId, "f_early")
        await waitUntil("idle") { uploader.isIdle }
        XCTAssertEqual(status(entry.id), .done)
    }

    func testSmallFileSingleUploadMarksDoneAndDeletesCopy() async throws {
        MockURLProtocol.reset { _ in .json(201, Fixtures.itemJSON(id: "f_1", parentId: "d_1", name: "a (2).txt")) }
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("done") { status(entry.id) == .done }

        let done = try XCTUnwrap(queue.entry(id: entry.id))
        XCTAssertEqual(done.itemId, "f_1")
        XCTAssertEqual(done.name, "a (2).txt")
        XCTAssertEqual(done.finishedAt, clock.now)
        XCTAssertNil(done.failure)
        XCTAssertFalse(FileManager.default.fileExists(atPath: queue.fileURL(for: entry.id).path))

        let requests = MockURLProtocol.requests
        XCTAssertEqual(requests.count, 1)
        XCTAssertEqual(requests.first?.method, "POST")
        XCTAssertEqual(requests.first?.path, "/api/sync/v1/items/upload")
        XCTAssertEqual(requests.first?.query, ["parentId": "d_1", "name": "a.txt", "onConflict": "rename"])
        XCTAssertEqual(requests.first?.header("Authorization"), "Bearer syd_t")
        XCTAssertEqual(requests.first?.bodyString, "hello")

        await waitUntil("done reported") { changes.all.contains { $0.id == entry.id && $0.status == .done } }
        XCTAssertTrue(changes.all.contains { $0.id == entry.id && $0.status == .uploading })
    }

    func testLargeFileUsesTusInChunks() async throws {
        let size: Int64 = 40 << 20
        MockURLProtocol.reset(tusHandler(size: size))
        let entry = try enqueueSparse(size: size)
        await uploader.pump()
        await waitUntil("done", timeout: 30) { status(entry.id) == .done }

        let requests = MockURLProtocol.requests
        XCTAssertEqual(requests.map(\.method), ["POST", "PATCH", "PATCH", "PATCH"])
        let create = requests[0]
        XCTAssertEqual(create.path, "/api/sync/v1/uploads")
        XCTAssertEqual(create.header("Upload-Length"), String(size))
        XCTAssertEqual(FakeTusServer.decodeMetadata(create.header("Upload-Metadata") ?? ""),
                       ["name": "Film.mov", "parentId": "d_1", "onConflict": "rename",
                        "modifiedAt": SyncDate.format(try XCTUnwrap(entry.modifiedAt))])
        let patches = requests.dropFirst()
        XCTAssertEqual(patches.map { $0.header("Upload-Offset") }, ["0", String(16 << 20), String(32 << 20)])
        XCTAssertEqual(patches.map(\.body.count), [16 << 20, 16 << 20, 8 << 20])
        XCTAssertTrue(patches.allSatisfy { $0.request.url?.absoluteString == "https://synclet.example.test/api/sync/v1/uploads/abc" })
        XCTAssertTrue(patches.allSatisfy { $0.header("Authorization") == "Bearer syd_t" })

        let done = try XCTUnwrap(queue.entry(id: entry.id))
        XCTAssertEqual(done.itemId, "f_big")
        XCTAssertEqual(done.name, "Film (2).mov")
        XCTAssertFalse(FileManager.default.fileExists(atPath: queue.fileURL(for: entry.id).path))
        await waitUntil("chunks cleaned") { chunkFiles().isEmpty }
    }

    /// A proxy that swallows the chunk, or a wrong offset: back off like after any other bad answer.
    func testAnOffsetThatDoesNotAdvanceBacksOff() async throws {
        let size = Int64(40 << 20)
        for answer in ["0", "-1"] {
            MockURLProtocol.reset { request in
                request.method == "POST" ? .empty(201, headers: ["Location": "/api/sync/v1/uploads/abc"])
                    : request.method == "PATCH" ? .empty(204, headers: ["Upload-Offset": answer]) : .empty(500)
            }
            let entry = try enqueueSparse(size: size)
            await uploader.pump()
            await waitUntil("backing off after \(answer)") { status(entry.id) == .waiting }
            XCTAssertEqual(queue.entry(id: entry.id)?.attempts, 1)
            XCTAssertEqual(queue.entry(id: entry.id)?.tusOffset, 0)
            XCTAssertEqual(MockURLProtocol.requests.filter { $0.method == "PATCH" }.count, 1)
            queue.remove(id: entry.id)
        }
    }

    func testAHugeErrorPageIsNotKept() async throws {
        let page = Data(repeating: 0x20, count: BackgroundUploader.maxBody + 1)
            + Data(#"{"statusCode":403,"message":"from the end","code":"forbidden"}"#.utf8)
        MockURLProtocol.reset { _ in .data(403, page) }
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil { status(entry.id) == .failed }
        XCTAssertEqual(queue.entry(id: entry.id)?.failure, .readOnly)
        XCTAssertNil(queue.entry(id: entry.id)?.failureMessage)
    }

    func testResumeUsesHeadOffset() async throws {
        let size: Int64 = 40 << 20
        MockURLProtocol.reset(tusHandler(size: size, headOffset: 16 << 20))
        let entry = try enqueueSparse(size: size)
        // Left over by a previous process: uploading, but no live task in this session.
        queue.update(id: entry.id) { e in
            e.status = .uploading
            e.tusURL = URL(string: "https://synclet.example.test/api/sync/v1/uploads/abc")
            e.tusOffset = 0
        }
        await uploader.pump()
        await waitUntil("done", timeout: 30) { status(entry.id) == .done }

        let requests = MockURLProtocol.requests
        XCTAssertEqual(requests.map(\.method), ["HEAD", "PATCH", "PATCH"])
        XCTAssertEqual(requests[0].header("Tus-Resumable"), "1.0.0")
        XCTAssertEqual(requests.dropFirst().map { $0.header("Upload-Offset") }, [String(16 << 20), String(32 << 20)])
    }

    func testExpiredTusURLRestarts() async throws {
        let size: Int64 = 40 << 20
        MockURLProtocol.reset(tusHandler(size: size, uploadId: "new", headStatus: 404))
        let entry = try enqueueSparse(size: size)
        queue.update(id: entry.id) { e in
            e.status = .uploading
            e.tusURL = URL(string: "https://synclet.example.test/api/sync/v1/uploads/old")
            e.tusOffset = 16 << 20
        }
        await uploader.pump()
        await waitUntil("done", timeout: 30) { status(entry.id) == .done }

        let requests = MockURLProtocol.requests
        XCTAssertEqual(requests.map(\.method), ["HEAD", "POST", "PATCH", "PATCH", "PATCH"])
        XCTAssertEqual(requests[0].path, "/api/sync/v1/uploads/old")
        XCTAssertEqual(requests[2].path, "/api/sync/v1/uploads/new")
        XCTAssertEqual(requests[2].header("Upload-Offset"), "0")
    }

    /// #115: hours without a connection do not fail an upload; the pause between tries still grows.
    func testOfflineTriesAreNotCounted() async throws {
        let codes: [URLError.Code] = [.notConnectedToInternet, .networkConnectionLost, .timedOut, .cannotConnectToHost]
        let tries = Counter()
        MockURLProtocol.reset { _ in throw URLError(codes[tries.next() % codes.count]) }
        let entry = try enqueueSmall()
        for attempt in 1...15 {
            await uploader.pump()
            await waitUntil("try \(attempt)") { status(entry.id) == .waiting && queue.entry(id: entry.id)?.nextAttemptAt != nil }
            let e = try XCTUnwrap(queue.entry(id: entry.id))
            XCTAssertEqual(e.attempts, 0)
            XCTAssertNil(e.failure)
            let delay = BackgroundUploader.backoff(retriesBefore: attempt - 1)
            XCTAssertEqual(e.nextAttemptAt, clock.now.addingTimeInterval(delay), "try \(attempt)")
            guard e.status == .waiting else { return }
            queue.update(id: entry.id) { $0.nextAttemptAt = nil }
        }
        MockURLProtocol.reset(RenamingServer().handle)
        await uploader.pump()
        await waitUntil("done") { status(entry.id) == .done }
    }

    func testSessionWaitsForConnectivity() {
        XCTAssertTrue(uploader.sessionWaitsForConnectivity)
    }

    func testServerErrorsBackOffThenFail() async throws {
        MockURLProtocol.reset { _ in .error(503, "unavailable") }
        let entry = try enqueueSmall()
        for attempt in 1...10 {
            await uploader.pump()
            await waitUntil("attempt \(attempt)") {
                guard let e = queue.entry(id: entry.id) else { return false }
                return e.attempts == attempt && e.status != .uploading
            }
            let e = try XCTUnwrap(queue.entry(id: entry.id))
            if attempt < 10 {
                XCTAssertEqual(e.status, .waiting)
                // 2 s · 2^n, n = retries before this one: 2, 4, 8 … capped at 300.
                let delay = min(2 * pow(2, Double(attempt - 1)), 300)
                XCTAssertNil(e.owner); XCTAssertNil(e.leaseUntil)
                XCTAssertEqual(e.nextAttemptAt, clock.now.addingTimeInterval(delay), "attempt \(attempt)")
                // Not runnable before its time.
                await uploader.pump()
                XCTAssertEqual(MockURLProtocol.requests.count, attempt)
                clock.advance(delay)
            } else {
                XCTAssertEqual(e.status, .failed)
                XCTAssertEqual(e.failure, .network)
                XCTAssertNil(e.nextAttemptAt)
            }
        }
        XCTAssertEqual(MockURLProtocol.requests.count, 10)
        XCTAssertTrue(FileManager.default.fileExists(atPath: queue.fileURL(for: entry.id).path))
    }

    func testInsufficientStorageFailsImmediately() async throws {
        MockURLProtocol.reset { _ in .error(507, "insufficient_storage") }
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("failed") { status(entry.id) == .failed }
        let e = try XCTUnwrap(queue.entry(id: entry.id))
        XCTAssertEqual(e.failure, .insufficientStorage)
        XCTAssertEqual(e.failureMessage, "insufficient_storage")
        XCTAssertEqual(e.attempts, 0)
        XCTAssertTrue(FileManager.default.fileExists(atPath: queue.fileURL(for: entry.id).path), "copy kept for retry")
    }

    func testMissingTokenFailsSignedOut() async throws {
        MockURLProtocol.reset { _ in .json(201, Fixtures.itemJSON(id: "f_1")) }
        credentials.delete(for: accountKey)
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("failed") { status(entry.id) == .failed }
        XCTAssertEqual(queue.entry(id: entry.id)?.failure, .signedOut)
        XCTAssertTrue(MockURLProtocol.requests.isEmpty)
    }

    func testCancelRemovesEntry() async throws {
        useHoldingProtocol()
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("request sent") { HoldingURLProtocol.count == 1 }
        XCTAssertEqual(status(entry.id), .uploading)

        await uploader.cancel(id: entry.id)
        XCTAssertNil(queue.entry(id: entry.id))
        XCTAssertFalse(FileManager.default.fileExists(atPath: queue.fileURL(for: entry.id).path))
        HoldingURLProtocol.releaseAll()
        await waitUntil("idle") { uploader.isIdle }
        XCTAssertNil(queue.entry(id: entry.id), "a late completion must not resurrect the entry")
        XCTAssertFalse(changes.all.contains { $0.id == entry.id && $0.status != .uploading })
    }

    func testAtMostTwoConcurrentUploads() async throws {
        useHoldingProtocol()
        let entries = try (1...3).map { try enqueueSmall(name: "f\($0).txt") }
        await uploader.pump()
        await uploader.pump()
        XCTAssertEqual(uploader.runningTaskCount, 2)
        await waitUntil("two in flight") { HoldingURLProtocol.count == 2 }
        XCTAssertEqual(HoldingURLProtocol.count, 2)
        XCTAssertEqual(entries.compactMap { status($0.id) }.filter { $0 == .uploading }.count, 2)
        await waitUntil("all done") {
            HoldingURLProtocol.releaseAll()
            return entries.allSatisfy { status($0.id) == .done }
        }
        XCTAssertEqual(HoldingURLProtocol.count, 3)
    }

    func testPausedUploaderStartsNothingUntilResumed() async throws {
        MockURLProtocol.reset { _ in .json(201, Fixtures.itemJSON(id: "f_1")) }
        let entry = try enqueueSmall()
        uploader.pause()
        await uploader.pump()
        XCTAssertTrue(uploader.isIdle, "nothing started")
        XCTAssertEqual(status(entry.id), .waiting)
        XCTAssertTrue(MockURLProtocol.requests.isEmpty)

        uploader.resume()
        await uploader.pump()
        await waitUntil("done") { status(entry.id) == .done }
    }

    /// The app's own entry of an earlier launch goes back to `waiting` even while paused.
    func testPausedUploaderStillRecoversAfterLaunch() async throws {
        MockURLProtocol.reset { _ in .json(201, Fixtures.itemJSON(id: "f_1")) }
        let entry = try enqueueSmall()
        markUploading(entry.id, owner: "tech.jensk.synclet.upload.test", leaseUntil: clock.now.addingTimeInterval(3600))
        uploader.pause()
        await uploader.pump()
        XCTAssertEqual(status(entry.id), .waiting)
        XCTAssertTrue(MockURLProtocol.requests.isEmpty)
    }

    /// The foreground uploader yields its running upload (the app goes to the background);
    /// the other uploader takes it over, and the cancelled task changes nothing afterwards.
    func testYieldRunningHandsEntryToAnotherUploader() async throws {
        useHoldingProtocol()
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("request sent") { HoldingURLProtocol.count == 1 }
        XCTAssertEqual(queue.entry(id: entry.id)?.owner, "tech.jensk.synclet.upload.test")

        await uploader.yieldRunning(onlyUnstarted: false)
        let yielded = try XCTUnwrap(queue.entry(id: entry.id))
        XCTAssertEqual(yielded.status, .waiting)
        XCTAssertNil(yielded.owner)
        XCTAssertNil(yielded.leaseUntil)
        XCTAssertEqual(yielded.attempts, 0, "no attempt counted")
        await uploader.pump()
        await waitUntil("idle") { uploader.isIdle }
        XCTAssertEqual(status(entry.id), .waiting, "paused after yielding")

        MockURLProtocol.reset(RenamingServer().handle)
        let other = makeUploader(MockURLProtocol.self, identifier: "tech.jensk.synclet.upload.app")
        defer { other.invalidate() }
        await other.pump()
        await waitUntil("done by the other uploader") { status(entry.id) == .done }
        HoldingURLProtocol.releaseAll()
        await waitUntil("both idle") { uploader.isIdle && other.isIdle }
        XCTAssertEqual(status(entry.id), .done)
    }

    func testBackoffSequence() {
        XCTAssertEqual((0..<10).map { BackgroundUploader.backoff(retriesBefore: $0) },
                       [2, 4, 8, 16, 32, 64, 128, 256, 300, 300])
    }

    func testClaimSetsOwnerAndLeaseAndDoneClearsThem() async throws {
        MockURLProtocol.reset { _ in .json(201, Fixtures.itemJSON(id: "f_1")) }
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("done") { status(entry.id) == .done }
        let claim = try XCTUnwrap(changes.all.first { $0.id == entry.id && $0.status == .uploading })
        XCTAssertEqual(claim.owner, "tech.jensk.synclet.upload.test")
        XCTAssertEqual(claim.leaseUntil, clock.now.addingTimeInterval(BackgroundUploader.leaseDuration))
        let done = try XCTUnwrap(queue.entry(id: entry.id))
        XCTAssertNil(done.owner)
        XCTAssertNil(done.leaseUntil)
    }

    private func markUploading(_ id: String, owner: String?, leaseUntil: Date?) {
        queue.update(id: id) { e in e.status = .uploading; e.owner = owner; e.leaseUntil = leaseUntil }
    }

    func testRecoveryLeavesEntryOfOtherProcessWithValidLease() async throws {
        MockURLProtocol.reset { _ in .json(201, Fixtures.itemJSON(id: "f_1")) }
        let entry = try enqueueSmall()
        markUploading(entry.id, owner: "tech.jensk.synclet.upload.share", leaseUntil: clock.now.addingTimeInterval(300))
        await uploader.pump()
        XCTAssertTrue(uploader.isIdle, "nothing started")
        let e = try XCTUnwrap(queue.entry(id: entry.id))
        XCTAssertEqual(e.status, .uploading)
        XCTAssertEqual(e.owner, "tech.jensk.synclet.upload.share")
        XCTAssertTrue(MockURLProtocol.requests.isEmpty)
    }

    func testRecoveryTakesOverEntryWithExpiredLease() async throws {
        MockURLProtocol.reset { _ in .json(201, Fixtures.itemJSON(id: "f_1")) }
        let entry = try enqueueSmall()
        markUploading(entry.id, owner: "tech.jensk.synclet.upload.share", leaseUntil: clock.now.addingTimeInterval(-1))
        await uploader.pump()
        await waitUntil("done") { status(entry.id) == .done }
        XCTAssertTrue(changes.all.contains { $0.id == entry.id && $0.status == .waiting && $0.owner == nil })
        XCTAssertEqual(MockURLProtocol.requests.count, 1)
    }

    func testRecoveryTakesOverEntryWithoutLease() async throws {
        MockURLProtocol.reset { _ in .json(201, Fixtures.itemJSON(id: "f_1")) }
        let entry = try enqueueSmall()
        markUploading(entry.id, owner: nil, leaseUntil: nil)
        await uploader.pump()
        await waitUntil("done") { status(entry.id) == .done }
    }

    func testRecoveryResetsOwnEntryWithoutLiveTask() async throws {
        MockURLProtocol.reset { _ in .json(201, Fixtures.itemJSON(id: "f_1")) }
        let entry = try enqueueSmall()
        // Ours (same session identifier), lease still valid, but no task survived.
        markUploading(entry.id, owner: "tech.jensk.synclet.upload.test", leaseUntil: clock.now.addingTimeInterval(300))
        await uploader.pump()
        await waitUntil("done") { status(entry.id) == .done }
        XCTAssertEqual(MockURLProtocol.requests.count, 1)
    }

    /// Lease takeover: while our PATCH is in flight another process takes the entry over
    /// (our lease expired). Our late `204` must neither re-take the entry nor send more requests.
    func testLateCompletionAfterTakeoverIsDropped() async throws {
        useHoldingProtocol()
        let size: Int64 = 40 << 20
        HoldingURLProtocol.respond { request in
            switch request.httpMethod {
            case "POST": return .empty(201, headers: ["Location": "/api/sync/v1/uploads/abc"])
            default: return .empty(204, headers: ["Upload-Offset": String(16 << 20)])
            }
        }
        let entry = try enqueueSparse(size: size)
        await uploader.pump()
        await waitUntil("create sent") { HoldingURLProtocol.count == 1 }
        HoldingURLProtocol.releaseAll()
        await waitUntil("first PATCH sent") { HoldingURLProtocol.count == 2 }

        let other = "tech.jensk.synclet.upload.share"
        let otherLease = clock.now.addingTimeInterval(600)
        queue.update(id: entry.id) { e in e.owner = other; e.leaseUntil = otherLease; e.tusOffset = 1234 }
        HoldingURLProtocol.releaseAll()
        await waitUntil("idle") { uploader.isIdle }

        let e = try XCTUnwrap(queue.entry(id: entry.id))
        XCTAssertEqual(e.status, .uploading)
        XCTAssertEqual(e.owner, other)
        XCTAssertEqual(e.leaseUntil, otherLease)
        XCTAssertEqual(e.tusOffset, 1234, "the other owner's progress is left alone")
        XCTAssertEqual(HoldingURLProtocol.count, 2, "no further request")
        XCTAssertTrue(chunkFiles().isEmpty)
    }

    /// The old owner's completion that published the file still records `done`.
    func testLateFinishedCompletionAfterTakeoverStillMarksDone() async throws {
        useHoldingProtocol()
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("upload sent") { HoldingURLProtocol.count == 1 }
        queue.update(id: entry.id) { e in e.owner = "tech.jensk.synclet.upload.share"; e.leaseUntil = clock.now.addingTimeInterval(600) }
        HoldingURLProtocol.releaseAll()
        await waitUntil("done") { status(entry.id) == .done }
        XCTAssertNil(queue.entry(id: entry.id)?.owner)
    }

    func testBackgroundEventsCompletionWhenHandedOverFirst() async {
        let called = expectation(description: "completion")
        uploader.handleBackgroundEvents { called.fulfill() }
        uploader.urlSessionDidFinishEvents(forBackgroundURLSession: URLSession.shared)
        await fulfillment(of: [called], timeout: 5)
    }

    func testBackgroundEventsCompletionWhenEventsFinishedFirst() async {
        uploader.urlSessionDidFinishEvents(forBackgroundURLSession: URLSession.shared)
        let called = expectation(description: "completion")
        uploader.handleBackgroundEvents { called.fulfill() }
        await fulfillment(of: [called], timeout: 5)
        // Consumed: the next handler waits for the next delivery again.
        let second = expectation(description: "second completion")
        second.isInverted = true
        uploader.handleBackgroundEvents { second.fulfill() }
        await fulfillment(of: [second], timeout: 0.3)
    }

    // MARK: Lease vs. task lifetime (final review, finding 1)

    /// No task can outlive the claim it was started under: the session's resource timeout
    /// bounds every task, the lease covers it plus a margin.
    func testLeaseOutlivesTheResourceTimeoutOfEveryTask() {
        XCTAssertGreaterThanOrEqual(BackgroundUploader.resourceTimeout, 3600)
        XCTAssertGreaterThan(BackgroundUploader.leaseDuration, BackgroundUploader.resourceTimeout)
        XCTAssertEqual(uploader.sessionResourceTimeout, BackgroundUploader.resourceTimeout)
    }

    /// The Share extension claimed an entry and is gone; its task waits (offline) without
    /// progress. The app, launched long after the old 10-minute renewal window, must not
    /// take the entry over while that task could still run – only after the lease ran out.
    func testShareClaimIsNotTakenOverWhileItsTaskCouldStillRun() async throws {
        useHoldingProtocol()
        uploader.invalidate()
        let share = makeUploader(HoldingURLProtocol.self, identifier: Self.shareIdentifier)
        let entry = try enqueueSmall()
        uploader = makeUploader(MockURLProtocol.self, identifier: "tech.jensk.synclet.upload.app")
        MockURLProtocol.reset(RenamingServer().handle)
        await share.pump()
        await waitUntil("share request sent") { HoldingURLProtocol.count == 1 }
        XCTAssertEqual(queue.entry(id: entry.id)?.owner, Self.shareIdentifier)

        clock.advance(11 * 60)
        await uploader.pump()
        XCTAssertTrue(uploader.isIdle, "nothing started")
        XCTAssertEqual(queue.entry(id: entry.id)?.owner, Self.shareIdentifier, "taken over after 11 min")
        XCTAssertTrue(MockURLProtocol.requests.isEmpty)

        clock.advance(BackgroundUploader.resourceTimeout - 11 * 60)
        let later = makeUploader(MockURLProtocol.self, identifier: "tech.jensk.synclet.upload.app")
        defer { later.invalidate() }
        await later.pump()
        XCTAssertTrue(later.isIdle, "nothing started")
        XCTAssertEqual(queue.entry(id: entry.id)?.owner, Self.shareIdentifier, "taken over within the resource timeout")
        XCTAssertTrue(MockURLProtocol.requests.isEmpty)

        clock.advance(BackgroundUploader.leaseDuration - BackgroundUploader.resourceTimeout + 1)
        let expired = makeUploader(MockURLProtocol.self, identifier: "tech.jensk.synclet.upload.app")
        defer { expired.invalidate() }
        await expired.pump()
        await waitUntil("taken over and done") { status(entry.id) == .done }
        share.invalidate()
    }

    /// The app and the Share extension never share a chunk file (a takeover must not
    /// overwrite or delete the file the other process' task reads).
    func testChunkFilesArePerSession() {
        let other = makeUploader(MockURLProtocol.self, identifier: Self.shareIdentifier)
        defer { other.invalidate() }
        let mine = uploader.chunkURL(of: "e1", offset: 16 << 20)
        let theirs = other.chunkURL(of: "e1", offset: 16 << 20)
        XCTAssertNotEqual(mine, theirs)
        XCTAssertEqual(mine.deletingLastPathComponent(), theirs.deletingLastPathComponent())
    }

    /// A `200` whose `done` could not be written keeps the copy (the entry is retried, not lost).
    func testFinishedButQueueWriteFailedKeepsTheCopy() async throws {
        useHoldingProtocol()
        let entry = try enqueueSmall()
        await uploader.pump()
        await waitUntil("upload sent") { HoldingURLProtocol.count == 1 }
        let uploads = dir.appending(path: "uploads")
        try FileManager.default.setAttributes([.posixPermissions: 0o555], ofItemAtPath: uploads.path)
        HoldingURLProtocol.releaseAll()
        await waitUntil("idle") { uploader.isIdle }
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: uploads.path)
        XCTAssertEqual(status(entry.id), .uploading, "the write failed")
        XCTAssertTrue(FileManager.default.fileExists(atPath: queue.fileURL(for: entry.id).path), "copy kept")
    }

    // MARK: Background events

    /// A `urlSessionDidFinishEvents` without a handler is only good for the handler of that
    /// delivery: a later event starts a new delivery, whose handler waits for its own end.
    func testEventsFinishedFlagExpiresWithTheNextEvent() async throws {
        final class Count: @unchecked Sendable {
            private let lock = NSLock(); private var n = 0
            func bump() { lock.withLock { n += 1 } }
            var value: Int { lock.withLock { n } }
        }
        uploader.urlSessionDidFinishEvents(forBackgroundURLSession: URLSession.shared)
        let task = URLSession.shared.dataTask(with: URL(string: "https://synclet.example.test/x")!)
        uploader.urlSession(URLSession.shared, task: task, didCompleteWithError: nil)
        let calls = Count()
        uploader.handleBackgroundEvents { calls.bump() }
        // The handler is called through the main queue: whatever was queued before this block has run.
        await withCheckedContinuation { continuation in DispatchQueue.main.async { continuation.resume() } }
        XCTAssertEqual(calls.value, 0, "called for a delivery that had not finished")
        uploader.urlSessionDidFinishEvents(forBackgroundURLSession: URLSession.shared)
        await waitUntil("called") { calls.value == 1 }
    }

    // MARK: Draining another process' session (final review, finding 2)

    /// The app's uploader for the Share extension's session only drains it: it starts nothing.
    func testDrainOnlyUploaderStartsNothing() async throws {
        MockURLProtocol.reset { _ in .json(201, Fixtures.itemJSON(id: "f_1")) }
        uploader.invalidate()
        uploader = makeUploader(MockURLProtocol.self, identifier: Self.shareIdentifier, drainOnly: true)
        let waiting = try enqueueSmall(name: "w.txt")
        let claimed = try enqueueSmall(name: "c.txt")
        markUploading(claimed.id, owner: Self.shareIdentifier, leaseUntil: clock.now.addingTimeInterval(60))
        await uploader.pump()
        XCTAssertTrue(uploader.isIdle, "nothing started")
        XCTAssertTrue(MockURLProtocol.requests.isEmpty)
        XCTAssertEqual(status(waiting.id), .waiting)
        XCTAssertEqual(queue.entry(id: claimed.id)?.owner, Self.shareIdentifier)
    }

    /// A non-final step that completes while draining goes back to `waiting` (keeping the tus
    /// URL) for the app's own uploader instead of starting the next request on the share session.
    func testDrainingHandsTheNextStepBack() async throws {
        useHoldingProtocol()
        uploader.invalidate()
        uploader = makeUploader(HoldingURLProtocol.self, identifier: Self.shareIdentifier)
        HoldingURLProtocol.respond { _ in .empty(201, headers: ["Location": "/api/sync/v1/uploads/abc"]) }
        let entry = try enqueueSparse(size: 40 << 20)
        await uploader.pump()
        await waitUntil("create sent") { HoldingURLProtocol.count == 1 }
        uploader.enterDrainOnly()
        HoldingURLProtocol.releaseAll()
        await waitUntil("handed back") { status(entry.id) == .waiting }
        await waitUntil("idle") { uploader.isIdle }
        let e = try XCTUnwrap(queue.entry(id: entry.id))
        XCTAssertNil(e.owner)
        XCTAssertNil(e.leaseUntil)
        XCTAssertNil(e.nextAttemptAt)
        XCTAssertEqual(e.attempts, 0)
        XCTAssertEqual(e.tusURL?.absoluteString, "https://synclet.example.test/api/sync/v1/uploads/abc")
        XCTAssertEqual(HoldingURLProtocol.count, 1, "no PATCH on the drained session")
        XCTAssertTrue(chunkFiles().isEmpty)
    }

    /// `relinquish()` lets running tasks finish, then the session is invalid and reported.
    func testRelinquishInvalidatesTheSession() async throws {
        let invalidated = expectation(description: "invalidated")
        uploader.invalidate()
        uploader = makeUploader(MockURLProtocol.self, identifier: Self.shareIdentifier, drainOnly: true,
                                onInvalidated: { invalidated.fulfill() })
        XCTAssertFalse(uploader.isInvalidated)
        uploader.relinquish()
        await fulfillment(of: [invalidated], timeout: 5)
        XCTAssertTrue(uploader.isInvalidated)
    }

    func testTaskDescriptionRoutesCompletion() throws {
        let tag = BackgroundUploader.TaskTag(entryId: "e1", step: .tusPatch(offset: 16 << 20, length: 8 << 20))
        let text = try XCTUnwrap(tag.encoded)
        XCTAssertEqual(BackgroundUploader.TaskTag(text), tag)
        XCTAssertNil(BackgroundUploader.TaskTag("garbage"))
        XCTAssertNil(BackgroundUploader.TaskTag(nil))
    }
}

/// `URLProtocol` that keeps every request open until ``releaseAll()`` answers it with
/// `201` + item JSON (answers from another thread, never blocking the loading thread).
final class HoldingURLProtocol: URLProtocol, @unchecked Sendable {
    private static let lock = NSLock()
    nonisolated(unsafe) private static var held: [HoldingURLProtocol] = []
    nonisolated(unsafe) private static var started = 0
    nonisolated(unsafe) private static var responder: (@Sendable (URLRequest) -> MockResponse)?
    private var stopped = false

    nonisolated(unsafe) private static var onRequest: (@Sendable () -> Void)?

    /// `onRequest` is called for every request that starts.
    static func reset(onRequest: (@Sendable () -> Void)? = nil) {
        lock.withLock { held = []; started = 0; responder = nil; self.onRequest = onRequest }
    }

    /// Answers released requests with `respond` instead of `201` + item JSON.
    static func respond(_ respond: @escaping @Sendable (URLRequest) -> MockResponse) {
        lock.withLock { responder = respond }
    }
    /// Requests started so far.
    static var count: Int { lock.withLock { started } }

    static func releaseAll() {
        let pending = lock.withLock { () -> [HoldingURLProtocol] in defer { held = [] }; return held }
        for p in pending { p.answer() }
    }

    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        let onRequest = Self.lock.withLock {
            Self.held.append(self)
            Self.started += 1
            return Self.onRequest
        }
        onRequest?()
    }

    override func stopLoading() { Self.lock.withLock { stopped = true } }

    private func answer() {
        guard !Self.lock.withLock({ stopped }) else { return }
        let mock = Self.lock.withLock { Self.responder }?(request)
            ?? .json(201, Fixtures.itemJSON(id: "f_\(UUID().uuidString.prefix(6))"))
        let response = HTTPURLResponse(url: request.url!, statusCode: mock.status, httpVersion: "HTTP/1.1",
                                       headerFields: mock.headers)!
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        if !mock.body.isEmpty { client?.urlProtocol(self, didLoad: mock.body) }
        client?.urlProtocolDidFinishLoading(self)
    }
}
