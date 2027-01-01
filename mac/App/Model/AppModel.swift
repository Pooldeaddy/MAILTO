import MailCore
import SwiftUI

enum SidebarItem: Hashable {
    case unified(FolderRole), flagged, snoozed, outbox, everything
    case smart(String)
    case folder(Int64)

    var key: String {
        switch self {
        case .unified(let r): "u-\(r.rawValue)"
        case .flagged: "flagged"
        case .snoozed: "snoozed"
        case .outbox: "outbox"
        case .everything: "all"
        case .smart(let id): "s-\(id)"
        case .folder(let id): "f-\(id)"
        }
    }
}

struct UndoToast: Equatable {
    /// `done` solo informa; con una dirección, ofrece mostrar el archivo.
    enum Kind: Equatable { case operation([Int64]), send(String), done(URL?) }
    var text: String
    var kind: Kind
    var expires: Date
    /// Carpeta a la que se movió, por si se deshace.
    var movedTo: String?
    var canUndo: Bool { if case .done = kind { false } else { true } }
}

/// Tarea larga en curso.
struct Activity: Equatable { var title: String; var done = 0; var total = 0 }

/// Carpeta local que se va a crear; con mensajes, se mueven a ella.
struct LocalFolderRequest: Identifiable { var id = UUID(); var parent: Folder?; var moving: [Int64] = [] }
struct StashRequest: Identifiable { var id = UUID(); var ids: [Int64]; var folder: Folder }

struct MessageGroup: Identifiable {
    var id: String
    var title: String
    var messages: [MessageSummary]
}

@Observable final class AppModel {
    let service: MailService
    let isDemo: Bool
    private let isTemporary: Bool
    var store: MailStore { service.store }

    var prefs: Preferences {
        didSet {
            guard prefs != oldValue else { return }
            if !isTemporary { prefs.save() }
            if prefs.appearance != oldValue.appearance { NSApp.appearance = prefs.appearance.nsAppearance }
            if prefs.sort != oldValue.sort || prefs.folderSort != oldValue.folderSort { scheduleReload(now: true) }
            if prefs.badge != oldValue.badge { updateBadge() }
        }
    }

    // Datos
    private(set) var isReady = false
    private(set) var accounts: [Account] = []
    private(set) var folders: [Folder] = []
    private(set) var statuses: [String: AccountStatus] = [:]
    private(set) var outbox: [OutboxItem] = []
    private(set) var snoozedCount = 0
    private(set) var smartCounts: [String: Int] = [:]
    /// Para completar direcciones: primero la agenda y después lo aprendido del correo.
    private(set) var contacts: [Contact] = []
    private var learned: [Contact] = []
    private(set) var agenda: [ContactCard] = []
    var agendaSelection: Set<String> = []
    private var unsavedCards: Set<String> = []
    private var cardTask: Task<Void, Never>?
    var openAgenda: (() -> Void)?
    var isImportingCards = false
    var rules: [MailRule] = [] { didSet { if isReady, rules != oldValue { let r = rules; Task { try? await store.setValue(r, for: "rules") } } } }
    var signatures = SignatureBook() { didSet { if isReady, signatures != oldValue { let s = signatures; Task { try? await store.setValue(s, for: "signatures") } } } }
    var smartMailboxes: [SmartMailbox] = [] {
        didSet { if isReady, smartMailboxes != oldValue { let s = smartMailboxes; Task { try? await store.setValue(s, for: "smart") }; scheduleReload() } }
    }

    // Lista
    var selectedItem: SidebarItem? = .unified(.inbox) {
        didSet {
            guard selectedItem != oldValue else { return }
            limit = 300; selection = []; filters = []; reachedEnd = false; messages = []; isSwitching = true
            scheduleReload(now: true)
            if case .folder(let id) = selectedItem { Task { await service.open(folderID: id) } }
        }
    }
    private(set) var messages: [MessageSummary] = []
    /// Entre elegir una carpeta y tener su contenido: evita que asome «Todo al día» durante unos milisegundos.
    private(set) var isSwitching = false
    /// Cambia al mostrar otra carpeta; la lista entra entonces como un todo.
    private(set) var listToken = 0
    var selection: Set<Int64> = [] { didSet { if selection != oldValue { selectionChanged() } } }
    var search = "" { didSet { if search != oldValue { reachedEnd = false; scheduleReload() } } }
    var filters: Set<QuickFilter> = [] { didSet { if filters != oldValue { scheduleReload(now: true) } } }
    private var limit = 300
    private(set) var reachedEnd = false
    private(set) var isLoadingMore = false
    var isSearchingServer = false

    // Lectura
    let reader = ReaderModel()

    // Avisos
    var toast: UndoToast?
    var errorMessage: String?
    var showAddAccount = false
    var showWelcome = false
    private(set) var activity: Activity?
    private var activityTask: Task<Void, Never>?
    var localFolderRequest: LocalFolderRequest?
    var stashRequest: StashRequest?
    var focusSearch = false

    // Redacción
    private(set) var composing: [String: Draft] = [:]
    var openCompose: ((String) -> Void)?
    var openMessage: ((Int64) -> Void)?
    private var pendingCompose: [String] = []
    /// Borradores cuyo texto ya no está en otro sitio: al cerrarlos hay que preguntar aunque no se hayan tocado.
    private(set) var unsavedDrafts: Set<String> = []

    private var reloadTask: Task<Void, Never>?
    private var markReadTask: Task<Void, Never>?
    private var generation = 0

    /// - Parameter isTemporary: demostración o prueba; no lee ni escribe la personalización del usuario.
    init(service: MailService, isDemo: Bool, isTemporary: Bool) {
        self.service = service; self.isDemo = isDemo; self.isTemporary = isTemporary
        prefs = isTemporary ? Preferences() : Preferences.load()
        reader.app = self
    }

    // MARK: Arranque

