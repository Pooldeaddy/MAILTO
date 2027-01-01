import AppKit
import MailCore
import SwiftUI
import UniformTypeIdentifiers

struct AgendaView: View {
    @Environment(AppModel.self) private var model
    @State private var search = ""
    @State private var result: String?
    @State private var deleting: Set<String> = []

    private var shown: [ContactCard] { search.trimmingCharacters(in: .whitespaces).isEmpty ? model.agenda : model.agenda.filter { $0.matches(search) } }
    private var selected: [ContactCard] { model.agenda.filter { model.agendaSelection.contains($0.id) } }

    var body: some View {
        @Bindable var model = model
        NavigationSplitView {
            List(selection: $model.agendaSelection) {
                ForEach(shown) { c in ContactRow(card: c).tag(c.id) }
            }
            .overlay {
                if model.agenda.isEmpty {
                    ContentUnavailableView {
                        Label("La agenda está vacía", systemImage: "person.crop.rectangle.stack")
                    } description: { Text("Importa tus contactos o suéltalos aquí en un archivo vCard o CSV.") } actions: { Button("Importar…") { model.isImportingCards = true } }
                } else if shown.isEmpty { ContentUnavailableView.search(text: search) }
            }
            .searchable(text: $search, placement: .sidebar, prompt: "Buscar")
            .contextMenu(forSelectionType: String.self) { ids in
                if !ids.isEmpty {
                    Button("Escribir") { write(ids) }.disabled(addresses(ids).isEmpty)
                    Menu("Exportar") { exportButtons(model.agenda.filter { ids.contains($0.id) }) }
                    Divider()
                    Button("Eliminar…", role: .destructive) { deleting = ids }
                }
            } primaryAction: { write($0) }
            .onDeleteCommand { deleting = model.agendaSelection }
            .navigationSplitViewColumnWidth(min: 220, ideal: 260, max: 360)
        } detail: {
            if let c = selected.first, selected.count == 1 { ContactEditor(card: c).id(c.id) } else {
                ContentUnavailableView(selected.isEmpty ? "Ningún contacto seleccionado" : "\(selected.count) contactos seleccionados", systemImage: selected.isEmpty ? "person.crop.circle" : "person.2.crop.square.stack")
            }
        }
        .navigationTitle("Agenda")
        .navigationSubtitle(model.agenda.isEmpty ? "" : model.agenda.count == 1 ? "1 contacto" : "\(model.agenda.count) contactos")
        .toolbar {
            Button { search = ""; model.newCard() } label: { Label("Contacto nuevo", systemImage: "person.badge.plus") }.help("Contacto nuevo")
            Button { write(model.agendaSelection) } label: { Label("Escribir", systemImage: "square.and.pencil") }.help("Escribir a los seleccionados").disabled(addresses(model.agendaSelection).isEmpty)
            Menu {
                Button("Importar vCard o CSV…") { model.isImportingCards = true }
                Divider()
                if selected.count > 1 { Section("Los \(selected.count) seleccionados") { exportButtons(selected) } }
                Section("Toda la agenda") { exportButtons(model.agenda) }.disabled(model.agenda.isEmpty)
            } label: { Label("Importar y exportar", systemImage: "square.and.arrow.up.on.square") }.help("Importar y exportar")
        }
        .fileImporter(isPresented: $model.isImportingCards, allowedContentTypes: [.vCard, .commaSeparatedText, .tabSeparatedText, .plainText], allowsMultipleSelection: true) { r in
            if case .success(let l) = r { load(l) }
        }
        .dropDestination(for: URL.self) { l, _ in load(l); return true }
        .alert("Importar contactos", isPresented: Binding(get: { result != nil }, set: { if !$0 { result = nil } })) { Button("Aceptar") {} } message: { Text(result ?? "") }
        .confirmationDialog(deleting.count == 1 ? "¿Eliminar este contacto?" : "¿Eliminar \(deleting.count) contactos?", isPresented: Binding(get: { !deleting.isEmpty }, set: { if !$0 { deleting = [] } })) {
            Button("Eliminar", role: .destructive) { model.deleteCards(deleting) }
        } message: { Text("Se borra de la agenda de Mailto. Sus mensajes no se tocan.") }
        .onChange(of: model.agendaSelection) { model.tidyAgenda() }
        .onDisappear { model.tidyAgenda(closing: true) }
    }

