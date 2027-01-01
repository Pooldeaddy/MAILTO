import MailCore
import SwiftUI

struct SettingsView: View {
    enum Page: String { case general, accounts, signatures, inbox, reading, compose, rules, keys, advanced }
    @AppStorage("ajustes.pagina") private var page = Page.general
    var body: some View {
        TabView(selection: $page) {
            Tab("General", systemImage: "gearshape", value: .general) { GeneralSettings() }
            Tab("Cuentas", systemImage: "at", value: .accounts) { AccountSettings() }
            Tab("Firmas", systemImage: "signature", value: .signatures) { SignatureSettings() }
            Tab("Bandeja", systemImage: "tray", value: .inbox) { InboxSettings() }
            Tab("Lectura", systemImage: "book", value: .reading) { ReadingSettings() }
            Tab("Redacción", systemImage: "square.and.pencil", value: .compose) { ComposeSettings() }
            Tab("Reglas", systemImage: "wand.and.stars", value: .rules) { RuleSettings() }
            Tab("Teclado", systemImage: "keyboard", value: .keys) { KeySettings() }
            Tab("Avanzado", systemImage: "wrench.and.screwdriver", value: .advanced) { AdvancedSettings() }
        }
        .frame(width: 840, height: 600)
    }
}

private struct GeneralSettings: View {
    @Environment(AppModel.self) private var model
    @State private var isDefault = false
    var body: some View {
        @Bindable var model = model
        Form {
            Section("Aspecto") {
                Picker("Tema", selection: $model.prefs.appearance) { ForEach(Appearance.allCases, id: \.self) { Text($0.title) } }.pickerStyle(.segmented)
                LabeledContent("Color de acento") {
                    HStack {
                        ColorPicker("Color", selection: Binding(get: { Color(hex: model.prefs.accentHex) ?? .accentColor }, set: { model.prefs.accentHex = $0.hex }), supportsOpacity: false).labelsHidden()
                        Button("Usar el del sistema") { model.prefs.accentHex = "" }.disabled(model.prefs.accentHex.isEmpty)
                    }
                }
            }
            Section("Avisos") {
                Toggle("Notificar los mensajes nuevos", isOn: $model.prefs.notifications).onChange(of: model.prefs.notifications) { if model.prefs.notifications { Notifier.shared.requestPermission() } }
                Picker("Número en el Dock", selection: $model.prefs.badge) { ForEach(BadgeMode.allCases, id: \.self) { Text($0.title) } }
            }
            SoundSettings()
            Section("Sistema") {
                LabeledContent("App de correo predeterminada") {
                    if isDefault { Label("Mailto", systemImage: "checkmark.circle.fill").foregroundStyle(.green) }
                    else { Button("Usar Mailto") { Task { try? await NSWorkspace.shared.setDefaultApplication(at: Bundle.main.bundleURL, toOpenURLsWithScheme: "mailto"); check() } } }
                }
            }
        }.formStyle(.grouped).onAppear(perform: check)
    }
    private func check() { isDefault = NSWorkspace.shared.urlForApplication(toOpen: URL(string: "mailto:a@b.c")!)?.standardizedFileURL == Bundle.main.bundleURL.standardizedFileURL }
}

