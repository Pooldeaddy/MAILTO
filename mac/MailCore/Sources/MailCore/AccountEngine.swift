import Foundation

public enum AccountStatus: Sendable, Equatable {
    case idle, connecting, syncing, online
    case offline(String)
    case needsLogin(String)
}

public enum MailEvent: Sendable {
    case status(accountID: String, AccountStatus)
    case newMessages([MessageSummary])
    case snoozeEnded([MessageSummary])
    case sent(Draft)
    case error(String)
}

/// Sincroniza una cuenta. Usa una conexión para trabajar y otra que solo escucha avisos (IDLE) de la bandeja de entrada.
public actor AccountEngine {
    public private(set) var account: Account
    private let store: MailStore
    private let credentials: CredentialProvider
    private let rules: @Sendable () async -> [MailRule]
    private let emit: @Sendable (MailEvent) -> Void
    private let mutex = AsyncMutex()
    private var client: IMAPClient?
    private var idleClient: IMAPClient?
    private var loop: Task<Void, Never>?
    public private(set) var status: AccountStatus = .idle

    init(account: Account, store: MailStore, credentials: CredentialProvider,
         rules: @escaping @Sendable () async -> [MailRule], emit: @escaping @Sendable (MailEvent) -> Void) {
        self.account = account; self.store = store; self.credentials = credentials; self.rules = rules; self.emit = emit
    }

    public func start() {
        guard loop == nil else { return }
        loop = Task { [weak self] in await self?.run() }
    }

    public func stop() {
        loop?.cancel(); loop = nil
        client?.close(); client = nil
        idleClient?.close(); idleClient = nil
        set(.idle)
    }

    public func restart() { stop(); start() }

    private func set(_ s: AccountStatus) {
        guard status != s else { return }
        status = s
        emit(.status(accountID: account.id, s))
    }

    private func run() async {
        var backoff = 5.0
        while !Task.isCancelled {
            do {
                try await syncAll()
                backoff = 5
                try await waitForChanges()
            } catch is CancellationError { return } catch {
                if Task.isCancelled { return }
                client?.close(); client = nil
                idleClient?.close(); idleClient = nil
                var pause = backoff
                switch error as? MailError {
                case .authentication?, .oauthNotConfigured?:
                    set(.needsLogin(error.localizedDescription)); pause = 900
                default:
                    set(.offline(error.localizedDescription)); backoff = min(backoff * 2, 300)
                }
                try? await Task.sleep(for: .seconds(pause))
            }
        }
    }

    // MARK: Conexión

    private func connectedClient() async throws -> IMAPClient {
        if let client { return client }
        set(.connecting)
        let c = IMAPClient(account: account)
        do { try await c.connect(user: account.imapUser, credential: try await credentials.credential(for: account)) }
        catch { c.close(); throw error }
        client = c
        return c
    }

    /// Ejecuta en exclusiva sobre la conexión de trabajo; reintenta una vez si se había caído.
    private func perform<T: Sendable>(_ path: String? = nil, urgent: Bool = false, _ body: (IMAPClient) async throws -> T) async throws -> T {
        try await mutex.run(urgent: urgent) {
            var retried = false
            while true {
                let hadClient = client != nil
                let c = try await connectedClient()
                do {
                    if let path { try await c.ensureSelected(path) }
                    return try await body(c)
                } catch let e as MailError {
                    switch e {
                    case .connection, .protocolError:
                        c.close(); client = nil
                        if hadClient && !retried && !Task.isCancelled { retried = true; continue }
                    default: break
                    }
                    throw e
                }
            }
        }
    }

    private func waitForChanges() async throws {
        let deadline = Date().addingTimeInterval(Double(max(1, account.checkIntervalMinutes)) * 60)
        let supportsIdle = await client?.capabilities.contains("IDLE") ?? false
        guard supportsIdle, let inbox = try await store.folder(accountID: account.id, role: .inbox) else {
            try await Task.sleep(until: .now + .seconds(deadline.timeIntervalSinceNow), clock: .continuous)
            return
        }
        while Date() < deadline {
            try Task.checkCancellation()
            let c: IMAPClient
            if let i = idleClient { c = i } else {
                c = IMAPClient(account: account)
                do {
                    try await c.connect(user: account.imapUser, credential: try await credentials.credential(for: account))
                    _ = try await c.select(inbox.path)
                } catch { c.close(); throw error }
                idleClient = c
                // Algo pudo llegar entre la sincronización y la escucha.
                try await sync(folderID: inbox.id)
            }
            do {
                if try await c.idle(maxDuration: min(540, max(1, deadline.timeIntervalSinceNow))) {
                    try await sync(folderID: inbox.id)
                    try await prefetch(folderID: inbox.id, limit: 20)
                }
            } catch { c.close(); idleClient = nil; throw error }
        }
    }

    // MARK: Sincronización

    public func syncAll() async throws {
        let remote = try await perform { try await $0.listFolders() }
        set(.syncing)
        try await store.syncFolderList(accountID: account.id, remote: remote)
        let folders = try await store.folders(accountID: account.id).filter(\.selectable)
        // «Todos» y «Destacados» de Gmail duplican el resto: solo se sincronizan al abrirlos.
        for f in folders where f.role != .all && f.role != .flagged {
            try Task.checkCancellation()
            do { try await sync(folderID: f.id) } catch MailError.server(let m) {
                if f.role == .inbox { throw MailError.server(m) } // una carpeta compartida ilegible no detiene al resto
            }
        }
        set(.online)
        for f in folders where [.inbox, .sent, .drafts].contains(f.role) || f.total < 50 {
            try await prefetch(folderID: f.id, limit: f.role == .inbox ? 150 : 25)
        }
    }

    public func sync(folderID: Int64) async throws {
        try await flush()
        try await pull(folderID: folderID)
    }

    private func pull(folderID: Int64) async throws {
        guard let folder = try await store.folder(id: folderID), folder.selectable else { return }
        let store = self.store
        let wanted = folder.role == .inbox ? account.initialSyncCount : min(account.initialSyncCount, 250)
        let (fresh, initial): ([Int64], Bool) = try await perform(urgent: folder.role == .inbox) { c in
            let sel = try await c.select(folder.path)
            if folder.uidValidity != 0, sel.uidValidity != folder.uidValidity { try await store.clear(folderID: folder.id) }
            var ids: [Int64] = []
            let range = try await store.uidRange(folderID: folder.id)
            if let range {
                if sel.uidNext == 0 || sel.uidNext > range.max + 1 {
                    // «n:*» devuelve siempre el último mensaje, aunque sea anterior a n.
                    let new = try await c.fetchHeaders("\(range.max + 1):*").filter { $0.uid > range.max }
                    ids = try await store.insert(new, folder: folder)
                }
                let unchanged = sel.highestModSeq != 0 && sel.highestModSeq == folder.highestModSeq && sel.exists == folder.serverCount
                if !unchanged {
                    let known = try await store.knownUIDs(folderID: folder.id).sorted()
                    var flags: [UInt32: MessageFlags] = [:]
                    for start in stride(from: 0, to: known.count, by: 800) {
                        flags.merge(try await c.fetchFlags(IMAPClient.uidSet(Array(known[start..<min(start + 800, known.count)])))) { $1 }
                    }
                    try await store.reconcile(folderID: folder.id, server: flags)
                }
            } else if sel.exists > 0 {
                var top = sel.exists
                let floor = max(1, sel.exists - wanted + 1)
                while top >= floor { // lo más reciente primero
                    let bottom = max(floor, top - 199)
                    ids += try await store.insert(try await c.fetchHeaders("\(bottom):\(top)", bySequence: true), folder: folder)
                    top = bottom - 1
                }
            }
            try await store.updateSyncState(folderID: folder.id, sel)
            return (ids, range == nil)
        }
        if folder.role == .inbox, !initial, !fresh.isEmpty { try await arrived(fresh) }
    }

    private func arrived(_ ids: [Int64]) async throws {
        let active = await rules()
        let muted = try await apply(rules: active, to: ids)
        let list = try await store.messages(ids: ids).filter { $0.isUnread && !muted.contains($0.id) }
        if !list.isEmpty, account.notificationsEnabled { emit(.newMessages(list)) }
    }

    /// Devuelve los mensajes que no deben avisar.
    @discardableResult
    public func apply(rules: [MailRule], to ids: [Int64]) async throws -> Set<Int64> {
        let mine = rules.filter { $0.isEnabled && ($0.accountID == nil || $0.accountID == account.id) }
        guard !mine.isEmpty, !ids.isEmpty else { return [] }
        // Las condiciones sobre el contenido necesitan el cuerpo descargado.
        if mine.contains(where: { $0.conditions.contains { $0.field == .body } }) {
            for id in ids { _ = try? await body(messageID: id) }
        }
        var remaining = Set(ids), quiet: Set<Int64> = []
        for rule in mine {
            let hits = try await store.matching(rule, among: Array(remaining))
            guard !hits.isEmpty else { continue }
            var gone = false
            for a in rule.actions {
                switch a.kind {
                case .markRead: try await store.setFlags(hits, add: true, flags: .seen)
                case .flag: try await store.setFlags(hits, add: true, flags: .flagged)
                case .pin: try await store.setPinned(hits, true)
                case .mute: quiet.formUnion(hits)
                case .move, .archive, .trash:
                    guard !gone else { continue }
                    let path: String? = switch a.kind {
                    case .move: try await store.folder(accountID: account.id, path: a.folderPath)?.path
                    case .archive: try await archivePath()
                    default: try await store.folder(accountID: account.id, role: .trash)?.path
                    }
                    guard let path else { continue }
                    _ = try await store.move(hits, to: path, undoWindow: 0)
                    gone = true; quiet.formUnion(hits)
                }
            }
            if gone || rule.stopProcessing { remaining.subtract(hits) }
        }
        try await flush()
        return quiet
    }

    /// Aplica las reglas a lo que ya está en la bandeja, a petición del usuario.
    public func runRulesOnInbox() async throws {
        guard let inbox = try await store.folder(accountID: account.id, role: .inbox) else { return }
        try await apply(rules: await rules(), to: try await store.ids(folderID: inbox.id))
    }

    private func prefetch(folderID: Int64, limit: Int) async throws {
        guard let f = try await store.folder(id: folderID) else { return }
        for m in try await store.missingBodies(folderID: folderID, limit: limit, maxSize: 1_000_000) {
            try Task.checkCancellation()
            if let raw = try await perform(f.path, { try await $0.fetchBody(uid: m.uid) }) { try await store.saveBody(id: m.id, raw: raw) }
        }
    }

    public func body(messageID id: Int64) async throws -> Data {
        if let d = await store.body(id: id) { return d }
        guard let m = try await store.message(id: id), let f = try await store.folder(id: m.folderID) else { throw MailError.notFound("el mensaje") }
        guard let raw = try await perform(f.path, urgent: true, { try await $0.fetchBody(uid: m.uid) }) else {
            throw MailError.notFound("el mensaje ya no está en el servidor")
        }
        try await store.saveBody(id: id, raw: raw)
        return raw
    }

    /// Descarga `count` mensajes anteriores. Devuelve cuántos había.
    public func loadOlder(folderID: Int64, count: Int = 250) async throws -> Int {
        guard let f = try await store.folder(id: folderID) else { return 0 }
        let store = self.store
        return try await perform(f.path, urgent: true) { c in
            let known = try await store.knownUIDs(folderID: folderID)
            let missing = try await c.search([.raw("ALL")]).filter { !known.contains($0) }.suffix(count)
            return try await Self.fetch(Array(missing), c, store, f)
        }
    }

    public func searchServer(_ expression: SearchExpression, folderID: Int64, limit: Int = 200) async throws -> Int {
        guard let f = try await store.folder(id: folderID), f.selectable else { return 0 }
        let store = self.store
        return try await perform(f.path, urgent: true) { c in
            let known = try await store.knownUIDs(folderID: folderID)
            let missing = try await c.search(expression.imapCriteria).filter { !known.contains($0) }.suffix(limit)
            return try await Self.fetch(Array(missing), c, store, f)
        }
    }

    private static func fetch(_ uids: [UInt32], _ c: IMAPClient, _ store: MailStore, _ f: Folder) async throws -> Int {
        for start in stride(from: 0, to: uids.count, by: 200) {
            let set = IMAPClient.uidSet(Array(uids[start..<min(start + 200, uids.count)]))
            try await store.insert(try await c.fetchHeaders(set), folder: f)
        }
        return uids.count
    }

    // MARK: Cola de operaciones

    public func flush() async throws {
        let store = self.store, accountID = account.id, emit = self.emit
        guard try await !store.pending(accountID: accountID).isEmpty else { return }
        let gone = try await store.folder(accountID: accountID, role: .all) == nil ? nil : try await store.folder(accountID: accountID, role: .trash)?.path
        let touched: Set<String> = try await perform { c in
            var touched: Set<String> = []
            for item in try await store.pending(accountID: accountID) {
                guard try await store.begin(item) else { continue }
                do {
                    try await c.ensureSelected(item.folderPath)
                    switch item.op {
                    case .flags(let add, let flags): try await c.store(uids: item.uids, add: add, flags: flags)
                    case .move(let path): try await c.move(uids: item.uids, to: path); touched.insert(path)
                    case .expunge: try await c.expunge(uids: item.uids)
                    case .stash:
                        // En Gmail, borrar de una carpeta solo quita la etiqueta y el mensaje sigue ocupando en «Todos»: hay que pasarlo por la papelera.
                        if let gone, item.folderPath != gone {
                            let there = try await c.move(uids: item.uids, to: gone)
                            // Ya está en la papelera: si no se deja vaciar, la vacía el servidor pasado su plazo.
                            do { try await c.ensureSelected(gone); try await c.expunge(uids: there) } catch MailError.server {}
                        } else { try await c.expunge(uids: item.uids) }
                    case .relocate: break // solo entre carpetas locales, que no pasan por aquí
                    }
                    try await store.finish(item)
                } catch MailError.server(let m) {
                    try await store.reject(item)
                    let place = MailboxName.decode(item.folderPath)
                    if case .stash = item.op { emit(.error("La copia está guardada en este equipo, pero el servidor no dejó quitar el original de «\(place)»: \(m)")) }
                    else { emit(.error("No se pudo completar la operación en «\(place)»: \(m)")) }
                }
            }
            return touched
        }
        for p in touched { if let f = try await store.folder(accountID: accountID, path: p) { try await pull(folderID: f.id) } }
    }

    /// Envía la cola cuando venza el plazo para deshacer.
    public func scheduleFlush(after delay: TimeInterval) {
        guard loop != nil else { return }
        Task { [weak self] in
            try? await Task.sleep(for: .seconds(delay + 0.2))
            try? await self?.flush()
        }
    }

    // MARK: Carpetas y mensajes propios

    public func archivePath() async throws -> String {
        for role in [FolderRole.archive, .all] { if let f = try await store.folder(accountID: account.id, role: role) { return f.path } }
        return try await folder(.archive, orCreate: "Archive").path
    }

    /// Algunos servidores no traen todas las carpetas habituales: se crea la que falte, con el nombre que reconocen los demás programas.
    private func folder(_ role: FolderRole, orCreate name: String) async throws -> Folder {
        if let f = try await store.folder(accountID: account.id, role: role) { return f }
        // Puede que aún no se haya descargado la lista de carpetas.
        try await refreshFolders()
        if let f = try await store.folder(accountID: account.id, role: role) { return f }
        try await createFolder(named: name, parent: nil)
        guard let f = try await store.folder(accountID: account.id, role: role) else { throw MailError.notFound("la carpeta «\(name)»") }
        return f
    }

    private func refreshFolders() async throws {
        try await store.syncFolderList(accountID: account.id, remote: try await perform { try await $0.listFolders() })
    }

    public func createFolder(named name: String, parent: Folder?) async throws {
        let all = try await store.folders(accountID: account.id)
        let delimiter = parent?.delimiter ?? all.first { !$0.delimiter.isEmpty }?.delimiter ?? "/"
        guard !name.isEmpty, !name.contains(delimiter) else { throw MailError.server("nombre de carpeta no válido") }
        let encoded = MailboxName.encode(name)
        var path = parent.map { $0.path + delimiter + encoded } ?? encoded
        do { try await perform { try await $0.createFolder(path) } } catch MailError.server(let m) {
            // Algunos servidores (Courier, Dovecot con prefijo) solo admiten carpetas bajo INBOX.
            guard parent == nil, let inbox = all.first(where: { $0.role == .inbox }) else { throw MailError.server(m) }
            path = inbox.path + delimiter + encoded
            try await perform { try await $0.createFolder(path) }
        }
        try await refreshFolders()
    }

    public func renameFolder(_ f: Folder, to name: String) async throws {
        guard !name.isEmpty, f.delimiter.isEmpty || !name.contains(f.delimiter) else { throw MailError.server("nombre de carpeta no válido") }
        let new = (f.parentPath.map { $0 + f.delimiter } ?? "") + MailboxName.encode(name)
        try await perform { try await $0.renameFolder(f.path, to: new) }
        try await refreshFolders()
    }

    public func deleteFolder(_ f: Folder) async throws {
        try await perform { try await $0.deleteFolder(f.path) }
        try await refreshFolders()
    }

    public func append(_ raw: Data, role: FolderRole, flags: MessageFlags) async throws {
        let f = try await folder(role, orCreate: role == .sent ? "Sent" : "Drafts")
        try await perform { try await $0.append(raw, to: f.path, flags: flags) }
        try await pull(folderID: f.id)
    }
    func append(_ raw: Data, path: String, flags: MessageFlags, date: Date) async throws {
        try await perform { try await $0.append(raw, to: path, flags: flags, date: date) }
    }
}
