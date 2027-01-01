import MailCore
import SwiftUI
import UniformTypeIdentifiers

struct ComposeView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss
    @State var draft: Draft
    @State private var editor = RichTextController()
    @State private var showCopies: Bool
    @State private var showQuote = false
    @State private var quoteHeight: CGFloat = 80
    @State private var finished = false
    @State private var changed = false
    @State private var showLater = false
    @State private var chosenDate: Date?
    @State private var warning: Warning?
    @State private var linkPrompt = false
    @State private var linkText = ""
    @State private var importing = false
    @State private var signatureHeight: CGFloat = 40
    @State private var window: NSWindow?
    @State private var signed = Loaded()
    @AppStorage("ajustes.pagina") private var settingsPage = SettingsView.Page.general
    @Environment(\.openSettings) private var openSettings

    /// La firma ya está pintada. No es estado de la vista: nadie se redibuja por ello.
    private final class Loaded { var done = false }
    private struct Warning: Identifiable { var id: String { text }; var text: String; var date: Date? }

    init(draft: Draft) {
        _draft = State(initialValue: draft)
        _showCopies = State(initialValue: !draft.cc.isEmpty || !draft.bcc.isEmpty)
    }

    private var regular: [DraftAttachment] { draft.attachments.filter { !isInline($0) } }
    private func isInline(_ a: DraftAttachment) -> Bool { draft.bodyHTML.contains("cid:\(a.id)") || draft.quotedHTML.contains("cid:\(a.id)") || draft.signatureHTML?.contains("cid:\(a.id)") == true }

    /// Hay algo que se perdería al cerrar. Abrir y cerrar sin escribir nada no pregunta.
    private var hasNews: Bool {
        guard changed || model.unsavedDrafts.contains(draft.id) else { return false }
        let empty = (draft.to + draft.cc + draft.bcc).isEmpty && draft.subject.isEmpty && regular.isEmpty && editor.plainText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        return !empty || draft.kind == .edit
    }

    var body: some View {
        VStack(spacing: 0) {
            fields
            formatBar
            Divider()
            RichTextEditor(controller: editor, focused: [.reply, .replyAll].contains(draft.kind), initial: {
                editor.baseSize = model.prefs.composeFontSize
                return HTMLExporter.importHTML(draft.bodyHTML, images: draft.attachments, baseSize: model.prefs.composeFontSize)
            }, onFiles: attach)
            if let s = draft.signatureHTML, !s.isEmpty { signature(s).transition(.opacity) }
            if !regular.isEmpty { attachmentStrip.transition(Motion.slide(.bottom)) }
            if !draft.quotedHTML.isEmpty { quote }
        }
        .animation(Motion.smooth, value: regular.map(\.id))
        .animation(Motion.smooth, value: draft.signatureHTML == nil)
        .background(WindowReader { w in
            guard let w, window !== w else { return }
            window = w
            w.tabbingMode = .disallowed // como pestaña no podría entrar ni salir volando
            w.prepareToFly()
            let empty = draft.signatureHTML?.isEmpty ?? true
            Task { await w.flyIn { empty || signed.done } }
        })
        .navigationTitle(draft.subject.isEmpty ? "Mensaje nuevo" : draft.subject)
        .toolbar { toolbar }
        .dropDestination(for: URL.self) { urls, _ in attach(urls); return true }
        .fileImporter(isPresented: $importing, allowedContentTypes: [.item], allowsMultipleSelection: true) { if case .success(let u) = $0 { attach(u) } }
        .onChange(of: draft) { changed = true }
        .onChange(of: editor.revision) { changed = true }
        .task(id: editor.revision) { // copia local por si algo se cierra de golpe
            guard changed else { return }
            try? await Task.sleep(for: .seconds(2))
            if !Task.isCancelled, !finished { try? await model.store.save(draft: collect()) }
        }
        .onDisappear { if !finished { model.closeCompose(collect(), changed: hasNews) } }
        .dismissalConfirmationDialog(draft.kind == .edit ? "¿Guardar los cambios del borrador?" : "¿Guardar este mensaje como borrador?", shouldPresent: hasNews && !finished) {
            Button(draft.kind == .edit ? "Guardar cambios" : "Guardar borrador") {} // al cerrarse la ventana
            Button(draft.kind == .edit ? "Descartar cambios" : "Descartar", role: .destructive) {
                finished = true
                // De un borrador que ya existía se conserva la versión anterior.
                if draft.kind == .edit { model.closeCompose(draft, changed: false) } else { model.discard(draft) }
            }
            Button("Seguir escribiendo", role: .cancel) {}
        } message: { Text(draft.kind == .edit ? "Si los descartas, el borrador quedará como estaba." : "Lo encontrarás en Borradores para terminarlo más tarde.") }
        .alert(item: $warning) { w in
            Alert(title: Text(w.text), primaryButton: .default(Text("Enviar de todos modos")) { finish(at: w.date) }, secondaryButton: .cancel(Text("Volver")))
        }
        .alert("Insertar enlace", isPresented: $linkPrompt) {
            TextField("https://", text: $linkText)
            Button("Insertar") { editor.setLink(linkText); linkText = "" }
            Button("Cancelar", role: .cancel) {}
        }
        // Hoja y no globo: el de la barra de herramientas se cerraba solo al actualizarse la cuenta. El envío espera a que
        // se retire, porque puede tener que mostrar un aviso.
        .sheet(isPresented: $showLater, onDismiss: { if let d = chosenDate { chosenDate = nil; trySend(at: d) } }) { SchedulePicker { chosenDate = $0 } }
        .focusedSceneValue(\.scheduleSend, $showLater)
        .frame(minWidth: 560, minHeight: 420)
    }

    private var fields: some View {
        VStack(spacing: 0) {
            if model.accounts.flatMap(\.allAddresses).count > 1 {
                field("De") {
                    Picker("De", selection: Binding(get: { "\(draft.accountID)|\(draft.fromAddress)" }, set: changeSender)) {
                        ForEach(model.accounts) { a in ForEach(a.allAddresses, id: \.self) { Text("\(a.displayName) <\($0)>").tag("\(a.id)|\($0)") } }
                    }.labelsHidden().buttonStyle(.borderless).fixedSize()
                    Spacer()
                }
            }
            field("Para") {
                RecipientField(recipients: $draft.to, contacts: { model.contacts })
                if !showCopies { Button("Cc/Cco") { withAnimation(Motion.smooth) { showCopies = true } }.buttonStyle(.borderless).foregroundStyle(.secondary) }
            }
            if showCopies {
                Group {
                    field("Cc") { RecipientField(recipients: $draft.cc, contacts: { model.contacts }) }
                    field("Cco") { RecipientField(recipients: $draft.bcc, contacts: { model.contacts }) }
                }.transition(.opacity)
            }
            field("Asunto") {
                TextField("Asunto", text: $draft.subject, prompt: Text("")).textFieldStyle(.plain).labelsHidden()
                if draft.highPriority { Image(systemName: "exclamationmark").foregroundStyle(.red).help("Prioridad alta").transition(Motion.pop) }
            }.animation(Motion.quick, value: draft.highPriority)
        }
    }

    private func field(_ label: String, @ViewBuilder _ content: () -> some View) -> some View {
        VStack(spacing: 0) {
            HStack(spacing: 8) { Text(label).foregroundStyle(.secondary).frame(width: 52, alignment: .trailing); content() }
                .padding(.horizontal, 12).padding(.vertical, 6).frame(minHeight: 32)
            Divider().padding(.leading, 72)
        }
    }

    private var formatBar: some View {
        HStack(spacing: 2) {
            format("bold", "Negrita", editor.bold) { editor.toggleBold() }.keyboardShortcut("b")
            format("italic", "Cursiva", editor.italic) { editor.toggleItalic() }.keyboardShortcut("i")
            format("underline", "Subrayado", editor.underline) { editor.toggleUnderline() }.keyboardShortcut("u")
            format("strikethrough", "Tachado", editor.strike) { editor.toggleStrike() }
            Divider().frame(height: 16).padding(.horizontal, 5)
            Menu {
                Button("Pequeño") { editor.setSize(editor.baseSize - 2) }
                Button("Normal") { editor.setSize(editor.baseSize) }
                Button("Grande") { editor.setSize(editor.baseSize + 4) }
                Button("Título") { editor.setSize(editor.baseSize + 10) }
            } label: { Image(systemName: "textformat.size") }.menuStyle(.borderlessButton).fixedSize().help("Tamaño")
            Menu {
                Button("Automático") { editor.setColor(nil) }
                ForEach([("Rojo", NSColor(srgbRed: 0.8, green: 0.1, blue: 0.1, alpha: 1)), ("Azul", NSColor(srgbRed: 0.05, green: 0.35, blue: 0.8, alpha: 1)),
                         ("Verde", NSColor(srgbRed: 0.1, green: 0.5, blue: 0.2, alpha: 1)), ("Gris", NSColor(srgbRed: 0.45, green: 0.45, blue: 0.45, alpha: 1))], id: \.0) { n, c in Button(n) { editor.setColor(c) } }
            } label: { Image(systemName: "paintpalette") }.menuStyle(.borderlessButton).fixedSize().help("Color")
            Divider().frame(height: 16).padding(.horizontal, 5)
            format("list.bullet", "Lista", false) { editor.toggleList(ordered: false) }
            format("list.number", "Lista numerada", false) { editor.toggleList(ordered: true) }
            format("text.alignleft", "Alinear a la izquierda", false) { editor.align(.left) }
            format("text.aligncenter", "Centrar", false) { editor.align(.center) }
            Divider().frame(height: 16).padding(.horizontal, 5)
            format("link", "Enlace", false) { linkPrompt = true }.keyboardShortcut("k")
            format("eraser", "Quitar formato", false) { editor.clearFormatting() }
            Spacer()
            signatureMenu
        }.padding(.horizontal, 12).padding(.vertical, 5)
    }

    private func format(_ symbol: String, _ help: String, _ on: Bool, _ action: @escaping () -> Void) -> FormatButton { FormatButton(symbol: symbol, help: help, on: on, action: action) }

    private var signatureMenu: some View {
        Menu {
            Picker("Firma", selection: Binding(get: { draft.signatureID ?? (draft.signatureHTML == nil ? "" : "actual") }, set: { id in draft.setSignature(model.signatures.items.first { $0.id == id }) })) {
                Text("Ninguna").tag("")
                if draft.signatureID == nil, draft.signatureHTML != nil { Text("La del borrador").tag("actual") }
                ForEach(model.signatures.items) { Text($0.name).tag($0.id) }
            }.pickerStyle(.inline).labelsHidden()
            Divider()
            Button("Crear o editar firmas…") { settingsPage = .signatures; openSettings() }
        } label: { Label("Firma", systemImage: "signature") }.menuStyle(.borderlessButton).fixedSize().help("Firma de este mensaje")
    }

    /// Aparte del texto: el editor de Cocoa desharía sus tablas y tamaños. Con colores propios se ve sobre blanco, como al recibirla.
    private func signature(_ html: String) -> some View {
        let plain = html.range(of: "color", options: .caseInsensitive) == nil
        return ScrollView {
            MessageWebView(html: MessageHTML.sanitizedForPreview(html, fontSize: model.prefs.composeFontSize, attachments: draft.attachments, allowRemote: true, dark: plain), height: $signatureHeight, onReady: { signed.done = true })
                .frame(height: signatureHeight).clipShape(.rect(cornerRadius: 8))
        }
        .scrollBounceBehavior(.basedOnSize).frame(height: min(signatureHeight, 190))
        .padding(.horizontal, 18).padding(.vertical, 10)
    }

    private var attachmentStrip: some View {
        ScrollView(.horizontal) {
            HStack {
                ForEach(regular) { a in
                    HStack(spacing: 6) {
                        Image(systemName: "paperclip")
                        Text(a.filename).lineLimit(1)
                        Text(a.data.count.formatted(.byteCount(style: .file))).foregroundStyle(.secondary)
                        Button { draft.attachments.removeAll { $0.id == a.id } } label: { Image(systemName: "xmark.circle.fill") }.buttonStyle(.plain).foregroundStyle(.secondary).help("Quitar")
                    }.font(.callout).padding(.horizontal, 10).padding(.vertical, 6).background(.quaternary.opacity(0.6), in: .capsule).transition(Motion.pop)
                }
                let total = draft.attachments.map(\.data.count).reduce(0, +)
                if total > 20_000_000 { Label("\(total.formatted(.byteCount(style: .file))): muchos servidores lo rechazarán", systemImage: "exclamationmark.triangle").font(.callout).foregroundStyle(.orange) }
            }.padding(.horizontal, 12).padding(.vertical, 8)
        }
    }

    private var quote: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                Button { withAnimation(Motion.smooth) { showQuote.toggle() } } label: {
                    Label { Text(draft.kind == .forward ? "Mensaje reenviado" : "Mensaje original") } icon: { Image(systemName: "chevron.right").rotationEffect(.degrees(showQuote ? 90 : 0)) }
                }.buttonStyle(.plain)
                Spacer()
                if draft.kind != .forward { Toggle("Incluir", isOn: $draft.includeQuote).toggleStyle(.checkbox) }
            }.font(.callout).foregroundStyle(.secondary)
            if showQuote {
                ScrollView { MessageWebView(html: MessageHTML.sanitizedForPreview(draft.quotedHTML, fontSize: 13, attachments: draft.attachments), height: $quoteHeight).frame(height: quoteHeight) }
                    .frame(maxHeight: 200).opacity(draft.includeQuote ? 1 : 0.4).animation(Motion.fade, value: draft.includeQuote).transition(.opacity)
            }
        }.padding(.horizontal, 14).padding(.vertical, 8).background(.quaternary.opacity(0.3))
    }

    @ToolbarContentBuilder private var toolbar: some ToolbarContent {
        ToolbarItem(placement: .primaryAction) {
            Button { trySend(at: nil) } label: { Label("Enviar", systemImage: "paperplane.fill").labelStyle(.titleAndIcon) }.help("Enviar ahora (⌘↩)")
        }
        ToolbarItem(placement: .primaryAction) {
            Menu { ScheduleMenu { trySend(at: $0) } custom: { showLater = true } } label: { Label("Programar", systemImage: "calendar.badge.clock").labelStyle(.titleAndIcon) }
                .help("Programar envío (⇧⌘↩)")
        }
        ToolbarItem(placement: .primaryAction) { Button { importing = true } label: { Label("Adjuntar", systemImage: "paperclip") }.keyboardShortcut("a", modifiers: [.command, .shift]).help("Adjuntar archivos (⇧⌘A)") }
        ToolbarItem(placement: .primaryAction) {
            Menu {
                if !model.prefs.templates.isEmpty { Section("Plantillas") { ForEach(model.prefs.templates) { t in Button(t.name) { apply(t) } } } }
                Button("Guardar como plantilla") { let c = collect(); model.prefs.templates.append(Template(name: c.subject.isEmpty ? "Plantilla \(model.prefs.templates.count + 1)" : c.subject, subject: c.subject, html: c.bodyHTML)) }
                Divider()
                Toggle("Prioridad alta", isOn: $draft.highPriority)
                Toggle("Pedir confirmación de lectura", isOn: $draft.requestReceipt)
                Divider()
                Button("Descartar borrador", role: .destructive) { finished = true; model.discard(draft); DispatchQueue.main.async { dismiss() } }
            } label: { Label("Opciones", systemImage: "ellipsis.circle") }
        }
        ToolbarItem(placement: .keyboard) { Button("Enviar") { trySend(at: nil) }.keyboardShortcut(.return, modifiers: .command) }
    }

    // MARK: Lógica

    private func changeSender(_ tag: String) {
        let p = tag.split(separator: "|", maxSplits: 1).map(String.init)
        guard p.count == 2 else { return }
        // Si llevaba la firma habitual de la otra cuenta, pasa a la de esta; si la eligió a mano, se respeta.
        let isReply = [.reply, .replyAll, .forward].contains(draft.kind)
        if p[0] != draft.accountID, draft.kind != .edit, draft.signatureID == model.signatures.signature(for: draft.accountID, isReply: isReply)?.id {
            draft.setSignature(model.signatures.signature(for: p[0], isReply: isReply))
        }
        draft.accountID = p[0]; draft.fromAddress = p[1]
    }

    private func apply(_ t: Template) { if draft.subject.isEmpty { draft.subject = t.subject }; editor.insert(html: t.html) }

    private func collect() -> Draft {
        var d = draft
        guard editor.view != nil else { return d }
        let (html, images) = editor.export()
        let old = d.bodyHTML
        // Fuera las imágenes que estaban en el texto y ya no están; dentro las actuales.
        d.attachments.removeAll { a in old.contains("cid:\(a.id)") && !d.quotedHTML.contains("cid:\(a.id)") }
        d.attachments += images.filter { i in !d.attachments.contains { $0.id == i.id } }
        d.bodyHTML = html
        return d
    }

    private func attach(_ urls: [URL]) {
        for u in urls {
            let scoped = u.startAccessingSecurityScopedResource()
            defer { if scoped { u.stopAccessingSecurityScopedResource() } }
            var isDir: ObjCBool = false
            guard FileManager.default.fileExists(atPath: u.path, isDirectory: &isDir), !isDir.boolValue else {
                model.errorMessage = "«\(u.lastPathComponent)» es una carpeta. Comprímela antes de adjuntarla."; continue
            }
            do { draft.attachments.append(DraftAttachment(filename: u.lastPathComponent, mimeType: UTType(filenameExtension: u.pathExtension)?.preferredMIMEType ?? "application/octet-stream", data: try Data(contentsOf: u))) }
            catch { model.errorMessage = error.localizedDescription }
        }
    }

    private func trySend(at date: Date?) {
        NSApp.keyWindow?.makeFirstResponder(nil) // confirma lo que se esté escribiendo en los campos
        DispatchQueue.main.async {
            let all = draft.to + draft.cc + draft.bcc
            guard !all.isEmpty else { model.errorMessage = "Añade al menos un destinatario."; return }
            if let bad = all.first(where: { $0.email.range(of: #"^[^@\s<>]+@[^@\s<>]+\.[^@\s<>]+$"#, options: .regularExpression) == nil }) {
                model.errorMessage = "«\(bad.email)» no es una dirección válida."; return
            }
            let text = (draft.subject + " " + editor.plainText).lowercased()
            if draft.subject.trimmingCharacters(in: .whitespaces).isEmpty { warning = Warning(text: "El mensaje no tiene asunto.", date: date) }
            else if model.prefs.warnMissingAttachment, regular.isEmpty, text.range(of: #"\b(adjunto|adjunta|adjuntos|adjuntas|te adjunt|attached|attachment)"#, options: .regularExpression) != nil {
                warning = Warning(text: "Mencionas un adjunto, pero no hay ninguno.", date: date)
            } else { finish(at: date) }
        }
    }

    private func finish(at date: Date?) {
        guard !finished else { return }
        finished = true
        let d = collect()
        Task {
            try? await model.store.save(draft: d) // si la app se cierra en pleno vuelo, no se pierde
            await window?.flyAway()
            model.send(d, at: date)
            dismiss()
        }
    }
}

extension FocusedValues {
    /// Abre el selector de fecha del mensaje que está delante.
    @Entry var scheduleSend: Binding<Bool>?
}
