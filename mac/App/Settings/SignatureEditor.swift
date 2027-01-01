import MailCore
import SwiftUI
import UniformTypeIdentifiers
import WebKit

/// Habla con la página `shared/editor-firma.html`.
@Observable final class SignatureEditorController: NSObject, WKScriptMessageHandler, WKNavigationDelegate {
    struct State: Decodable, Equatable {
        var bold = false, italic = false, underline = false, strike = false, ul = false, ol = false
        var align = "left", size = 14, font = "", color = "", link = ""
        /// Ancho de la imagen seleccionada; 0 si no hay ninguna.
        var image = 0
    }
    private struct Message: Decodable { var `do`: String; var text: String? }

    private(set) var state = State()
    var error: String?
    var askLink = false
    @ObservationIgnored fileprivate weak var web: WKWebView?
    @ObservationIgnored fileprivate var initial = ""
    @ObservationIgnored fileprivate var commit: (String) -> Void = { _ in }
    @ObservationIgnored private var pending: Task<Void, Never>?

    func userContentController(_ c: WKUserContentController, didReceive m: WKScriptMessage) {
        guard let d = (m.body as? String)?.data(using: .utf8), let message = try? JSONDecoder().decode(Message.self, from: d) else { return }
        switch message.do {
        case "ready": call("firma.set(h)", ["h": initial])
        case "state": if let s = try? JSONDecoder().decode(State.self, from: d), s != state { state = s }
        case "link": askLink = true
        case "error": error = message.text
        case "changed":
            pending?.cancel()
            pending = Task { try? await Task.sleep(for: .milliseconds(300)); if !Task.isCancelled { flush() } }
        default: break
        }
    }
    /// Solo existe la página del editor: ningún enlace navega.
    func webView(_ w: WKWebView, decidePolicyFor a: WKNavigationAction) async -> WKNavigationActionPolicy {
        a.navigationType == .other && a.request.url?.absoluteString == "about:blank" ? .allow : .cancel
    }

    private func call(_ js: String, _ arguments: [String: Any] = [:]) { web?.callAsyncJavaScript(js, arguments: arguments, in: nil, in: .page) { _ in } }

    func flush() { read(commit) }
    func read(_ then: @escaping (String) -> Void) {
        guard let web else { return }
        web.callAsyncJavaScript("return firma.html()", arguments: [:], in: nil, in: .page) { r in
            _ = web // sigue viva hasta contestar, aunque se cierre la ventana
            if case .success(let v) = r, let h = v as? String { then(h) }
        }
    }
    func set(_ html: String) { call("firma.set(h)", ["h": html]); flush() }
    func run(_ command: String, _ value: String = "") { call("firma.run(c,v)", ["c": command, "v": value]) }
    func size(_ n: Int) { call("firma.size(n)", ["n": n]) }
    func link(_ url: String) { call("firma.link(u)", ["u": url.trimmingCharacters(in: .whitespaces)]) }
    func width(_ n: Int) { call("firma.width(n)", ["n": n]) }
    func design(_ kind: String, name: String, email: String) { call("firma.design(k,n,m)", ["k": kind, "n": name, "m": email]) }

    func insertImage(_ url: URL) {
        let scoped = url.startAccessingSecurityScopedResource()
        defer { if scoped { url.stopAccessingSecurityScopedResource() } }
        guard var data = try? Data(contentsOf: url) else { error = "No se pudo leer «\(url.lastPathComponent)»."; return }
        var type = UTType(filenameExtension: url.pathExtension)?.preferredMIMEType ?? ""
        // HEIC, TIFF, PDF o SVG no se ven en todos los programas de correo.
        if !["image/png", "image/jpeg", "image/gif"].contains(type) {
            guard let image = NSImage(data: data), let tiff = image.tiffRepresentation, let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]) else {
                error = "«\(url.lastPathComponent)» no es una imagen compatible."; return
            }
            data = png; type = "image/png"
        }
        call("return firma.image(s)", ["s": "data:\(type);base64,\(data.base64EncodedString())"])
    }
}

