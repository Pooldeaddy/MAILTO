import SwiftUI

struct KeySettings: View {
    @Environment(AppModel.self) private var model
    var body: some View {
        @Bindable var model = model
        Form {
            Section {
                Toggle("Usar teclas sueltas en la ventana principal", isOn: $model.prefs.singleKeys)
            } footer: { Text("Sin ⌘ ni otras teclas. No actúan mientras escribes en un campo de texto. Los atajos de los menús siguen funcionando.") }
            Group {
                ForEach(KeyCommand.groups, id: \.0) { g in
                    Section(g.0) {
                        ForEach(g.1) { KeyRow(command: $0) }
                        if g.1.contains(.archive) { LabeledContent("Eliminar") { KeyCap(text: "⌫"); KeyCap(text: "Supr") } }
                    }
                }
            }.disabled(!model.prefs.singleKeys)
            Button("Restaurar las teclas originales") { model.prefs.keys = [:] }.disabled(model.prefs.keys.isEmpty)
        }.formStyle(.grouped)
    }
}

private struct KeyCap: View {
    let text: String
    var body: some View {
        Text(text).font(.callout.weight(.medium)).frame(minWidth: 16).padding(.horizontal, 7).padding(.vertical, 3)
            .background(.quaternary.opacity(0.6), in: .rect(cornerRadius: 5)).overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(.separator))
    }
}

/// Al pulsar la tecla actual, espera la nueva.
private struct KeyRow: View {
    @Environment(AppModel.self) private var model
    let command: KeyCommand
    @State private var token: Any?
    var body: some View {
        let key = model.prefs.key(for: command)
        LabeledContent(command.title) {
            Button { token == nil ? listen() : stop() } label: { KeyCap(text: token != nil ? "Pulsa una tecla…" : key.isEmpty ? "Ninguna" : KeyCommand.name(key)).foregroundStyle(token != nil || key.isEmpty ? .secondary : .primary) }
                .buttonStyle(.plain).help("Cambiar la tecla (⌫ para dejarla sin ninguna)").accessibilityLabel("Tecla de \(command.title): \(key.isEmpty ? "ninguna" : KeyCommand.name(key))")
        }.onDisappear(perform: stop)
    }
    private func listen() {
        token = NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .leftMouseDown]) { e in
            nonisolated(unsafe) let event = e
            return MainActor.assumeIsolated { take(event) } ? nil : e
        }
    }
    private func take(_ e: NSEvent) -> Bool {
        if e.type == .leftMouseDown { DispatchQueue.main.async { stop() }; return false }
        if e.isDelete { model.prefs.set("", for: command) } else if let k = e.plainKey { model.prefs.set(k, for: command) } else if e.keyCode != 53 { NSSound.beep(); return true }
        stop()
        return true
    }
    private func stop() { if let token { NSEvent.removeMonitor(token) }; token = nil }
}