    func start() async {
        NSApp.appearance = prefs.appearance.nsAppearance
        rules = await store.value([MailRule].self, for: "rules") ?? []
        smartMailboxes = await store.value([SmartMailbox].self, for: "smart") ?? []
        await reload()
        if let book = await store.value(SignatureBook.self, for: "signatures") { signatures = book } else {
            signatures = SignatureBook(migrating: accounts)
            try? await store.setValue(signatures, for: "signatures")
        }
        isReady = true
        agenda = (try? await store.agenda()) ?? []
        await learnContacts()
        // El asistente solo recibe a quien llega de nuevas; si ya lo cerró sin añadir cuenta, basta con la hoja de siempre.
        if accounts.isEmpty { if UserDefaults.standard.bool(forKey: Self.welcomeKey) { showAddAccount = true } else { showWelcome = true } }
        Task { for await _ in await store.changes() { scheduleReload() } }
        Task { for await e in service.events { handle(e) } }
        do { try await service.start() } catch { errorMessage = error.localizedDescription }
        // Borradores que quedaron abiertos en un cierre inesperado
        for d in (try? await store.localDrafts()) ?? [] { present(d, unsaved: true) }
    }

    private static let welcomeKey = "bienvenida.vista"

    func closeWelcome() {
        if !isTemporary { UserDefaults.standard.set(true, forKey: Self.welcomeKey) }
        showWelcome = false
        if !accounts.isEmpty, prefs.notifications, !isTemporary { Notifier.shared.requestPermission() }
    }
    func addAccount() { if !showWelcome { showAddAccount = true } }

    private func handle(_ e: MailEvent) {
        switch e {
        case .status(let id, let s): statuses[id] = s
        case .newMessages(let list): if prefs.notifications { Notifier.shared.notify(list, sound: prefs.sound(for:)) }
        case .snoozeEnded(let list): if prefs.notifications { Notifier.shared.notify(list, sound: prefs.sound(for:), prefix: "Pospuesto: ") }
        case .sent(let d): Task { await learnContacts() }; if toast?.kind == .send(d.id) { toast = nil }
        case .error(let m): errorMessage = m
        }
    }

    // MARK: Agenda

    private func learnContacts() async { learned = (try? await store.topContacts()) ?? learned; mixContacts() }
    private func mixContacts() {
        let uses = Dictionary(learned.map { ($0.email, $0.uses) }, uniquingKeysWith: max)
        let mine = agenda.flatMap(\.addresses).filter { $0.email.contains("@") }.map { Contact(email: $0.email.lowercased(), name: $0.name, uses: uses[$0.email.lowercased()] ?? 0) }.sorted { $0.uses > $1.uses }
        let known = Set(mine.map(\.email))
        contacts = mine + learned.filter { !known.contains($0.email) }
    }

    func card(for email: String) -> ContactCard? { let e = email.lowercased(); return agenda.first { $0.emails.contains { $0.lowercased() == e } } }

    func newCard() {
        if let empty = agenda.first(where: \.isEmpty) { agendaSelection = [empty.id]; return }
        let c = ContactCard()
        agenda.insert(c, at: 0); agendaSelection = [c.id]
    }
    /// Guarda según se escribe; la lista no se reordena hasta cambiar de ficha, para que no salte.
    func save(card: ContactCard) {
        guard let i = agenda.firstIndex(where: { $0.id == card.id }), agenda[i] != card else { return }
        agenda[i] = card
        unsavedCards.insert(card.id)
        cardTask?.cancel()
        cardTask = Task { try? await Task.sleep(for: .milliseconds(300)); if !Task.isCancelled { await flushCards() } }
    }
    private func flushCards() async {
        let list = agenda.filter { unsavedCards.contains($0.id) }.map { $0.cleaned() }
        unsavedCards = []
        do { try await store.save(cards: list.filter { !$0.isEmpty }) } catch { errorMessage = error.localizedDescription }
        mixContacts()
    }
    /// Al dejar una ficha: quita las vacías y ordena.
    func tidyAgenda(closing: Bool = false) {
        let empty = agenda.filter { $0.cleaned().isEmpty && (closing || !agendaSelection.contains($0.id)) }.map(\.id)
        let next = agenda.filter { !empty.contains($0.id) }.map { agendaSelection.contains($0.id) && !closing ? $0 : $0.cleaned() }.sorted { ($0.isEmpty ? "" : $0.sortKey) < ($1.isEmpty ? "" : $1.sortKey) }
        if next != agenda { agenda = next }
        if closing { agendaSelection = [] }
        if !empty.isEmpty { Task { try? await store.delete(cards: empty) } }
    }
    func deleteCards(_ ids: Set<String>) {
        agenda.removeAll { ids.contains($0.id) }
        agendaSelection.subtract(ids); unsavedCards.subtract(ids)
        mixContacts()
        run { [self] in try await store.delete(cards: Array(ids)) }
    }
    func importCards(_ urls: [URL]) async throws -> String {
        let found = try await Task.detached {
            try urls.flatMap { u in
                let scoped = u.startAccessingSecurityScopedResource()
                defer { if scoped { u.stopAccessingSecurityScopedResource() } }
                return Agenda.parse(try Data(contentsOf: u))
            }
        }.value
        guard !found.isEmpty else { return "No se han encontrado contactos. Se admiten archivos vCard (.vcf) y CSV con una columna de correo o de nombre." }
        let r = Agenda.merge(found, into: agenda)
        try await store.save(cards: r.changed)
        agenda = try await store.agenda()
        mixContacts()
        return r.summary.text
    }
    /// Abre la ficha de una dirección, creándola si hace falta.
    func showCard(for a: MailAddress) {
        if let c = card(for: a.email) { agendaSelection = [c.id] } else {
            // Lo habitual es «Nombre Apellidos»; con una coma, al revés.
            var c = ContactCard(emails: [a.email])
            if a.name.contains(","), let k = a.name.firstIndex(of: ",") { c.family = String(a.name[..<k]); c.given = String(a.name[a.name.index(after: k)...]) } else {
                let w = a.name.split(separator: " ", maxSplits: 1).map(String.init)
                c.given = w.first ?? ""; c.family = w.count > 1 ? w[1] : ""
            }
            c = c.cleaned()
            agenda.append(c); unsavedCards.insert(c.id); agendaSelection = [c.id]
            tidyAgenda()
            Task { await flushCards() }
        }
        openAgenda?()
    }

