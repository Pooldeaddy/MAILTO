import SwiftUI
import UniformTypeIdentifiers

/// Selector de sonido: lo reproduce al elegirlo y permite añadir archivos propios.
struct SoundPicker<Label: View>: View {
    @Environment(AppModel.self) private var model
    /// Nulo: «Igual que el general» (solo en los buzones).
    @Binding var sound: String?
    var inherits = false
    @Binding var own: [String]
    @ViewBuilder let label: Label
    @State private var adding = false

    private static var add: String { "\u{0}añadir" }
    private static var same: String { "\u{0}general" }

    var body: some View {
        HStack(spacing: 8) {
            Picker(selection: Binding(get: { sound ?? Self.same }, set: choose)) {
                if inherits { Text("Igual que el general").tag(Self.same); Divider() }
                Text("Sin sonido").tag(Sounds.none)
                Text("El del sistema").tag(Sounds.system)
                Divider()
                ForEach(Sounds.bundled, id: \.self) { Text($0).tag($0) }
                if !own.isEmpty { Divider(); ForEach(own, id: \.self) { Text($0).tag(Sounds.ownID($0)) } }
                Divider()
                Text("Añadir un archivo…").tag(Self.add)
            } label: { label }
            let audible = sound ?? model.prefs.generalSound
            Button { Sounds.play(audible) } label: { Image(systemName: "play.circle") }
                .buttonStyle(.borderless).disabled(Sounds.url(audible) == nil).help("Escuchar").accessibilityLabel("Escuchar")
        }
        .fileImporter(isPresented: $adding, allowedContentTypes: [.audio]) { r in
            guard case .success(let u) = r else { return }
            do { let id = try Sounds.add(u); own = Sounds.own(); choose(id) } catch { model.errorMessage = error.localizedDescription }
        }
    }

    private func choose(_ id: String) {
        if id == Self.add { adding = true; return }
        sound = id == Self.same ? nil : id
        if id != Self.same { Sounds.play(id) }
    }
}

/// Sonido general y el de cada buzón, para saber de oído a cuál ha llegado el correo.
struct SoundSettings: View {
    @Environment(AppModel.self) private var model
    @State private var own = Sounds.own()

    var body: some View {
        @Bindable var model = model
        Section {
            SoundPicker(sound: Binding(get: { model.prefs.generalSound }, set: { model.prefs.generalSound = $0 ?? Sounds.system }), own: $own) { Text("General") }
            if model.accounts.count > 1 {
                ForEach(model.accounts) { a in
                    SoundPicker(sound: $model.prefs.accountSounds[a.id], inherits: true, own: $own) {
                        Label { Text(a.label) } icon: { Image(systemName: "circle.fill").font(.system(size: 9)).foregroundStyle(Color(hex: a.colorHex) ?? .accentColor) }
                    }
                }
            }
            if !own.isEmpty {
                LabeledContent("Sonidos añadidos") {
                    Menu("Quitar") { ForEach(own, id: \.self) { n in Button(n) { model.forgetSound(Sounds.ownID(n)); Sounds.remove(n); own = Sounds.own() } } }.fixedSize()
                }
            }
        } header: { Text("Sonido de los avisos") } footer: {
            if model.accounts.count > 1 { Text("Con un sonido distinto en cada buzón sabrás de oído a cuál ha llegado el correo.") }
        }
        .disabled(!model.prefs.notifications)
    }
}
