import Foundation

/// Almacén local: carpetas que solo existen en este equipo, para vaciar los buzones sin perder el correo.
/// Por dentro es una cuenta más, sin servidor, así que lectura, búsqueda, hilos y orden funcionan igual.
public enum LocalStore {
    public static let accountID = "local"
    static let trashPath = "#papelera"
    static let delimiter = "/"
}

extension Folder {
    public var isLocal: Bool { accountID == LocalStore.accountID }
}
extension MessageSummary {
    public var isLocal: Bool { accountID == LocalStore.accountID }
}

/// Un mensaje completo que se va a guardar en el almacén.
public struct LocalMail: Sendable {
    public var raw: Data
    public var flags: MessageFlags
    /// Nada para tomar la del propio mensaje.
    public var date: Date?
    public var original: MessageSummary?
    public init(raw: Data, flags: MessageFlags, date: Date? = nil, original: MessageSummary? = nil) {
        self.raw = raw; self.flags = flags; self.date = date; self.original = original
    }
}

extension MailStore {
    /// La fila de cuenta que exigen las carpetas. `accounts()` no la devuelve.
    static let localRow = """
    INSERT OR IGNORE INTO accounts VALUES('local', -1, '{}');
    INSERT OR IGNORE INTO folders(account_id,path,name,delimiter,role,selectable) VALUES('local','#papelera','Papelera','/','trash',1);
    """

    // MARK: Carpetas

    @discardableResult
    public func createLocalFolder(named name: String, parent: Folder? = nil) throws -> Folder {
        let path = try localPath(name, under: parent?.path)
        guard try folder(accountID: LocalStore.accountID, path: path) == nil else { throw MailError.storage("ya hay una carpeta «\(name)» en ese sitio") }
        try db.run("INSERT INTO folders(account_id,path,name,delimiter,role,selectable) VALUES('local',?,?,'/','other',1)", [.text(path), .text(name)])
        changed()
        return try folder(accountID: LocalStore.accountID, path: path)!
    }
    /// La carpeta con esa ruta de nombres, creando lo que falte.
    public func localFolder(_ names: [String]) throws -> Folder {
        var f: Folder?
        for n in names {
            let path = try localPath(n, under: f?.path)
            f = try folder(accountID: LocalStore.accountID, path: path) ?? createLocalFolder(named: n, parent: f)
        }
        guard let f else { throw MailError.storage("falta el nombre de la carpeta") }
        return f
    }
    private func localPath(_ name: String, under parent: String?) throws -> String {
        guard !name.isEmpty, !name.contains(LocalStore.delimiter), !name.hasPrefix("#") else { throw MailError.storage("nombre de carpeta no válido; no puede llevar «/» ni empezar por «#»") }
        return (parent.map { $0 + LocalStore.delimiter } ?? "") + MailboxName.encode(name)
    }

    public func renameLocalFolder(_ f: Folder, to name: String) throws {
        let new = try localPath(name, under: f.parentPath)
        guard new != f.path else { return }
        guard try folder(accountID: LocalStore.accountID, path: new) == nil else { throw MailError.storage("ya hay una carpeta «\(name)» en ese sitio") }
        try db.transaction {
            for sub in try localBranch(f) { try db.run("UPDATE folders SET path=? WHERE id=?", [.text(new + sub.path.dropFirst(f.path.count)), .int(sub.id)]) }
            try db.run("UPDATE folders SET name=? WHERE id=?", [.text(name), .int(f.id)])
        }
        changed()
    }

    /// Borra la carpeta y sus subcarpetas. Los mensajes van a la papelera local: aquí no hay otra copia.
    public func deleteLocalFolder(_ f: Folder) throws {
        guard f.isLocal, f.role != .trash, let trash = try folder(accountID: LocalStore.accountID, role: .trash) else { return }
        try flushLocal(ignoringDelay: true)
        try db.transaction {
            for sub in try localBranch(f) {
                try db.run("UPDATE messages SET folder_id=? WHERE folder_id=?", [.int(trash.id), .int(sub.id)])
                try db.run("DELETE FROM folders WHERE id=?", [.int(sub.id)])
            }
        }
        changed()
    }
    /// La carpeta y todo lo que cuelga de ella, primero la de arriba.
    public func localBranch(_ f: Folder) throws -> [Folder] {
        try folders(accountID: LocalStore.accountID).filter { $0.path == f.path || $0.path.hasPrefix(f.path + LocalStore.delimiter) }.sorted { $0.path < $1.path }
    }

    // MARK: Mensajes