    /// Un sonido que se quita deja a quien lo usaba con el general o el del sistema.
    func forgetSound(_ id: String) {
        prefs.accountSounds = prefs.accountSounds.filter { $0.value != id }
        if prefs.sound == id { prefs.sound = Sounds.system }
    }

    // MARK: Recarga

    func scheduleReload(now: Bool = false) {
        reloadTask?.cancel()
        reloadTask = Task {
            if !now { try? await Task.sleep(for: .milliseconds(180)) }
            if !Task.isCancelled { await reload() }
        }
    }

    private func reload() async {
        generation += 1
        let mine = generation
        do {
            let a = try await store.accounts(), f = try await store.folders(), o = try await store.outbox()
            let snoozed = try await store.count(MessageQuery(scope: .snoozed), unreadOnly: false)
            var counts: [String: Int] = [:]
            for s in smartMailboxes { counts[s.id] = try await store.count(MessageQuery(scope: .smart(s)), unreadOnly: true) }
            var list: [MessageSummary] = []
            if let q = query() { list = try await store.messages(q) }
            // Con «No leídos», el mensaje que se está leyendo no desaparece al marcarse como leído: se va al abrir otro.
            if filters.contains(.unread), !isSwitching {
                for (i, old) in messages.enumerated() where selection.contains(old.id) && !list.contains(where: { $0.id == old.id || (currentSort.threaded && $0.accountID == old.accountID && $0.threadID == old.threadID) }) {
                    guard var now = try await store.messages(ids: [old.id]).first, now.folderID == old.folderID, !now.isUnread else { continue }
                    now.threadCount = old.threadCount
                    list.insert(now, at: min(i, list.count))
                }
            }
            guard mine == generation else { return }
            withAnimation(isReady ? Motion.smooth : nil) {
                if a != accounts { accounts = a }
                if f != folders { folders = f }
                if o != outbox { outbox = o }
            }
            snoozedCount = snoozed; smartCounts = counts
            if isSwitching { messages = list; isSwitching = false; listToken += 1 }
            else if list != messages { withAnimation(isSmallChange(to: list) ? Motion.smooth : nil) { messages = list } }
            // La selección conserva los mensajes de la conversación aunque cambie el más reciente.
            let visible = Set(list.map(\.id))
            let kept = selection.intersection(visible)
            if kept != selection {
                let lostThreads = Set(reader.items.map(\.message.threadID))
                let replaced = list.filter { lostThreads.contains($0.threadID) && currentSort.threaded }.map(\.id)
                if selection.count == 1, let r = replaced.first { selection = [r] } else { selection = kept }
            }
            reader.refresh()
            updateBadge()
        } catch { isSwitching = false; errorMessage = error.localizedDescription }
    }

    /// Las filas se mueven una a una si se puede seguir con la vista; una descarga grande o reordenar cientos aparece de golpe.
    private func isSmallChange(to list: [MessageSummary]) -> Bool {
        guard !messages.isEmpty, !list.isEmpty else { return true }
        let old = messages.map(\.id), new = list.map(\.id)
        let changed = Set(old).symmetricDifference(new).count
        return changed == 0 ? old == new || new.count <= 60 : changed <= 40
    }

    private func updateBadge() {
        let n = prefs.badge == .inbox ? folders.filter { $0.role == .inbox }.map(\.unread).reduce(0, +) : 0
        NSApp.dockTile.badgeLabel = n > 0 ? "\(n)" : nil
    }

    private func query() -> MessageQuery? {
        let searching = !search.trimmingCharacters(in: .whitespaces).isEmpty
        let scope: MessageQuery.Scope
        switch selectedItem {
        case .unified(let r): scope = .role(r)
        case .flagged: scope = .flagged
        case .snoozed: scope = .snoozed
        case .everything: scope = .everything
        case .folder(let id): scope = .folder(id)
        case .smart(let id): guard let s = smartMailboxes.first(where: { $0.id == id }) else { return nil }; scope = .smart(s)
        case .outbox, nil: return nil
        }
        var q = MessageQuery(scope: scope)
        let s = currentSort
        q.search = search; q.filters = filters; q.sort = s.key; q.ascending = s.ascending
        q.unreadFirst = s.unreadFirst; q.threaded = s.threaded && !searching; q.limit = limit
        return q
    }

    // MARK: Orden

    var currentSort: SortSettings {
        get {
            if prefs.rememberPerFolder, let k = selectedItem?.key, let s = prefs.folderSort[k] { return s }
            var s = prefs.sort
            if isOutgoing && s.key == .sender { s.key = .recipient }
            return s
        }
        set {
            if prefs.rememberPerFolder, let k = selectedItem?.key { prefs.folderSort[k] = newValue } else { prefs.sort = newValue }
        }
    }

    /// Enviados y borradores muestran el destinatario en lugar del remitente.
    var isOutgoing: Bool {
        switch selectedItem {
        case .unified(let r): r == .sent || r == .drafts
        case .folder(let id): [.sent, .drafts].contains(folder(id)?.role)
        default: false
        }
    }

