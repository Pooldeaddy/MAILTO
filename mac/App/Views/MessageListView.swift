import MailCore
import SwiftUI

struct MessageListView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        VStack(spacing: 0) {
            if model.prefs.showFilterBar { FilterBar().transition(Motion.slide(.top)) }
            if !model.search.isEmpty { searchBar.transition(Motion.slide(.top)) }
            ZStack {
                if model.prefs.listStyle == .table { MessageTable().transition(.opacity) } else { rows.transition(.opacity) }
            }
            .refreshes(on: model.listToken)
            .overlay { if model.messages.isEmpty && model.isReady && !model.isSwitching { empty.entrance() } }
            .zIndex(1)
        }
        .clipped()
        .animation(Motion.smooth, value: model.prefs.showFilterBar)
        .animation(Motion.smooth, value: model.search.isEmpty)
        .animation(Motion.fade, value: model.prefs.listStyle)
        .background(.background)
        .onKeyPress(.delete) { model.perform(.delete); return .handled }
    }

    private var searchBar: some View {
        HStack {
            Text("\(model.messages.count) resultados en este Mac").foregroundStyle(.secondary).contentTransition(.numericText())
            Spacer()
            if model.isSearchingServer { ProgressView().controlSize(.small) }
            if !isLocal { Button("Buscar también en el servidor") { model.searchOnServer() }.buttonStyle(.link).disabled(model.isSearchingServer || model.isDemo) }
        }
        .font(.callout).padding(.horizontal, 12).padding(.vertical, 6)
    }

    private var isLocal: Bool { if case .folder(let id) = model.selectedItem { model.folder(id)?.isLocal == true } else { false } }

    @ViewBuilder private var empty: some View {
        if model.accounts.isEmpty {
            ContentUnavailableView {
                Label("Añade tu primera cuenta", systemImage: "at")
            } description: { Text("Gmail, Outlook, iCloud, Yahoo o el correo de tu empresa.") } actions: {
                Button("Añadir cuenta…") { model.addAccount() }.buttonStyle(.borderedProminent)
            }
        } else if !model.search.isEmpty { ContentUnavailableView.search(text: model.search) }
        else if !model.filters.isEmpty { ContentUnavailableView("Nada con este filtro", systemImage: "line.3.horizontal.decrease.circle") }
        else if model.isSyncing { ProgressView("Descargando correo…") }
        else if isLocal { ContentUnavailableView("Carpeta vacía", systemImage: "folder", description: Text("Arrastra aquí mensajes de cualquier cuenta para guardarlos en este Mac y liberar espacio en el buzón.")) }
        else { ContentUnavailableView("Todo al día", systemImage: "checkmark.circle", description: Text("No hay mensajes aquí.")) }
    }

    private var rows: some View {
        @Bindable var model = model
        return ScrollViewReader { proxy in
            List(selection: $model.selection) {
                ForEach(model.groups) { g in
                    Section {
                        ForEach(g.messages) { m in
                            MessageRow(message: m)
                                .tag(m.id)
                                .listRowSeparator(.hidden, edges: .top)
                                .listRowSeparator(m.id == g.messages.last?.id ? .hidden : .visible, edges: .bottom)
                                .draggable(MessageDrag(ids: model.selection.contains(m.id) ? Array(model.selection) : [m.id]))
                                .swipeActions(edge: .leading) { swipe(model.prefs.swipeLeading, m) }
                                .swipeActions(edge: .trailing) { swipe(model.prefs.swipeTrailing, m); if model.prefs.swipeTrailing != .delete { swipe(.delete, m) } }
                                .onAppear { if m.id == model.messages.last?.id { model.reachedBottom() } }
                        }
                    } header: { if !g.title.isEmpty { Text(g.title) } }.listSectionSeparator(.hidden)
                }
                if model.isLoadingMore { ProgressView().frame(maxWidth: .infinity).listRowSeparator(.hidden) }
                else if canLoadOlder { Button("Cargar mensajes anteriores") { model.loadOlderInCurrentView() }.buttonStyle(.link).frame(maxWidth: .infinity).listRowSeparator(.hidden) }
            }
            .listStyle(.inset)
            // Sin esto, List conserva la altura estimada de cuando estaba vacía y recorta las filas que llegan después.
            .environment(\.defaultMinListRowHeight, model.prefs.rowHeight)
            .id(ListIdentity(height: model.prefs.rowHeight, isEmpty: model.messages.isEmpty))
            .contextMenu(forSelectionType: Int64.self) { MessageMenu(ids: Array($0), model: model) } primaryAction: { ids in
                if let m = model.messages.first(where: { ids.contains($0.id) }) { model.openDraftOrMessage(m) }
            }
            .onChange(of: model.selection) { if model.selection.count == 1, let id = model.selection.first { proxy.scrollTo(id) } }
        }
    }

    private var canLoadOlder: Bool {
        guard !model.isDemo, !model.reachedEnd, model.search.isEmpty, model.filters.isEmpty, !model.messages.isEmpty else { return false }
        if case .unified = model.selectedItem { return true }
        return false
    }

    @ViewBuilder private func swipe(_ a: MessageAction, _ m: MessageSummary) -> some View {
        if a != .none { Button { model.perform(a, on: [m.id]) } label: { Label(a.title, systemImage: a.symbol) }.tint(a.tint) }
    }
}