private struct AccountSettings: View {
    @Environment(AppModel.self) private var model
    @State private var selected: String?
    @State private var removing: Account?
    var body: some View {
        MasterDetail {
            List(selection: $selected) {
                ForEach(model.accounts) { a in
                    HStack(spacing: 8) {
                        Circle().fill(model.color(a.id)).frame(width: 9, height: 9)
                        VStack(alignment: .leading, spacing: 1) { Text(a.label); Text(a.email).font(.caption).foregroundStyle(.secondary) }
                    }.lineLimit(1).padding(.vertical, 2).tag(a.id)
                }.onMove(perform: model.moveAccounts)
            }
        } buttons: {
            ListButton(title: "Añadir cuenta", symbol: "plus") { model.addAccount(); NSApp.windows.first { $0.identifier?.rawValue.hasPrefix("main") == true }?.makeKeyAndOrderFront(nil) }
            ListButton(title: "Quitar cuenta", symbol: "minus") { removing = model.account(selected ?? "") }.disabled(selected == nil)
            Spacer()
        } detail: {
            if let a = model.account(selected ?? "") { AccountEditor(account: a).id(a.id).entrance(offset: 0) }
            else if model.accounts.isEmpty { ContentUnavailableView("Sin cuentas", systemImage: "at", description: Text("Pulsa + para añadir la primera.")) }
            else { ContentUnavailableView("Elige una cuenta", systemImage: "at") }
        }
        .onAppear { selected = selected ?? model.accounts.first?.id }
        .confirmationDialog("¿Quitar «\(removing?.label ?? "")» de Mailto?", isPresented: Binding(get: { removing != nil }, set: { if !$0 { removing = nil } }), presenting: removing) { a in
            Button("Quitar cuenta", role: .destructive) { model.remove(a); selected = nil }
        } message: { _ in Text("Se borra la copia local, incluidos los envíos pendientes. El correo del servidor no se toca.") }
    }
}

private struct AccountEditor: View {
    @Environment(AppModel.self) private var model
    @State var account: Account
    @AppStorage("ajustes.pagina") private var page = SettingsView.Page.general
    @State private var newPassword = ""
    @State private var status: String?
    @State private var busy = false

    var body: some View {
        Form {
            Section {
                TextField("Nombre de la cuenta", text: $account.label)
                TextField("Tu nombre", text: $account.displayName)
                TextField("Otras direcciones", text: Binding(get: { account.aliases.joined(separator: ", ") }, set: { account.aliases = $0.split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty } }), prompt: Text("alias separados por comas"))
                ColorPicker("Color", selection: Binding(get: { Color(hex: account.colorHex) ?? .blue }, set: { account.colorHex = $0.hex }), supportsOpacity: false)
                Toggle("Activa", isOn: $account.isEnabled)
                Toggle("Notificaciones", isOn: $account.notificationsEnabled)
            }
            Section("Firma") {
                signaturePicker("Mensajes nuevos", \.forNew)
                signaturePicker("Respuestas y reenvíos", \.forReplies)
                Button("Crear o editar firmas…") { page = .signatures }
            }
            Section("Sincronización") {
                Picker("Comprobar cada", selection: $account.checkIntervalMinutes) { ForEach([1, 5, 15, 30, 60], id: \.self) { Text($0 == 60 ? "1 hora" : "\($0) min").tag($0) } }
                Picker("Mensajes iniciales por carpeta", selection: $account.initialSyncCount) { ForEach([200, 500, 1000, 3000], id: \.self) { Text("\($0)").tag($0) } }
                Text("La bandeja de entrada se actualiza al instante si el servidor lo permite.").font(.caption).foregroundStyle(.secondary)
            }
            Section("Servidores") {
                ServerFields(title: "Entrada (IMAP)", config: $account.imap)
                ServerFields(title: "Salida (SMTP)", config: $account.smtp)
                Toggle("Guardar copia en Enviados", isOn: $account.appendSent)
                Toggle("Aceptar certificados no válidos", isOn: $account.allowInvalidCertificate)
                if account.auth == .password { SecureField("Contraseña nueva", text: $newPassword, prompt: Text("sin cambios")) }
                else { Button("Iniciar sesión de nuevo…") { signIn() }.disabled(busy) }
            }
            Section {
                HStack {
                    Button("Probar conexión") { test() }.disabled(busy)
                    if busy { ProgressView().controlSize(.small) }
                    if let status { Text(status).font(.callout).foregroundStyle(.secondary).textSelection(.enabled) }
                    Spacer()
                    Button("Guardar cambios") { save() }.buttonStyle(.borderedProminent).disabled(account == model.account(account.id) && newPassword.isEmpty)
                }
            }
        }.formStyle(.grouped)
    }

    private func signaturePicker(_ title: String, _ path: WritableKeyPath<SignatureBook, [String: String]>) -> some View {
        Picker(title, selection: Binding(get: { model.signatures[keyPath: path][account.id] ?? "" }, set: { model.signatures[keyPath: path][account.id] = $0.isEmpty ? nil : $0 })) {
            Text("Ninguna").tag("")
            ForEach(model.signatures.items) { Text($0.name).tag($0.id) }
        }
    }

    private func save() {
        do { if !newPassword.isEmpty { try model.service.credentials.setPassword(newPassword, account: account.id); newPassword = "" }; model.save(account); status = "Guardado" }
        catch { status = error.localizedDescription }
    }
    private func test() {
        busy = true; status = nil
        Task { do { try await model.service.verify(account); status = "Entrada y salida correctas" } catch { status = error.localizedDescription }; busy = false }
    }
    private func signIn() {
        guard let p = OAuthProvider.provider(for: account.auth) else { return }
        busy = true; status = "Continúa en el navegador…"
        Task {
            do {
                let c = model.service.credentials
                let r = try await OAuthFlow.signIn(provider: p, client: await c.client(for: account.auth), email: account.email) { u in await MainActor.run { _ = NSWorkspace.shared.open(u) } }
                if let e = r.email, e.lowercased() != account.email.lowercased() { throw MailError.oauth("has iniciado sesión con \(e)") }
                try c.setTokens(r.tokens, account: account.id)
                model.save(account); status = "Sesión renovada"
            } catch { status = error.localizedDescription }
            busy = false
        }
    }
}

