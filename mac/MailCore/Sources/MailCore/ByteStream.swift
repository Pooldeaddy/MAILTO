import Foundation

/// Transporte bidireccional. Es un protocolo para poder probar IMAP y SMTP sin red.
public protocol ByteStream: AnyObject, Sendable {
    func open() async throws
    /// Devuelve al menos un byte, o datos vacíos si el servidor cerró.
    func read(timeout: TimeInterval) async throws -> Data
    func write(_ data: Data) async throws
    func startTLS() async throws
    func close()
}

/// URLSessionStreamTask es la única API moderna de Apple que permite pasar a TLS a mitad de conexión (STARTTLS).
public final class SocketStream: NSObject, ByteStream, URLSessionTaskDelegate, @unchecked Sendable {
    private let config: ServerConfig
    private let allowInvalidCertificate: Bool
    private var session: URLSession!
    private var task: URLSessionStreamTask!
    private let lock = NSLock()
    private var tlsError: String?

    public init(config: ServerConfig, allowInvalidCertificate: Bool) {
        self.config = config
        self.allowInvalidCertificate = allowInvalidCertificate
        super.init()
        let c = URLSessionConfiguration.ephemeral
        c.waitsForConnectivity = false
        c.tlsMinimumSupportedProtocolVersion = .TLSv12
        session = URLSession(configuration: c, delegate: self, delegateQueue: nil)
        task = session.streamTask(withHostName: config.host, port: config.port)
    }

    public func open() async throws {
        guard !config.host.isEmpty else { throw MailError.connection("falta el nombre del servidor") }
        if config.security == .tls { task.startSecureConnection() }
        task.resume()
    }

    public func read(timeout: TimeInterval) async throws -> Data {
        do {
            let (data, eof) = try await task.readData(ofMinLength: 1, maxLength: 128 * 1024, timeout: timeout)
            if let data, !data.isEmpty { return data }
            if eof { return Data() }
            return Data()
        } catch { throw translate(error) }
    }

    public func write(_ data: Data) async throws {
        do { try await task.write(data, timeout: 60) } catch { throw translate(error) }
    }

    public func startTLS() async throws { task.startSecureConnection() }

    public func close() {
        task.cancel()
        session.invalidateAndCancel()
    }

    private func translate(_ error: Error) -> Error {
        if error is CancellationError { return error }
        lock.lock(); defer { lock.unlock() }
        if let tlsError { return MailError.connection(tlsError) }
        let ns = error as NSError
        let tlsCodes = [NSURLErrorServerCertificateUntrusted, NSURLErrorServerCertificateHasBadDate,
                        NSURLErrorServerCertificateHasUnknownRoot, NSURLErrorServerCertificateNotYetValid]
        if tlsCodes.contains(ns.code) {
            return MailError.connection("el certificado de \(config.host) no es de confianza")
        }
        return MailError.connection("\(config.host):\(config.port) — \(ns.localizedDescription)")
    }

    public func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                           completionHandler: @escaping @Sendable (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              let trust = challenge.protectionSpace.serverTrust else {
            return completionHandler(.performDefaultHandling, nil)
        }
        if allowInvalidCertificate { return completionHandler(.useCredential, URLCredential(trust: trust)) }
        var error: CFError?
        if SecTrustEvaluateWithError(trust, &error) {
            completionHandler(.useCredential, URLCredential(trust: trust))
        } else {
            lock.lock()
            tlsError = "el certificado de \(config.host) no es de confianza (\(error?.localizedDescription ?? "desconocido"))"
            lock.unlock()
            completionHandler(.cancelAuthenticationChallenge, nil)
        }
    }
}

/// Lector con búfer: líneas y bloques de longitud fija.
final class BufferedReader {
    private let stream: ByteStream
    private var buffer = [UInt8]()
    private var pos = 0

    init(stream: ByteStream) { self.stream = stream }

    var isEmpty: Bool { pos >= buffer.count }
    func discard() { buffer.removeAll(); pos = 0 }

    private func fill(_ timeout: TimeInterval, isolation: isolated (any Actor)? = #isolation) async throws {
        if pos > 256 * 1024 { buffer.removeFirst(pos); pos = 0 }
        else if pos == buffer.count { buffer.removeAll(keepingCapacity: true); pos = 0 }
        let data = try await stream.read(timeout: timeout)
        if data.isEmpty { throw MailError.connection("el servidor cerró la conexión") }
        buffer.append(contentsOf: data)
    }

    /// Añade a `out` una línea completa, con su CRLF.
    func readLine(into out: inout [UInt8], timeout: TimeInterval, isolation: isolated (any Actor)? = #isolation) async throws {
        var scan = pos
        while true {
            if let nl = buffer[scan...].firstIndex(of: 10) {
                out.append(contentsOf: buffer[pos...nl]); pos = nl + 1; return
            }
            let consumed = buffer.count - pos
            guard consumed < 16 * 1024 * 1024 else { throw MailError.protocolError("línea demasiado larga") }
            try await fill(timeout)
            scan = pos + consumed
        }
    }

    func readBytes(_ count: Int, into out: inout [UInt8], timeout: TimeInterval, isolation: isolated (any Actor)? = #isolation) async throws {
        var left = count
        while left > 0 {
            if pos >= buffer.count { try await fill(timeout) }
            let n = min(left, buffer.count - pos)
            out.append(contentsOf: buffer[pos..<(pos + n)])
            pos += n; left -= n
        }
    }
}

/// Exclusión mutua asíncrona con dos prioridades: abrir un correo no espera a que termine la sincronización.
public final class AsyncMutex: @unchecked Sendable {
    private let lock = NSLock()
    private var held = false
    private var high: [CheckedContinuation<Void, Never>] = []
    private var low: [CheckedContinuation<Void, Never>] = []

    public init() {}

    private func acquire(urgent: Bool) async {
        await withCheckedContinuation { c in
            lock.lock()
            if !held { held = true; lock.unlock(); c.resume(); return }
            if urgent { high.append(c) } else { low.append(c) }
            lock.unlock()
        }
    }

    private func release() {
        lock.lock()
        let next = !high.isEmpty ? high.removeFirst() : (!low.isEmpty ? low.removeFirst() : nil)
        if next == nil { held = false }
        lock.unlock()
        next?.resume()
    }

    public func run<T: Sendable>(urgent: Bool = false, isolation: isolated (any Actor)? = #isolation, _ body: () async throws -> T) async rethrows -> T {
        await acquire(urgent: urgent)
        defer { release() }
        return try await body()
    }
}
