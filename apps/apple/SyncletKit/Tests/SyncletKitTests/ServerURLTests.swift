import XCTest
@testable import SyncletKit

final class ServerURLTests: XCTestCase {
    private func normalized(_ input: String) throws -> String {
        try ServerURL.normalize(input).absoluteString
    }

    func testAddsHTTPSWithoutScheme() throws {
        XCTAssertEqual(try normalized("synclet.dw83.de"), "https://synclet.dw83.de")
    }

    func testStripsTrailingSlashPathQueryAndWhitespace() throws {
        XCTAssertEqual(try normalized("https://synclet.dw83.de/"), "https://synclet.dw83.de")
        XCTAssertEqual(try normalized("  https://Files.Example.com/app/files?x=1#top \n"), "https://files.example.com")
    }

    func testKeepsPort() throws {
        XCTAssertEqual(try normalized("synclet.example.com:8443/"), "https://synclet.example.com:8443")
    }

    func testLocalhostHTTPAllowed() throws {
        XCTAssertEqual(try normalized("http://localhost:8080/"), "http://localhost:8080")
        XCTAssertEqual(try normalized("http://127.0.0.1"), "http://127.0.0.1")
    }

    func testHTTPToAnotherDeviceIsNotAllowed() {
        for address in ["http://192.168.1.10:3000/api", "http://10.0.0.5", "http://172.20.1.1", "http://nas", "http://nas.local",
                        "http://8.8.8.8", "http://synclet.dw83.de", "http://127.0.0.1.example.com"] {
            XCTAssertThrowsError(try ServerURL.normalize(address), address) {
                XCTAssertEqual($0 as? ServerURLError, .httpNotAllowed, address)
            }
        }
    }

    func testPrivateAddressWithoutSchemeMeansHTTPS() throws {
        XCTAssertEqual(try normalized("192.168.1.10:3000"), "https://192.168.1.10:3000")
        XCTAssertEqual(try normalized("http://[::1]:3000"), "http://[::1]:3000")
        XCTAssertEqual(try normalized("http://127.0.0.53"), "http://127.0.0.53")
    }

    /// Accounts of earlier versions stay as they are; only the app's note tells them apart.
    func testStoredHTTPAccountIsKeptAndMarkedAsUnencrypted() throws {
        let store = AccountStore(directory: Fixtures.tempDirectory())
        defer { try? FileManager.default.removeItem(at: store.directory) }
        func account(_ url: String) throws -> StoredAccount {
            try store.upsert(StoredAccount(key: url, serverURL: URL(string: url)!, userId: "u1", username: "jens",
                                           displayName: "Jens", spaces: [Fixtures.personal]))
            return try XCTUnwrap(store.account(key: url))
        }
        XCTAssertTrue(try account("http://192.168.1.10:3000").isUnencrypted)
        XCTAssertFalse(try account("http://localhost:3000").isUnencrypted)
        XCTAssertFalse(try account("https://192.168.1.10:3000").isUnencrypted)
        XCTAssertNil(try account("http://192.168.1.10:3000").pin)
    }

    func testFTPThrows() {
        XCTAssertThrowsError(try ServerURL.normalize("ftp://x")) { XCTAssertEqual($0 as? ServerURLError, .invalid) }
    }

    func testEmptyAndGarbageThrow() {
        XCTAssertThrowsError(try ServerURL.normalize(""))
        XCTAssertThrowsError(try ServerURL.normalize("   "))
        XCTAssertThrowsError(try ServerURL.normalize("https://"))
        XCTAssertThrowsError(try ServerURL.normalize("not a host"))
    }

    func testHTTPSWithIPAllowed() throws {
        XCTAssertEqual(try normalized("https://8.8.8.8"), "https://8.8.8.8")
    }

    func testDropsUserInfo() throws {
        XCTAssertEqual(try normalized("https://user:pw@synclet.dw83.de"), "https://synclet.dw83.de")
    }

    func testDisplayHost() throws {
        XCTAssertEqual(ServerURL.displayHost(try ServerURL.normalize("synclet.dw83.de")), "synclet.dw83.de")
        XCTAssertEqual(ServerURL.displayHost(try ServerURL.normalize("http://localhost:8080")), "localhost:8080")
    }
}