    var groups: [MessageGroup] {
        let pinned = messages.filter(\.isPinned), rest = messages.filter { !$0.isPinned }
        var out = pinned.isEmpty ? [] : [MessageGroup(id: "pinned", title: "Fijados", messages: pinned)]
        let s = currentSort
        func key(_ m: MessageSummary) -> (String, String) {
            switch s.group {
            case .none: ("", "")
            case .date: DateBucket.title(m.date)
            case .sender: (m.from.email.lowercased(), m.from.display)
            case .account: (m.accountID, ownerName(m.accountID))
            }
        }
        // Agrupar por fecha solo tiene sentido si la fecha manda en el orden.
        guard s.group != .none, s.group != .date || (s.key == .date && !s.unreadFirst) else {
            if !rest.isEmpty { out.append(MessageGroup(id: "all", title: pinned.isEmpty ? "" : "Resto", messages: rest)) }
            return out
        }
        var index: [String: Int] = [:]
        for m in rest {
            let (k, title) = key(m)
            if let i = index[k] { out[i].messages.append(m) } else { index[k] = out.count; out.append(MessageGroup(id: k, title: title, messages: [m])) }
        }
        return out
    }

    // MARK: Consultas de interfaz

    func account(_ id: String) -> Account? { accounts.first { $0.id == id } }
    func folder(_ id: Int64) -> Folder? { folders.first { $0.id == id } }
    func ownerName(_ accountID: String) -> String { accountID == LocalStore.accountID ? Self.localName : account(accountID)?.label ?? "" }
    static let localName = "En este Mac"
    func color(_ accountID: String) -> Color { accountID == LocalStore.accountID ? .gray : account(accountID).flatMap { Color(hex: $0.colorHex) } ?? .accentColor }
    var defaultAccount: Account? {
        if let m = selectedMessages.first, let a = account(m.accountID) { return a }
        if case .folder(let id) = selectedItem, let f = folder(id), let a = account(f.accountID) { return a }
        return account(prefs.defaultAccountID) ?? accounts.first
    }
    var selectedMessages: [MessageSummary] { messages.filter { selection.contains($0.id) } }

    var title: String {
        switch selectedItem {
        case .unified(let r): r.title
        case .flagged: "Destacados"
        case .snoozed: "Pospuestos"
        case .outbox: "Bandeja de salida"
        case .everything: "Todo el correo"
        case .smart(let id): smartMailboxes.first { $0.id == id }?.name ?? ""
        case .folder(let id): folder(id).map(displayName) ?? ""
        case nil: "Mailto"
        }
    }
    var subtitle: String {
        if selectedItem == .outbox { return "\(outbox.count) por enviar" }
        let unread = messages.map(\.threadUnread).reduce(0, +)
        if selection.count > 1 { return "\(selection.count) seleccionados" }
        // Con varias cuentas, «Bandeja de entrada» a secas no dice cuál es.
        var owner = ""
        if accounts.count > 1, case .folder(let id) = selectedItem, let f = folder(id), !f.isLocal, let a = account(f.accountID) { owner = a.label + " · " }
        if case .folder(let id) = selectedItem, folder(id)?.isLocal == true { owner = Self.localName + " · " }
        return owner + summary(unread)
    }
    private func summary(_ unread: Int) -> String {
        unread > 0 ? "\(unread) sin leer" : "\(messages.count)\(messages.count >= limit ? "+" : "") \(messages.count == 1 ? "elemento" : "elementos")"
    }
    func displayName(_ f: Folder) -> String { f.role == .other ? f.name : f.role.title }

    var syncText: String? {
        for a in accounts {
            switch statuses[a.id] {
            case .needsLogin: return "\(a.label): hay que iniciar sesión"
            case .offline: return "\(a.label): sin conexión"
            case .connecting: return "Conectando…"
            case .syncing: return "Actualizando \(a.label)…"
            default: continue
            }
        }
        return nil
    }
    var isSyncing: Bool { statuses.values.contains { $0 == .syncing || $0 == .connecting } }

    // MARK: Paginación y búsqueda en servidor

    func reachedBottom() {
        guard !isLoadingMore, !reachedEnd else { return }
        if messages.count >= limit { limit += 300; scheduleReload(now: true); return }
        guard case .folder(let id) = selectedItem, search.isEmpty, filters.isEmpty, !isDemo else { return }
        loadOlder(folders: [id])
    }

    func loadOlder(folders ids: [Int64]) {
        isLoadingMore = true
        Task {
            var n = 0
            for id in ids { n += (try? await service.loadOlder(folderID: id)) ?? 0 }
            if n == 0 { reachedEnd = true } else { limit += n; scheduleReload(now: true) }
            isLoadingMore = false
        }
    }

    func loadOlderInCurrentView() {
        switch selectedItem {
        case .folder(let id): loadOlder(folders: [id])
        case .unified(let r): loadOlder(folders: folders.filter { $0.role == r }.map(\.id))
        default: break
        }
    }

    func searchOnServer() {
        isSearchingServer = true
        let text = search
        var id: Int64?
        if case .folder(let f) = selectedItem { id = f }
        Task {
            do { _ = try await service.searchServer(text, folderID: id) } catch { errorMessage = error.localizedDescription }
            isSearchingServer = false
            scheduleReload(now: true)
        }
    }

    // MARK: Selección y lectura

    private func selectionChanged() {
        markReadTask?.cancel()
        guard selection.count == 1, let id = selection.first, let m = messages.first(where: { $0.id == id }) else {
            reader.clear(); return
        }
        reader.show(m, threaded: currentSort.threaded)
        guard prefs.layout != .hidden, prefs.markRead != .manual, m.threadUnread > 0 || m.isUnread else { return }
        let delay = prefs.markRead == .immediately ? 0 : prefs.markReadDelay
        markReadTask = Task {
            try? await Task.sleep(for: .seconds(delay))
            guard !Task.isCancelled, selection == [id] else { return }
            let ids = reader.items.map(\.message).filter(\.isUnread).map(\.id)
            try? await service.setFlags(ids.isEmpty ? [id] : ids, add: true, .seen)
        }
    }

    func openDraftOrMessage(_ m: MessageSummary) {
        if folder(m.folderID)?.role == .drafts { editDraft(m) } else { openMessage?(m.id) }
    }

