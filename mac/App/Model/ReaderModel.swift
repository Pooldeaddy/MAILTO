import MailCore
import SwiftUI

struct ReaderItem: Identifiable {
    var message: MessageSummary
    var parsed: ParsedMessage?
    var error: String?
    var isExpanded: Bool
    var allowRemote = false
    var id: Int64 { message.id }
}

@Observable final class ReaderModel {
    @ObservationIgnored weak var app: AppModel?
    private(set) var items: [ReaderItem] = []
    private(set) var root: MessageSummary?
    private var threaded = true
    @ObservationIgnored private var task: Task<Void, Never>?

    func clear() { task?.cancel(); items = []; root = nil }

    func show(_ m: MessageSummary, threaded: Bool) {
        task?.cancel()
        let sameThread = root.map { $0.accountID == m.accountID && $0.threadID == m.threadID } ?? false
        root = m; self.threaded = threaded
        if !sameThread || !threaded { items = [ReaderItem(message: m, isExpanded: true)] }
        task = Task { await loadThread(initial: !sameThread) }
    }

    /// Actualiza marcas y mensajes nuevos sin perder qué estaba desplegado.
    func refresh() {
        guard root != nil else { return }
        task?.cancel()
        task = Task { await loadThread(initial: false) }
    }

    private func loadThread(initial: Bool) async {
        guard let app, let root else { return }
        var list = threaded ? ((try? await app.store.thread(of: root.id)) ?? []) : ((try? await app.store.messages(ids: [root.id])) ?? [])
        if list.isEmpty { list = [root] }
        guard !Task.isCancelled, self.root?.id == root.id else { return }
        let old = Dictionary(items.map { ($0.id, $0) }, uniquingKeysWith: { a, _ in a })
        let fresh = list.enumerated().map { i, m in
            var item = old[m.id] ?? ReaderItem(message: m, isExpanded: m.isUnread || i == list.count - 1)
            if initial { item.isExpanded = m.isUnread || i == list.count - 1 }
            item.message = m
            return item
        }
        withAnimation(initial || fresh.count == items.count ? nil : Motion.smooth) { items = fresh }
        for item in items where item.isExpanded && item.parsed == nil { await loadBody(item.id) }
    }

    func toggle(_ id: Int64) {
        guard let i = items.firstIndex(where: { $0.id == id }) else { return }
        withAnimation(Motion.smooth) { items[i].isExpanded.toggle() }
        if items[i].isExpanded, items[i].parsed == nil { Task { await loadBody(id) } }
    }
    func expandAll() {
        withAnimation(Motion.smooth) { for i in items.indices { items[i].isExpanded = true } }
        Task { for i in items where i.parsed == nil { await loadBody(i.id) } }
    }
    func allowRemote(_ id: Int64) { if let i = items.firstIndex(where: { $0.id == id }) { withAnimation(Motion.smooth) { items[i].allowRemote = true } } }

    private func loadBody(_ id: Int64) async {
        guard let app, let m = items.first(where: { $0.id == id })?.message else { return }
        do {
            let raw = try await app.service.body(of: m)
            let parsed = await Task.detached { ParsedMessage(raw: raw) }.value
            if let i = items.firstIndex(where: { $0.id == id }) { items[i].parsed = parsed; items[i].error = nil }
        } catch {
            if let i = items.firstIndex(where: { $0.id == id }) { items[i].error = error.localizedDescription }
        }
    }
    func retry(_ id: Int64) { Task { await loadBody(id) } }
}