private struct SignatureCanvas: NSViewRepresentable {
    let controller: SignatureEditorController
    let html: String
    let commit: (String) -> Void

    func makeNSView(context: Context) -> WKWebView {
        let c = WKWebViewConfiguration()
        c.websiteDataStore = .nonPersistent()
        c.preferences.javaScriptCanOpenWindowsAutomatically = false
        c.userContentController.add(controller, name: "firma")
        let w = WKWebView(frame: .zero, configuration: c)
        w.navigationDelegate = controller
        w.setValue(false, forKey: "drawsBackground") // sin destello oscuro mientras carga
        controller.web = w; controller.initial = html; controller.commit = commit
        w.loadHTMLString(SignatureEditorPage.html(), baseURL: nil)
        return w
    }
    func updateNSView(_ w: WKWebView, context: Context) {}
    static func dismantleNSView(_ w: WKWebView, coordinator: ()) { w.configuration.userContentController.removeAllScriptMessageHandlers() }
}

/// Editor visual de una firma: texto con formato, imágenes que se redimensionan, tablas, diseños de partida y código HTML.
struct SignatureEditor: View {
    let html: String
    let person: (name: String, email: String)
    let commit: (String) -> Void

    @State private var editor = SignatureEditorController()
    @State private var source: String?
    @State private var picking = false
    @State private var link = ""

    private static let fonts = ["Arial", "Helvetica", "Verdana", "Tahoma", "Trebuchet MS", "Georgia", "Times New Roman", "Courier New"]
    private static let sizes = [10, 11, 12, 13, 14, 16, 18, 20, 24, 28, 36]

    var body: some View {
        VStack(spacing: 0) {
            VStack(spacing: 4) { text; insertions }.padding(.horizontal, 8).padding(.vertical, 6)
            Divider()
            ZStack {
                SignatureCanvas(controller: editor, html: html, commit: commit).background(.white).opacity(source == nil ? 1 : 0)
                if source != nil {
                    TextEditor(text: Binding(get: { source ?? "" }, set: { source = $0 })).font(.system(size: 12, design: .monospaced))
                        .autocorrectionDisabled().scrollContentBackground(.hidden).padding(8).background(.background)
                }
            }
        }
        .background(.quaternary.opacity(0.35), in: .rect(cornerRadius: 10))
        .clipShape(.rect(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.separator))
        .onDisappear { if let source { editor.set(source) } else { editor.flush() } }
        .onChange(of: editor.askLink) { if editor.askLink { link = editor.state.link } }
        .fileImporter(isPresented: $picking, allowedContentTypes: [.image]) { if case .success(let u) = $0 { editor.insertImage(u) } }
        .alert("Enlace", isPresented: Bindable(editor).askLink) {
            TextField("https://, correo o tel:", text: $link)
            Button("Aceptar") { editor.link(link) }
            if !editor.state.link.isEmpty { Button("Quitar enlace", role: .destructive) { editor.link("") } }
            Button("Cancelar", role: .cancel) {}
        }
        .alert("Firma", isPresented: Binding(get: { editor.error != nil }, set: { if !$0 { editor.error = nil } })) { Button("Aceptar") {} } message: { Text(editor.error ?? "") }
    }