    func selectNext(_ step: Int) {
        let order = groups.flatMap(\.messages)
        guard !order.isEmpty else { return }
        let i = order.firstIndex { selection.contains($0.id) }.map { $0 + step } ?? 0
        if order.indices.contains(i) { selection = [order[i].id] }
    }

    // MARK: Acciones

    /// Con conversaciones agrupadas, la acción alcanza a todo el hilo dentro de su carpeta.
    private func expand(_ ids: [Int64]) async throws -> [Int64] {
        currentSort.threaded && search.isEmpty ? try await store.threadRows(ids) : ids
    }

    private func run(_ body: @escaping () async throws -> Void) {
        Task { do { try await body() } catch { errorMessage = error.localizedDescription } }
    }

    private func leave(_ ids: Set<Int64>) {
        guard !selection.isDisjoint(with: ids) else { return }
        let order = groups.flatMap(\.messages)
        guard prefs.selectNextAfterAction, let last = order.lastIndex(where: { ids.contains($0.id) }) else { selection = []; return }
        let next = order[(last + 1)...].first { !ids.contains($0.id) } ?? order[..<last].last { !ids.contains($0.id) }
        selection = next.map { [$0.id] } ?? []
    }

    private func undoable(_ text: String, _ ids: [Int64], movedTo: String? = nil, _ op: @escaping ([Int64]) async throws -> [Int64]) {
        guard !ids.isEmpty else { return }
        run { [self] in
            let all = try await expand(ids)
            leave(Set(ids))
            let ops = try await op(all)
            toast = UndoToast(text: all.count == 1 ? text : "\(text) (\(all.count))", kind: .operation(ops), expires: Date().addingTimeInterval(6), movedTo: movedTo)
            if let movedTo, !ops.isEmpty { prefs.moves.record(movedTo) }
        }
    }

    func perform(_ a: MessageAction, on ids: [Int64]) {
        let list = messages.filter { ids.contains($0.id) }
        if [.archive, .junk].contains(a), list.contains(where: \.isLocal) {
            errorMessage = "Los mensajes de las carpetas locales ya no están en el buzón. Puedes moverlos a otra carpeta local, devolverlos a una cuenta o eliminarlos."; return
        }
        switch a {
        case .none: break
        case .archive: undoable("Archivado", ids) { try await self.service.move($0, toRole: .archive) }
        case .junk: undoable("Movido a no deseado", ids) { try await self.service.move($0, toRole: .junk) }
        case .delete: undoable("Eliminado", ids) { try await self.service.delete($0) }
        case .toggleRead:
            let unread = list.contains { $0.isUnread || $0.threadUnread > 0 }
            markReadTask?.cancel()
            run { [self] in try await service.setFlags(unread ? try await expand(ids) : ids, add: unread, .seen) }
        case .flag:
            let on = !list.allSatisfy(\.isFlagged)
            run { [self] in try await service.setFlags(on ? ids : try await expand(ids), add: on, .flagged) }
        case .pin:
            let on = !list.allSatisfy(\.isPinned)
            run { [self] in try await store.setPinned(ids, on) }
        case .snooze: snooze(ids, until: SnoozeOption.tomorrow.date)
        }
    }

    func perform(_ a: MessageAction) { perform(a, on: Array(selection)) }

    func move(_ ids: [Int64], to f: Folder) {
        let local = Set(messages.filter { ids.contains($0.id) && $0.isLocal }.map(\.id))
        if f.isLocal {
            // La primera vez se explica: el correo deja de estar en el servidor.
            if local.count < ids.count, !prefs.localExplained { stashRequest = StashRequest(ids: ids, folder: f) } else { stash(ids, to: f) }
            return
        }
        if !local.isEmpty { upload(Array(local), to: f) }
        let rest = ids.filter { !local.contains($0) }
        if !rest.isEmpty { moveInServer(rest, to: f) }
    }
    private func moveInServer(_ ids: [Int64], to f: Folder) {
        undoable("Movido a \(displayName(f))", ids, movedTo: FolderKey.make(f)) { try await self.service.move($0, to: f) }
    }

    /// Cuenta común de los mensajes, o nada si son de varias: un mismo destino no serviría para todos.
    func commonAccount(_ ids: [Int64]) -> String? {
        let all = Set(messages.filter { ids.contains($0.id) }.map(\.accountID))
        return all.count == 1 ? all.first : nil
    }

    /// Carpetas a las que se está llevando correo una y otra vez, para no buscarlas en la lista.
    func suggestedFolders(for ids: [Int64]) -> [Folder] {
        let a = commonAccount(ids)
        let here = Set(messages.filter { ids.contains($0.id) }.map(\.folderID))
        // Archivo, papelera y no deseado ya tienen su propia orden.
        let options = Dictionary(folders.filter { ($0.isLocal || $0.accountID == a) && $0.selectable && ![.archive, .trash, .junk].contains($0.role) && here != [$0.id] }.map { (FolderKey.make($0), $0) }) { x, _ in x }
        return prefs.moves.suggestions { options[$0] != nil }.compactMap { options[$0] }
    }
    /// La última a la que se movió algo y que sirve para estos mensajes.
    func lastFolder(for ids: [Int64]) -> Folder? {
        guard !ids.isEmpty else { return nil }
        let a = commonAccount(ids), here = Set(messages.filter { ids.contains($0.id) }.map(\.folderID))
        return prefs.moves.entries.lazy.compactMap { [folders] e in folders.first { FolderKey.make($0) == e.folder && ($0.isLocal || $0.accountID == a) && here != [$0.id] } }.first
    }

    // MARK: Almacén local

    /// Las del usuario, sin la papelera.
    var localFolders: [Folder] { folders.filter { $0.isLocal && $0.role != .trash } }

