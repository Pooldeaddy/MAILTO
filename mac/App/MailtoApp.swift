import MailCore
import SwiftUI

@main struct MailtoApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate
    @State private var model: AppModel
    @Environment(\.openWindow) private var openWindow

    init() {
        let model = Self.makeModel()
        _model = State(initialValue: model)
        AppDelegate.model = model
        Notifier.shared.activate(app: model)
        Task {
            await DemoData.fillIfNeeded(model)
            #if DEBUG
            await LocalTest.addAccountIfNeeded(model)
            #endif
            await model.start()
        }
    }

    static func oauthClients() -> [AuthMethod: OAuthClient] {
        func value(_ settings: String, _ plist: String) -> String {
            let s = UserDefaults.standard.string(forKey: settings) ?? ""
            return s.isEmpty ? (Bundle.main.object(forInfoDictionaryKey: plist) as? String ?? "") : s
        }
        return [
            .oauthGoogle: OAuthClient(clientID: value("oauth.google.id", "MailtoGoogleClientID"), clientSecret: value("oauth.google.secret", "MailtoGoogleClientSecret")),
            .oauthMicrosoft: OAuthClient(clientID: value("oauth.microsoft.id", "MailtoMicrosoftClientID")),
        ]
    }

    private static func makeModel() -> AppModel {
        let demo = CommandLine.arguments.contains("--demo")
        var temporary = demo
        #if DEBUG
        temporary = temporary || LocalTest.isActive
        #endif
        let base = temporary
            ? FileManager.default.temporaryDirectory.appendingPathComponent("mailto-demo-\(UUID().uuidString)")
            : URL.applicationSupportDirectory.appendingPathComponent("Mailto")
        do {
            try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
            let service = try MailService(directory: base, secrets: demo ? MemorySecrets() : Keychain(service: "com.mosaicosoluciones.mailto"),
                                          clients: oauthClients(), offline: demo)
            return AppModel(service: service, isDemo: demo, isTemporary: temporary)
        } catch {
            let a = NSAlert()
            a.messageText = "No se pudo abrir la base de datos de correo"
            a.informativeText = error.localizedDescription
            a.runModal()
            exit(1)
        }
    }

    var body: some Scene {
        Window("Mailto", id: "main") {
            MainView()
                .environment(model)
                .tint(Color(hex: model.prefs.accentHex))
                .onAppear {
                    model.openMessage = { openWindow(id: "message", value: $0) }
                    model.openAgenda = { openWindow(id: "agenda") }
                    model.attachComposeOpener { openWindow(id: "compose", value: $0) }
                }
                .onOpenURL { model.compose(url: $0) }
        }
        .defaultSize(width: 1320, height: 820)
        .defaultLaunchBehavior(.presented) // aunque la última vez se saliera con ella cerrada
        .commands { MailCommands(model: model) }

        WindowGroup("Redactar", id: "compose", for: String.self) { $id in
            if let id, let draft = model.composing[id] {
                ComposeView(draft: draft).environment(model).tint(Color(hex: model.prefs.accentHex))
            } else {
                ClosedComposeView()
            }
        }
        .defaultSize(width: 760, height: 640)
        .restorationBehavior(.disabled)
        .commandsRemoved()

        WindowGroup("Mensaje", id: "message", for: Int64.self) { $id in
            if let id { MessageWindow(id: id).environment(model).tint(Color(hex: model.prefs.accentHex)) }
        }
        .defaultSize(width: 760, height: 700)
        .restorationBehavior(.disabled)
        .commandsRemoved()

        Window("Agenda", id: "agenda") { AgendaView().environment(model).tint(Color(hex: model.prefs.accentHex)) }
            .defaultSize(width: 820, height: 560)
            .keyboardShortcut("a", modifiers: [.command, .option])
            .defaultLaunchBehavior(.suppressed)
            .restorationBehavior(.disabled)

        Settings { SettingsView().environment(model).tint(Color(hex: model.prefs.accentHex)) }
    }
}

/// Una ventana de redacción cuyo borrador ya no existe se cierra sola.
private struct ClosedComposeView: View {
    @Environment(\.dismissWindow) private var dismissWindow
    var body: some View { Color.clear.frame(width: 1, height: 1).onAppear { dismissWindow() } }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    static weak var model: AppModel?

    func applicationDidFinishLaunching(_ n: Notification) {
        WebWarmup.start()
        NSWorkspace.shared.notificationCenter.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { _ in
            MainActor.assumeIsolated { if let m = AppDelegate.model { Task { await m.service.reconnect() } } }
        }
    }
    /// Sigue recibiendo correo con la ventana cerrada, como Mail.
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard let m = AppDelegate.model, !m.isDemo else { return .terminateNow }
        let soon = m.outbox.filter { $0.state != .failed && $0.sendAt < Date().addingTimeInterval(60) }
        guard !soon.isEmpty else { return leaveScheduled(m) }
        let a = NSAlert()
        a.messageText = soon.count == 1 ? "Hay un mensaje enviándose" : "Hay \(soon.count) mensajes enviándose"
        a.informativeText = "Si sales ahora, se enviará la próxima vez que abras Mailto."
        a.addButton(withTitle: "Esperar")
        a.addButton(withTitle: "Salir de todos modos")
        return a.runModal() == .alertFirstButtonReturn ? .terminateCancel : .terminateNow
    }

    /// Un envío programado no sale con la app cerrada: se recuerda antes de salir.
    private func leaveScheduled(_ m: AppModel) -> NSApplication.TerminateReply {
        let waiting = m.outbox.filter { $0.state == .queued }
        guard let first = waiting.map(\.sendAt).min(), !UserDefaults.standard.bool(forKey: "salir.sinAvisarProgramados") else { return .terminateNow }
        let a = NSAlert()
        a.messageText = waiting.count == 1 ? "Hay un envío programado" : "Hay \(waiting.count) envíos programados"
        a.informativeText = "El próximo es el \(first.formatted(.dateTime.weekday(.wide).day().month(.wide).hour().minute())). Con Mailto cerrado no saldrá a su hora, sino al volver a abrirlo. Puedes dejarlo abierto sin ninguna ventana."
        a.addButton(withTitle: "Dejar abierto")
        a.addButton(withTitle: "Salir")
        a.showsSuppressionButton = true
        a.suppressionButton?.title = "No volver a avisar"
        let stay = a.runModal() == .alertFirstButtonReturn
        if a.suppressionButton?.state == .on { UserDefaults.standard.set(true, forKey: "salir.sinAvisarProgramados") }
        if stay { NSApp.windows.first { $0.identifier?.rawValue.hasPrefix("main") == true }?.close() }
        return stay ? .terminateCancel : .terminateNow
    }
}

