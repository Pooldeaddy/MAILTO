import MailCore
import SwiftUI

struct MainView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.openSettings) private var openSettings
    @AppStorage("ajustes.pagina") private var settingsPage = SettingsView.Page.general
    @FocusState private var searching: Bool

    var body: some View {
        @Bindable var model = model
        NavigationSplitView {
            SidebarView().navigationSplitViewColumnWidth(min: 200, ideal: 235, max: 360)
        } detail: {
            ZStack { content.transition(.opacity) }
                .animation(Motion.fade, value: model.prefs.layout)
                .animation(Motion.fade, value: model.selectedItem == .outbox)
                .navigationTitle(model.title)
                .navigationSubtitle(model.subtitle)
        }
        .toolbar(id: "principal") { MainToolbar(model: model) }
        .searchable(text: $model.search, placement: .toolbar, prompt: "Buscar: de:, asunto:, tiene:adjunto…")
        .searchSuggestions {
            if model.search.isEmpty {
                ForEach(["de:", "para:", "asunto:", "tiene:adjunto", "es:noleido", "es:destacado", "despues:2026-01-01"], id: \.self) { Text($0).searchCompletion($0) }
            }
        }
        .searchFocused($searching)
        .onChange(of: model.focusSearch) { if model.focusSearch { searching = true; model.focusSearch = false } }
        .overlay(alignment: .bottom) { VStack(spacing: 8) { ActivityView(); ToastView() }.padding(.bottom, 22) }
        .sheet(item: $model.localFolderRequest) { r in
            FolderNameSheet(title: r.parent.map { "Subcarpeta de «\($0.name)»" } ?? "Carpeta local nueva", name: "") { model.createLocalFolder($0, r) }
        }
        .alert("¿Mover a una carpeta local?", isPresented: Binding(get: { model.stashRequest != nil }, set: { if !$0 { model.stashRequest = nil } }), presenting: model.stashRequest) { r in
            Button("Mover") { model.confirmStash(r) }
            Button("Cancelar", role: .cancel) {}
        } message: { _ in
            Text("El mensaje entero, con sus adjuntos, se guarda en este Mac y después se borra del servidor para liberar espacio. Dejarás de verlo en el móvil, en la web y en otros equipos.\n\nPuedes hacer una copia de seguridad con Archivo › Exportar carpetas locales.")
        }
        .onAppear { KeyMonitor.openKeySettings = { settingsPage = .keys; openSettings() }; KeyMonitor.start(model) }
        .sheet(isPresented: $model.showAddAccount) { AddAccountView().environment(model) }
        .sheet(isPresented: $model.showWelcome) { WelcomeView().environment(model).tint(Color(hex: model.prefs.accentHex)) }
        .alert("Aviso", isPresented: Binding(get: { model.errorMessage != nil }, set: { if !$0 { model.errorMessage = nil } })) {
            Button("Aceptar") {}
        } message: { Text(model.errorMessage ?? "") }
        .frame(minWidth: 860, minHeight: 500)
    }

    @ViewBuilder private var content: some View {
        if model.selectedItem == .outbox {
            OutboxView()
        } else {
            switch model.prefs.layout {
            case .right:
                SplitPane(axis: .horizontal, key: "anchoLista", initial: 400, minFirst: 280, minSecond: 340) { MessageListView() } second: { ReaderView() }
            case .bottom:
                SplitPane(axis: .vertical, key: "altoLista", initial: 340, minFirst: 160, minSecond: 180) { MessageListView() } second: { ReaderView() }
            case .hidden:
                MessageListView().frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
    }
}

struct MainToolbar: CustomizableToolbarContent {
    @Bindable var model: AppModel

    private var none: Bool { model.selection.isEmpty }

    var body: some CustomizableToolbarContent {
        ToolbarItem(id: "recibir") { ReceiveButton(model: model) }
        ToolbarItem(id: "nuevo") { Button { model.compose() } label: { Label("Redactar", systemImage: "square.and.pencil") }.help("Mensaje nuevo (⌘N)") }
        ToolbarItem(id: "responder") { Button { model.respond(.reply) } label: { Label("Responder", systemImage: "arrowshape.turn.up.left") }.disabled(model.selection.count != 1).help("Responder (⌘R)") }
        ToolbarItem(id: "todos") { Button { model.respond(.replyAll) } label: { Label("Responder a todos", systemImage: "arrowshape.turn.up.left.2") }.disabled(model.selection.count != 1).help("Responder a todos (⇧⌘R)") }
        ToolbarItem(id: "reenviar") { Button { model.respond(.forward) } label: { Label("Reenviar", systemImage: "arrowshape.turn.up.right") }.disabled(model.selection.count != 1).help("Reenviar (⇧⌘F)") }
        ToolbarItem(id: "archivar") { Button { model.perform(.archive) } label: { Label("Archivar", systemImage: "archivebox") }.disabled(none).help("Archivar (⌃⌘A)") }
        ToolbarItem(id: "eliminar") { Button { model.perform(.delete) } label: { Label("Eliminar", systemImage: "trash") }.disabled(none).help("Eliminar (⌘⌫)") }
        ToolbarItem(id: "mover") { Menu { MoveMenu(ids: Array(model.selection), model: model) } label: { Label("Mover", systemImage: "folder") }.disabled(none).help("Mover a una carpeta") }
        ToolbarItem(id: "posponer") { Menu { SnoozeMenu(ids: Array(model.selection), model: model) } label: { Label("Posponer", systemImage: "clock") }.disabled(none).help("Posponer") }
        ToolbarItem(id: "destacar", showsByDefault: false) { Button { model.perform(.flag) } label: { Label("Destacar", systemImage: "star") }.disabled(none) }
        ToolbarItem(id: "leido", showsByDefault: false) { Button { model.perform(.toggleRead) } label: { Label("Leído / no leído", systemImage: "envelope.badge") }.disabled(none) }
        ToolbarItem(id: "nodeseado", showsByDefault: false) { Button { model.perform(.junk) } label: { Label("No deseado", systemImage: "xmark.bin") }.disabled(none) }
        ToolbarItem(id: "vista") { Menu { ViewMenu(model: model) } label: { Label("Vista", systemImage: "slider.horizontal.3") }.help("Personalizar la bandeja") }
    }
}

/// Busca correo nuevo. Gira mientras busca y confirma cuando está todo al día.
struct ReceiveButton: View {
    let model: AppModel
    var body: some View {
        let done = model.receiving == .done, working = model.receiving == .working || model.isSyncing
        Button { model.refresh() } label: {
            Label { Text(done ? "Al día" : "Recibir") } icon: {
                // Dos imágenes y no una que cambia: la marca heredaría el giro y saldría del revés.
                ZStack {
                    if done { Image(systemName: "checkmark").foregroundStyle(.green).transition(Motion.pop) }
                    else {
                        Image(systemName: "arrow.clockwise")
                            .symbolEffect(.rotate, options: .repeat(.continuous).speed(2.6), isActive: working && !Motion.reduced)
                            .foregroundStyle(working ? AnyShapeStyle(.tint) : AnyShapeStyle(.primary))
                            .transition(.opacity)
                    }
                }
            }
        }
        .animation(Motion.fade, value: done).animation(Motion.fade, value: working)
        .disabled(model.accounts.isEmpty)
        .help(done ? "Todo al día" : working ? "Recibiendo…" : "Recibir correo nuevo (⇧⌘N)")
    }
}

struct ViewMenu: View {
    @Bindable var model: AppModel
    var body: some View {
        SortMenu(model: model)
        Divider()
        Picker("Panel de lectura", selection: $model.prefs.layout) { ForEach(ReadingLayout.allCases, id: \.self) { Label($0.title, systemImage: $0.symbol) } }
        Picker("Estilo de lista", selection: $model.prefs.listStyle) { ForEach(ListStyleKind.allCases, id: \.self) { Text($0.title) } }
        Picker("Densidad", selection: $model.prefs.density) { ForEach(Density.allCases, id: \.self) { Text($0.title) } }
        Picker("Líneas de vista previa", selection: $model.prefs.previewLines) { ForEach(0..<5) { Text($0 == 0 ? "Ninguna" : "\($0)").tag($0) } }
        Divider()
        Toggle("Fotos con iniciales", isOn: $model.prefs.showAvatars)
        Toggle("Color de la cuenta", isOn: $model.prefs.showAccountColor)
        Toggle("Barra de filtros", isOn: $model.prefs.showFilterBar)
        Divider()
        SettingsLink { Text("Más opciones…") }
    }
}

struct SortMenu: View {
    @Bindable var model: AppModel
    var body: some View {
        Picker("Ordenar por", selection: Binding(get: { model.currentSort.key }, set: { var s = model.currentSort; s.key = $0; s.ascending = $0.defaultAscending; model.currentSort = s })) {
            ForEach(SortKey.allCases, id: \.self) { Text($0.title) }
        }
        Picker("Sentido", selection: $model.currentSort.ascending) {
            Text(model.currentSort.key == .date ? "Lo más reciente primero" : "Descendente").tag(false)
            Text(model.currentSort.key == .date ? "Lo más antiguo primero" : "Ascendente").tag(true)
        }
        Picker("Agrupar", selection: $model.currentSort.group) { ForEach(GroupBy.allCases, id: \.self) { Text($0.title) } }
        Toggle("Agrupar en conversaciones", isOn: $model.currentSort.threaded)
        Toggle("No leídos siempre arriba", isOn: $model.currentSort.unreadFirst)
    }
}

struct SnoozeMenu: View {
    let ids: [Int64]
    let model: AppModel
    var body: some View {
        ForEach(SnoozeOption.available) { o in Button(o.title) { model.snooze(ids, until: o.date) } }
        if model.selectedItem == .snoozed { Divider(); Button("Devolver a la bandeja ahora") { model.snooze(ids, until: nil) } }
    }
}

struct MoveMenu: View {
    let ids: [Int64]
    let model: AppModel
    var body: some View {
        let often = model.suggestedFolders(for: ids), owner = model.commonAccount(ids)
        if !often.isEmpty { Section("Las que más usas") { ForEach(often) { item($0) } } }
        if owner == LocalStore.accountID {
            Section("Devolver a una cuenta") { ForEach(model.accounts) { a in Menu(a.label) { ForEach(folders(a.id)) { item($0) } } } }
        } else if let owner { Section(model.ownerName(owner)) { ForEach(folders(owner)) { item($0) } } }
        // Las locales admiten correo de cualquier cuenta, también mezclado.
        Section(AppModel.localName) {
            ForEach(model.localFolders) { item($0) }
            Button { model.localFolderRequest = LocalFolderRequest(moving: ids) } label: { Label("Carpeta local nueva…", systemImage: "folder.badge.plus") }
        }
    }
    private func folders(_ account: String) -> [Folder] { model.folders.filter { $0.accountID == account && $0.selectable && $0.role != .drafts && $0.role != .flagged } }
    private func item(_ f: Folder) -> some View {
        Button { model.move(ids, to: f) } label: { Label(MailboxName.decode(f.role == .other ? f.path : model.displayName(f)), systemImage: f.role.symbol) }
    }
}

/// Destinos repetidos, directamente en el menú: aparecen solos desde el segundo movimiento a la misma carpeta.
struct SuggestedMoves: View {
    let ids: [Int64]
    let model: AppModel
    var body: some View {
        ForEach(model.suggestedFolders(for: ids)) { f in
            Button { model.move(ids, to: f) } label: { Label("Mover a «\(model.displayName(f))»", systemImage: "arrow.turn.down.right") }
        }
    }
}

/// Momentos habituales para programar un envío, o una fecha a medida.
struct ScheduleMenu: View {
    let pick: (Date) -> Void
    let custom: () -> Void
    var body: some View {
        Section("Enviar más tarde") { ForEach(SnoozeOption.available) { o in Button(o.title) { pick(o.date) } } }
        Divider()
        Button("Elegir fecha y hora…", action: custom)
    }
}

struct SchedulePicker: View {
    var title = "Programar envío"
    @State var date = SnoozeOption.tomorrow.date
    let pick: (Date) -> Void
    @Environment(\.dismiss) private var dismiss
    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(title).font(.headline)
            DatePicker("Fecha", selection: $date, in: Date()..., displayedComponents: .date).datePickerStyle(.graphical).labelsHidden()
            DatePicker("Hora", selection: $date, in: Date()..., displayedComponents: .hourAndMinute)
            Text("Mailto debe estar abierto a esa hora, aunque sea sin ventanas. Si no lo está, el mensaje saldrá al volver a abrirlo.").font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            HStack {
                Spacer()
                Button("Cancelar", role: .cancel) { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Programar") { pick(date); dismiss() }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
        }.frame(width: 240).padding()
    }
}

/// Avance de una tarea larga: guardar en local, exportar, importar.
struct ActivityView: View {
    @Environment(AppModel.self) private var model
    var body: some View {
        ZStack {
            if let a = model.activity {
                HStack(spacing: 12) {
                    Text(a.title)
                    ProgressView(value: Double(a.done), total: Double(max(a.total, 1))).frame(width: 130)
                    Button("Parar") { model.stopActivity() }.buttonStyle(.borderless).fontWeight(.semibold)
                }
                .padding(.horizontal, 18).padding(.vertical, 10)
                .background(.regularMaterial, in: .capsule)
                .overlay(Capsule().strokeBorder(.separator))
                .shadow(color: .black.opacity(0.18), radius: 12, y: 4)
                .transition(Motion.slide(.bottom))
            }
        }
        .animation(Motion.reduced ? Motion.fade : .snappy(duration: 0.3), value: model.activity == nil)
    }
}

struct ToastView: View {
    @Environment(AppModel.self) private var model
    var body: some View {
        ZStack {
            if let t = model.toast {
                HStack(spacing: 12) {
                    if t.canUndo { CountdownRing(until: t.expires).id(t.expires) } else { Image(systemName: "checkmark.circle.fill").foregroundStyle(.green) }
                    Text(t.text).contentTransition(.opacity)
                    if t.kind != .done(nil) { Button(t.canUndo ? "Deshacer" : "Mostrar en el Finder") { model.undoToast() }.buttonStyle(.borderless).fontWeight(.semibold) }
                }
                .padding(.leading, 14).padding(.trailing, 18).padding(.vertical, 10)
                .background(.regularMaterial, in: .capsule)
                .overlay(Capsule().strokeBorder(.separator))
                .shadow(color: .black.opacity(0.18), radius: 12, y: 4)
                .transition(Motion.slide(.bottom))
                .task(id: t) {
                    try? await Task.sleep(for: .seconds(max(0, t.expires.timeIntervalSinceNow)))
                    if !Task.isCancelled, model.toast == t { model.toast = nil }
                }
            }
        }
        .animation(Motion.reduced ? Motion.fade : .snappy(duration: 0.3), value: model.toast)
    }
}

/// Envíos programados, en curso y fallidos.
struct OutboxView: View {
    @Environment(AppModel.self) private var model
    @State private var changing: OutboxItem?
    var body: some View {
        List(model.outbox) { o in row(o).padding(.vertical, 6) }
            .safeAreaInset(edge: .top, spacing: 0) {
                if model.outbox.contains(where: { $0.state == .queued }) {
                    Text("Los envíos programados salen mientras Mailto está abierto, aunque sea sin ventanas. Si no lo está, saldrán al volver a abrirlo.")
                        .font(.caption).foregroundStyle(.secondary).frame(maxWidth: .infinity).padding(10).background(.bar)
                }
            }
            .overlay { if model.outbox.isEmpty { ContentUnavailableView("Nada pendiente", systemImage: "calendar.badge.clock", description: Text("Aquí verás los envíos programados y los que hayan fallado. Para programar uno, usa «Programar» en la ventana del mensaje.")) } }
            .sheet(item: $changing) { o in SchedulePicker(title: "Cambiar hora", date: max(o.sendAt, Date().addingTimeInterval(300))) { model.reschedule(o, at: $0) } }
    }

    private func row(_ o: OutboxItem) -> some View {
            HStack(alignment: .top, spacing: 12) {
                Image(systemName: o.state == .failed ? "exclamationmark.triangle.fill" : o.state == .sending ? "paperplane.fill" : "clock")
                    .foregroundStyle(o.state == .failed ? .red : .secondary).frame(width: 20)
                VStack(alignment: .leading, spacing: 3) {
                    Text(o.draft.subject.isEmpty ? "(sin asunto)" : o.draft.subject).fontWeight(.medium)
                    Text("Para \((o.draft.to + o.draft.cc + o.draft.bcc).map(\.display).joined(separator: ", "))").foregroundStyle(.secondary)
                    if let e = o.error { Text(e).font(.callout).foregroundStyle(.red) }
                    else { Text(o.state == .sending ? "Enviando…" : "Saldrá el \(o.sendAt.formatted(.dateTime.weekday(.wide).day().month(.wide).hour().minute()))").font(.callout).foregroundStyle(.secondary) }
                }
                Spacer()
                if o.state != .sending {
                    Button(o.state == .failed ? "Reintentar" : "Enviar ahora") { model.reschedule(o, at: Date()) }
                    Menu("Cambiar hora") { ScheduleMenu { model.reschedule(o, at: $0) } custom: { changing = o } }.fixedSize()
                    Button("Editar") { model.editScheduled(o) }
                    Button { model.returnToDrafts(o) } label: { Image(systemName: "xmark") }.help("Cancelar el envío y guardarlo en Borradores").accessibilityLabel("Cancelar el envío")
                }
            }
    }
}