    /// Una cada vez, con su avance a la vista y la posibilidad de pararla.
    private func long(_ title: String, _ body: @escaping (@escaping MailProgress) async throws -> Void) {
        guard activityTask == nil else { errorMessage = "Espera a que termine lo que está en marcha."; return }
        var latest = Activity(title: title)
        // Si acaba enseguida, no llega a asomar.
        let reveal = Task { try? await Task.sleep(for: .milliseconds(400)); if !Task.isCancelled { activity = latest } }
        activityTask = Task {
            do {
                try await body { @MainActor done, total in
                    latest.done = done; latest.total = total
                    if self.activity != nil { self.activity = latest }
                }
            } catch is CancellationError {} catch { errorMessage = error.localizedDescription }
            reveal.cancel(); activity = nil; activityTask = nil
        }
    }
    func stopActivity() { activityTask?.cancel() }

    func confirmStash(_ r: StashRequest) { prefs.localExplained = true; stash(r.ids, to: r.folder) }

    private func stash(_ ids: [Int64], to f: Folder) {
        long("Guardando en «\(displayName(f))»") { [self] report in
            let all = try await expand(ids)
            leave(Set(ids))
            let r = try await service.stash(all, to: f, progress: report)
            if r.saved > 0 {
                let key = FolderKey.make(f), many = r.saved == 1 ? "" : " (\(r.saved))", freed = r.bytes > 1_000_000 ? ", \(r.bytes.formatted(.byteCount(style: .file))) menos en el servidor" : ""
                toast = UndoToast(text: "Guardado en \(displayName(f))\(many)\(freed)", kind: .operation(r.ops), expires: Date().addingTimeInterval(6), movedTo: key)
                prefs.moves.record(key)
            }
            if let e = r.failure { errorMessage = "\(all.count - r.saved == 1 ? "Un mensaje sigue" : "\(all.count - r.saved) mensajes siguen") en su sitio, sin tocar. \(e)" }
        }
    }

    private func upload(_ ids: [Int64], to f: Folder) {
        long("Devolviendo a \(ownerName(f.accountID))") { [self] report in
            let all = try await expand(ids)
            leave(Set(ids))
            let n = try await service.upload(all, to: f, progress: report)
            inform(n == 1 ? "Devuelto a \(displayName(f))" : "\(n) mensajes devueltos a \(displayName(f))")
        }
    }

    private func inform(_ text: String, _ url: URL? = nil) { toast = UndoToast(text: text, kind: .done(url), expires: Date().addingTimeInterval(url == nil ? 4 : 10)) }

    func createLocalFolder(_ name: String, _ r: LocalFolderRequest) {
        run { [self] in
            let f = try await store.createLocalFolder(named: name, parent: r.parent)
            await reload()
            if !r.moving.isEmpty { move(r.moving, to: f) } else { selectedItem = .folder(f.id) }
        }
    }

    /// - Parameter branch: una carpeta con sus subcarpetas; sin ella, todo el almacén.
    func exportLocal(_ branch: Folder? = nil) {
        let p = NSOpenPanel()
        p.canChooseDirectories = true; p.canChooseFiles = false; p.canCreateDirectories = true
        p.prompt = "Exportar aquí"; p.message = "Elige dónde guardar la copia. Se creará una carpeta con un archivo .mbox por cada carpeta."
        guard p.runModal() == .OK, let dir = p.url else { return }
        long("Exportando") { [self] report in
            let list = try await store.folders(accountID: LocalStore.accountID), chosen = if let branch { try await store.localBranch(branch) } else { list.filter { $0.role != .trash || $0.total > 0 } }
            let day = Date().formatted(.iso8601.year().month().day())
            let (url, r) = try await LocalBackup.export(chosen, from: store, to: dir, name: branch.map { "\($0.name) \(day)" } ?? "Correo de Mailto \(day)", progress: report)
            if r.failed > 0 { errorMessage = "\(r.failed) mensajes no se han podido leer y no están en la copia." }
            inform(r.messages == 1 ? "Un mensaje exportado" : "\(r.messages) mensajes exportados", url)
        }
    }
    func importLocal() {
        let p = NSOpenPanel()
        p.canChooseDirectories = true; p.canChooseFiles = true; p.allowsMultipleSelection = true
        p.prompt = "Importar"; p.message = "Elige una copia de Mailto, buzones .mbox (Mail, Thunderbird…) o mensajes .eml."
        guard p.runModal() == .OK, !p.urls.isEmpty else { return }
        let urls = p.urls
        long("Importando") { [self] report in
            let found = LocalBackup.sources(urls)
            guard !found.isEmpty else { errorMessage = "No hay correo que importar en lo que has elegido. Se admiten archivos .mbox y .eml; los .pst de Outlook, no."; return }
            let r = try await LocalBackup.import(found, into: store, progress: report)
            let again = r.repeated == 0 ? "" : r.repeated == 1 ? "; uno ya estaba" : "; \(r.repeated) ya estaban"
            inform((r.messages == 1 ? "Un mensaje importado" : "\(r.messages) mensajes importados") + again)
        }
    }

    // MARK: Favoritos

    var favoriteFolders: [Folder] { prefs.favorites.compactMap { k in folders.first { $0.selectable && FolderKey.make($0) == k } } }
    func isFavorite(_ f: Folder) -> Bool { prefs.favorites.contains(FolderKey.make(f)) }
    func toggleFavorite(_ f: Folder) {
        let k = FolderKey.make(f)
        withAnimation(Motion.smooth) { if isFavorite(f) { prefs.favorites.removeAll { $0 == k } } else { prefs.favorites.append(k) } }
    }
    func moveFavorites(from: IndexSet, to: Int) {
        // Las que no se ven (de una cuenta desconectada, por ejemplo) se conservan al final.
        var seen = favoriteFolders.map(FolderKey.make)
        let rest = prefs.favorites.filter { !seen.contains($0) }
        seen.move(fromOffsets: from, toOffset: to)
        prefs.favorites = seen + rest
    }