    private var text: some View {
        let s = editor.state
        return HStack(spacing: 2) {
            Menu(Self.fonts.contains(s.font) ? s.font : "Fuente") { ForEach(Self.fonts, id: \.self) { f in Button(f) { editor.run("fontName", f) } } }
                .menuStyle(.borderlessButton).fixedSize().frame(width: 124, alignment: .leading).padding(.leading, 6)
            Menu("\(s.size) px") { ForEach(Self.sizes, id: \.self) { n in Button("\(n) px") { editor.size(n) } } }
                .menuStyle(.borderlessButton).fixedSize().frame(width: 58, alignment: .leading)
            ColorPicker("Color del texto", selection: Binding(get: { Color(hex: s.color.uppercased()) ?? .black }, set: { editor.run("foreColor", $0.hex) }), supportsOpacity: false).labelsHidden().help("Color del texto")
            separator
            FormatButton(symbol: "bold", help: "Negrita", on: s.bold) { editor.run("bold") }
            FormatButton(symbol: "italic", help: "Cursiva", on: s.italic) { editor.run("italic") }
            FormatButton(symbol: "underline", help: "Subrayado", on: s.underline) { editor.run("underline") }
            FormatButton(symbol: "strikethrough", help: "Tachado", on: s.strike) { editor.run("strikeThrough") }
            separator
            FormatButton(symbol: "text.alignleft", help: "Alinear a la izquierda", on: s.align == "left") { editor.run("justifyLeft") }
            FormatButton(symbol: "text.aligncenter", help: "Centrar", on: s.align == "center") { editor.run("justifyCenter") }
            FormatButton(symbol: "text.alignright", help: "Alinear a la derecha", on: s.align == "right") { editor.run("justifyRight") }
            FormatButton(symbol: "list.bullet", help: "Lista", on: s.ul) { editor.run("insertUnorderedList") }
            Spacer(minLength: 0)
        }.disabled(source != nil)
    }

    private var insertions: some View {
        let s = editor.state
        return HStack(spacing: 2) {
            Group {
                Button { picking = true } label: { Label(s.image > 0 ? "Cambiar imagen…" : "Imagen…", systemImage: "photo").padding(.horizontal, 6).frame(height: 22).contentShape(.rect) }.buttonStyle(.plain)
                FormatButton(symbol: "link", help: "Enlace", on: !s.link.isEmpty) { link = s.link; editor.askLink = true }
                FormatButton(symbol: "minus", help: "Línea de separación") { editor.run("insertHorizontalRule") }
                FormatButton(symbol: "eraser", help: "Quitar formato") { editor.run("removeFormat") }
                Menu {
                    Button("Sencilla") { editor.design("simple", name: person.name, email: person.email) }
                    Button("Con logotipo") { editor.design("logo", name: person.name, email: person.email) }
                    Button("Con aviso legal") { editor.design("legal", name: person.name, email: person.email) }
                } label: { Label("Diseños", systemImage: "rectangle.3.group") }.menuStyle(.borderlessButton).fixedSize().padding(.leading, 4).help("Sustituye el contenido por un diseño de partida")
                if s.image > 0 {
                    separator
                    Slider(value: Binding(get: { Double(min(max(s.image, 16), 600)) }, set: { editor.width(Int($0)) }), in: 16...600).controlSize(.small).frame(width: 110).accessibilityLabel("Ancho de la imagen")
                    Text("\(s.image) px").font(.callout.monospacedDigit()).foregroundStyle(.secondary).frame(width: 52, alignment: .leading)
                }
            }.disabled(source != nil)
            Spacer(minLength: 0)
            FormatButton(symbol: "chevron.left.forwardslash.chevron.right", help: source == nil ? "Editar el código HTML" : "Volver al editor visual", on: source != nil) {
                if let h = source { editor.set(h); source = nil } else { editor.read { source = $0 } }
            }
        }
    }
    private var separator: some View { Divider().frame(height: 16).padding(.horizontal, 5) }
}

struct SignatureSettings: View {
    @Environment(AppModel.self) private var model
    @AppStorage("ajustes.firma") private var selected = ""
    @State private var removing: MailSignature?