/// Cuando cambia, la lista se reconstruye y vuelve a medir sus filas.
private struct ListIdentity: Hashable { var height: CGFloat; var isEmpty: Bool }

struct FilterBar: View {
    @Environment(AppModel.self) private var model
    var body: some View {
        // Si no caben, primero pierden el icono y después el texto, en lugar de cortarse por el borde.
        ViewThatFits(in: .horizontal) {
            chips { Label($0.title, systemImage: $0.symbol) }
            chips { Text($0.title) }
            chips(padding: 7, spacing: 4) { Text($0.title).font(.subheadline) }
            chips(padding: 8) { Image(systemName: $0.symbol).frame(minWidth: 18).accessibilityLabel($0.title) }
        }
        .padding(.horizontal, 12).padding(.vertical, 7).frame(maxWidth: .infinity, alignment: .leading)
    }

    private func chips(padding: CGFloat = 9, spacing: CGFloat = 6, @ViewBuilder _ label: @escaping (QuickFilter) -> some View) -> some View {
        HStack(spacing: spacing) {
            ForEach(model.prefs.filters) { f in
                let on = model.filters.contains(f)
                Button { withAnimation(Motion.quick) { if on { model.filters.remove(f) } else { model.filters.insert(f) } } } label: {
                    label(f).lineLimit(1).fixedSize()
                        .font(.callout).padding(.horizontal, padding).frame(height: 24)
                        .background(on ? AnyShapeStyle(.tint) : AnyShapeStyle(.quaternary.opacity(0.6)), in: .capsule)
                        .foregroundStyle(on ? AnyShapeStyle(.white) : AnyShapeStyle(.secondary))
                }
                .buttonStyle(PressableStyle()).help(f.title).accessibilityAddTraits(on ? .isSelected : [])
            }
        }
    }
}

struct MessageMenu: View {
    let ids: [Int64]
    let model: AppModel
    var body: some View {
        if !ids.isEmpty {
            let one = ids.count == 1 ? model.messages.first { $0.id == ids[0] } : nil
            if let one {
                Button("Responder") { model.respond(.reply, to: one) }
                Button("Responder a todos") { model.respond(.replyAll, to: one) }
                Button("Reenviar") { model.respond(.forward, to: one) }
                Divider()
            }
            ForEach([MessageAction.toggleRead, .flag, .pin]) { a in Button { model.perform(a, on: ids) } label: { Label(a.title, systemImage: a.symbol) } }
            Menu("Posponer") { SnoozeMenu(ids: ids, model: model) }
            SuggestedMoves(ids: ids, model: model)
            Menu("Mover a") { MoveMenu(ids: ids, model: model) }
            Divider()
            ForEach([MessageAction.archive, .junk]) { a in Button { model.perform(a, on: ids) } label: { Label(a.title, systemImage: a.symbol) } }
            Button(role: .destructive) { model.perform(.delete, on: ids) } label: { Label("Eliminar", systemImage: "trash") }
            if let one {
                Divider()
                Button("Buscar mensajes de \(one.from.display)") { model.selectedItem = .everything; model.search = "de:\(one.from.email)" }
                AgendaButton(address: one.from)
                Button("Crear regla para este remitente") {
                    var r = MailRule()
                    r.name = "Correo de \(one.from.display)"; r.isEnabled = false
                    r.conditions = [Condition(field: .from, op: .contains, value: one.from.email)]
                    model.rules.append(r)
                    model.errorMessage = "Regla creada y desactivada. Elige qué debe hacer en Ajustes › Reglas."
                }
            }
        }
    }
}