    /// Guarda los mensajes enteros en disco. Si algo falla no queda ninguno a medias.
    @discardableResult
    public func addLocal(_ list: [LocalMail], to folder: Folder) throws -> [Int64] {
        try saveLocal(list, to: folder) { $0 }
    }

    /// Guarda una copia local y, en la misma operación, pone en cola el borrado de los originales en el servidor.
    /// Devuelve los identificadores con los que deshacer.
    public func stash(_ list: [LocalMail], to folder: Folder, undoWindow: TimeInterval) throws -> [Int64] {
        try saveLocal(list, to: folder) { copies in
            var ops: [Int64] = []
            let pairs = zip(list, copies).compactMap { m, copy in m.original.map { ($0, copy) } }
            for (folderID, group) in Dictionary(grouping: pairs, by: \.0.folderID) {
                guard let f = try self.folder(id: folderID) else { throw MailError.notFound("la carpeta de origen") }
                for (m, _) in group { try db.run("UPDATE messages SET hidden=1 WHERE id=?", [.int(m.id)]) }
                try db.run("INSERT INTO pending(account_id,folder_path,rows,uids,op,not_before) VALUES(?,?,?,?,?,?)",
                           [.text(f.accountID), .text(f.path), .blob(try encoder.encode(group.map(\.0.id))), .blob(try encoder.encode(group.map(\.0.uid))),
                            .blob(try encoder.encode(PendingOp.stash(copies: group.map(\.1)))), .date(Date().addingTimeInterval(undoWindow))])
                ops.append(db.lastID)
            }
            return ops
        }
    }

    private func saveLocal<T>(_ list: [LocalMail], to folder: Folder, then: ([Int64]) throws -> T) throws -> T {
        guard folder.isLocal else { throw MailError.storage("la carpeta no es local") }
        // El original se borrará después: esto tiene que estar en el disco de verdad, no en una caché del sistema.
        try db.exec("PRAGMA synchronous=FULL")
        defer { try? db.exec("PRAGMA synchronous=NORMAL") }
        var written: [Int64] = []
        do {
            let out = try db.transaction {
                var uid = try db.scalar("SELECT ifnull(max(uid),0) FROM messages WHERE account_id='local'") ?? 0
                for m in list {
                    guard !m.raw.isEmpty else { throw MailError.storage("el mensaje está vacío") }
                    uid += 1
                    let p = ParsedMessage(raw: m.raw), o = m.original
                    let head = FetchedMessage(uid: UInt32(uid), flags: m.flags, received: m.date, size: m.raw.count, headers: p.headers, hasAttachments: !p.visibleAttachments.isEmpty)
                    guard let id = try insertRow(head, folder: folder) else { throw MailError.storage("no se pudo guardar «\(head.subject)»") }
                    written.append(id)
                    try writeLocalFile(id, m.raw)
                    try indexBody(id: id, p)
                    if let o { try db.run("UPDATE messages SET date=?, pinned=?, snooze_until=? WHERE id=?", [.date(o.date), .bool(o.isPinned), .date(o.snoozedUntil), .int(id)]) }
                }
                return try then(written)
            }
            changed()
            return out
        } catch {
            for id in written { try? FileManager.default.removeItem(at: localURL(id)) }
            throw error
        }
    }

    private func writeLocalFile(_ id: Int64, _ raw: Data) throws {
        let url = localURL(id)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try raw.write(to: url, options: .atomic)
        let h = try FileHandle(forUpdating: url)
        defer { try? h.close() }
        try h.synchronize()
        guard try h.readToEnd() ?? Data() == raw else { throw MailError.storage("la copia en el disco no coincide con el original") }
    }

    /// Entre carpetas locales es inmediato; se anota de dónde venían para poder deshacerlo.
    func relocate(_ ids: [Int64], to folder: Folder, undoWindow: TimeInterval) throws -> [Int64] {
        let list = try messages(ids: ids).filter { $0.isLocal && $0.folderID != folder.id }
        guard !list.isEmpty else { return [] }
        let ops = try db.transaction {
            for m in list { try db.run("UPDATE messages SET folder_id=? WHERE id=?", [.int(folder.id), .int(m.id)]) }
            return try Dictionary(grouping: list, by: \.folderID).flatMap { from, group in try enqueue(group, op: .relocate(from: from), delay: undoWindow) }
        }
        changed()
        return ops
    }

    /// Da por definitivo lo que ya no se puede deshacer.
    public func flushLocal(ignoringDelay: Bool = false) throws {
        for item in try pending(accountID: LocalStore.accountID, ignoringDelay: ignoringDelay) where try begin(item) { try finish(item) }
    }

