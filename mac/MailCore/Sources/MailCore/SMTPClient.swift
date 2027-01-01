import Foundation

public actor SMTPClient {
    private let stream: ByteStream
    private let reader: BufferedReader
    private let security: ConnectionSecurity
    private var extensions: [String: String] = [:]
    /// Verdadero desde que se entrega el contenido: si luego se corta la conexión, no se sabe si salió.
    public private(set) var mayHaveBeenSent = false

    public init(stream: ByteStream, security: ConnectionSecurity) {
        self.stream = stream; self.security = security
        reader = BufferedReader(stream: stream)
    }

    public init(account: Account) {
        self.init(stream: SocketStream(config: account.smtp, allowInvalidCertificate: account.allowInvalidCertificate),
                  security: account.smtp.security)
    }

    public nonisolated func close() { stream.close() }

    private func reply() async throws -> (code: Int, lines: [String]) {
        var lines: [String] = []
        while true {
            var raw = [UInt8]()
            try await reader.readLine(into: &raw, timeout: 120)
            let s = String(decoding: raw, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
            guard s.count >= 3, let code = Int(s.prefix(3)) else { throw MailError.protocolError(s) }
            lines.append(String(s.dropFirst(4)))
            if s.count == 3 || s[s.index(s.startIndex, offsetBy: 3)] != "-" { return (code, lines) }
        }
    }

    @discardableResult
    private func command(_ s: String, expect: ClosedRange<Int> = 200...299) async throws -> [String] {
        try await stream.write(Data((s + "\r\n").utf8))
        let r = try await reply()
        guard expect.contains(r.code) else { throw MailError.server("\(r.code) \(r.lines.joined(separator: " "))") }
        return r.lines
    }

    private func ehlo() async throws {
        // Nombre genérico: no se revela el del equipo.
        let lines = try await command("EHLO [127.0.0.1]")
        extensions = [:]
        for l in lines.dropFirst() {
            let p = l.split(separator: " ", maxSplits: 1)
            if let k = p.first { extensions[k.uppercased()] = p.count > 1 ? p[1].uppercased() : "" }
        }
    }

    public func connect(user: String, credential: Credential) async throws {
        try await stream.open()
        let hello = try await reply()
        guard hello.code == 220 else { throw MailError.connection(hello.lines.joined(separator: " ")) }
        try await ehlo()
        if security == .startTLS {
            guard extensions["STARTTLS"] != nil else { throw MailError.connection("el servidor SMTP no admite STARTTLS") }
            try await command("STARTTLS")
            reader.discard()
            try await stream.startTLS()
            try await ehlo()
        }
        guard let mechanisms = extensions["AUTH"]?.split(separator: " ").map(String.init) else {
            if case .password(let p) = credential, p.isEmpty { return }
            throw MailError.authentication("el servidor SMTP no ofrece autenticación en esta conexión")
        }
        do {
            switch credential {
            case .accessToken(let t):
                let payload = Data("user=\(user)\u{1}auth=Bearer \(t)\u{1}\u{1}".utf8).base64EncodedString()
                try await stream.write(Data("AUTH XOAUTH2 \(payload)\r\n".utf8))
                var r = try await reply()
                if r.code == 334 { try await stream.write(Data("\r\n".utf8)); r = try await reply() }
                guard r.code == 235 else { throw MailError.server("\(r.code) \(r.lines.joined(separator: " "))") }
            case .password(let p):
                if mechanisms.contains("PLAIN") {
                    try await command("AUTH PLAIN " + Data("\0\(user)\0\(p)".utf8).base64EncodedString())
                } else {
                    try await command("AUTH LOGIN", expect: 334...334)
                    try await command(Data(user.utf8).base64EncodedString(), expect: 334...334)
                    try await command(Data(p.utf8).base64EncodedString())
                }
            }
        } catch MailError.server(let m) { throw MailError.authentication(m) }
    }

    public func send(from: String, to recipients: [String], message: Data) async throws {
        for a in recipients + [from] where a.contains(where: { $0.isNewline || $0 == "<" || $0 == ">" || $0 == " " }) || !a.contains("@") {
            throw MailError.invalidRecipient(a)
        }
        guard !recipients.isEmpty else { throw MailError.invalidRecipient("no hay destinatarios") }
        if let max = extensions["SIZE"].flatMap(Int.init), max > 0, message.count > max {
            throw MailError.server("el mensaje ocupa \(message.count / 1_048_576) MB y el servidor admite \(max / 1_048_576) MB")
        }
        let needsUTF8 = (recipients + [from]).contains { !$0.utf8.allSatisfy { $0 < 128 } }
        if needsUTF8 && extensions["SMTPUTF8"] == nil { throw MailError.invalidRecipient("el servidor no admite direcciones con acentos") }
        try await command("MAIL FROM:<\(from)>\(needsUTF8 ? " SMTPUTF8" : "")")
        for r in recipients {
            do { try await command("RCPT TO:<\(r)>") } catch MailError.server(let m) {
                // Todo o nada: así un reintento no duplica el envío al resto.
                _ = try? await command("RSET")
                throw MailError.invalidRecipient("\(r) (\(m))")
            }
        }
        try await command("DATA", expect: 354...354)
        try await stream.write(Self.dotStuff(message))
        mayHaveBeenSent = true
        do { try await command(".") } catch let e as MailError {
            if case .server = e { mayHaveBeenSent = false }
            throw e
        }
    }

    static func dotStuff(_ m: Data) -> Data {
        var out = [UInt8](), prev: UInt8 = 10
        out.reserveCapacity(m.count + 1024)
        for b in m {
            if b == 10 && prev != 13 { out.append(13) }
            if b == 46 && prev == 10 { out.append(46) }
            out.append(b); prev = b
        }
        if prev != 10 { out += [13, 10] }
        return Data(out)
    }

    public func quit() async {
        _ = try? await command("QUIT")
        stream.close()
    }
}
