import Foundation

/// Reads files in blocks of 1 MiB. Each block is released before the next one is read:
/// `FileHandle` returns autoreleased data, so without the pool a plain read loop keeps the
/// whole file in memory, which an extension's memory budget does not allow.
enum FileBlocks {
    static let size = 1 << 20

    /// Hands the next block (at most `limit` bytes) to `body`; `false` at the end of the file.
    static func next(_ handle: FileHandle, limit: Int = size, _ body: (Data) throws -> Void) throws -> Bool {
        try autoreleasepool {
            guard let block = try handle.read(upToCount: min(limit, size)), !block.isEmpty else { return false }
            try body(block)
            return true
        }
    }

    /// Writes `length` bytes of `source` from `offset` to the new file `target` (an existing
    /// one is replaced). Throws, and leaves no file, when `source` is shorter.
    static func copy(_ source: URL, offset: Int64, length: Int64, to target: URL) throws {
        let input = try FileHandle(forReadingFrom: source)
        defer { try? input.close() }
        try input.seek(toOffset: UInt64(offset))
        // Not truncated in place: a task may still read the previous file.
        try? FileManager.default.removeItem(at: target)
        try Data().write(to: target)
        do {
            let output = try FileHandle(forWritingTo: target)
            defer { try? output.close() }
            var left = Int(length)
            while left > 0 {
                let more = try next(input, limit: left) { block in
                    try output.write(contentsOf: block)
                    left -= block.count
                }
                guard more else { throw CocoaError(.fileReadUnknown) }
            }
        } catch {
            try? FileManager.default.removeItem(at: target)
            throw error
        }
    }
}