    /// Quita del almacén lo que ya se ha entregado a un servidor.
    func removeLocal(_ ids: [Int64]) throws {
        for id in ids where try db.run("DELETE FROM messages WHERE id=? AND account_id='local'", [.int(id)]) > 0 { removeBodyFile(id) }
        changed()
    }

    /// Mensajes de una carpeta, sin repetidos: sirve para no importar dos veces lo mismo.
    public func messageIDs(folderID: Int64) throws -> Set<String> {
        Set(try db.query("SELECT message_id FROM messages WHERE folder_id=? AND message_id<>''", [.int(folderID)]) { $0.text(0) })
    }
}

/// Avance de una tarea larga: mover, exportar o importar.
public typealias MailProgress = @Sendable (_ done: Int, _ total: Int) async -> Void

public struct StashResult: Sendable {
    public var ops: [Int64] = []
    public var saved = 0
    public var bytes = 0
    /// Lo que impidió terminar; lo ya guardado se conserva y lo demás sigue en su sitio.
    public var failure: String?
    public var failed = 0
}

extension MailService {
    /// Guarda en el equipo los mensajes, de la cuenta que sean, y los quita del servidor para liberar espacio.
    /// El original solo se borra cuando la copia completa ya está en el disco.
    public func stash(_ ids: [Int64], to folder: Folder, undoWindow: TimeInterval = 6, progress: MailProgress? = nil) async throws -> StashResult {
        let all = try await store.messages(ids: ids).filter { $0.folderID != folder.id }
        var r = StashResult()
        r.ops = try await store.relocate(all.filter(\.isLocal).map(\.id), to: folder, undoWindow: undoWindow)
        r.saved = all.filter(\.isLocal).count
        let remote = all.filter { !$0.isLocal }
        // Mientras dura la descarga no se borra nada; el plazo para deshacer cuenta desde el final.
        let hold: TimeInterval = 1800
        var batch: [LocalMail] = [], size = 0
        do {
            for (i, m) in remote.enumerated() {
                try Task.checkCancellation()
                await progress?(i, remote.count)
                do {
                    let raw = try await body(of: m)
                    // Una copia equivocada costaría el original: tiene que ser el mismo mensaje.
                    let found = HeaderCoding.messageIDs(ParsedMessage(raw: raw).headers["Message-ID"] ?? "").first ?? ""
                    guard !raw.isEmpty, m.messageID.isEmpty || found == m.messageID else { throw MailError.notFound("el contenido completo de «\(m.subject)»") }
                    batch.append(LocalMail(raw: raw, flags: m.flags, date: m.date, original: m)); size += raw.count
                } catch let e as MailError {
                    switch e {
                    case .notFound, .server: r.failed += 1; r.failure = e.localizedDescription; continue // este no; los demás sí
                    default: throw e
                    }
                }
                if batch.count >= 25 || size > 20_000_000 { let b = batch; batch = []; size = 0; try await save(b, to: folder, hold, &r) }
            }
            let b = batch; batch = []
            try await save(b, to: folder, hold, &r)
        } catch {
            try? await save(batch, to: folder, hold, &r)
            if !(error is CancellationError) { r.failure = error.localizedDescription }
        }
        await progress?(remote.count, remote.count)
        try await store.release(r.ops, after: undoWindow)
        flushSoon(Set(all.map(\.accountID)), after: undoWindow)
        return r
    }

    private func save(_ batch: [LocalMail], to folder: Folder, _ hold: TimeInterval, _ r: inout StashResult) async throws {
        guard !batch.isEmpty else { return }
        r.ops += try await store.stash(batch, to: folder, undoWindow: hold)
        r.saved += batch.count; r.bytes += batch.map(\.raw.count).reduce(0, +)
    }

    /// Devuelve a una cuenta mensajes del almacén. Cada uno se quita de aquí cuando el servidor confirma que lo tiene.
    public func upload(_ ids: [Int64], to folder: Folder, progress: MailProgress? = nil) async throws -> Int {
        let list = try await store.messages(ids: ids).filter(\.isLocal)
        var done = 0
        defer { Task { await open(folderID: folder.id) } }
        for m in list {
            try Task.checkCancellation()
            await progress?(done, list.count)
            guard let raw = await store.body(id: m.id) else { throw MailError.notFound("el archivo de «\(m.subject)»") }
            try await upload(raw, to: folder, flags: m.flags, date: m.date)
            try await store.removeLocal([m.id])
            done += 1
        }
        await progress?(done, list.count)
        return done
    }
}
