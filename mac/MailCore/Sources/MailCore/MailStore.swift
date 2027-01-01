import Foundation

public enum PendingOp: Codable, Sendable, Equatable {
    case flags(add: Bool, flags: MessageFlags)
    case move(to: String)
    case expunge
    /// Los mensajes ya tienen copia en el almacén local (`copies`): se borran del servidor de forma definitiva.
    case stash(copies: [Int64])
    /// Movidos entre carpetas locales; ya está hecho, solo se recuerda para poder deshacerlo.
    case relocate(from: Int64)

    var removesRows: Bool { switch self { case .flags, .relocate: false; default: true } }
}

public struct PendingItem: Sendable {
    public var id: Int64
    public var folderPath: String
    public var rows: [Int64]
    public var uids: [UInt32]
    public var op: PendingOp
    public var attempts: Int
}

/// Caché local. Todo lo que ve la interfaz sale de aquí, así que la app funciona igual sin conexión.
public actor MailStore {
    let db: SQLiteDB
    private let bodies: URL
    /// Correo que solo existe aquí: aparte de la caché, para que nadie lo confunda con ella.
    private let localBodies: URL
    let encoder = JSONEncoder(), decoder = JSONDecoder()
    private var observers: [UUID: AsyncStream<Void>.Continuation] = [:]

    public init(directory: URL) throws {
        bodies = directory.appendingPathComponent("Mensajes", isDirectory: true)
        localBodies = directory.appendingPathComponent("Almacén local", isDirectory: true)
        try FileManager.default.createDirectory(at: bodies, withIntermediateDirectories: true)
        db = try SQLiteDB(path: directory.appendingPathComponent("correo.sqlite").path)
        try db.exec(Self.schema)
        try db.exec(Self.localRow)
        // Un envío a medias al cerrarse la app pudo salir o no: decide el usuario, no se reintenta a ciegas.
        try db.run("UPDATE outbox SET state='failed', error='La app se cerró durante el envío. Comprueba en Enviados si salió antes de reintentar.' WHERE state='sending'")
    }

    private static let schema = """
    CREATE TABLE IF NOT EXISTS kv(key TEXT PRIMARY KEY, value BLOB NOT NULL);
    CREATE TABLE IF NOT EXISTS accounts(id TEXT PRIMARY KEY, position INTEGER NOT NULL, json BLOB NOT NULL);
    CREATE TABLE IF NOT EXISTS folders(
      id INTEGER PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
      path TEXT NOT NULL, name TEXT NOT NULL, delimiter TEXT NOT NULL, role TEXT NOT NULL, selectable INTEGER NOT NULL,
      uid_validity INTEGER NOT NULL DEFAULT 0, modseq INTEGER NOT NULL DEFAULT 0, server_count INTEGER NOT NULL DEFAULT 0,
      UNIQUE(account_id, path));
    CREATE TABLE IF NOT EXISTS messages(
      id INTEGER PRIMARY KEY, folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE, account_id TEXT NOT NULL,
      uid INTEGER NOT NULL, message_id TEXT NOT NULL, thread_id INTEGER NOT NULL DEFAULT 0,
      subject TEXT NOT NULL, subject_sort TEXT NOT NULL, from_name TEXT NOT NULL, from_email TEXT NOT NULL, sender_sort TEXT NOT NULL,
      to_json BLOB NOT NULL, cc_json BLOB NOT NULL, to_text TEXT NOT NULL,
      date REAL NOT NULL, size INTEGER NOT NULL, flags INTEGER NOT NULL, has_attachments INTEGER NOT NULL,
      snippet TEXT NOT NULL DEFAULT '', has_body INTEGER NOT NULL DEFAULT 0, pinned INTEGER NOT NULL DEFAULT 0,
      snooze_until REAL, list_unsub TEXT NOT NULL DEFAULT '', hidden INTEGER NOT NULL DEFAULT 0,
      UNIQUE(folder_id, uid));
    CREATE INDEX IF NOT EXISTS idx_messages_folder_date ON messages(folder_id, date DESC);
    CREATE INDEX IF NOT EXISTS idx_messages_thread ON messages(account_id, thread_id);
    CREATE INDEX IF NOT EXISTS idx_messages_mid ON messages(account_id, message_id);
    CREATE TABLE IF NOT EXISTS thread_refs(account_id TEXT NOT NULL, message_id TEXT NOT NULL, thread_id INTEGER NOT NULL,
      PRIMARY KEY(account_id, message_id)) WITHOUT ROWID;
    CREATE INDEX IF NOT EXISTS idx_thread_refs ON thread_refs(account_id, thread_id);
    CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(subject, sender, recipients, body, tokenize='unicode61 remove_diacritics 2');
    CREATE TRIGGER IF NOT EXISTS messages_ad AFTER DELETE ON messages BEGIN DELETE FROM messages_fts WHERE rowid = old.id; END;
    CREATE TABLE IF NOT EXISTS pending(id INTEGER PRIMARY KEY, account_id TEXT NOT NULL, folder_path TEXT NOT NULL, rows BLOB NOT NULL,
      uids BLOB NOT NULL, op BLOB NOT NULL, not_before REAL NOT NULL, attempts INTEGER NOT NULL DEFAULT 0);
    CREATE TABLE IF NOT EXISTS outbox(id TEXT PRIMARY KEY, account_id TEXT NOT NULL, draft BLOB NOT NULL, send_at REAL NOT NULL,
      state TEXT NOT NULL, error TEXT);
    CREATE TABLE IF NOT EXISTS drafts(id TEXT PRIMARY KEY, draft BLOB NOT NULL, updated REAL NOT NULL);
    CREATE TABLE IF NOT EXISTS agenda(id TEXT PRIMARY KEY, card BLOB NOT NULL);
    CREATE TABLE IF NOT EXISTS contacts(email TEXT PRIMARY KEY, name TEXT NOT NULL, uses INTEGER NOT NULL, last REAL NOT NULL);
    """

    // MARK: Avisos de cambio

    public func changes() -> AsyncStream<Void> {
        let id = UUID()
        return AsyncStream(bufferingPolicy: .bufferingNewest(1)) { c in
            observers[id] = c
            c.onTermination = { [weak self] _ in Task { await self?.removeObserver(id) } }
        }
    }
    private func removeObserver(_ id: UUID) { observers[id] = nil }
    func changed() { observers.values.forEach { $0.yield() } }

    // MARK: Preferencias

    public func value<T: Decodable & Sendable>(_ type: T.Type, for key: String) -> T? {
        (try? db.query("SELECT value FROM kv WHERE key=?", [.text(key)]) { $0.blob(0) })?.first.flatMap { try? decoder.decode(type, from: $0) }
    }
    public func setValue<T: Encodable & Sendable>(_ v: T, for key: String) throws {
        try db.run("INSERT INTO kv VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", [.text(key), .blob(try encoder.encode(v))])
    }

    // MARK: Cuentas

    public func accounts() throws -> [Account] {
        try db.query("SELECT json FROM accounts WHERE id<>'local' ORDER BY position") { $0.blob(0) }.compactMap { try? decoder.decode(Account.self, from: $0) }
    }
    public func save(account: Account) throws {
        try db.run("""
        INSERT INTO accounts VALUES(?, (SELECT ifnull(max(position),0)+1 FROM accounts), ?)
        ON CONFLICT(id) DO UPDATE SET json=excluded.json
        """, [.text(account.id), .blob(try encoder.encode(account))])
        changed()
    }
    public func reorder(accountIDs: [String]) throws {
        for (i, id) in accountIDs.enumerated() { try db.run("UPDATE accounts SET position=? WHERE id=?", [.int(i), .text(id)]) }
        changed()
    }
    public func delete(accountID: String) throws {
        guard accountID != LocalStore.accountID else { return }
        let rows = try db.query("SELECT id FROM messages WHERE account_id=? AND has_body=1", [.text(accountID)]) { $0.int(0) }
        try db.transaction {
            for t in ["pending", "outbox", "thread_refs"] { try db.run("DELETE FROM \(t) WHERE account_id=?", [.text(accountID)]) }
            try db.run("DELETE FROM accounts WHERE id=?", [.text(accountID)])
        }
        rows.forEach(removeBodyFile)
        changed()
    }

    // MARK: Carpetas

    private static let folderSelect = """
    SELECT f.id, f.account_id, f.path, f.name, f.delimiter, f.role, f.selectable, f.uid_validity, f.modseq, f.server_count,
      (SELECT count(*) FROM messages m WHERE m.folder_id=f.id AND m.hidden=0 AND m.flags&1=0 AND (m.snooze_until IS NULL OR m.snooze_until<=unixepoch())),
      (SELECT count(*) FROM messages m WHERE m.folder_id=f.id AND m.hidden=0)
    FROM folders f
    """
    private func folder(_ r: Row) -> Folder {
        Folder(id: r.int(0), accountID: r.text(1), path: r.text(2), name: r.text(3), delimiter: r.text(4),
               role: FolderRole(rawValue: r.text(5)) ?? .other, selectable: r.int(6) == 1, uidValidity: UInt32(r.int(7)),
               highestModSeq: UInt64(r.int(8)), serverCount: Int(r.int(9)), unread: Int(r.int(10)), total: Int(r.int(11)))
    }
    public func folders(accountID: String? = nil) throws -> [Folder] {
        let list = try accountID.map { try db.query(Self.folderSelect + " WHERE f.account_id=?", [.text($0)], folder) } ?? db.query(Self.folderSelect, [], folder)
        return list.sorted { ($0.role.order, $0.path.lowercased()) < ($1.role.order, $1.path.lowercased()) }
    }
    public func folder(id: Int64) throws -> Folder? { try db.query(Self.folderSelect + " WHERE f.id=?", [.int(id)], folder).first }
    public func folder(accountID: String, role: FolderRole) throws -> Folder? {
        try db.query(Self.folderSelect + " WHERE f.account_id=? AND f.role=? AND f.selectable=1", [.text(accountID), .text(role.rawValue)], folder).first
    }
    public func folder(accountID: String, path: String) throws -> Folder? {
        try db.query(Self.folderSelect + " WHERE f.account_id=? AND f.path=?", [.text(accountID), .text(path)], folder).first
    }

    public func syncFolderList(accountID: String, remote: [RemoteFolder]) throws {
        guard !remote.isEmpty else { return }
        var orphans: [Int64] = []
        try db.transaction {
            for f in remote {
                try db.run("""
                INSERT INTO folders(account_id,path,name,delimiter,role,selectable) VALUES(?,?,?,?,?,?)
                ON CONFLICT(account_id,path) DO UPDATE SET name=excluded.name, delimiter=excluded.delimiter, role=excluded.role, selectable=excluded.selectable
                """, [.text(accountID), .text(f.path), .text(f.name), .text(f.delimiter), .text(f.role.rawValue), .bool(f.selectable)])
            }
            let keep = Set(remote.map(\.path))
            for (id, path) in try db.query("SELECT id, path FROM folders WHERE account_id=?", [.text(accountID)], { ($0.int(0), $0.text(1)) }) where !keep.contains(path) {
                // Los identificadores se reutilizan: un archivo olvidado acabaría siendo el contenido de otro mensaje.
                orphans += try db.query("SELECT id FROM messages WHERE folder_id=? AND has_body=1", [.int(id)]) { $0.int(0) }
                try db.run("DELETE FROM folders WHERE id=?", [.int(id)])
            }
        }
        orphans.forEach(removeBodyFile)
        changed()
    }

    public func updateSyncState(folderID: Int64, _ s: SelectResult) throws {
        try db.run("UPDATE folders SET uid_validity=?, modseq=?, server_count=? WHERE id=?",
                   [.int(Int64(s.uidValidity)), .int(Int64(clamping: s.highestModSeq)), .int(s.exists), .int(folderID)])
    }

    public func clear(folderID: Int64) throws {
        let ids = try db.query("SELECT id FROM messages WHERE folder_id=? AND has_body=1", [.int(folderID)]) { $0.int(0) }
        try db.transaction {
            // El servidor ha renumerado la carpeta: lo que estaba en cola apuntaría ahora a otros mensajes.
            if let f = try folder(id: folderID) { try db.run("DELETE FROM pending WHERE account_id=? AND folder_path=?", [.text(f.accountID), .text(f.path)]) }
            try db.run("DELETE FROM messages WHERE folder_id=?", [.int(folderID)])
        }
        ids.forEach(removeBodyFile)
        changed()
    }

    // MARK: Mensajes: sincronización

    public func uidRange(folderID: Int64) throws -> (min: UInt32, max: UInt32)? {
        try db.query("SELECT min(uid), max(uid) FROM messages WHERE folder_id=?", [.int(folderID)]) {
            $0.isNull(0) ? nil : (UInt32($0.int(0)), UInt32($0.int(1)))
        }.first ?? nil
    }
    public func knownUIDs(folderID: Int64) throws -> Set<UInt32> {
        Set(try db.query("SELECT uid FROM messages WHERE folder_id=?", [.int(folderID)]) { UInt32($0.int(0)) })
    }

    static func normalizedSubject(_ s: String) -> String {
        var t = SQLiteDB.fold(s).trimmingCharacters(in: .whitespaces)
        while let r = t.range(of: #"^(re|rv|fw|fwd|aw|tr|res|enc)(\[\d+\])?\s*:\s*"#, options: .regularExpression) { t.removeSubrange(r) }
        return t
    }

    /// Une por Message-ID/References todos los hilos que el mensaje conecta.
    private func assignThread(accountID: String, messageID: String, references: [String]) throws -> Int64 {
        let ids = Array(Set(([messageID] + references).filter { !$0.isEmpty }).prefix(60))
        guard !ids.isEmpty else { return try nextThread() }
        let marks = ids.map { _ in "?" }.joined(separator: ",")
        let found = try db.query("SELECT DISTINCT thread_id FROM thread_refs WHERE account_id=? AND message_id IN (\(marks))",
                                 [.text(accountID)] + ids.map { .text($0) }) { $0.int(0) }.sorted()
        let thread = try found.first ?? nextThread()
        for other in found.dropFirst() {
            try db.run("UPDATE thread_refs SET thread_id=? WHERE account_id=? AND thread_id=?", [.int(thread), .text(accountID), .int(other)])
            try db.run("UPDATE messages SET thread_id=? WHERE account_id=? AND thread_id=?", [.int(thread), .text(accountID), .int(other)])
        }
        for id in ids { try db.run("INSERT OR IGNORE INTO thread_refs VALUES(?,?,?)", [.text(accountID), .text(id), .int(thread)]) }
        return thread
    }
    private func nextThread() throws -> Int64 {
        try db.run("INSERT INTO kv VALUES('_thread', 1) ON CONFLICT(key) DO UPDATE SET value=value+1")
        return try db.scalar("SELECT value FROM kv WHERE key='_thread'") ?? 1
    }

    @discardableResult
    public func insert(_ list: [FetchedMessage], folder: Folder) throws -> [Int64] {
        guard !list.isEmpty else { return [] }
        var ids: [Int64] = []
        let learn = folder.role == .sent
        try db.transaction {
            for m in list {
                guard let id = try insertRow(m, folder: folder) else { continue }
                ids.append(id)
                if learn { for a in m.to + m.cc { try learnContact(a, date: m.date) } }
            }
        }
        changed()
        return ids
    }

    /// Nada si ya estaba.
    func insertRow(_ m: FetchedMessage, folder: Folder) throws -> Int64? {
        let thread = try assignThread(accountID: folder.accountID, messageID: m.messageID, references: m.references)
        let n = try db.run("""
        INSERT OR IGNORE INTO messages(folder_id,account_id,uid,message_id,thread_id,subject,subject_sort,from_name,from_email,sender_sort,
          to_json,cc_json,to_text,date,size,flags,has_attachments,list_unsub) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
        """, [.int(folder.id), .text(folder.accountID), .int(Int64(m.uid)), .text(m.messageID), .int(thread), .text(m.subject),
              .text(Self.normalizedSubject(m.subject)), .text(m.from.name), .text(m.from.email), .text(SQLiteDB.fold(m.from.display)),
              .blob(try encoder.encode(m.to)), .blob(try encoder.encode(m.cc)), .text((m.to + m.cc).map(\.full).joined(separator: ", ")),
              .date(m.date), .int(m.size), .int(m.flags.rawValue), .bool(m.hasAttachments), .text(m.listUnsubscribe)])
        guard n > 0 else { return nil }
        let id = db.lastID
        try db.run("INSERT INTO messages_fts(rowid,subject,sender,recipients,body) VALUES(?,?,?,?,'')",
                   [.int(id), .text(m.subject), .text(m.from.full), .text((m.to + m.cc).map(\.full).joined(separator: " "))])
        return id
    }

    /// Aplica el estado del servidor a todo lo guardado, respetando los cambios locales que aún no se han enviado.
    public func reconcile(folderID: Int64, server: [UInt32: MessageFlags]) throws {
        guard let f = try folder(id: folderID) else { return }
        let busy = Set(try pending(accountID: f.accountID, ignoringDelay: true).filter { $0.folderPath == f.path }.flatMap(\.uids))
        var dirty = false, removed: [Int64] = []
        try db.transaction {
            for (id, uid, flags) in try db.query("SELECT id, uid, flags FROM messages WHERE folder_id=?", [.int(folderID)],
                                                { ($0.int(0), UInt32($0.int(1)), Int($0.int(2))) }) {
                if busy.contains(uid) { continue }
                if let s = server[uid] {
                    if s.rawValue != flags { try db.run("UPDATE messages SET flags=? WHERE id=?", [.int(s.rawValue), .int(id)]); dirty = true }
                } else { try db.run("DELETE FROM messages WHERE id=?", [.int(id)]); removed.append(id); dirty = true }
            }
        }
        removed.forEach(removeBodyFile)
        if dirty { changed() }
    }

    // MARK: Cuerpos

    private func bodyURL(_ id: Int64) -> URL { bodies.appendingPathComponent("\(id % 100)/\(id).eml") }
    func localURL(_ id: Int64) -> URL { localBodies.appendingPathComponent("\(id % 100)/\(id).eml") }
    /// Un número de fila es de un solo mensaje, así que nunca hay a la vez un archivo en la caché y otro en el almacén.
    func removeBodyFile(_ id: Int64) { for u in [bodyURL(id), localURL(id)] { try? FileManager.default.removeItem(at: u) } }

    public func body(id: Int64) -> Data? {
        guard let owner = (try? db.query("SELECT account_id FROM messages WHERE id=? AND has_body=1", [.int(id)]) { $0.text(0) })?.first else { return nil }
        return try? Data(contentsOf: owner == LocalStore.accountID ? localURL(id) : bodyURL(id), options: .mappedIfSafe)
    }

    public func saveBody(id: Int64, raw: Data) throws {
        guard try db.scalar("SELECT 1 FROM messages WHERE id=?", [.int(id)]) != nil else { return }
        let url = bodyURL(id)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try raw.write(to: url, options: .atomic)
        let p = ParsedMessage(raw: raw)
        try db.transaction { try indexBody(id: id, p) }
        changed()
    }
    func indexBody(id: Int64, _ p: ParsedMessage) throws {
        let text = p.plainText
        try db.run("UPDATE messages SET has_body=1, snippet=?, has_attachments=? WHERE id=?",
                   [.text(HTMLText.snippet(text)), .bool(!p.visibleAttachments.isEmpty), .int(id)])
        try db.run("UPDATE messages_fts SET body=? WHERE rowid=?", [.text(String(text.prefix(200_000))), .int(id)])
    }

    public func missingBodies(folderID: Int64, limit: Int, maxSize: Int) throws -> [(id: Int64, uid: UInt32)] {
        try db.query("SELECT id, uid FROM messages WHERE folder_id=? AND has_body=0 AND hidden=0 AND size<? ORDER BY date DESC LIMIT ?",
                     [.int(folderID), .int(maxSize), .int(limit)]) { ($0.int(0), UInt32($0.int(1))) }
    }

    // MARK: Mensajes: lectura

    private static let columns = """
    id, folder_id, account_id, uid, message_id, thread_id, subject, from_name, from_email, to_json, cc_json, date, size, flags,
    has_attachments, snippet, pinned, snooze_until, list_unsub, has_body
    """
    private func summary(_ r: Row) -> MessageSummary {
        MessageSummary(id: r.int(0), folderID: r.int(1), accountID: r.text(2), uid: UInt32(r.int(3)), messageID: r.text(4), threadID: r.int(5),
                       subject: r.text(6), from: MailAddress(name: r.text(7), email: r.text(8)),
                       to: (try? decoder.decode([MailAddress].self, from: r.blob(9))) ?? [], cc: (try? decoder.decode([MailAddress].self, from: r.blob(10))) ?? [],
                       date: Date(timeIntervalSince1970: r.real(11)), size: Int(r.int(12)), flags: MessageFlags(rawValue: Int(r.int(13))),
                       hasAttachments: r.int(14) == 1, snippet: r.text(15), isPinned: r.int(16) == 1, snoozedUntil: r.date(17),
                       listUnsubscribe: r.text(18), hasBody: r.int(19) == 1)
    }

    private func conditions(_ q: MessageQuery, _ args: inout [SQLValue]) -> [String] {
        var c = ["m.hidden = 0"]
        let now = SQLValue.date(Date())
        if case .snoozed = q.scope { args.append(now); c.append("m.snooze_until > ?") }
        else { args.append(now); c.append("(m.snooze_until IS NULL OR m.snooze_until <= ?)") }
        let notJunk = "f.role NOT IN ('trash','junk')"
        switch q.scope {
        case .folder(let id): args.append(.int(id)); c.append("m.folder_id = ?")
        case .role(let r): args.append(.text(r.rawValue)); c.append("f.role = ?")
        case .flagged: c += [notJunk, "m.flags & 4 != 0"]
        case .snoozed: break
        case .everything: c.append(notJunk)
        case .smart(let s): c.append(notJunk); c.append(Condition.combine(s.conditions, matchAll: s.matchAll, &args) ?? "0")
        }
        for f in q.filters.sorted(by: { $0.rawValue < $1.rawValue }) { c.append(f.sql(&args)) }
        if !q.search.trimmingCharacters(in: .whitespaces).isEmpty { c += SearchExpression(q.search).sql(&args) }
        return c
    }

    public func messages(_ q: MessageQuery) throws -> [MessageSummary] {
        var args: [SQLValue] = []
        let cond = conditions(q, &args).joined(separator: " AND ")
        // Con etiquetas de Gmail un mismo mensaje está en varias carpetas: fuera de una carpeta concreta se muestra una vez.
        let single = if case .folder = q.scope { true } else { false }
        let unique = "account_id || '/' || CASE WHEN message_id='' THEN id ELSE message_id END"
        let part = q.threaded ? "account_id, thread_id" : (single ? "id" : unique)
        var order = "pinned DESC"
        if q.unreadFirst { order += ", (tu > 0) DESC" }
        order += ", \(q.sort.column) \(q.ascending ? "ASC" : "DESC")"
        if q.sort != .date { order += ", date DESC" }
        let sql = """
        SELECT \(Self.columns), tc, tu FROM (
          SELECT m.*, row_number() OVER w AS rn, count(*) OVER (PARTITION BY \(part)) AS tc,
                 sum(m.flags & 1 = 0) OVER (PARTITION BY \(part)) AS tu
          FROM (SELECT m.* FROM messages m JOIN folders f ON f.id = m.folder_id WHERE \(cond)) m
          WINDOW w AS (PARTITION BY \(part) ORDER BY date DESC, id DESC))
        WHERE rn = 1 ORDER BY \(order), id DESC LIMIT ?
        """
        return try db.query(sql, args + [.int(q.limit)]) { r in
            var s = summary(r)
            if q.threaded { s.threadCount = Int(r.int(20)) }
            s.threadUnread = Int(r.int(21))
            return s
        }
    }

    public func count(_ q: MessageQuery, unreadOnly: Bool) throws -> Int {
        var args: [SQLValue] = []
        var c = conditions(q, &args)
        if unreadOnly { c.append("m.flags & 1 = 0") }
        return Int(try db.scalar("SELECT count(*) FROM messages m JOIN folders f ON f.id=m.folder_id WHERE \(c.joined(separator: " AND "))", args) ?? 0)
    }

    public func message(id: Int64) throws -> MessageSummary? {
        try db.query("SELECT \(Self.columns) FROM messages WHERE id=?", [.int(id)], summary).first
    }
    public func messages(ids: [Int64]) throws -> [MessageSummary] { try ids.compactMap { try message(id: $0) } }

    /// Conversación completa, incluidos los enviados, sin duplicados entre carpetas.
    public func thread(of id: Int64) throws -> [MessageSummary] {
        guard let m = try message(id: id) else { return [] }
        let cols = Self.columns.split(separator: ",").map { "m." + $0.trimmingCharacters(in: .whitespacesAndNewlines) }.joined(separator: ",")
        let all = try db.query("""
        SELECT \(cols) FROM messages m JOIN folders f ON f.id=m.folder_id
        WHERE m.account_id=? AND m.thread_id=? AND m.hidden=0 AND (f.role NOT IN ('trash','junk','drafts') OR m.folder_id=?)
        ORDER BY m.date, (m.folder_id=?) DESC
        """, [.text(m.accountID), .int(m.threadID), .int(m.folderID), .int(m.folderID)], summary)
        var seen: Set<String> = []
        let sorted = all.sorted { ($0.folderID == m.folderID ? 0 : 1) < ($1.folderID == m.folderID ? 0 : 1) }
        return sorted.filter { $0.messageID.isEmpty || seen.insert($0.messageID).inserted }.sorted { $0.date < $1.date }
    }

    /// Filas de la conversación dentro de la misma carpeta: sobre ellas actúan archivar, mover y eliminar.
    public func threadRows(_ ids: [Int64]) throws -> [Int64] {
        var out: [Int64] = []
        for id in ids {
            guard let m = try message(id: id) else { continue }
            out += try db.query("SELECT id FROM messages WHERE folder_id=? AND account_id=? AND thread_id=? AND hidden=0",
                                [.int(m.folderID), .text(m.accountID), .int(m.threadID)]) { $0.int(0) }
        }
        return Array(Set(out))
    }

    // MARK: Cambios locales con cola

    func enqueue(_ list: [MessageSummary], op: PendingOp, delay: TimeInterval) throws -> [Int64] {
        var out: [Int64] = []
        for (folderID, group) in Dictionary(grouping: list, by: \.folderID) {
            guard let f = try folder(id: folderID) else { continue }
            try db.run("INSERT INTO pending(account_id,folder_path,rows,uids,op,not_before) VALUES(?,?,?,?,?,?)",
                       [.text(f.accountID), .text(f.path), .blob(try encoder.encode(group.map(\.id))), .blob(try encoder.encode(group.map(\.uid))),
                        .blob(try encoder.encode(op)), .date(Date().addingTimeInterval(delay))])
            out.append(db.lastID)
        }
        return out
    }

    public func setFlags(_ ids: [Int64], add: Bool, flags: MessageFlags) throws {
        let list = try messages(ids: ids).filter { add ? !$0.flags.isSuperset(of: flags) : !$0.flags.isDisjoint(with: flags) }
        guard !list.isEmpty else { return }
        try db.transaction {
            for m in list {
                let f = add ? m.flags.union(flags) : m.flags.subtracting(flags)
                try db.run("UPDATE messages SET flags=? WHERE id=?", [.int(f.rawValue), .int(m.id)])
            }
            _ = try enqueue(list.filter { !$0.isLocal }, op: .flags(add: add, flags: flags), delay: 0)
        }
        changed()
    }

    /// Oculta al instante y deja la operación en espera `undoWindow` segundos para poder deshacerla.
    public func move(_ ids: [Int64], to path: String, undoWindow: TimeInterval) throws -> [Int64] {
        try hideAndEnqueue(ids, op: .move(to: path), undoWindow)
    }
    public func expunge(_ ids: [Int64], undoWindow: TimeInterval) throws -> [Int64] { try hideAndEnqueue(ids, op: .expunge, undoWindow) }

    private func hideAndEnqueue(_ ids: [Int64], op: PendingOp, _ delay: TimeInterval) throws -> [Int64] {
        let list = try messages(ids: ids)
        guard !list.isEmpty else { return [] }
        let ops = try db.transaction {
            for m in list { try db.run("UPDATE messages SET hidden=1 WHERE id=?", [.int(m.id)]) }
            return try enqueue(list, op: op, delay: delay)
        }
        changed()
        return ops
    }

    public func undo(_ ops: [Int64]) throws {
        var copies: [Int64] = []
        try db.transaction {
            for id in ops {
                guard let (rows, op) = try db.query("SELECT rows, op FROM pending WHERE id=? AND attempts=0", [.int(id)], {
                    (try decoder.decode([Int64].self, from: $0.blob(0)), try decoder.decode(PendingOp.self, from: $0.blob(1)))
                }).first else { continue }
                for r in rows {
                    if case .relocate(let from) = op { try db.run("UPDATE messages SET folder_id=? WHERE id=?", [.int(from), .int(r)]) }
                    else { try db.run("UPDATE messages SET hidden=0 WHERE id=?", [.int(r)]) }
                }
                if case .stash(let c) = op {
                    // La copia local sobra solo si el original sigue estando.
                    guard try db.scalar("SELECT count(*) FROM messages WHERE id IN (\(rows.map(String.init).joined(separator: ",")))") == Int64(rows.count) else { continue }
                    for r in c { try db.run("DELETE FROM messages WHERE id=? AND account_id='local'", [.int(r)]) }
                    copies += c
                }
                try db.run("DELETE FROM pending WHERE id=?", [.int(id)])
            }
        }
        copies.forEach(removeBodyFile)
        changed()
    }

    /// Fija cuándo puede ejecutarse lo que estaba retenido.
    func release(_ ops: [Int64], after delay: TimeInterval) throws {
        for id in ops { try db.run("UPDATE pending SET not_before=? WHERE id=? AND attempts=0", [.date(Date().addingTimeInterval(delay)), .int(id)]) }
    }

    public func pending(accountID: String, ignoringDelay: Bool = false) throws -> [PendingItem] {
        try db.query("SELECT id, folder_path, rows, uids, op, attempts FROM pending WHERE account_id=? AND not_before<=? ORDER BY id",
                     [.text(accountID), .date(ignoringDelay ? .distantFuture : Date())]) { r in
            PendingItem(id: r.int(0), folderPath: r.text(1), rows: try decoder.decode([Int64].self, from: r.blob(2)),
                        uids: try decoder.decode([UInt32].self, from: r.blob(3)), op: try decoder.decode(PendingOp.self, from: r.blob(4)), attempts: Int(r.int(5)))
        }
    }

    /// Marca que se va a intentar, para que ya no pueda deshacerse. Falso si el usuario la deshizo antes.
    public func begin(_ item: PendingItem) throws -> Bool {
        try db.run("UPDATE pending SET attempts=attempts+1 WHERE id=?", [.int(item.id)]) > 0
    }

    public func finish(_ item: PendingItem) throws {
        try db.transaction {
            try db.run("DELETE FROM pending WHERE id=?", [.int(item.id)])
            if item.op.removesRows { for r in item.rows { try db.run("DELETE FROM messages WHERE id=?", [.int(r)]) } }
        }
        if item.op.removesRows { item.rows.forEach(removeBodyFile) }
        changed()
    }

    /// El servidor la rechazó: se revierte lo visible.
    public func reject(_ item: PendingItem) throws {
        try db.transaction {
            try db.run("DELETE FROM pending WHERE id=?", [.int(item.id)])
            for r in item.rows { try db.run("UPDATE messages SET hidden=0 WHERE id=?", [.int(r)]) }
        }
        changed()
    }

    // MARK: Estado solo local

    public func setPinned(_ ids: [Int64], _ on: Bool) throws {
        for id in ids { try db.run("UPDATE messages SET pinned=? WHERE id=?", [.bool(on), .int(id)]) }
        changed()
    }
    public func snooze(_ ids: [Int64], until: Date?) throws {
        for id in ids { try db.run("UPDATE messages SET snooze_until=? WHERE id=?", [.date(until), .int(id)]) }
        changed()
    }
    public func nextSnooze() throws -> Date? { try db.query("SELECT min(snooze_until) FROM messages WHERE snooze_until IS NOT NULL") { $0.date(0) }.first ?? nil }
    /// Mensajes cuyo aplazamiento acaba de vencer.
    public func wakeSnoozed() throws -> [MessageSummary] {
        let list = try db.query("SELECT \(Self.columns) FROM messages WHERE snooze_until<=?", [.date(Date())], summary)
        guard !list.isEmpty else { return [] }
        try snooze(list.map(\.id), until: nil)
        try setFlags(list.map(\.id), add: false, flags: .seen)
        return list
    }

    // MARK: Reglas

    public func matching(_ rule: MailRule, among ids: [Int64]) throws -> [Int64] {
        guard !ids.isEmpty else { return [] }
        var args: [SQLValue] = []
        guard let c = Condition.combine(rule.conditions, matchAll: rule.matchAll, &args) else { return [] }
        return try db.query("SELECT m.id FROM messages m WHERE \(c) AND m.id IN (\(ids.map(String.init).joined(separator: ",")))", args) { $0.int(0) }
    }

    public func ids(folderID: Int64) throws -> [Int64] { try db.query("SELECT id FROM messages WHERE folder_id=? AND hidden=0", [.int(folderID)]) { $0.int(0) } }

    // MARK: Contactos

    /// La agenda la lleva el usuario; `contacts` se aprende sola de los envíos.
    public func agenda() throws -> [ContactCard] {
        try db.query("SELECT card FROM agenda") { $0.blob(0) }.compactMap { try? decoder.decode(ContactCard.self, from: $0) }.sorted { $0.sortKey < $1.sortKey }
    }
    public func save(cards: [ContactCard]) throws {
        try db.transaction { for c in cards { try db.run("INSERT OR REPLACE INTO agenda VALUES(?,?)", [.text(c.id), .blob(try encoder.encode(c))]) } }
    }
    public func delete(cards ids: [String]) throws { try db.transaction { for i in ids { try db.run("DELETE FROM agenda WHERE id=?", [.text(i)]) } } }

    private func learnContact(_ a: MailAddress, date: Date) throws {
        guard a.email.contains("@") else { return }
        try db.run("""
        INSERT INTO contacts VALUES(?,?,1,?) ON CONFLICT(email) DO UPDATE SET uses=uses+1, last=max(last,excluded.last),
        name=CASE WHEN excluded.name!='' THEN excluded.name ELSE name END
        """, [.text(a.email.lowercased()), .text(a.name), .date(date)])
    }
    public func learn(_ list: [MailAddress]) throws { for a in list { try learnContact(a, date: Date()) } }

    public func contacts(matching text: String, limit: Int = 8) throws -> [Contact] {
        let f = SQLiteDB.fold(text.trimmingCharacters(in: .whitespaces)).replacingOccurrences(of: "%", with: "").replacingOccurrences(of: "_", with: "\\_")
        guard !f.isEmpty else { return [] }
        // Primero a quienes se ha escrito; después, remitentes recibidos.
        return try db.query("""
        SELECT email, name, uses FROM (
          SELECT email, name, uses, last FROM contacts
          UNION ALL
          SELECT lower(from_email), max(from_name), 0, max(date) FROM messages
          WHERE list_unsub='' AND lower(from_email) NOT IN (SELECT email FROM contacts) GROUP BY lower(from_email))
        WHERE email LIKE ? ESCAPE '\\' OR fold(name) LIKE ? ESCAPE '\\' OR fold(name) LIKE ? ESCAPE '\\'
        ORDER BY uses DESC, last DESC LIMIT ?
        """, [.text(f + "%"), .text(f + "%"), .text("% " + f + "%"), .int(limit)]) { Contact(email: $0.text(0), name: $0.text(1), uses: Int($0.int(2))) }
    }

    /// Contactos más usados, para el autocompletado instantáneo del redactor.
    public func topContacts(limit: Int = 3000) throws -> [Contact] {
        try db.query("""
        SELECT email, name, uses FROM (
          SELECT email, name, uses, last FROM contacts
          UNION ALL
          SELECT lower(from_email), max(from_name), 0, max(date) FROM messages
          WHERE list_unsub='' AND from_email!='' AND lower(from_email) NOT IN (SELECT email FROM contacts) GROUP BY lower(from_email))
        ORDER BY uses DESC, last DESC LIMIT ?
        """, [.int(limit)]) { Contact(email: $0.text(0), name: $0.text(1), uses: Int($0.int(2))) }
    }

    // MARK: Borradores y bandeja de salida

    public func save(draft: Draft) throws {
        try db.run("INSERT INTO drafts VALUES(?,?,?) ON CONFLICT(id) DO UPDATE SET draft=excluded.draft, updated=excluded.updated",
                   [.text(draft.id), .blob(try encoder.encode(draft)), .date(Date())])
    }
    public func deleteDraft(id: String) throws { try db.run("DELETE FROM drafts WHERE id=?", [.text(id)]) }
    public func localDrafts() throws -> [Draft] {
        try db.query("SELECT draft FROM drafts ORDER BY updated DESC") { $0.blob(0) }.compactMap { try? decoder.decode(Draft.self, from: $0) }
    }

    public func queue(_ draft: Draft, at date: Date) throws {
        try db.transaction {
            try db.run("INSERT OR REPLACE INTO outbox VALUES(?,?,?,?,'queued',NULL)",
                       [.text(draft.id), .text(draft.accountID), .blob(try encoder.encode(draft)), .date(date)])
            try deleteDraft(id: draft.id)
        }
        changed()
    }
    public func outbox() throws -> [OutboxItem] {
        try db.query("SELECT id, draft, send_at, state, error FROM outbox ORDER BY send_at") { r in
            OutboxItem(id: r.text(0), draft: try decoder.decode(Draft.self, from: r.blob(1)), sendAt: Date(timeIntervalSince1970: r.real(2)),
                       state: OutboxItem.State(rawValue: r.text(3)) ?? .failed, error: r.isNull(4) ? nil : r.text(4))
        }
    }
    /// Reserva el siguiente envío vencido. El cambio de estado es atómico: no puede salir dos veces ni tras cancelarse.
    public func claimDue() throws -> OutboxItem? {
        guard let item = try outbox().first(where: { $0.state == .queued && $0.sendAt <= Date() }) else { return nil }
        guard try db.run("UPDATE outbox SET state='sending' WHERE id=? AND state='queued'", [.text(item.id)]) > 0 else { return nil }
        changed()
        return item
    }
    public func nextSend() throws -> Date? { try outbox().filter { $0.state == .queued }.map(\.sendAt).min() }
    /// Retira un envío que aún no ha empezado y lo devuelve para seguir editándolo.
    public func cancelSend(id: String) throws -> Draft? {
        guard let item = try outbox().first(where: { $0.id == id && $0.state != .sending }) else { return nil }
        try db.run("DELETE FROM outbox WHERE id=?", [.text(id)])
        try save(draft: item.draft)
        changed()
        return item.draft
    }
    public func sendSucceeded(id: String) throws { try db.run("DELETE FROM outbox WHERE id=?", [.text(id)]); changed() }
    public func sendFailed(id: String, error: String, retryAt: Date?) throws {
        if let retryAt { try db.run("UPDATE outbox SET state='queued', error=?, send_at=? WHERE id=?", [.text(error), .date(retryAt), .text(id)]) }
        else { try db.run("UPDATE outbox SET state='failed', error=? WHERE id=?", [.text(error), .text(id)]) }
        changed()
    }
}