private struct InboxSettings: View {
    @Environment(AppModel.self) private var model
    var body: some View {
        @Bindable var model = model
        Form {
            Section("Disposición") {
                Picker("Panel de lectura", selection: $model.prefs.layout) { ForEach(ReadingLayout.allCases, id: \.self) { Label($0.title, systemImage: $0.symbol) } }.pickerStyle(.segmented)
                Picker("Estilo de lista", selection: $model.prefs.listStyle) { ForEach(ListStyleKind.allCases, id: \.self) { Text($0.title) } }.pickerStyle(.segmented)
                Picker("Densidad", selection: $model.prefs.density) { ForEach(Density.allCases, id: \.self) { Text($0.title) } }.pickerStyle(.segmented)
                Stepper("Líneas de vista previa: \(model.prefs.previewLines)", value: $model.prefs.previewLines, in: 0...4)
                LabeledContent("Tamaño del texto") { Slider(value: $model.prefs.listFontSize, in: 11...18, step: 1).frame(width: 200) }
            }
            Section("Qué se muestra") {
                Toggle("Asunto antes que remitente", isOn: $model.prefs.subjectFirst)
                Toggle("Fotos con iniciales", isOn: $model.prefs.showAvatars)
                Toggle("Color de la cuenta", isOn: $model.prefs.showAccountColor)
                Toggle("Tamaño del mensaje", isOn: $model.prefs.showSize)
                Toggle("Fecha y hora completas", isOn: $model.prefs.fullDates)
                Toggle("Buzones unificados en la barra lateral", isOn: $model.prefs.showUnified)
            }
            Section {
                sort("Ordenar por", $model.prefs.sort)
                Toggle("Recordar el orden de cada carpeta", isOn: $model.prefs.rememberPerFolder)
                if !model.prefs.folderSort.isEmpty { Button("Olvidar los órdenes guardados (\(model.prefs.folderSort.count))") { model.prefs.folderSort = [:] } }
            } header: { Text("Orden predeterminado") } footer: { Text("Cámbialo en cada carpeta desde el botón Vista o pulsando la cabecera de una columna.") }
            Section("Acciones rápidas") {
                Picker("Deslizar a la derecha", selection: $model.prefs.swipeLeading) { actions }
                Picker("Deslizar a la izquierda", selection: $model.prefs.swipeTrailing) { actions }
                LabeledContent("Botones al pasar el ratón") {
                    Menu(model.prefs.hoverActions.isEmpty ? "Ninguno" : model.prefs.hoverActions.map(\.title).joined(separator: ", ")) {
                        ForEach(MessageAction.allCases.filter { $0 != .none }) { a in
                            Toggle(a.title, isOn: Binding(get: { model.prefs.hoverActions.contains(a) }, set: { on in if on { model.prefs.hoverActions.append(a) } else { model.prefs.hoverActions.removeAll { $0 == a } } }))
                        }
                    }.fixedSize()
                }
                Toggle("Al archivar o eliminar, abrir el siguiente", isOn: $model.prefs.selectNextAfterAction)
            }
            Section("Filtros rápidos") {
                Toggle("Mostrar la barra de filtros", isOn: $model.prefs.showFilterBar)
                ForEach(QuickFilter.allCases) { f in
                    Toggle(f.title, isOn: Binding(get: { model.prefs.filters.contains(f) }, set: { on in
                        model.prefs.filters = QuickFilter.allCases.filter { $0 == f ? on : model.prefs.filters.contains($0) }
                    })).disabled(!model.prefs.showFilterBar)
                }
            }
        }.formStyle(.grouped)
    }
    private var actions: some View { ForEach(MessageAction.allCases) { Label($0.title, systemImage: $0.symbol).tag($0) } }

