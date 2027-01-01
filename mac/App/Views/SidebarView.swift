import MailCore
import SwiftUI
import UniformTypeIdentifiers

nonisolated struct MessageDrag: Codable, Transferable {
    var ids: [Int64]
    static var transferRepresentation: some TransferRepresentation { CodableRepresentation(contentType: .mailtoMessages) }
}
nonisolated struct AccountDrag: Codable, Transferable {
    var id: String
    static var transferRepresentation: some TransferRepresentation { CodableRepresentation(contentType: .mailtoAccount) }
}
extension UTType {
    nonisolated static let mailtoMessages = UTType(exportedAs: "com.mosaicosoluciones.mailto.messages")
    nonisolated static let mailtoAccount = UTType(exportedAs: "com.mosaicosoluciones.mailto.account")
}

private struct FolderNode: Identifiable {
    var folder: Folder
    var children: [FolderNode]?
    var id: Int64 { folder.id }
}

struct SidebarView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.openWindow) private var openWindow
    @State private var editor: FolderEditor?
    @State private var deleting: Folder?
    @State private var emptying: Folder?
    @State private var newSmart: SmartMailbox?
    @State private var target: String?
    @State private var picked = Row(item: .unified(.inbox))

    /// La misma carpeta puede salir en varios sitios (su cuenta, «Todas las bandejas», favoritos): solo se resalta la fila pulsada.
    private struct Row: Hashable { var item: SidebarItem; var place = "" }

    private var selectedRow: Binding<Row?> {
        Binding {
            model.selectedItem.map { $0 == picked.item && isVisible(picked) ? picked : Row(item: $0) }
        } set: { r in
            if let r { picked = r }
            model.selectedItem = r?.item
        }
    }
    private func isVisible(_ r: Row) -> Bool {
        guard !r.place.isEmpty else { return true }
        guard r.place == Self.favorites else { return model.prefs.showUnified && model.accounts.count > 1 && model.prefs.expandedGroups.contains(r.place) }
        return model.favoriteFolders.contains { r.item == .folder($0.id) }
    }
    private static let favorites = "favoritos"

    struct FolderEditor: Identifiable {
        var id = UUID(); var accountID: String; var parent: Folder?; var renaming: Folder?; var name = ""
    }

    var body: some View {
        // Al pie y no superpuesto: como añadido flotante, las carpetas se veían por debajo de los botones.
        VStack(spacing: 0) {
            folders
            Divider()
            footer
        }
        .sheet(item: $editor) { e in
            FolderNameSheet(title: e.renaming == nil ? "Carpeta nueva" : "Cambiar nombre", name: e.name) { name in
                if let f = e.renaming { model.rename(f, to: name) } else { model.createFolder(name, accountID: e.accountID, parent: e.parent) }
            }
        }
        .sheet(item: $newSmart) { s in
            SmartMailboxEditor(mailbox: s) { new in
                if let i = model.smartMailboxes.firstIndex(where: { $0.id == new.id }) { model.smartMailboxes[i] = new } else { model.smartMailboxes.append(new) }
                model.selectedItem = .smart(new.id)
            }
        }
        .confirmationDialog(deleting?.isLocal == true ? "¿Eliminar la carpeta local «\(deleting?.name ?? "")»?" : "¿Eliminar la carpeta «\(deleting?.name ?? "")» y todo su contenido?", isPresented: Binding(get: { deleting != nil }, set: { if !$0 { deleting = nil } }), presenting: deleting) { f in
            Button("Eliminar carpeta", role: .destructive) { model.delete(f) }
        } message: { f in Text(f.isLocal ? "Sus mensajes, y los de sus subcarpetas, pasarán a la papelera local." : "Se borrará también del servidor. No se puede deshacer.") }
        .confirmationDialog("¿Vaciar «\(emptying.map(model.displayName) ?? "")»?", isPresented: Binding(get: { emptying != nil }, set: { if !$0 { emptying = nil } }), presenting: emptying) { f in
            Button("Eliminar definitivamente \(f.total) mensajes", role: .destructive) { model.emptyTrash(f) }
        } message: { f in Text(f.isLocal ? "Estos mensajes solo están en este Mac: no quedará ninguna copia. No se puede deshacer." : "Se borran los mensajes descargados en este Mac y sus originales en el servidor. No se puede deshacer.") }
    }

    private var folders: some View {
        List(selection: selectedRow) {
            let favorites = model.favoriteFolders
            if model.prefs.showUnified || !favorites.isEmpty {
                Section("Favoritos") {
                    if model.prefs.showUnified { general }
                    ForEach(favorites) { favoriteRow($0) }.onMove(perform: model.moveFavorites)
                }
            }
            smart
            ForEach(model.accounts) { a in
                Section {
                    OutlineGroup(tree(a.id), children: \.children) { folderRow($0.folder) }
                } header: {
                    HStack(spacing: 6) {
                        Circle().fill(model.color(a.id)).frame(width: 8, height: 8)
                        Text(a.label).lineLimit(1)
                        Spacer()
                        statusIcon(a)
                    }
                    .contentShape(.rect)
                    .background { if target == a.id { RoundedRectangle(cornerRadius: 5).fill(Color.accentColor.opacity(0.25)).padding(.horizontal, -5).padding(.vertical, -2) } }
                    // Las secciones de una lista no se pueden reordenar: se arrastra el encabezado hasta otro.
                    .draggable(AccountDrag(id: a.id)) { Text(a.label).padding(.horizontal, 10).padding(.vertical, 5).background(.regularMaterial, in: .capsule) }
                    .dropDestination(for: AccountDrag.self) { items, _ in
                        guard let from = items.first?.id, from != a.id else { return false }
                        model.moveAccount(from, to: a.id); return true
                    } isTargeted: { on in if on { target = a.id } else if target == a.id { target = nil } }
                    .contextMenu {
                        orderButtons(a.id)
                        Button("Carpeta nueva…") { editor = FolderEditor(accountID: a.id) }
                        if let hidden = hiddenCount(a.id), hidden > 0 {
                            Button("Mostrar carpetas ocultas (\(hidden))") { model.prefs.hiddenFolders = model.prefs.hiddenFolders.filter { !$0.hasPrefix(a.id + "/") } }
                        }
                    }
                }
            }
            local
        }
        .listStyle(.sidebar)
    }

    @ViewBuilder private func orderButtons(_ id: String) -> some View {
        if model.accounts.count > 1 {
            let up = model.neighbor(of: id, -1), down = model.neighbor(of: id, 1)
            Button("Subir buzón") { if let up { model.moveAccount(id, to: up) } }.disabled(up == nil)
            Button("Bajar buzón") { if let down { model.moveAccount(id, to: down) } }.disabled(down == nil)
            Divider()
        }
    }

    /// Correo que ya no está en ningún servidor.
    private var local: some View {
        Section {
            if model.localFolders.isEmpty {
                Button { model.localFolderRequest = LocalFolderRequest() } label: { Label("Crear una carpeta…", systemImage: "folder.badge.plus") }.buttonStyle(.plain).foregroundStyle(.secondary)
                    .help("Guarda aquí correo para liberar espacio en tus buzones")
            }
            OutlineGroup(tree(LocalStore.accountID), children: \.children) { folderRow($0.folder) }
        } header: {
            HStack(spacing: 6) {
                Text(AppModel.localName)
                Spacer()
                Menu { localMenu } label: { Image(systemName: "ellipsis") }.menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().help("Carpetas locales")
            }.contextMenu { localMenu }
        }
    }
    @ViewBuilder private var localMenu: some View {
        Button("Carpeta nueva…") { model.localFolderRequest = LocalFolderRequest() }
        Divider()
        Button("Exportar copia de seguridad…") { model.exportLocal() }.disabled(!model.folders.contains { $0.isLocal && $0.total > 0 })
        Button("Importar…") { model.importLocal() }
    }

    // En esta sección no se repite ningún icono.
    @ViewBuilder private var general: some View {
        unified(.inbox, model.accounts.count > 1 ? "Todas las bandejas" : "Bandeja de entrada", byAccount: true)
        row(.flagged, "Destacados", "star", 0)
        if model.snoozedCount > 0 || model.selectedItem == .snoozed { row(.snoozed, "Pospuestos", "clock", model.snoozedCount) }
        unified(.drafts, "Borradores")
        unified(.sent, "Enviados", byAccount: true)
        if !model.outbox.isEmpty || model.selectedItem == .outbox { row(.outbox, "Bandeja de salida", "calendar.badge.clock", model.outbox.count) }
        row(.everything, "Todo el correo", "envelope", 0)
    }

    @ViewBuilder private var smart: some View {
        if !model.smartMailboxes.isEmpty {
            Section("Inteligentes") {
                ForEach(model.smartMailboxes) { s in
                    row(.smart(s.id), s.name, s.symbol, model.smartCounts[s.id] ?? 0)
                        .contextMenu {
                            Button("Editar…") { newSmart = s }
                            Button("Eliminar", role: .destructive) { model.smartMailboxes.removeAll { $0.id == s.id } }
                        }
                }
            }
        }
    }

    private var footer: some View {
        HStack(spacing: 8) {
            Menu {
                Button("Añadir cuenta…") { model.addAccount() }
                Button("Buzón inteligente nuevo…") { newSmart = SmartMailbox() }
                if let a = model.defaultAccount { Button("Carpeta nueva en \(a.label)…") { editor = FolderEditor(accountID: a.id) } }
            } label: { Image(systemName: "plus") }
                .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().help("Añadir")
            if let t = model.syncText { Text(t).font(.caption).foregroundStyle(.secondary).lineLimit(1).contentTransition(.opacity).transition(.opacity) }
            Spacer(minLength: 0)
            Button { openWindow(id: "agenda") } label: { Image(systemName: "person.crop.rectangle.stack") }.buttonStyle(.borderless).help("Agenda").accessibilityLabel("Agenda")
        }
        .animation(Motion.fade, value: model.isSyncing).animation(Motion.fade, value: model.syncText)
        .padding(.horizontal, 12).padding(.vertical, 8)
    }

    @ViewBuilder private func statusIcon(_ a: Account) -> some View {
        switch model.statuses[a.id] {
        case .needsLogin(let m): Image(systemName: "person.crop.circle.badge.exclamationmark").foregroundStyle(.red).help(m)
        case .offline(let m): Image(systemName: "wifi.slash").foregroundStyle(.orange).help(m)
        default: EmptyView()
        }
    }

    /// - Parameter byAccount: con varias cuentas, se despliega para ver la carpeta de cada una.
    @ViewBuilder private func unified(_ r: FolderRole, _ title: String, byAccount: Bool = false) -> some View {
        let list = model.folders.filter { $0.role == r }
        if byAccount, model.accounts.count > 1 {
            DisclosureGroup(isExpanded: expanded(r)) {
                ForEach(model.accounts) { a in
                    if let f = list.first(where: { $0.accountID == a.id }) {
                        folderRow(f, place: r.rawValue) { Label { Text(a.label) } icon: { Image(systemName: "circle.fill").imageScale(.small).foregroundStyle(model.color(a.id)) } }
                    }
                }.onMove(perform: model.moveAccounts)
            } label: { unifiedRow(r, title, list) }
        } else { unifiedRow(r, title, list) }
    }

    private func expanded(_ r: FolderRole) -> Binding<Bool> {
        Binding { model.prefs.expandedGroups.contains(r.rawValue) } set: { on in
            withAnimation(Motion.smooth) { if on { model.prefs.expandedGroups.insert(r.rawValue) } else { model.prefs.expandedGroups.remove(r.rawValue) } }
        }
    }

    private func unifiedRow(_ r: FolderRole, _ title: String, _ list: [Folder]) -> some View {
        row(.unified(r), title, r.symbol, r == .drafts ? list.map(\.total).reduce(0, +) : r == .sent ? 0 : list.map(\.unread).reduce(0, +))
            .contextMenu { if r == .inbox { Button("Marcar todo como leído") { model.markAllRead(.unified(r)) } } }
    }

    private func row(_ item: SidebarItem, _ title: String, _ symbol: String, _ count: Int) -> some View {
        Label(title, systemImage: symbol).lineLimit(1).badge(count).tag(Row(item: item))
    }

    private func favoriteRow(_ f: Folder) -> some View {
        folderRow(f, place: Self.favorites) {
            Label {
                HStack(spacing: 5) {
                    Text(model.displayName(f))
                    if model.accounts.count > 1 || f.isLocal { Text(model.ownerName(f.accountID)).foregroundStyle(.secondary).font(.callout) }
                }
            } icon: { Image(systemName: "heart").foregroundStyle(model.color(f.accountID)) }
        }
    }

    private func folderRow(_ f: Folder) -> some View { folderRow(f, place: "") { Label(model.displayName(f), systemImage: f.role.symbol) } }

    private func folderRow(_ f: Folder, place: String, @ViewBuilder label: () -> some View) -> some View {
        label()
            .lineLimit(1)
            .badge(f.role == .drafts ? f.total : [.sent, .trash].contains(f.role) ? 0 : f.unread)
            .tag(Row(item: .folder(f.id), place: place))
            .selectionDisabled(!f.selectable)
            .dropDestination(for: MessageDrag.self) { items, _ in
                guard f.selectable else { return false }
                model.move(items.flatMap(\.ids), to: f); return true
            }
            .contextMenu {
                if !place.isEmpty, place != Self.favorites { orderButtons(f.accountID) }
                if f.selectable {
                    Button { model.toggleFavorite(f) } label: { Label(model.isFavorite(f) ? "Quitar de favoritos" : "Añadir a favoritos", systemImage: model.isFavorite(f) ? "heart.slash" : "heart") }
                    Divider()
                }
                Button("Marcar todo como leído") { model.markAllRead(.folder(f.id)) }
                if f.isLocal {
                    if f.role != .trash {
                        Button("Subcarpeta nueva…") { model.localFolderRequest = LocalFolderRequest(parent: f) }
                        Button("Exportar…") { model.exportLocal(f) }
                    }
                } else { Button("Subcarpeta nueva…") { editor = FolderEditor(accountID: f.accountID, parent: f) } }
                if f.role == .trash || f.role == .junk { Button("Vaciar…", role: .destructive) { emptying = f }.disabled(f.total == 0) }
                if f.role != .inbox, !f.isLocal { Button("Ocultar en la barra lateral") { model.prefs.hiddenFolders.insert(FolderKey.make(f)) } }
                if f.role == .other {
                    Divider()
                    Button("Cambiar nombre…") { editor = FolderEditor(accountID: f.accountID, renaming: f, name: f.name) }
                    Button("Eliminar…", role: .destructive) { deleting = f }
                }
            }
    }

    private func hiddenCount(_ id: String) -> Int? { model.prefs.hiddenFolders.filter { $0.hasPrefix(id + "/") }.count }

    private func order(_ f: Folder) -> Int { f.isLocal && f.role == .trash ? 99 : f.role.order }

    private func tree(_ accountID: String) -> [FolderNode] {
        let all = model.folders.filter { $0.accountID == accountID && !model.prefs.hiddenFolders.contains(FolderKey.make($0))
            // La papelera local solo aparece si tiene algo.
            && !($0.isLocal && $0.role == .trash && $0.total == 0 && model.selectedItem != .folder($0.id)) }
        let paths = Set(all.map(\.path)), byParent = Dictionary(grouping: all) { f in f.parentPath.flatMap { paths.contains($0) ? $0 : nil } ?? "" }
        func build(_ parent: String, _ depth: Int) -> [FolderNode] {
            guard depth < 20 else { return [] }
            return (byParent[parent] ?? []).flatMap { f -> [FolderNode] in
                let kids = build(f.path, depth + 1)
                // Contenedores vacíos como «[Gmail]»: sus hijos suben de nivel.
                if !f.selectable && f.role == .other && depth == 0 { return kids }
                return [FolderNode(folder: f, children: kids.isEmpty ? nil : kids)]
            }.sorted { (order($0.folder), $0.folder.name.lowercased()) < (order($1.folder), $1.folder.name.lowercased()) }
        }
        return build("", 0)
    }
}

struct FolderNameSheet: View {
    let title: String
    @State var name: String
    let onSave: (String) -> Void
    @Environment(\.dismiss) private var dismiss
    var body: some View {
        Form { Section(title) { TextField("Nombre", text: $name) } }
            .formStyle(.grouped).frame(width: 340)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button("Cancelar") { dismiss() } }
                ToolbarItem(placement: .confirmationAction) { Button("Guardar") { onSave(name.trimmingCharacters(in: .whitespaces)); dismiss() }.disabled(name.trimmingCharacters(in: .whitespaces).isEmpty) }
            }
    }
}