struct AgendaButton: View {
    let address: MailAddress
    var body: some View {
        if let m = AppDelegate.model, !address.email.isEmpty { Button(m.card(for: address.email) == nil ? "Añadir a la agenda" : "Ver en la agenda") { m.showCard(for: address) } }
    }
}

struct Avatar: View {
    let address: MailAddress
    var size: CGFloat = 32
    var body: some View {
        // FNV-1a: direcciones parecidas dan colores distintos, y siempre los mismos.
        let hash = address.email.lowercased().utf8.reduce(UInt32(2_166_136_261)) { ($0 ^ UInt32($1)) &* 16_777_619 }
        let hue = Double((hash ^ hash >> 15) % 360) / 360
        let words = address.display.split(whereSeparator: { !$0.isLetter && !$0.isNumber })
        Text(words.prefix(2).compactMap(\.first).map(String.init).joined().uppercased())
            .font(.system(size: size * 0.38, weight: .semibold, design: .rounded)).foregroundStyle(.white)
            .frame(width: size, height: size)
            .background(Color(hue: hue, saturation: 0.5, brightness: 0.68).gradient, in: .circle)
            .accessibilityHidden(true)
    }
}

struct MessageRow: View {
    @Environment(AppModel.self) private var model
    let message: MessageSummary
    @State private var hovering = false

    var body: some View {
        let p = model.prefs, m = message
        let unread = m.isUnread || m.threadUnread > 0
        let who = model.isOutgoing ? (m.to.isEmpty ? "(sin destinatario)" : m.to.map(\.display).joined(separator: ", ")) : m.from.display
        let subject = m.subject.isEmpty ? "(sin asunto)" : m.subject
        HStack(alignment: .top, spacing: 9) {
            Circle().fill(unread ? AnyShapeStyle(.tint) : AnyShapeStyle(.clear)).frame(width: 8, height: 8).padding(.top, p.showAvatars ? 12 : 5)
                .scaleEffect(unread || Motion.reduced ? 1 : 0.2).animation(Motion.smooth, value: unread)
                .accessibilityLabel(unread ? "No leído" : "")
            if p.showAvatars { Avatar(address: model.isOutgoing ? m.to.first ?? m.from : m.from, size: p.density == .compact ? 24 : 32) }
            VStack(alignment: .leading, spacing: p.density == .compact ? 1 : 2) {
                HStack(spacing: 5) {
                    Text(p.subjectFirst ? subject : who).font(.system(size: p.listFontSize, weight: unread ? .semibold : .regular)).lineLimit(1)
                    if m.threadCount > 1 {
                        Text("\(m.threadCount)").font(.caption2.monospacedDigit()).padding(.horizontal, 5).padding(.vertical, 1)
                            .background(.quaternary, in: .capsule).accessibilityLabel("\(m.threadCount) mensajes")
                    }
                    Spacer(minLength: 4)
                    ZStack(alignment: .trailing) { if hovering && !p.hoverActions.isEmpty { hoverButtons.transition(.opacity) } else { indicators.transition(.opacity) } }
                        .animation(.easeOut(duration: 0.12), value: hovering)
                }
                Text(p.subjectFirst ? who : subject).font(.system(size: p.listFontSize - 1)).foregroundStyle(p.subjectFirst ? .secondary : .primary).lineLimit(1)
                if p.previewLines > 0 && !m.snippet.isEmpty {
                    Text(m.snippet).font(.system(size: p.listFontSize - 1)).foregroundStyle(.secondary).lineLimit(p.previewLines)
                }
            }.alignmentGuide(.listRowSeparatorLeading) { $0[.leading] }
        }
        .padding(.vertical, p.density.padding)
        .frame(height: p.rowHeight, alignment: .top)
        .overlay(alignment: .leading) {
            if p.showAccountColor && model.accounts.count > 1 {
                Capsule().fill(model.color(m.accountID)).frame(width: 3).padding(.vertical, 3).offset(x: -7).accessibilityHidden(true)
            }
        }
        .contentShape(.rect)
        .onHover { hovering = $0 }
        .accessibilityElement(children: .combine)
    }