    @ViewBuilder private func sort(_ title: String, _ s: Binding<SortSettings>) -> some View {
        Picker(title, selection: Binding(get: { s.wrappedValue.key }, set: { s.wrappedValue.key = $0; s.wrappedValue.ascending = $0.defaultAscending })) { ForEach(SortKey.allCases, id: \.self) { Text($0.title) } }
        Picker("Sentido", selection: s.ascending) { Text("Descendente").tag(false); Text("Ascendente").tag(true) }
        Picker("Agrupar", selection: s.group) { ForEach(GroupBy.allCases, id: \.self) { Text($0.title) } }
        Toggle("Agrupar en conversaciones", isOn: s.threaded)
        Toggle("No leídos siempre arriba", isOn: s.unreadFirst)
    }
}

private struct ReadingSettings: View {
    @Environment(AppModel.self) private var model
    var body: some View {
        @Bindable var model = model
        Form {
            Section {
                Picker("Marcar como leído", selection: $model.prefs.markRead) { ForEach(MarkRead.allCases, id: \.self) { Text($0.title) } }
                if model.prefs.markRead == .delayed { Stepper("Tras \(Int(model.prefs.markReadDelay)) segundos", value: $model.prefs.markReadDelay, in: 1...15) }
                LabeledContent("Tamaño del texto") { Slider(value: $model.prefs.readerFontSize, in: 11...22, step: 1).frame(width: 200) }
                Toggle("Adaptar los mensajes sencillos al modo oscuro", isOn: $model.prefs.darkMessages)
            }
            Section {
                Picker("Imágenes remotas", selection: $model.prefs.remoteImages) { ForEach(RemoteImages.allCases, id: \.self) { Text($0.title) } }
                ForEach(model.prefs.trustedSenders.sorted(), id: \.self) { s in
                    LabeledContent(s) { Button("Quitar") { model.prefs.trustedSenders.remove(s) } }
                }
            } header: { Text("Privacidad") } footer: { Text("Las imágenes remotas revelan al remitente cuándo y desde dónde abres el mensaje.") }
        }.formStyle(.grouped)
    }
}

private struct ComposeSettings: View {
    @Environment(AppModel.self) private var model
    @State private var editing: Template?
    var body: some View {
        @Bindable var model = model
        Form {
            Section {
                Picker("Cuenta predeterminada", selection: $model.prefs.defaultAccountID) { Text("La primera").tag(""); ForEach(model.accounts) { Text($0.label).tag($0.id) } }
                Picker("Plazo para deshacer el envío", selection: $model.prefs.undoSendSeconds) { ForEach([0, 5, 10, 20, 30], id: \.self) { Text($0 == 0 ? "Sin plazo" : "\($0) segundos").tag($0) } }
                LabeledContent("Tamaño del texto") { Slider(value: $model.prefs.composeFontSize, in: 11...20, step: 1).frame(width: 200) }
                Toggle("Avisar si menciono un adjunto y no lo hay", isOn: $model.prefs.warnMissingAttachment)
            }
            Section("Plantillas") {
                ForEach($model.prefs.templates) { $t in
                    HStack { TextField("Nombre", text: $t.name).labelsHidden(); Button("Eliminar", role: .destructive) { model.prefs.templates.removeAll { $0.id == t.id } } }
                }
                if model.prefs.templates.isEmpty { Text("Crea plantillas desde la ventana de redacción: Opciones › Guardar como plantilla.").foregroundStyle(.secondary) }
            }
        }.formStyle(.grouped)
    }
}