    var body: some View {
        @Bindable var model = model
        MasterDetail {
            List(selection: selection) {
                ForEach(model.signatures.items) { s in
                    VStack(alignment: .leading, spacing: 1) {
                        Text(s.name.isEmpty ? "Sin nombre" : s.name)
                        Text(users(s)).font(.caption).foregroundStyle(.secondary)
                    }.lineLimit(1).padding(.vertical, 2).tag(s.id)
                }.onMove { model.signatures.items.move(fromOffsets: $0, toOffset: $1) }
            }
        } buttons: {
            ListButton(title: "Firma nueva", symbol: "plus", action: add)
            ListButton(title: "Eliminar firma", symbol: "minus") { removing = current }.disabled(current == nil)
            Spacer()
            ListButton(title: "Duplicar firma", symbol: "plus.square.on.square") {
                guard let c = current else { return }
                let copy = MailSignature(name: c.name + " (copia)", html: c.html)
                model.signatures.items.append(copy); selected = copy.id
            }.disabled(current == nil)
        } detail: {
            if let s = current { detail(s).id(s.id).entrance(offset: 0) } else {
                ContentUnavailableView {
                    Label("Firmas", systemImage: "signature")
                } description: { Text("Con texto, imágenes y enlaces. Puedes tener varias y elegir cuál usa cada cuenta.") } actions: {
                    Button("Crear una firma", action: add).buttonStyle(.borderedProminent)
                }
            }
        }
        .onAppear { if current == nil { selected = model.signatures.items.first?.id ?? "" } }
        .confirmationDialog("¿Eliminar la firma «\(removing?.name ?? "")»?", isPresented: Binding(get: { removing != nil }, set: { if !$0 { removing = nil } }), presenting: removing) { s in
            Button("Eliminar", role: .destructive) { model.signatures.remove(s.id); selected = model.signatures.items.first?.id ?? "" }
        } message: { _ in Text("Las cuentas que la usan se quedarán sin firma.") }
    }

    private var selection: Binding<String?> { Binding { selected } set: { selected = $0 ?? "" } }
    private var current: MailSignature? { model.signatures.items.first { $0.id == selected } }

    private func users(_ s: MailSignature) -> String {
        let names = model.accounts.filter { model.signatures.forNew[$0.id] == s.id || model.signatures.forReplies[$0.id] == s.id }.map(\.label)
        return names.isEmpty ? "Sin usar" : names.joined(separator: ", ")
    }

    private func add() {
        let first = model.signatures.items.isEmpty
        let s = MailSignature(name: first ? "Principal" : "Firma \(model.signatures.items.count + 1)")
        model.signatures.items.append(s)
        // La primera se usa en todas partes sin tener que asignarla.
        if first { for a in model.accounts { model.signatures.forNew[a.id] = s.id; model.signatures.forReplies[a.id] = s.id } }
        selected = s.id
    }

    private func detail(_ s: MailSignature) -> some View {
        let user = model.accounts.first { model.signatures.forNew[$0.id] == s.id } ?? model.accounts.first
        return VStack(alignment: .leading, spacing: 12) {
            TextField("Nombre", text: Binding(get: { s.name }, set: { n in edit(s.id) { $0.name = n } })).textFieldStyle(.roundedBorder)
            SignatureEditor(html: s.html, person: (user?.displayName ?? "", user?.email ?? "")) { h in edit(s.id) { $0.html = h } }
            if model.accounts.isEmpty { Text("Cuando añadas una cuenta podrás elegir aquí si usa esta firma.").font(.callout).foregroundStyle(.secondary) } else { usage(s) }
        }.padding(20)
    }

    private func usage(_ s: MailSignature) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text("Usar esta firma en").font(.headline)
            ScrollView {
                Grid(alignment: .leading, horizontalSpacing: 18, verticalSpacing: 6) {
                    ForEach(model.accounts) { a in
                        GridRow {
                            HStack(spacing: 6) { Circle().fill(model.color(a.id)).frame(width: 8, height: 8); Text(a.label).lineLimit(1) }.frame(maxWidth: .infinity, alignment: .leading)
                            Toggle("Mensajes nuevos", isOn: use(s.id, a.id, \.forNew))
                            Toggle("Respuestas y reenvíos", isOn: use(s.id, a.id, \.forReplies))
                        }
                    }
                }.toggleStyle(.checkbox)
            }
            .frame(height: min(CGFloat(model.accounts.count) * 24, 96)).scrollBounceBehavior(.basedOnSize)
        }
    }

    private func use(_ signature: String, _ account: String, _ path: WritableKeyPath<SignatureBook, [String: String]>) -> Binding<Bool> {
        Binding { model.signatures[keyPath: path][account] == signature } set: { model.signatures[keyPath: path][account] = $0 ? signature : nil }
    }
    private func edit(_ id: String, _ change: (inout MailSignature) -> Void) {
        if let i = model.signatures.items.firstIndex(where: { $0.id == id }) { change(&model.signatures.items[i]) }
    }
}
