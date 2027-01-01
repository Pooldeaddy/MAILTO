import Foundation
import Network

/// Fachada para la interfaz: cuentas, acciones, envío y aplazados.
public actor MailService {
    public nonisolated let store: MailStore
    public nonisolated let credentials: CredentialProvider
    public nonisolated let events: AsyncStream<MailEvent>
    private nonisolated let sink: AsyncStream<MailEvent>.Continuation
    private var engines: [String: AccountEngine] = [:]
    private var outboxLoop: Task<Void, Never>?
    private var outboxWake: Task<Void, Never>?
    private var kicks = 0
    private let monitor = NWPathMonitor()
    private var lastPathOK = true
    /// Modo demostración y pruebas: nunca abre conexiones.
    private let offline: Bool

    public init(directory: URL, secrets: SecretStore, clients: [AuthMethod: OAuthClient] = [:], offline: Bool = false) throws {
        store = try MailStore(directory: directory)
        credentials = CredentialProvider(secrets: secrets, clients: clients)
        self.offline = offline
        (events, sink) = AsyncStream.makeStream(of: MailEvent.self, bufferingPolicy: .bufferingNewest(200))
    }

    public func start() async throws {
        try await store.flushLocal(ignoringDelay: true) // lo que quedó por confirmar al cerrar
        guard !offline else { return }
        for a in try await store.accounts() where a.isEnabled { await launch(a) }
        kickOutbox()
        monitor.pathUpdateHandler = { [weak self] p in Task { await self?.pathChanged(p.status == .satisfied) } }
        monitor.start(queue: .global(qos: .utility))
    }

    private func pathChanged(_ ok: Bool) async {
        defer { lastPathOK = ok }
        if ok && !lastPathOK { await reconnect() }
    }

    /// Tras recuperar la red o despertar el equipo, las conexiones viejas no sirven.
    public func reconnect() async {
        for e in engines.values { await e.restart() }
        kickOutbox()
    }

    private func launch(_ account: Account) async {
        if let old = engines[account.id] { await old.stop() }
        let store = self.store, sink = self.sink
        let e = AccountEngine(account: account, store: store, credentials: credentials,
                              rules: { await store.value([MailRule].self, for: "rules") ?? [] }, emit: { sink.yield($0) })
        engines[account.id] = e
        await e.start()
    }

    // MARK: Cuentas

    /// Comprueba entrada y salida antes de guardar nada.
    public func verify(_ account: Account) async throws {
        let imap = IMAPClient(account: account)
        do {
            try await imap.connect(user: account.imapUser, credential: try await credentials.credential(for: account))
            await imap.logout()
        } catch { imap.close(); throw Self.tag(error, "Entrada (IMAP)") }
        let smtp = SMTPClient(account: account)
        do {
            try await smtp.connect(user: account.smtpUser, credential: try await credentials.credential(for: account, smtp: true))
            await smtp.quit()
        } catch { smtp.close(); throw Self.tag(error, "Salida (SMTP)") }
    }

    private static func tag(_ e: Error, _ part: String) -> Error {
        switch e as? MailError {
        case .connection(let m)?: MailError.connection("\(part): \(m)")
        case .authentication(let m)?: MailError.authentication("\(part): \(m)")
        case .server(let m)?: MailError.server("\(part): \(m)")
        default: e
        }
    }

    public func save(_ account: Account) async throws {
        try await store.save(account: account)
        guard !offline else { return }
        if account.isEnabled { await launch(account) } else { await engines.removeValue(forKey: account.id)?.stop() }
    }

    public func remove(accountID: String) async throws {
        await engines.removeValue(forKey: accountID)?.stop()
        try await store.delete(accountID: accountID)
        credentials.forget(account: accountID)
    }

    private func engine(_ id: String) throws -> AccountEngine {
        guard let e = engines[id] else { throw MailError.connection(offline ? "modo de demostración" : "la cuenta está desactivada") }
        return e
    }

    // MARK: Lectura

    public func refresh() async {
        await withTaskGroup(of: Void.self) { g in
            for e in engines.values {
                g.addTask {
                    switch await e.status {
                    case .offline, .needsLogin, .idle: await e.restart()
                    default: try? await e.syncAll()
                    }
                }
            }
        }
    }
    public func open(folderID: Int64) async {
        guard let f = try? await store.folder(id: folderID) else { return }
        try? await engines[f.accountID]?.sync(folderID: folderID)
    }
    public func body(of m: MessageSummary) async throws -> Data {
        if let d = await store.body(id: m.id) { return d }
        return try await engine(m.accountID).body(messageID: m.id)
    }
    public func loadOlder(folderID: Int64) async throws -> Int {
        guard let f = try await store.folder(id: folderID), !f.isLocal else { return 0 }
        return try await engine(f.accountID).loadOlder(folderID: folderID)
    }
    /// Busca en el servidor lo que no está descargado. Sin carpeta concreta, mira en las principales de cada cuenta.
    public func searchServer(_ text: String, folderID: Int64?) async throws -> Int {
        let e = SearchExpression(text)
        if let folderID, let f = try await store.folder(id: folderID) { return f.isLocal ? 0 : try await engine(f.accountID).searchServer(e, folderID: folderID) }
        var total = 0
        for (id, eng) in engines {
            let folders = try await store.folders(accountID: id)
            let targets = folders.first { $0.role == .all }.map { [$0] } ?? folders.filter { [.inbox, .sent, .archive].contains($0.role) }
            for f in targets { total += try await eng.searchServer(e, folderID: f.id) }
        }
        return total
    }

    // MARK: Acciones

    public func setFlags(_ ids: [Int64], add: Bool, _ flags: MessageFlags) async throws {
        try await store.setFlags(ids, add: add, flags: flags)
        for e in engines.values { await e.scheduleFlush(after: 0) }
    }

    private func byAccount(_ ids: [Int64]) async throws -> [String: [MessageSummary]] {
        Dictionary(grouping: try await store.messages(ids: ids), by: \.accountID)
    }

    /// Devuelve los identificadores con los que deshacer.
    public func move(_ ids: [Int64], to folder: Folder, undoWindow: TimeInterval = 6) async throws -> [Int64] {
        if folder.isLocal { return try await stash(ids, to: folder, undoWindow: undoWindow).ops }
        let list = try await store.messages(ids: ids).filter { $0.accountID == folder.accountID && $0.folderID != folder.id }
        let ops = try await store.move(list.map(\.id), to: folder.path, undoWindow: undoWindow)
        await engines[folder.accountID]?.scheduleFlush(after: undoWindow)
        return ops
    }

    public func move(_ ids: [Int64], toRole role: FolderRole, undoWindow: TimeInterval = 6) async throws -> [Int64] {
        var ops: [Int64] = []
        for (acc, list) in try await byAccount(ids) {
            guard acc != LocalStore.accountID else { throw MailError.storage("los mensajes de las carpetas locales ya están fuera del buzón; muévelos a otra carpeta local o devuélvelos a una cuenta") }
            var target = try await store.folder(accountID: acc, role: role)
            if target == nil, role == .archive {
                if let all = try await store.folder(accountID: acc, role: .all) { target = all }
                else { target = try await store.folder(accountID: acc, path: try await engine(acc).archivePath()) }
            }
            guard let target else { throw MailError.notFound("la carpeta de destino en esta cuenta") }
            ops += try await move(list.map(\.id), to: target, undoWindow: undoWindow)
        }
        return ops
    }

    /// A la papelera; si ya estaba en ella, borrado definitivo.
    public func delete(_ ids: [Int64], permanently: Bool = false, undoWindow: TimeInterval = 6) async throws -> [Int64] {
        var ops: [Int64] = []
        for (acc, list) in try await byAccount(ids) {
            let trash = try await store.folder(accountID: acc, role: .trash)
            let direct = list.filter { permanently || trash == nil || $0.folderID == trash?.id }.map(\.id)
            let toTrash = list.map(\.id).filter { !direct.contains($0) }
            if !direct.isEmpty { ops += try await store.expunge(direct, undoWindow: undoWindow) }
            if !toTrash.isEmpty, let trash {
                ops += trash.isLocal ? try await store.relocate(toTrash, to: trash, undoWindow: undoWindow) : try await store.move(toTrash, to: trash.path, undoWindow: undoWindow)
            }
            flushSoon([acc], after: undoWindow)
        }
        return ops
    }

    func flushSoon(_ accounts: Set<String>, after delay: TimeInterval) {
        for a in accounts where a != LocalStore.accountID { if let e = engines[a] { Task { await e.scheduleFlush(after: delay) } } }
        guard accounts.contains(LocalStore.accountID) else { return }
        Task {
            if delay > 0 { try? await Task.sleep(for: .seconds(delay + 0.2)) }
            try? await store.flushLocal()
        }
    }
    func upload(_ raw: Data, to folder: Folder, flags: MessageFlags, date: Date) async throws {
        try await engine(folder.accountID).append(raw, path: folder.path, flags: flags, date: date)
    }

    public func undo(_ ops: [Int64]) async throws { try await store.undo(ops) }

    public func snooze(_ ids: [Int64], until: Date?) async throws { try await store.snooze(ids, until: until); kickOutbox() }

    public func runRules() async throws { for e in engines.values { try await e.runRulesOnInbox() } }

    public func createFolder(named n: String, accountID: String, parent: Folder?) async throws {
        if accountID == LocalStore.accountID { try await store.createLocalFolder(named: n, parent: parent) } else { try await engine(accountID).createFolder(named: n, parent: parent) }
    }
    public func rename(_ f: Folder, to n: String) async throws { if f.isLocal { try await store.renameLocalFolder(f, to: n) } else { try await engine(f.accountID).renameFolder(f, to: n) } }
    public func delete(folder f: Folder) async throws { if f.isLocal { try await store.deleteLocalFolder(f) } else { try await engine(f.accountID).deleteFolder(f) } }

    // MARK: Borradores

    /// Guarda el borrador en el servidor y retira la versión anterior.
    public func saveDraft(_ draft: Draft) async throws {
        guard let account = try await store.accounts().first(where: { $0.id == draft.accountID }) else { return }
        try await store.save(draft: draft)
        let raw = MIMEBuilder.build(draft, displayName: account.displayName, messageID: MIMEBuilder.makeMessageID(domain: Autoconfig.domain(of: draft.fromAddress)), includeBcc: true)
        try await engine(account.id).append(raw, role: .drafts, flags: [.draft, .seen])
        try await store.deleteDraft(id: draft.id)
        if let old = draft.serverDraftRow { _ = try await delete([old], permanently: true, undoWindow: 0) }
    }

    public func discardDraft(_ draft: Draft) async throws {
        try await store.deleteDraft(id: draft.id)
        if let old = draft.serverDraftRow { _ = try await delete([old], undoWindow: 0) }
    }

    // MARK: Envío

    public func send(_ draft: Draft, at date: Date) async throws {
        guard !(draft.to + draft.cc + draft.bcc).isEmpty else { throw MailError.invalidRecipient("añade al menos un destinatario") }
        try await store.queue(draft, at: date)
        kickOutbox()
    }

    public func cancelSend(id: String) async throws -> Draft? { try await store.cancelSend(id: id) }

    /// Despierta el planificador, que duerme hasta el próximo envío o aplazado.
    public func kickOutbox() {
        guard !offline else { return }
        kicks += 1
        outboxWake?.cancel()
        guard outboxLoop == nil else { return }
        outboxLoop = Task { [weak self] in
            while !Task.isCancelled { guard let self else { return }; await self.outboxStep() }
        }
    }

    private func outboxStep() async {
        let seen = kicks
        while let item = try? await store.claimDue() { await deliver(item) }
        if let woke = try? await store.wakeSnoozed(), !woke.isEmpty {
            sink.yield(.snoozeEnded(woke))
            for e in engines.values { await e.scheduleFlush(after: 0) }
        }
        let next = [try? await store.nextSend(), try? await store.nextSnooze()].compactMap { $0 ?? nil }.min()
        // Tope de 60 s: tras suspender el equipo, los relojes de espera pueden retrasarse.
        let wait = min(60, max(0.2, next?.timeIntervalSinceNow ?? 60))
        guard seen == kicks else { return } // algo cambió mientras se consultaba
        let sleeper = Task { _ = try? await Task.sleep(for: .seconds(wait)) }
        outboxWake = sleeper
        await sleeper.value
    }

    private func deliver(_ item: OutboxItem) async {
        let draft = item.draft
        var smtp: SMTPClient?
        do {
            guard let account = try await store.accounts().first(where: { $0.id == draft.accountID }) else { throw MailError.notFound("la cuenta de envío") }
            let raw = MIMEBuilder.build(draft, displayName: account.displayName, messageID: MIMEBuilder.makeMessageID(domain: Autoconfig.domain(of: draft.fromAddress)))
            let c = SMTPClient(account: account)
            smtp = c
            try await c.connect(user: account.smtpUser, credential: try await credentials.credential(for: account, smtp: true))
            var seen: Set<String> = []
            let recipients = (draft.to + draft.cc + draft.bcc).map(\.email).filter { seen.insert($0.lowercased()).inserted }
            try await c.send(from: draft.fromAddress, to: recipients, message: raw)
            // Desde aquí el mensaje ha salido: ningún fallo posterior puede provocar un segundo envío.
            try await store.sendSucceeded(id: item.id)
            sink.yield(.sent(draft))
            await c.quit()
            await afterSend(draft, raw: raw, account: account)
        } catch {
            let ambiguous = await smtp?.mayHaveBeenSent ?? false
            smtp?.close()
            var retry: Date?
            var message = error.localizedDescription
            if ambiguous { message = "Se cortó la conexión al terminar. Comprueba en Enviados si salió antes de reintentar." }
            else if case MailError.connection = error { retry = Date().addingTimeInterval(60) }
            try? await store.sendFailed(id: item.id, error: message, retryAt: retry)
            if retry == nil { sink.yield(.error("No se envió «\(draft.subject)»: \(message)")) }
        }
    }

    private func afterSend(_ draft: Draft, raw: Data, account: Account) async {
        try? await store.learn(draft.to + draft.cc + draft.bcc)
        do {
            if account.appendSent { try await engine(account.id).append(raw, role: .sent, flags: .seen) }
        } catch { sink.yield(.error("El mensaje se envió, pero no se pudo guardar la copia en Enviados: \(error.localizedDescription)")) }
        if let row = draft.originalMessageRow {
            if [.reply, .replyAll].contains(draft.kind) { try? await setFlags([row], add: true, .answered) }
            if draft.kind == .forward { try? await setFlags([row], add: true, .forwarded) }
        }
        if let old = draft.serverDraftRow { _ = try? await delete([old], permanently: true, undoWindow: 0) }
        if !account.appendSent, let sent = try? await store.folder(accountID: account.id, role: .sent) { await open(folderID: sent.id) }
    }
}