private struct RuleSettings: View {
    @Environment(AppModel.self) private var model
    @State private var selected: String?
    var body: some View {
        @Bindable var model = model
        MasterDetail {
            List(selection: $selected) {
                ForEach($model.rules) { $r in
                    HStack { Toggle("Activa", isOn: $r.isEnabled).labelsHidden(); Text(r.name).lineLimit(1) }.padding(.vertical, 2).tag(r.id)
                }.onMove { model.rules.move(fromOffsets: $0, toOffset: $1) }
            }
        } buttons: {
            ListButton(title: "Regla nueva", symbol: "plus", action: add)
            ListButton(title: "Eliminar regla", symbol: "minus") { model.rules.removeAll { $0.id == selected }; selected = nil }.disabled(selected == nil)
            Spacer()
            Button("Aplicar ahora") { model.runRules() }.font(.callout).disabled(model.rules.isEmpty).help("Aplica las reglas activas a la bandeja de entrada")
        } detail: {
            if let i = model.rules.firstIndex(where: { $0.id == selected }) { RuleEditor(rule: $model.rules[i]).id(selected) }
            else {
                ContentUnavailableView {
                    Label("Reglas", systemImage: "wand.and.stars")
                } description: { Text("Ordenan solas el correo que llega. Se aplican de arriba abajo.") } actions: {
                    if model.rules.isEmpty { Button("Crear una regla", action: add).buttonStyle(.borderedProminent) }
                }
            }
        }
        .onAppear { selected = selected ?? model.rules.first?.id }
    }
    private func add() { let r = MailRule(); model.rules.append(r); selected = r.id }
}

private struct RuleEditor: View {
    @Environment(AppModel.self) private var model
    @Binding var rule: MailRule
    var body: some View {
        Form {
            Section {
                TextField("Nombre", text: $rule.name)
                Picker("Cuenta", selection: $rule.accountID) { Text("Todas").tag(String?.none); ForEach(model.accounts) { Text($0.label).tag(Optional($0.id)) } }
            }
            ConditionsSection(conditions: $rule.conditions, matchAll: $rule.matchAll)
            Section("Hacer") {
                ForEach($rule.actions) { $a in
                    HStack {
                        Picker("Acción", selection: $a.kind) { ForEach(RuleAction.Kind.allCases, id: \.self) { Text($0.title) } }.labelsHidden()
                        if a.kind == .move {
                            Picker("Carpeta", selection: $a.folderPath) {
                                Text("Elige…").tag("")
                                ForEach(folderPaths, id: \.self) { Text(MailboxName.decode($0)).tag($0) }
                            }.labelsHidden()
                        }
                        Spacer()
                        Button { rule.actions.removeAll { $0.id == a.id } } label: { Image(systemName: "minus.circle") }.buttonStyle(.borderless).disabled(rule.actions.count == 1)
                    }
                }
                Button("Añadir acción") { rule.actions.append(RuleAction()) }
                Toggle("No aplicar más reglas después", isOn: $rule.stopProcessing)
            }
        }.formStyle(.grouped)
    }
    private var folderPaths: [String] { Array(Set(model.folders.filter { $0.selectable && (rule.accountID == nil || $0.accountID == rule.accountID) }.map(\.path))).sorted() }
}