    private var indicators: some View {
        HStack(spacing: 5) {
            let m = message
            Group {
                if m.isPinned { Image(systemName: "pin.fill").foregroundStyle(.yellow).transition(Motion.pop) }
                if m.isFlagged { Image(systemName: "star.fill").foregroundStyle(.orange).transition(Motion.pop) }
                if m.flags.contains(.answered) { Image(systemName: "arrowshape.turn.up.left") }
                if m.flags.contains(.forwarded) { Image(systemName: "arrowshape.turn.up.right") }
                if m.hasAttachments { Image(systemName: "paperclip") }
            }.imageScale(.small)
            if model.prefs.showSize { Text(m.size.formatted(.byteCount(style: .file))) }
            Text(m.snoozedUntil.map { "hasta \($0.formatted(date: .abbreviated, time: .shortened))" } ?? DateLabel.text(m.date, full: model.prefs.fullDates)).monospacedDigit()
        }
        .font(.system(size: model.prefs.listFontSize - 2)).foregroundStyle(.secondary).lineLimit(1).fixedSize()
    }

    private var hoverButtons: some View {
        HStack(spacing: 8) {
            ForEach(model.prefs.hoverActions) { a in
                Button { model.perform(a, on: [message.id]) } label: { Image(systemName: a.symbol) }.buttonStyle(.borderless).help(a.title)
            }
        }.imageScale(.medium)
    }
}

enum DateLabel {
    static func text(_ d: Date, full: Bool) -> String {
        if full { return d.formatted(date: .numeric, time: .shortened) }
        let c = Calendar.current
        if c.isDateInToday(d) { return d.formatted(date: .omitted, time: .shortened) }
        if c.isDateInYesterday(d) { return "Ayer" }
        if d > Date().addingTimeInterval(-6 * 86400) && d < Date() { return d.formatted(.dateTime.weekday(.wide)).capitalized }
        if c.isDate(d, equalTo: Date(), toGranularity: .year) { return d.formatted(.dateTime.day().month(.abbreviated)) }
        return d.formatted(date: .numeric, time: .omitted)
    }
}

// MARK: - Vista en columnas

nonisolated extension MessageSummary {
    fileprivate var readOrder: Int { isUnread ? 1 : 0 }
    fileprivate var flagOrder: Int { isFlagged ? 1 : 0 }
    fileprivate var attachOrder: Int { hasAttachments ? 1 : 0 }
    fileprivate var senderName: String { from.display }
    fileprivate var recipientNames: String { to.map(\.display).joined(separator: ", ") }
    fileprivate var displaySubject: String { subject.isEmpty ? "(sin asunto)" : subject }
}

/// Lista clásica: columnas que se ordenan pulsando la cabecera, se arrastran y se ocultan con clic derecho.
struct MessageTable: View {
    @Environment(AppModel.self) private var model
    @AppStorage("columnas") private var customization = TableColumnCustomization<MessageSummary>()

    private static let keys: [(PartialKeyPath<MessageSummary>, SortKey)] = [
        (\.date, .date), (\.senderName, .sender), (\.recipientNames, .recipient), (\.displaySubject, .subject), (\.size, .size),
        (\.readOrder, .unread), (\.flagOrder, .flagged), (\.attachOrder, .attachments), (\.accountID, .account),
    ]

