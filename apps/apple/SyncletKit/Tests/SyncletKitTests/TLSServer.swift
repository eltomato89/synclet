import Foundation
import XCTest

/// Certificates made for one test (never committed), with the system's `openssl`.
struct TestCertificate {
    let certificate: URL
    let key: URL
    /// What `openssl x509 -fingerprint -sha256` prints, `AB:CD:…`.
    let fingerprint: String

    /// - Parameters:
    ///   - names: subject alternative names (`IP:127.0.0.1`, `DNS:localhost`).
    ///   - expired: valid only in the year 2020.
    static func selfSigned(in directory: URL, names: [String] = ["IP:127.0.0.1", "DNS:localhost"],
                           expired: Bool = false) throws -> TestCertificate {
        let base = directory.appending(path: "cert-\(UUID().uuidString)", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        try """
        [req]
        distinguished_name = dn
        prompt = no
        [dn]
        CN = Synclet test
        [ext]
        basicConstraints = critical,CA:FALSE
        extendedKeyUsage = serverAuth
        subjectAltName = \(names.joined(separator: ","))
        [ca]
        default_ca = own
        [own]
        new_certs_dir = \(base.path)
        database = \(base.path)/index.txt
        serial = \(base.path)/serial
        default_md = sha256
        policy = any
        [any]
        commonName = supplied
        """.write(to: base.appending(path: "openssl.cnf"), atomically: true, encoding: .utf8)
        try Data().write(to: base.appending(path: "index.txt"))
        try "01".write(to: base.appending(path: "serial"), atomically: true, encoding: .utf8)
        func path(_ name: String) -> String { base.appending(path: name).path }
        try run(["req", "-new", "-newkey", "rsa:2048", "-nodes", "-keyout", path("key.pem"), "-out", path("csr.pem"),
                 "-config", path("openssl.cnf")])
        if expired {
            try run(["ca", "-batch", "-selfsign", "-config", path("openssl.cnf"), "-extensions", "ext", "-notext",
                     "-keyfile", path("key.pem"), "-in", path("csr.pem"), "-out", path("cert.pem"),
                     "-startdate", "20200101000000Z", "-enddate", "20201231000000Z"])
        } else {
            try run(["x509", "-req", "-in", path("csr.pem"), "-signkey", path("key.pem"), "-out", path("cert.pem"), "-days", "90",
                     "-sha256", "-extfile", path("openssl.cnf"), "-extensions", "ext"])
        }
        let printed = try run(["x509", "-noout", "-fingerprint", "-sha256", "-in", path("cert.pem")])
        return TestCertificate(certificate: base.appending(path: "cert.pem"), key: base.appending(path: "key.pem"),
                               fingerprint: String(printed.split(separator: "=").last ?? "").trimmingCharacters(in: .whitespacesAndNewlines))
    }

    @discardableResult
    private static func run(_ arguments: [String]) throws -> String {
        let process = Process(), output = Pipe(), errors = Pipe()
        process.executableURL = URL(filePath: "/usr/bin/openssl")
        process.arguments = arguments
        process.standardOutput = output
        process.standardError = errors
        try process.run()
        let text = String(decoding: output.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
        let problem = String(decoding: errors.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
        process.waitUntilExit()
        guard process.terminationStatus == 0 else { throw Failure(description: "openssl \(arguments[0]): \(problem)") }
        return text
    }

    struct Failure: Error, CustomStringConvertible { let description: String }
}

/// A real HTTPS server on 127.0.0.1 (Python's `ssl`) that records every request it receives. A
/// connection refused for its certificate leaves no request behind.
final class TLSServer {
    struct Request: Decodable {
        let method: String
        let path: String
        let headers: [String: String]
        var authorization: String? { headers["authorization"] }
    }

    struct Response: Encodable {
        var status = 200
        var body = "{}"
        var headers: [String: String] = [:]
    }

    let port: Int
    private let process = Process()
    private let log: URL

    /// - Parameter responses: `"<method> <path>"` (without query) → response; everything else is `200 {}`.
    init(_ certificate: TestCertificate, port: Int = 0, responses: [String: Response] = [:], in directory: URL) throws {
        let base = directory.appending(path: "server-\(UUID().uuidString)", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
        log = base.appending(path: "requests")
        let script = base.appending(path: "server.py"), answers = base.appending(path: "responses.json")
        try Self.script.write(to: script, atomically: true, encoding: .utf8)
        try JSONEncoder().encode(responses).write(to: answers)
        try Data().write(to: log)
        let ready = Pipe()
        process.executableURL = URL(filePath: "/usr/bin/python3")
        process.arguments = [script.path, String(port), certificate.certificate.path, certificate.key.path, answers.path, log.path]
        process.standardOutput = ready
        // Nothing of ours may stay open in it: `swift test` would wait for it if the tests crash.
        process.standardError = FileHandle.nullDevice
        try process.run()
        guard let line = String(data: ready.fileHandleForReading.availableData, encoding: .utf8),
              let port = Int(line.trimmingCharacters(in: .whitespacesAndNewlines)) else {
            process.terminate()
            throw TestCertificate.Failure(description: "the TLS server did not start")
        }
        self.port = port
    }

    func url(_ host: String = "127.0.0.1") -> URL { URL(string: "https://\(host):\(port)")! }

    var requests: [Request] {
        let lines = ((try? Data(contentsOf: log)) ?? Data()).split(separator: UInt8(ascii: "\n"))
        return lines.compactMap { try? JSONDecoder().decode(Request.self, from: $0) }
    }

    func stop() {
        guard process.isRunning else { return }
        process.terminate()
        process.waitUntilExit()
    }

    deinit { if process.isRunning { process.terminate() } }

    private static let script = """
    import json, socketserver, ssl, sys
    from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
    port, cert, key, answers, log = int(sys.argv[1]), sys.argv[2], sys.argv[3], json.load(open(sys.argv[4])), sys.argv[5]
    class Handler(BaseHTTPRequestHandler):
        protocol_version = 'HTTP/1.1'
        def handle_one(self):
            length = int(self.headers.get('Content-Length') or 0)
            if length: self.rfile.read(length)
            path = self.path.split('?')[0]
            with open(log, 'a') as f:
                f.write(json.dumps({'method': self.command, 'path': path,
                                    'headers': {k.lower(): v for k, v in self.headers.items()}}) + '\\n')
            a = answers.get(self.command + ' ' + path, {'status': 200, 'body': '{}', 'headers': {}})
            body = a['body'].encode()
            self.send_response(a['status'])
            headers = {'Content-Type': 'application/json', **a['headers']}
            for k, v in headers.items(): self.send_header(k, v)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            if self.command != 'HEAD': self.wfile.write(body)
        do_GET = do_POST = do_PUT = do_PATCH = do_DELETE = do_HEAD = handle_one
        def log_message(self, *a): pass
    class Server(ThreadingHTTPServer):
        daemon_threads = True
        def server_bind(self):
            # HTTPServer's own looks up the host name, which takes long on some machines (CI).
            socketserver.TCPServer.server_bind(self)
            self.server_name, self.server_port = 'localhost', self.server_address[1]
        def handle_error(self, *a): pass
        def get_request(self):
            s, a = self.socket.accept()
            return context.wrap_socket(s, server_side=True, do_handshake_on_connect=False), a
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(cert, key)
    server = Server(('127.0.0.1', port), Handler)
    print(server.server_address[1], flush=True)
    server.serve_forever()
    """
}
