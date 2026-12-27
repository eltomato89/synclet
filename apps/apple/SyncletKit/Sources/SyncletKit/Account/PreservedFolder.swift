import FileProvider
import Foundation

/// The folder "Synclet – Saved <date time>" for changes that were not uploaded when an
/// account signed out. Created with the first file; nothing in it is ever overwritten.
public struct PreservedFolder: Sendable {
    public let url: URL

    /// - Parameter parent: default: the app's documents directory (iOS: "On My iPhone → Synclet" in Files).
    public init(in parent: URL = .documentsDirectory, date: Date = Date()) {
        let title = L10n.string("preserved.folder", "Synclet – Saved")
        url = Self.unused("\(title) \(ConflictNaming.timestamp(date))", in: parent)
    }

    /// Whether anything was saved.
    public var exists: Bool { FileManager.default.fileExists(atPath: url.path) }

    /// Copies `file` to `path` (components below the folder); a taken name gets " (2)".
    public func add(_ file: URL, path: [String]) throws {
        let fm = FileManager.default
        var parts = path.filter { !$0.isEmpty && $0 != "." && $0 != ".." }
            .map { $0.replacingOccurrences(of: "/", with: ":") }
        let name = parts.popLast() ?? file.lastPathComponent
        let directory = parts.reduce(url) { $0.appending(path: $1, directoryHint: .isDirectory) }
        try fm.createDirectory(at: directory, withIntermediateDirectories: true)
        try fm.copyItem(at: file, to: Self.unused(name, in: directory))
    }

    /// Removes the folder again: the sign-out did not happen, the originals are still in place.
    public func discard() {
        try? FileManager.default.removeItem(at: url)
    }

    private static func unused(_ name: String, in directory: URL) -> URL {
        let (base, ext) = ConflictNaming.split(name)
        var candidate = directory.appending(path: name)
        var n = 2
        while FileManager.default.fileExists(atPath: candidate.path) {
            candidate = directory.appending(path: ext.map { "\(base) (\(n)).\($0)" } ?? "\(base) (\(n))")
            n += 1
        }
        return candidate
    }
}

/// What happens to local changes that are not uploaded yet when a domain is removed.
public enum DomainRemoval: Sendable {
    /// Keep them; the domain stays when that is not possible. macOS chooses the location
    /// itself; iOS cannot, there they are copied into the folder first.
    case preservingChanges(PreservedFolder)
    case discardingChanges
}

/// The changes to preserve could not be determined completely.
public struct PendingChangesUnreadable: LocalizedError {
    public init() {}
    public var errorDescription: String? {
        L10n.string("preserved.unreadable", "The changes that have not been uploaded could not be read.")
    }
}

/// Copies the changed files of a domain into a ``PreservedFolder``, keeping their paths.
struct PendingChangesExporter {
    /// User-visible root of the domain; paths are relative to it.
    var root: URL?
    /// User-visible (security-scoped) URL of an item.
    var locate: (NSFileProviderItemIdentifier) async throws -> URL

    func export(_ items: [NSFileProviderItemIdentifier], into folder: PreservedFolder) async throws {
        for item in items {
            let url: URL
            do {
                url = try await locate(item)
            } catch let error as NSFileProviderError where error.code == .noSuchItem {
                continue // deleted here: no content left to keep
            }
            let scoped = url.startAccessingSecurityScopedResource()
            defer { if scoped { url.stopAccessingSecurityScopedResource() } }
            let values = try? url.resourceValues(forKeys: [.isDirectoryKey, .ubiquitousItemDownloadingStatusKey])
            // A folder's changed files are items of their own; content that is not here is on the server.
            if values?.isDirectory == true || values?.ubiquitousItemDownloadingStatus == .notDownloaded { continue }
            var coordination: NSError?
            var copying: Result<Void, Error> = .success(())
            NSFileCoordinator().coordinate(readingItemAt: url, options: .withoutChanges, error: &coordination) { readable in
                copying = Result { try folder.add(readable, path: relativePath(of: url)) }
            }
            if let coordination { throw coordination }
            try copying.get()
        }
    }

    private func relativePath(of url: URL) -> [String] {
        let parts = url.standardizedFileURL.pathComponents
        guard let base = root?.standardizedFileURL.pathComponents, parts.starts(with: base), parts.count > base.count else {
            return [url.lastPathComponent]
        }
        return Array(parts.dropFirst(base.count))
    }
}