    // El orden de los buzones es uno solo: vale para sus secciones, «Todas las bandejas», «Enviados» y los ajustes.
    func orderAccounts(_ ids: [String]) {
        let known = ids.compactMap(account)
        guard known.count == accounts.count, known.map(\.id) != accounts.map(\.id) else { return }
        withAnimation(Motion.smooth) { accounts = known }
        run { [self] in try await store.reorder(accountIDs: ids) }
    }
    func moveAccounts(from: IndexSet, to: Int) {
        var ids = accounts.map(\.id)
        ids.move(fromOffsets: from, toOffset: to)
        orderAccounts(ids)
    }
    func moveAccount(_ id: String, to target: String) { orderAccounts(accounts.map(\.id).moving(id, to: target)) }
    /// El buzón de encima (-1) o de debajo (1), si lo hay.
    func neighbor(of id: String, _ step: Int) -> String? {
        guard let i = accounts.firstIndex(where: { $0.id == id }), accounts.indices.contains(i + step) else { return nil }
        return accounts[i + step].id
    }

    func snooze(_ ids: [Int64], until: Date?) {
        run { [self] in
            let all = try await expand(ids)
            leave(Set(ids))
            try await service.snooze(all, until: until)
        }
    }

    func markAllRead(_ item: SidebarItem) {
        let ids: [Int64] = switch item {
        case .folder(let id): [id]
        case .unified(let r): folders.filter { $0.role == r }.map(\.id)
        default: []
        }
        run { [self] in for id in ids { try await service.setFlags(try await store.ids(folderID: id), add: true, .seen) } }
    }

    func emptyTrash(_ f: Folder) {
        run { [self] in _ = try await service.delete(try await store.ids(folderID: f.id), permanently: true, undoWindow: 0) }
    }

    func undoToast() {
        guard let t = toast else { return }
        toast = nil
        run { [self] in
            switch t.kind {
            case .operation(let ops):
                if let m = t.movedTo { prefs.moves.takeBack(m) }
                try await service.undo(ops)
            case .send(let id): if let d = try await service.cancelSend(id: id) { present(d, unsaved: true) } else { errorMessage = "El mensaje ya se había enviado." }
            case .done(let url): if let url { NSWorkspace.shared.activateFileViewerSelecting([url]) }
            }
        }
    }

    enum Receiving { case idle, working, done }
    private(set) var receiving = Receiving.idle

    /// Lo pide el usuario: se ve trabajar aunque el servidor conteste al instante, y confirma al terminar.
    func refresh() {
        guard receiving != .working, !accounts.isEmpty else { return }
        receiving = .working
        Task {
            async let turn: Void? = try? Task.sleep(for: .milliseconds(900))
            await service.refresh()
            _ = await turn
            for _ in 0..<400 where isSyncing { try? await Task.sleep(for: .milliseconds(150)) }
            let fine = !isSyncing && accounts.allSatisfy { switch statuses[$0.id] { case .offline, .needsLogin: false; default: true } }
            receiving = fine ? .done : .idle // si algo falla, lo explica la barra lateral
            guard fine else { return }
            try? await Task.sleep(for: .seconds(2))
            if receiving == .done { receiving = .idle }
        }
    }

    // MARK: Redacción

    func present(_ d: Draft, unsaved: Bool = false) {
        if unsaved { unsavedDrafts.insert(d.id) }
        composing[d.id] = d
        if let openCompose { openCompose(d.id) } else { pendingCompose.append(d.id) }
    }
    func attachComposeOpener(_ f: @escaping (String) -> Void) {
        openCompose = f
        pendingCompose.forEach(f); pendingCompose = []
    }
    func updateDraft(_ d: Draft) { if composing[d.id] != nil { composing[d.id] = d } }

    func compose() {
        guard let a = defaultAccount else { addAccount(); return }
        present(ComposeFactory.new(account: a, signature: signatures.signature(for: a.id, isReply: false)))
    }
    func compose(to list: [MailAddress]) {
        guard let a = defaultAccount else { addAccount(); return }
        var d = ComposeFactory.new(account: a, signature: signatures.signature(for: a.id, isReply: false))
        d.to = list
        present(d)
    }
    func compose(url: URL) {
        guard let a = defaultAccount, let d = ComposeFactory.mailto(url, account: a, signature: signatures.signature(for: a.id, isReply: false)) else { return }
        present(d)
    }

    func respond(_ kind: Draft.Kind, to message: MessageSummary? = nil) {
        guard let m = message ?? reader.items.last?.message ?? selectedMessages.first, let a = replyAccount(for: m) else { return }
        run { [self] in
            let parsed = ParsedMessage(raw: try await service.body(of: m))
            present(ComposeFactory.response(kind, to: m, parsed: parsed, account: a, signature: signatures.signature(for: a.id, isReply: true)))
        }
    }

    /// Un mensaje del almacén ya no es de ninguna cuenta: se contesta desde la que lo recibió.
    private func replyAccount(for m: MessageSummary) -> Account? {
        if let a = account(m.accountID) { return a }
        let mine = Set((m.to + m.cc + [m.from]).map { $0.email.lowercased() })
        return accounts.first { $0.allAddresses.contains { mine.contains($0.lowercased()) } } ?? account(prefs.defaultAccountID) ?? accounts.first
    }

    func editDraft(_ m: MessageSummary) {
        guard let a = account(m.accountID) else { return }
        run { [self] in present(ComposeFactory.edit(m, parsed: ParsedMessage(raw: try await service.body(of: m)), account: a)) }
    }

    func send(_ d: Draft, at date: Date?) {
        composing[d.id] = nil
        let delay = Double(prefs.undoSendSeconds)
        let when = date ?? Date().addingTimeInterval(delay)
        run { [self] in
            try await service.send(d, at: when)
            if let date { toast = UndoToast(text: "Se enviará el \(date.formatted(date: .abbreviated, time: .shortened))", kind: .send(d.id), expires: Date().addingTimeInterval(6)) }
            else if delay > 0 { toast = UndoToast(text: "Enviando…", kind: .send(d.id), expires: when) }
        }
    }

    // MARK: Envíos pendientes