struct MailCommands: Commands {
    @Bindable var model: AppModel
    @Environment(\.openWindow) private var openWindow
    @Environment(\.openSettings) private var openSettings
    @AppStorage("ajustes.pagina") private var settingsPage = SettingsView.Page.general
    @FocusedValue(\.scheduleSend) private var scheduleSend

    var body: some Commands {
        CommandGroup(replacing: .newItem) {
            Button("Mensaje nuevo") { model.compose() }.keyboardShortcut("n")
            Button("Añadir cuenta…") { openWindow(id: "main"); model.addAccount() }.disabled(model.showWelcome)
            Divider()
            Button("Importar contactos…") { openWindow(id: "agenda"); model.isImportingCards = true }
            Divider()
            Button("Carpeta local nueva…") { openWindow(id: "main"); model.localFolderRequest = LocalFolderRequest() }
            Button("Importar en carpetas locales…") { openWindow(id: "main"); model.importLocal() }
            Button("Exportar carpetas locales…") { openWindow(id: "main"); model.exportLocal() }.disabled(!model.folders.contains { $0.isLocal && $0.total > 0 })
            Divider()
            Button("Recibir correo") { model.refresh() }.keyboardShortcut("n", modifiers: [.command, .shift])
        }
        CommandGroup(after: .undoRedo) {
            Button("Deshacer última acción de correo") { model.undoToast() }
                .keyboardShortcut("z", modifiers: [.command, .option]).disabled(model.toast?.canUndo != true)
        }
        CommandGroup(replacing: .help) { 
            Button("Bienvenida a Mailto") { openWindow(id: "main"); model.showWelcome = true }.disabled(model.showAddAccount)
            Button("Teclas rápidas") { settingsPage = .keys; openSettings() }
        }
        CommandGroup(before: .sidebar) {
            Picker("Panel de lectura", selection: $model.prefs.layout) { ForEach(ReadingLayout.allCases, id: \.self) { Text($0.title) } }
            Picker("Estilo de lista", selection: $model.prefs.listStyle) { ForEach(ListStyleKind.allCases, id: \.self) { Text($0.title) } }
            Picker("Densidad", selection: $model.prefs.density) { ForEach(Density.allCases, id: \.self) { Text($0.title) } }
            Menu("Ordenar y agrupar") { SortMenu(model: model) }
            Divider()
        }
        CommandMenu("Mensaje") {
            let none = model.selection.isEmpty
            Button("Responder") { model.respond(.reply) }.keyboardShortcut("r").disabled(model.selection.count != 1)
            Button("Responder a todos") { model.respond(.replyAll) }.keyboardShortcut("r", modifiers: [.command, .shift]).disabled(model.selection.count != 1)
            Button("Reenviar") { model.respond(.forward) }.keyboardShortcut("f", modifiers: [.command, .shift]).disabled(model.selection.count != 1)
            Divider()
            Button("Leído / no leído") { model.perform(.toggleRead) }.keyboardShortcut("u", modifiers: [.command, .shift]).disabled(none)
            Button("Destacar") { model.perform(.flag) }.keyboardShortcut("l", modifiers: [.command, .shift]).disabled(none)
            Button("Fijar arriba") { model.perform(.pin) }.keyboardShortcut("p", modifiers: [.command, .shift]).disabled(none)
            Menu("Posponer") { SnoozeMenu(ids: Array(model.selection), model: model) }.disabled(none)
            Menu("Mover a") { MoveMenu(ids: Array(model.selection), model: model) }.disabled(none)
            SuggestedMoves(ids: Array(model.selection), model: model)
            if model.selection.count == 1, let m = model.messages.first(where: { model.selection.contains($0.id) }) { AgendaButton(address: m.from) }
            Divider()
            Button("Programar envío…") { scheduleSend?.wrappedValue = true }.keyboardShortcut(.return, modifiers: [.command, .shift]).disabled(scheduleSend == nil)
            Divider()
            Button("Archivar") { model.perform(.archive) }.keyboardShortcut("a", modifiers: [.command, .control]).disabled(none)
            Button("No deseado") { model.perform(.junk) }.keyboardShortcut("j", modifiers: [.command, .shift]).disabled(none)
            Button("Eliminar") { model.perform(.delete) }.keyboardShortcut(.delete).disabled(none)
            Divider()
            Button("Siguiente") { model.selectNext(1) }.keyboardShortcut(.downArrow, modifiers: [.command, .option])
            Button("Anterior") { model.selectNext(-1) }.keyboardShortcut(.upArrow, modifiers: [.command, .option])
            Divider()
            Button("Aplicar reglas a la bandeja") { model.runRules() }.disabled(model.rules.isEmpty)
        }
    }
}