    private var order: Binding<[KeyPathComparator<MessageSummary>]> {
        Binding {
            let dir: SortOrder = model.currentSort.ascending ? .forward : .reverse
            return switch model.currentSort.key {
            case .date: [KeyPathComparator(\.date, order: dir)]
            case .sender: [KeyPathComparator(\.senderName, order: dir)]
            case .recipient: [KeyPathComparator(\.recipientNames, order: dir)]
            case .subject: [KeyPathComparator(\.displaySubject, order: dir)]
            case .size: [KeyPathComparator(\.size, order: dir)]
            case .unread: [KeyPathComparator(\.readOrder, order: dir)]
            case .flagged: [KeyPathComparator(\.flagOrder, order: dir)]
            case .attachments: [KeyPathComparator(\.attachOrder, order: dir)]
            case .account: [KeyPathComparator(\.accountID, order: dir)]
            }
        } set: { new in
            guard let c = new.first, let k = Self.keys.first(where: { $0.0 == c.keyPath })?.1 else { return }
            var s = model.currentSort
            // Al estrenar columna se usa su sentido natural; si se repite, se invierte.
            s.ascending = s.key == k ? !s.ascending : k.defaultAscending
            s.key = k
            model.currentSort = s
        }
    }

    var body: some View {
        @Bindable var model = model
        let size = model.prefs.listFontSize
        Table(of: MessageSummary.self, selection: $model.selection, sortOrder: order, columnCustomization: $customization) {
            TableColumn("●", value: \.readOrder) { m in Circle().fill(m.isUnread ? AnyShapeStyle(.tint) : AnyShapeStyle(.clear)).frame(width: 8, height: 8) }
                .width(18).customizationID("leido")
            TableColumn("★", value: \.flagOrder) { m in if m.isFlagged { Image(systemName: "star.fill").foregroundStyle(.orange).imageScale(.small) } }
                .width(18).customizationID("destacado")
            TableColumn("Adj.", value: \.attachOrder) { m in if m.hasAttachments { Image(systemName: "paperclip").imageScale(.small) } }
                .width(28).customizationID("adjunto")
            TableColumn("De", value: \.senderName) { m in Text(m.senderName).fontWeight(m.isUnread ? .semibold : .regular).font(.system(size: size)) }
                .width(min: 90, ideal: 170).customizationID("de")
            TableColumn("Asunto", value: \.displaySubject) { m in
                HStack(spacing: 6) {
                    Text(m.displaySubject).fontWeight(m.isUnread ? .semibold : .regular).layoutPriority(1)
                    if m.threadCount > 1 { Text("\(m.threadCount)").font(.caption2).foregroundStyle(.secondary).layoutPriority(2) }
                    if model.prefs.previewLines > 0 { Text(m.snippet).foregroundStyle(.secondary) }
                }.lineLimit(1).font(.system(size: size)).frame(maxWidth: .infinity, alignment: .leading)
            }.width(min: 160, ideal: 420).customizationID("asunto")
            TableColumn("Fecha", value: \.date) { m in Text(DateLabel.text(m.date, full: model.prefs.fullDates)).foregroundStyle(.secondary).font(.system(size: size)) }
                .width(min: 70, ideal: 110).customizationID("fecha")
            TableColumn("Tamaño", value: \.size) { m in Text(m.size.formatted(.byteCount(style: .file))).foregroundStyle(.secondary).monospacedDigit() }
                .width(min: 50, ideal: 70).customizationID("tamano")
            TableColumn("Para", value: \.recipientNames) { m in Text(m.recipientNames).foregroundStyle(.secondary) }
                .width(min: 80, ideal: 150).customizationID("para").defaultVisibility(.hidden)
            TableColumn("Cuenta", value: \.accountID) { m in
                HStack(spacing: 5) { Circle().fill(model.color(m.accountID)).frame(width: 7, height: 7); Text(model.ownerName(m.accountID)) }
            }.width(min: 60, ideal: 110).customizationID("cuenta").defaultVisibility(.hidden)
        } rows: {
            ForEach(model.messages) { m in TableRow(m).draggable(MessageDrag(ids: model.selection.contains(m.id) ? Array(model.selection) : [m.id])) }
        }
        .contextMenu(forSelectionType: Int64.self) { MessageMenu(ids: Array($0), model: model) } primaryAction: { ids in
            if let m = model.messages.first(where: { ids.contains($0.id) }) { model.openDraftOrMessage(m) }
        }
    }
}