    /// Se retira antes de volver a ponerlo en cola: si ya estaba saliendo, no puede salir dos veces.
    private func takeFromOutbox(_ o: OutboxItem, _ then: @escaping (Draft) async throws -> Void) {
        run { [self] in
            guard let d = try await service.cancelSend(id: o.id) else { errorMessage = "El mensaje ya se había enviado."; return }
            try await then(d)
        }
    }
    func reschedule(_ o: OutboxItem, at date: Date) { takeFromOutbox(o) { try await self.service.send($0, at: date) } }
    func editScheduled(_ o: OutboxItem) { takeFromOutbox(o) { self.present($0, unsaved: true) } }
    func returnToDrafts(_ o: OutboxItem) { takeFromOutbox(o) { self.closeCompose($0, changed: true) } }

    /// Al cerrar la ventana sin enviar, se guarda en Borradores.
    func closeCompose(_ d: Draft, changed: Bool) {
        composing[d.id] = nil; unsavedDrafts.remove(d.id)
        guard changed else { Task { try? await store.deleteDraft(id: d.id) }; return }
        Task {
            do { try await service.saveDraft(d) } catch {
                // Sin conexión queda en local y se recupera al volver a abrir la app.
                errorMessage = "El borrador está a salvo en este Mac, pero no se pudo subir a la cuenta. Se abrirá la próxima vez que inicies Mailto. \(error.localizedDescription)"
            }
        }
    }
    func discard(_ d: Draft) { composing[d.id] = nil; run { [self] in try await service.discardDraft(d) } }

    // MARK: Cuentas y carpetas

    func save(_ a: Account) { run { [self] in try await service.save(a) } }
    func remove(_ a: Account) { run { [self] in try await service.remove(accountID: a.id); selectedItem = .unified(.inbox) } }
    func createFolder(_ name: String, accountID: String, parent: Folder?) { run { [self] in try await service.createFolder(named: name, accountID: accountID, parent: parent) } }
    func rename(_ f: Folder, to n: String) { 
        run { [self] in
            try await service.rename(f, to: n)
            // Lo que se recuerda de la carpeta va con su nombre nuevo.
            let old = FolderKey.make(f), new = f.accountID + "/" + (f.parentPath.map { $0 + f.delimiter } ?? "") + MailboxName.encode(n)
            func now(_ k: String) -> String { FolderKey.renamed(k, from: old, to: new, delimiter: f.delimiter) }
            prefs.favorites = prefs.favorites.map(now)
            prefs.hiddenFolders = Set(prefs.hiddenFolders.map(now))
            prefs.moves.rename(from: old, to: new, delimiter: f.delimiter)
        }
    }
    func delete(_ f: Folder) { run { [self] in try await service.delete(folder: f); prefs.favorites.removeAll { $0 == FolderKey.make(f) }; prefs.moves.remove(FolderKey.make(f)); selectedItem = .unified(.inbox) } }
    func runRules() { run { [self] in try await service.runRules() } }
}

extension FolderRole {
    var title: String {
        switch self {
        case .inbox: "Bandeja de entrada"
        case .drafts: "Borradores"
        case .sent: "Enviados"
        case .archive: "Archivo"
        case .junk: "No deseado"
        case .trash: "Papelera"
        case .all: "Todos"
        case .flagged: "Destacados"
        case .other: "Carpeta"
        }
    }
    var symbol: String {
        switch self {
        case .inbox: "tray"
        case .drafts: "doc.text"
        case .sent: "paperplane"
        case .archive: "archivebox"
        case .junk: "xmark.bin"
        case .trash: "trash"
        case .all: "tray.full"
        case .flagged: "star"
        case .other: "folder"
        }
    }
}

enum DateBucket {
    static func title(_ d: Date) -> (String, String) {
        let c = Calendar.current, now = Date()
        if d > now.addingTimeInterval(60) && !c.isDateInToday(d) { return ("future", "Próximos") }
        if c.isDateInToday(d) { return ("today", "Hoy") }
        if c.isDateInYesterday(d) { return ("yesterday", "Ayer") }
        if c.isDate(d, equalTo: now, toGranularity: .weekOfYear) { return ("week", "Esta semana") }
        if let last = c.date(byAdding: .weekOfYear, value: -1, to: now), c.isDate(d, equalTo: last, toGranularity: .weekOfYear) { return ("lastweek", "Semana pasada") }
        let t = d.formatted(.dateTime.month(.wide).year())
        return (t, t.prefix(1).uppercased() + t.dropFirst())
    }
}

enum SnoozeOption: String, CaseIterable, Identifiable {
    case laterToday, tonight, tomorrow, weekend, nextWeek
    var id: String { rawValue }
    var title: String {
        switch self {
        case .laterToday: "Dentro de 3 horas"
        case .tonight: "Esta tarde, 20:00"
        case .tomorrow: "Mañana, 8:00"
        case .weekend: "El sábado, 9:00"
        case .nextWeek: "El lunes, 8:00"
        }
    }
    /// «Esta tarde» deja de ofrecerse cuando ya ha pasado.
    static var available: [SnoozeOption] { allCases.filter { $0 != .tonight || Calendar.current.component(.hour, from: Date()) < 20 } }
    var date: Date {
        let c = Calendar.current, now = Date()
        func next(_ comps: DateComponents) -> Date { c.nextDate(after: now, matching: comps, matchingPolicy: .nextTime) ?? now.addingTimeInterval(86400) }
        switch self {
        case .laterToday: return now.addingTimeInterval(3 * 3600)
        case .tonight: return next(DateComponents(hour: 20, minute: 0))
        case .tomorrow: return c.date(bySettingHour: 8, minute: 0, second: 0, of: c.date(byAdding: .day, value: 1, to: now)!)!
        case .weekend: return next(DateComponents(hour: 9, minute: 0, weekday: 7))
        case .nextWeek: return next(DateComponents(hour: 8, minute: 0, weekday: 2))
        }
    }
}