    @ViewBuilder private func exportButtons(_ list: [ContactCard]) -> some View {
        Button("Como vCard (.vcf)…") { save(list, .vCard, "vcf") { VCard.write($0) } }
        Button("Como CSV para Excel, Outlook o Google…") { save(list, .commaSeparatedText, "csv") { ContactCSV.write($0) } }
    }

    private func addresses(_ ids: Set<String>) -> [MailAddress] { model.agenda.filter { ids.contains($0.id) }.compactMap(\.addresses.first) }
    private func write(_ ids: Set<String>) { let to = addresses(ids); if !to.isEmpty { model.compose(to: to) } }

    private func load(_ urls: [URL]) {
        Task {
            do { result = try await model.importCards(urls) } catch { result = error.localizedDescription }
        }
    }

    private func save(_ list: [ContactCard], _ type: UTType, _ ext: String, _ make: ([ContactCard]) -> String) {
        let p = NSSavePanel()
        p.allowedContentTypes = [type]
        p.nameFieldStringValue = (list.count == 1 ? list[0].title.replacingOccurrences(of: "/", with: "-") : "Contactos") + "." + ext
        guard p.runModal() == .OK, let u = p.url else { return }
        do { try Data(make(list).utf8).write(to: u) } catch { result = error.localizedDescription }
    }
}

private struct ContactRow: View {
    let card: ContactCard
    var body: some View {
        HStack(spacing: 10) {
            Avatar(address: card.addresses.first ?? MailAddress(name: card.title, email: card.title), size: 28)
            VStack(alignment: .leading, spacing: 1) {
                Text(card.isEmpty ? "Contacto nuevo" : card.title).lineLimit(1)
                let detail = [card.company, card.emails.first ?? "", card.phones.first ?? ""].first { !$0.isEmpty && $0 != card.title }
                if let detail { Text(detail).font(.caption).foregroundStyle(.secondary).lineLimit(1) }
            }
        }
        .padding(.vertical, 2)
    }
}

/// Se guarda solo, según se escribe.
private struct ContactEditor: View {
    @Environment(AppModel.self) private var model
    @State var card: ContactCard
    @FocusState private var nameFocused: Bool

    var body: some View {
        Form {
            Section {
                TextField("Nombre", text: $card.given).focused($nameFocused)
                TextField("Apellidos", text: $card.family)
                TextField("Empresa", text: $card.company)
                TextField("Cargo", text: $card.job)
            } header: {
                HStack(spacing: 12) {
                    Avatar(address: card.addresses.first ?? MailAddress(name: card.title, email: card.title), size: 44)
                    Text(card.isEmpty ? "Contacto nuevo" : card.title).font(.title2.weight(.semibold)).foregroundStyle(.primary).lineLimit(1)
                    Spacer()
                }
                .textCase(nil).padding(.bottom, 6)
            }
            ValueList(title: "Correo electrónico", prompt: "nombre@ejemplo.com", add: "Añadir dirección", values: $card.emails)
            ValueList(title: "Teléfono", prompt: "600 000 000", add: "Añadir teléfono", values: $card.phones)
            Section("Notas") { TextField("Notas", text: $card.notes, axis: .vertical).labelsHidden().lineLimit(3...10) }
        }
        .formStyle(.grouped)
        .onChange(of: card) { model.save(card: card) }
        .onAppear { if card.isEmpty { nameFocused = true } }
    }
}

private struct ValueList: View {
    let title: String, prompt: String, add: String
    @Binding var values: [String]
    @FocusState private var focused: Int?

    var body: some View {
        Section(title) {
            ForEach(values.indices, id: \.self) { i in
                HStack {
                    // El índice puede haber desaparecido ya cuando el campo se despide al quitar su fila.
                    TextField(title, text: Binding(get: { values.indices.contains(i) ? values[i] : "" }, set: { if values.indices.contains(i) { values[i] = $0 } }), prompt: Text(prompt))
                        .labelsHidden().focused($focused, equals: i)
                    Button { values.remove(at: i) } label: { Image(systemName: "minus.circle.fill") }.buttonStyle(.borderless).foregroundStyle(.secondary).help("Quitar").accessibilityLabel("Quitar")
                }
            }
            Button { values.append(""); focused = values.count - 1 } label: { Label(add, systemImage: "plus.circle.fill") }.buttonStyle(.borderless)
        }
    }
}
