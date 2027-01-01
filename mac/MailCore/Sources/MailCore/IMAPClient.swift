import Foundation

public enum Credential: Sendable {
    case password(String)
    case accessToken(String)
}

public struct RemoteFolder: Sendable, Equatable {
    public var path: String
    public var name: String
    public var delimiter: String
    public var role: FolderRole
    public var selectable: Bool

    public init(path: String, name: String, delimiter: String, role: FolderRole, selectable: Bool) {
        self.path = path; self.name = name; self.delimiter = delimiter; self.role = role; self.selectable = selectable
    }
}

public struct SelectResult: Sendable {
    public var exists = 0
    public var uidValidity: UInt32 = 0
    public var uidNext: UInt32 = 0
    public var highestModSeq: UInt64 = 0
}

public actor IMAPClient {
    private let stream: ByteStream
    private let reader: BufferedReader
    private let security: ConnectionSecurity
    private var tagCounter = 0
    public private(set) var capabilities: Set<String> = []
    public private(set) var selectedPath: String?
    private var idling = false

    public init(stream: ByteStream, security: ConnectionSecurity) {
        self.stream = stream; self.security = security
        reader = BufferedReader(stream: stream)
    }

    public init(account: Account) {
        self.init(stream: SocketStream(config: account.imap, allowInvalidCertificate: account.allowInvalidCertificate),
                  security: account.imap.security)
    }

    public nonisolated func close() { stream.close() }

    // MARK: Conexión

    public func connect(user: String, credential: Credential) async throws {
        try await stream.open()
        guard case .status(let s, let code, let text) = try await readResponse(timeout: 30), s != "BYE" else {
            throw MailError.connection("el servidor no ofreció servicio IMAP")
        }
        _ = text
        absorbCapabilities(code)
        if security == .startTLS {
            if capabilities.isEmpty { try await refreshCapabilities() }
            guard capabilities.contains("STARTTLS") else { throw MailError.connection("el servidor no admite STARTTLS") }
            _ = try await command("STARTTLS")
            // Descarta lo que un intermediario hubiera inyectado antes del cifrado.
            reader.discard()
            capabilities = []
            try await stream.startTLS()
        }
        if capabilities.isEmpty { try await refreshCapabilities() }
        if s != "PREAUTH" { try await authenticate(user: user, credential: credential) }
        try await refreshCapabilities()
        if capabilities.contains("ID") { _ = try? await command("ID (\"name\" \"Mailto\")") }
    }

    private func refreshCapabilities() async throws {
        for case .data("CAPABILITY", _, let v) in try await command("CAPABILITY").untagged {
            capabilities = Set(v.compactMap { $0.text?.uppercased() })
        }
    }

    private func absorbCapabilities(_ code: String?) {
        guard let code, code.uppercased().hasPrefix("CAPABILITY ") else { return }
        capabilities = Set(code.uppercased().split(separator: " ").dropFirst().map(String.init))
    }

    private func authenticate(user: String, credential: Credential) async throws {
        do {
            switch credential {
            case .accessToken(let token):
                let payload = Data("user=\(user)\u{1}auth=Bearer \(token)\u{1}\u{1}".utf8).base64EncodedString()
                try await sasl("XOAUTH2", payload)
            case .password(let pw):
                if capabilities.contains("AUTH=PLAIN") {
                    try await sasl("PLAIN", Data("\0\(user)\0\(pw)".utf8).base64EncodedString())
                } else {
                    guard !capabilities.contains("LOGINDISABLED") else {
                        throw MailError.authentication("el servidor no permite usar contraseña en esta conexión")
                    }
                    _ = try await command("LOGIN", args: [.string(user), .string(pw)])
                }
            }
        } catch MailError.server(let text) { throw MailError.authentication(text) }
    }

    private func sasl(_ mechanism: String, _ payload: String) async throws {
        let ir = capabilities.contains("SASL-IR")
        let tag = nextTag()
        try await send("\(tag) AUTHENTICATE \(mechanism)\(ir ? " " + payload : "")\r\n")
        var sent = ir
        while true {
            switch try await readResponse() {
            case .continuation:
                // Con XOAUTH2, una segunda continuación trae el error: se responde vacío para recibir el NO.
                try await send(sent ? "\r\n" : payload + "\r\n"); sent = true
            case .tagged(tag, let status, let code, let text):
                guard status == "OK" else { throw MailError.server(text) }
                absorbCapabilities(code)
                return
            default: continue
            }
        }
    }

    // MARK: Comandos

    public enum Arg: Sendable { case raw(String), string(String), literal(Data) }

    public struct Result: Sendable {
        public var untagged: [IMAPResponse] = []
        public var code: String?
        public var text = ""
    }

    private func nextTag() -> String { tagCounter += 1; return "M\(tagCounter)" }

    private func send(_ s: String) async throws { try await stream.write(Data(s.utf8)) }

    private func readResponse(timeout: TimeInterval = 90) async throws -> IMAPResponse {
        var bytes = [UInt8](), lineStart = 0
        while true {
            try await reader.readLine(into: &bytes, timeout: timeout)
            // Solo la última línea leída puede anunciar otro literal.
            guard let n = IMAPParser.trailingLiteral(Array(bytes[lineStart...])) else { break }
            guard n < 300 * 1024 * 1024 else { throw MailError.protocolError("literal demasiado grande") }
            try await reader.readBytes(n, into: &bytes, timeout: timeout)
            lineStart = bytes.count
        }
        return try IMAPParser.parse(bytes)
    }

    @discardableResult
    func command(_ name: String, args: [Arg] = [], onData: ((IMAPResponse) throws -> Void)? = nil) async throws -> Result {
        let tag = nextTag()
        var line = "\(tag) \(name)"
        var result = Result()
        for arg in args {
            switch arg {
            case .raw(let s): line += " " + s
            case .string(let s) where s.utf8.allSatisfy({ $0 >= 32 && $0 < 127 }) && s.utf8.count < 900:
                line += " \"" + s.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"") + "\""
            case .string(let s): try await sendLiteral(&line, Data(s.utf8), tag, &result)
            case .literal(let d): try await sendLiteral(&line, d, tag, &result)
            }
        }
        try await send(line + "\r\n")
        while true {
            let r = try await readResponse()
            switch r {
            case .tagged(tag, let status, let code, let text):
                result.code = code; result.text = text
                guard status == "OK" else { throw MailError.server(text.isEmpty ? status : text) }
                return result
            case .status("BYE", _, let text) where name != "LOGOUT":
                throw MailError.connection("el servidor cerró la sesión: \(text)")
            default:
                if let onData, case .data = r { try onData(r) } else { result.untagged.append(r) }
            }
        }
    }

    private func sendLiteral(_ line: inout String, _ data: Data, _ tag: String, _ result: inout Result) async throws {
        if capabilities.contains("LITERAL+") {
            try await stream.write(Data((line + " {\(data.count)+}\r\n").utf8) + data)
        } else {
            try await send(line + " {\(data.count)}\r\n")
            wait: while true {
                let r = try await readResponse()
                switch r {
                case .continuation: break wait
                case .tagged(tag, _, _, let text): throw MailError.server(text)
                default: result.untagged.append(r)
                }
            }
            try await stream.write(data)
        }
        line = ""
    }

    // MARK: Carpetas

    public func listFolders() async throws -> [RemoteFolder] {
        let special = capabilities.contains("SPECIAL-USE") && !capabilities.contains("XLIST")
        let args: [Arg] = [.string(""), .string("*")] + (special ? [.raw("RETURN (SPECIAL-USE)")] : [])
        var res: Result
        do { res = try await command("LIST", args: args) } catch MailError.server where special {
            res = try await command("LIST", args: [.string(""), .string("*")])
        }
        var out: [RemoteFolder] = [], declared: Set<String> = []
        for case .data("LIST", _, let v) in res.untagged where v.count >= 3 {
            let attrs = (v[0].items ?? []).compactMap { $0.text?.lowercased() }
            guard let raw = v[2].text else { continue }
            let delimiter = v[1].text ?? ""
            let display = MailboxName.decode(raw)
            let name = delimiter.isEmpty ? display : display.components(separatedBy: delimiter).last ?? display
            if Self.role(attrs: attrs, path: "", name: "") != .other || raw.uppercased() == "INBOX" { declared.insert(raw) }
            out.append(RemoteFolder(path: raw, name: name, delimiter: delimiter,
                                    role: Self.role(attrs: attrs, path: display, name: name),
                                    selectable: !attrs.contains("\\noselect") && !attrs.contains("\\nonexistent")))
        }
        // El papel declarado por el servidor manda sobre el deducido del nombre, y nunca hay dos carpetas con el mismo.
        var taken = Set(out.filter { declared.contains($0.path) }.map(\.role))
        for i in out.indices.sorted(by: { out[$0].path.count < out[$1].path.count })
        where out[i].role != .other && !declared.contains(out[i].path) {
            if !taken.insert(out[i].role).inserted { out[i].role = .other }
        }
        return out
    }

    static func role(attrs: [String], path: String, name: String) -> FolderRole {
        if path.uppercased() == "INBOX" { return .inbox }
        let map: [(String, FolderRole)] = [("\\drafts", .drafts), ("\\sent", .sent), ("\\archive", .archive), ("\\junk", .junk),
                                           ("\\spam", .junk), ("\\trash", .trash), ("\\all", .all), ("\\flagged", .flagged)]
        for (a, r) in map where attrs.contains(a) { return r }
        switch name.lowercased() {
        case "drafts", "borradores", "draft": return .drafts
        case "sent", "sent items", "sent messages", "enviados", "elementos enviados", "sent mail": return .sent
        case "archive", "archivo", "archives", "archivados": return .archive
        case "junk", "spam", "junk email", "junk e-mail", "correo no deseado", "correo basura", "bulk mail": return .junk
        case "trash", "papelera", "deleted items", "deleted messages", "elementos eliminados", "deleted": return .trash
        default: return .other
        }
    }

    public func select(_ path: String, force: Bool = false) async throws -> SelectResult {
        selectedPath = nil
        let res = try await command("SELECT", args: [.string(path)])
        var out = SelectResult()
        for r in res.untagged {
            switch r {
            case .data("EXISTS", let n?, _): out.exists = Int(n)
            case .status(_, let code?, _):
                let p = code.split(separator: " ")
                guard p.count > 1 else { continue }
                switch p[0].uppercased() {
                case "UIDVALIDITY": out.uidValidity = UInt32(p[1]) ?? 0
                case "UIDNEXT": out.uidNext = UInt32(p[1]) ?? 0
                case "HIGHESTMODSEQ": out.highestModSeq = UInt64(p[1]) ?? 0
                default: break
                }
            default: break
            }
        }
        selectedPath = path
        return out
    }

    public func ensureSelected(_ path: String) async throws {
        if selectedPath != path { _ = try await select(path) }
    }

    public func createFolder(_ path: String) async throws {
        try await command("CREATE", args: [.string(path)])
        _ = try? await command("SUBSCRIBE", args: [.string(path)])
    }
    /// Algunos servidores cortan la sesión si desaparece la carpeta abierta.
    private func leave(_ path: String) async throws { if selectedPath == path { _ = try await select("INBOX") } }

    public func renameFolder(_ path: String, to new: String) async throws {
        try await leave(path)
        try await command("RENAME", args: [.string(path), .string(new)])
    }
    public func deleteFolder(_ path: String) async throws {
        try await leave(path)
        try await command("DELETE", args: [.string(path)])
    }

    public func status(_ path: String) async throws -> (messages: Int, unseen: Int) {
        for case .data("STATUS", _, let v) in try await command("STATUS", args: [.string(path), .raw("(MESSAGES UNSEEN)")]).untagged {
            let l = v.last?.items ?? []
            func get(_ k: String) -> Int {
                guard let i = l.firstIndex(where: { $0.text?.uppercased() == k }), i + 1 < l.count else { return 0 }
                return Int(l[i + 1].text ?? "") ?? 0
            }
            return (get("MESSAGES"), get("UNSEEN"))
        }
        return (0, 0)
    }

    // MARK: Mensajes

    private static let headerFields = "DATE FROM SENDER TO CC SUBJECT MESSAGE-ID IN-REPLY-TO REFERENCES LIST-UNSUBSCRIBE"

    private static func fetchPairs(_ values: [IMAPValue]) -> [String: IMAPValue] {
        guard let items = values.first?.items else { return [:] }
        var d: [String: IMAPValue] = [:], i = 0
        while i + 1 < items.count {
            let key = (items[i].text ?? "").uppercased()
            d[key.hasPrefix("BODY[") ? "BODY[]" : key] = items[i + 1]
            i += 2
        }
        return d
    }

    /// `set` son UID salvo que `bySequence` sea verdadero.
    public func fetchHeaders(_ set: String, bySequence: Bool = false) async throws -> [FetchedMessage] {
        var out: [FetchedMessage] = []
        try await command(bySequence ? "FETCH" : "UID FETCH", args: [
            .raw(set), .raw("(UID FLAGS INTERNALDATE RFC822.SIZE BODYSTRUCTURE BODY.PEEK[HEADER.FIELDS (\(Self.headerFields))])"),
        ]) { r in
            guard case .data("FETCH", _, let v) = r else { return }
            let d = Self.fetchPairs(v)
            guard let uid = d["UID"]?.text.flatMap(UInt32.init), let head = d["BODY[]"]?.data else { return }
            out.append(FetchedMessage(uid: uid, flags: MessageFlags(imap: (d["FLAGS"]?.items ?? []).compactMap(\.text)),
                                      received: d["INTERNALDATE"]?.text.flatMap(Self.parseInternalDate), size: Int(d["RFC822.SIZE"]?.text ?? "") ?? 0,
                                      headers: HeaderList(parsing: head), hasAttachments: Self.hasAttachment(d["BODYSTRUCTURE"])))
        }
        return out
    }

    /// Una disposición `("attachment" (…))` en cualquier nivel de BODYSTRUCTURE.
    static func hasAttachment(_ v: IMAPValue?) -> Bool {
        guard let items = v?.items else { return false }
        if case .string(let d)? = items.first, String(decoding: d, as: UTF8.self).lowercased() == "attachment" { return true }
        return items.contains { hasAttachment($0) }
    }

    static func parseInternalDate(_ s: String) -> Date? {
        // "17-Jul-1996 02:44:25 -0700"
        let p = s.trimmingCharacters(in: .whitespaces).split(separator: " ")
        guard p.count >= 2 else { return nil }
        return HeaderCoding.parseDate(p[0].replacingOccurrences(of: "-", with: " ") + " " + p.dropFirst().joined(separator: " "))
    }

    public func fetchFlags(_ uidSet: String) async throws -> [UInt32: MessageFlags] {
        var out: [UInt32: MessageFlags] = [:]
        try await command("UID FETCH", args: [.raw(uidSet), .raw("(UID FLAGS)")]) { r in
            guard case .data("FETCH", _, let v) = r else { return }
            let d = Self.fetchPairs(v)
            if let uid = d["UID"]?.text.flatMap(UInt32.init), let f = d["FLAGS"]?.items {
                out[uid] = MessageFlags(imap: f.compactMap(\.text))
            }
        }
        return out
    }

    public func fetchBody(uid: UInt32) async throws -> Data? {
        var out: Data?
        try await command("UID FETCH", args: [.raw("\(uid)"), .raw("(UID BODY.PEEK[])")]) { r in
            guard case .data("FETCH", _, let v) = r else { return }
            if let body = Self.fetchPairs(v)["BODY[]"]?.data { out = body }
        }
        return out
    }

    public func search(_ criteria: [Arg]) async throws -> [UInt32] {
        var out: [UInt32] = []
        for case .data("SEARCH", _, let v) in try await command("UID SEARCH", args: criteria).untagged {
            out += v.compactMap { $0.text.flatMap(UInt32.init) }
        }
        return out.sorted()
    }

    public func store(uids: [UInt32], add: Bool, flags: MessageFlags) async throws {
        guard !uids.isEmpty, !flags.imapNames.isEmpty else { return }
        try await command("UID STORE", args: [.raw(Self.uidSet(uids)), .raw(add ? "+FLAGS.SILENT" : "-FLAGS.SILENT"),
                                              .raw("(\(flags.imapNames.joined(separator: " ")))")])
    }

    /// Devuelve los UID que reciben en el destino, si el servidor los dice.
    @discardableResult
    public func move(uids: [UInt32], to path: String) async throws -> [UInt32] {
        guard !uids.isEmpty else { return [] }
        let set = Self.uidSet(uids)
        if capabilities.contains("MOVE") {
            let r = try await command("UID MOVE", args: [.raw(set), .string(path)])
            return Self.copiedUIDs([r.code] + r.untagged.map { if case .status(_, let c, _) = $0 { c } else { nil } })
        }
        let r = try await command("UID COPY", args: [.raw(set), .string(path)])
        try await expunge(uids: uids)
        return Self.copiedUIDs([r.code])
    }
    /// `COPYUID <validez> <origen> <destino>`
    static func copiedUIDs(_ codes: [String?]) -> [UInt32] {
        for c in codes {
            guard let p = c?.split(separator: " "), p.count == 4, p[0].uppercased() == "COPYUID" else { continue }
            return p[3].split(separator: ",").flatMap { part -> [UInt32] in
                let ends = part.split(separator: ":").compactMap { UInt32($0) }
                guard let a = ends.first, let b = ends.last, b >= a, b - a < 100_000 else { return [] }
                return Array(a...b)
            }
        }
        return []
    }

    /// Elimina solo estos UID. Sin UIDPLUS no se hace EXPUNGE, que borraría también lo marcado desde otro cliente.
    public func expunge(uids: [UInt32]) async throws {
        guard !uids.isEmpty else { return }
        let set = Self.uidSet(uids)
        try await command("UID STORE", args: [.raw(set), .raw("+FLAGS.SILENT"), .raw("(\\Deleted)")])
        if capabilities.contains("UIDPLUS") {
            try await command("UID EXPUNGE", args: [.raw(set)])
        } else {
            let others = try await search([.raw("DELETED")]).filter { !uids.contains($0) }
            if others.isEmpty { try await command("EXPUNGE") }
        }
    }

    /// - Parameter date: fecha de llegada que debe conservar; sin ella, el servidor pone la de ahora.
    public func append(_ message: Data, to path: String, flags: MessageFlags, date: Date? = nil) async throws {
        var args: [Arg] = [.string(path), .raw("(\(flags.imapNames.joined(separator: " ")))")]
        if let date { args.append(.raw("\"\(Self.internalDate(date))\"")) }
        try await command("APPEND", args: args + [.literal(message)])
    }
    static func internalDate(_ d: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX"); f.timeZone = TimeZone(identifier: "UTC"); f.dateFormat = "dd-MMM-yyyy HH:mm:ss Z"
        return f.string(from: d)
    }

    public func noop() async throws { try await command("NOOP") }

    public func logout() async {
        _ = try? await command("LOGOUT")
        stream.close()
    }

    // MARK: IDLE

    /// Espera avisos del servidor. Devuelve verdadero si hubo cambios, falso si venció el plazo.
    public func idle(maxDuration: TimeInterval = 9 * 60) async throws -> Bool {
        let tag = nextTag()
        try await send("\(tag) IDLE\r\n")
        idling = true
        let timer = Task { [weak self] in
            try await Task.sleep(for: .seconds(maxDuration))
            await self?.stopIdle()
        }
        defer { timer.cancel(); idling = false }
        var changed = false
        while true {
            switch try await readResponse(timeout: maxDuration + 60) {
            case .tagged(tag, let status, _, let text):
                guard status == "OK" else { throw MailError.server(text) }
                return changed
            case .data(let name, _, _) where ["EXISTS", "EXPUNGE", "FETCH"].contains(name):
                changed = true
                await stopIdle()
            case .status("BYE", _, let text): throw MailError.connection(text)
            default: continue
            }
        }
    }

    public func stopIdle() async {
        guard idling else { return }
        idling = false
        try? await send("DONE\r\n")
    }

    // MARK: Conjuntos de UID

    /// Compacta [1,2,3,7] en "1:3,7".
    public static func uidSet(_ uids: [UInt32]) -> String {
        var out: [String] = [], s = uids.sorted()[...]
        while let first = s.popFirst() {
            var last = first
            while let n = s.first, n <= last &+ 1 { last = n; s.removeFirst() }
            out.append(first == last ? "\(first)" : "\(first):\(last)")
        }
        return out.joined(separator: ",")
    }
}