struct ConditionsSection: View {
    @Binding var conditions: [Condition]
    @Binding var matchAll: Bool
    var body: some View {
        Section("Si") {
            Picker("Se cumple", selection: $matchAll) { Text("todo lo siguiente").tag(true); Text("algo de lo siguiente").tag(false) }
            ForEach($conditions) { $c in
                HStack {
                    Picker("Campo", selection: $c.field) { ForEach(Condition.Field.allCases, id: \.self) { Text($0.title) } }.labelsHidden().fixedSize()
                    if c.field.isText {
                        Picker("Operador", selection: $c.op) { ForEach(Condition.Op.allCases, id: \.self) { Text($0.title) } }.labelsHidden().fixedSize()
                        TextField("Valor", text: $c.value, prompt: Text("texto")).labelsHidden().textFieldStyle(.roundedBorder)
                    } else if c.field.isNumber { TextField("Valor", text: $c.value, prompt: Text("0")).labelsHidden().textFieldStyle(.roundedBorder).frame(width: 70); Spacer() }
                    else { Picker("Valor", selection: $c.isTrue) { Text("sí").tag(true); Text("no").tag(false) }.labelsHidden().fixedSize(); Spacer() }
                    Button { conditions.removeAll { $0.id == c.id } } label: { Image(systemName: "minus.circle") }.buttonStyle(.borderless).disabled(conditions.count == 1)
                }
            }
            Button("Añadir condición") { conditions.append(Condition()) }
        }
    }
}

struct SmartMailboxEditor: View {
    @Environment(\.dismiss) private var dismiss
    @State var mailbox: SmartMailbox
    let onSave: (SmartMailbox) -> Void
    private static let symbols = ["gearshape", "star", "flag", "briefcase", "person.2", "cart", "airplane", "doc.text", "eurosign.circle", "bell", "house", "heart"]
    var body: some View {
        VStack(spacing: 0) {
            Form {
                Section("Buzón inteligente") {
                    TextField("Nombre", text: $mailbox.name)
                    Picker("Icono", selection: $mailbox.symbol) { ForEach(Self.symbols, id: \.self) { Image(systemName: $0).tag($0) } }.pickerStyle(.segmented)
                }
                ConditionsSection(conditions: $mailbox.conditions, matchAll: $mailbox.matchAll)
            }.formStyle(.grouped)
            HStack { Spacer(); Button("Cancelar") { dismiss() }.keyboardShortcut(.cancelAction); Button("Guardar") { onSave(mailbox); dismiss() }.keyboardShortcut(.defaultAction).disabled(mailbox.name.isEmpty) }.padding(14)
        }.frame(width: 620, height: 420)
    }
}

private struct AdvancedSettings: View {
    @State private var resetting = false
    @Environment(AppModel.self) private var model
    @AppStorage("oauth.google.id") private var googleID = ""
    @AppStorage("oauth.google.secret") private var googleSecret = ""
    @AppStorage("oauth.microsoft.id") private var microsoftID = ""
    var body: some View {
        Form {
            Section {
                TextField("Google: identificador", text: $googleID, prompt: Text("sin configurar"))
                SecureField("Google: secreto", text: $googleSecret, prompt: Text("sin configurar"))
                TextField("Microsoft: identificador", text: $microsoftID, prompt: Text("sin configurar"))
            } header: { Text("Inicio de sesión OAuth") } footer: {
                Text("Necesarios para Gmail en el navegador y para Outlook, Hotmail y Microsoft 365. Cómo obtenerlos: docs/OAUTH.md.")
            }
            Section("Datos") {
                Button("Mostrar la carpeta de datos en el Finder") { NSWorkspace.shared.activateFileViewerSelecting([URL.applicationSupportDirectory.appendingPathComponent("Mailto")]) }
                Button("Restablecer la personalización…") { resetting = true }
                    .confirmationDialog("¿Restablecer la personalización?", isPresented: $resetting) {
                        Button("Restablecer", role: .destructive) { model.prefs = Preferences() }
                    } message: { Text("Vuelven a su valor inicial el aspecto, la lista, la lectura y la redacción. Las cuentas, las firmas y las reglas no cambian.") }
            }
        }
        .formStyle(.grouped)
        .onChange(of: [googleID, googleSecret, microsoftID]) {
            let c = MailtoApp.oauthClients()
            Task { for (k, v) in c { await model.service.credentials.setClient(v, for: k) } }
        }
    }
}
