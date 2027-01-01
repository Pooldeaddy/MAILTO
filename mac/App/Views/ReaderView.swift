import MailCore
import QuickLook
import SwiftUI

struct ReaderView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        let many = model.selection.count > 1, none = model.reader.items.isEmpty
        ZStack {
            if many { MultiSelectionView().transition(.opacity) }
            else if none { ContentUnavailableView("Ningún mensaje seleccionado", systemImage: "envelope.open").transition(.opacity) }
            else { ConversationView(reader: model.reader) }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .animation(Motion.fade, value: many ? 2 : none ? 1 : 0)
    }
}

struct MultiSelectionView: View {
    @Environment(AppModel.self) private var model
    var body: some View {
        VStack(spacing: 18) {
            Image(systemName: "square.stack.3d.up").font(.system(size: 42)).foregroundStyle(.secondary)
                .symbolEffect(.bounce, options: .speed(1.6), value: Motion.reduced ? 0 : model.selection.count)
            Text("\(model.selection.count) seleccionados").font(.title2).monospacedDigit()
                .contentTransition(.numericText(value: Double(model.selection.count))).animation(Motion.quick, value: model.selection.count)
            HStack {
                ForEach([MessageAction.archive, .delete, .toggleRead, .flag, .junk]) { a in
                    Button { model.perform(a) } label: { Label(a.title, systemImage: a.symbol) }
                }
            }
        }.frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

struct MessageWindow: View {
    @Environment(AppModel.self) private var model
    let id: Int64
    @State private var reader = ReaderModel()
    var body: some View {
        ConversationView(reader: reader)
            .navigationTitle(reader.root?.subject ?? "Mensaje")
            .task {
                reader.app = model
                guard let m = try? await model.store.message(id: id) else { return }
                reader.show(m, threaded: model.currentSort.threaded)
                if m.isUnread, model.prefs.markRead != .manual { try? await model.service.setFlags([id], add: true, .seen) }
            }
    }
}

struct ConversationView: View {
    @Environment(AppModel.self) private var model
    let reader: ReaderModel

    var body: some View {
        ScrollView {
            LazyVStack(alignment: .leading, spacing: 10) {
                header
                ForEach(reader.items) { MessageCard(reader: reader, item: $0) }
            }.padding(18)
        }
        .entrance()
        .background(.background)
        .id(reader.root.map { "\($0.accountID)-\($0.threadID)" })
    }

    private var header: some View {
        HStack(alignment: .firstTextBaseline) {
            Text(reader.root.map { $0.subject.isEmpty ? "(sin asunto)" : $0.subject } ?? "").font(.title2.weight(.semibold)).textSelection(.enabled)
            Spacer()
            if reader.items.count > 1 {
                Text("\(reader.items.count) mensajes").foregroundStyle(.secondary).font(.callout)
                if reader.items.contains(where: { !$0.isExpanded }) { Button("Desplegar todos") { reader.expandAll() }.buttonStyle(.link).font(.callout) }
            }
        }.padding(.bottom, 4)
    }
}

struct MessageCard: View {
    @Environment(AppModel.self) private var model
    let reader: ReaderModel
    let item: ReaderItem
    @State private var height: CGFloat = 60
    @State private var showDetails = false
    @State private var showSource = false
    @State private var confirmUnsubscribe = false
    /// Al desplegar a mano, la tarjeta crece hasta la altura del mensaje; al abrirlo, sale ya a su tamaño.
    @State private var toggled = false

    private var m: MessageSummary { item.message }
    private var allowRemote: Bool { item.allowRemote || model.prefs.remoteImages == .always || model.prefs.trustedSenders.contains(m.from.email.lowercased()) }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            cardHeader
            if item.isExpanded { content.transition(.opacity) }
        }
        .padding(14)
        .clipped()
        .background(.quaternary.opacity(0.35), in: .rect(cornerRadius: 12))
        .sheet(isPresented: $showSource) { SourceView(message: m) }
        .confirmationDialog("¿Darte de baja de \(m.from.display)?", isPresented: $confirmUnsubscribe) {
            Button("Continuar") { unsubscribe() }
        } message: { Text("Se abrirá la dirección que indica el remitente:\n\(unsubscribeURL?.absoluteString.prefix(140) ?? "")") }
    }

    private var cardHeader: some View {
        HStack(alignment: .top, spacing: 10) {
            Avatar(address: m.from, size: 36)
            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    Text(m.from.display).fontWeight(.semibold)
                    if item.isExpanded { Text(m.from.email).foregroundStyle(.secondary).font(.callout).textSelection(.enabled) }
                }.lineLimit(1)
                if item.isExpanded {
                    if showDetails { details } else {
                        Button { withAnimation(Motion.smooth) { showDetails = true } } label: {
                            Text("Para \(m.to.map(\.display).joined(separator: ", "))\(m.cc.isEmpty ? "" : " y \(m.cc.count) en copia")").lineLimit(1)
                        }.buttonStyle(.plain).foregroundStyle(.secondary).font(.callout).help("Ver detalles")
                    }
                } else { Text(m.snippet).foregroundStyle(.secondary).lineLimit(1) }
            }
            Spacer(minLength: 8)
            if m.isFlagged { Image(systemName: "star.fill").foregroundStyle(.orange).imageScale(.small).transition(Motion.pop) }
            Text(m.date.formatted(date: .abbreviated, time: .shortened)).foregroundStyle(.secondary).font(.callout).lineLimit(1).fixedSize()
            if item.isExpanded { actions }
        }
        .contentShape(.rect)
        .onTapGesture { if reader.items.count > 1 { toggled = true; reader.toggle(m.id) } }
    }

    private var details: some View {
        Grid(alignment: .topLeading, horizontalSpacing: 8, verticalSpacing: 2) {
            GridRow { Text("Para").foregroundStyle(.secondary); Text(m.to.map(\.full).joined(separator: ", ")) }
            if !m.cc.isEmpty { GridRow { Text("Copia").foregroundStyle(.secondary); Text(m.cc.map(\.full).joined(separator: ", ")) } }
            if let r = item.parsed?.headers.addresses("Reply-To"), !r.isEmpty { GridRow { Text("Responder a").foregroundStyle(.secondary); Text(r.map(\.full).joined(separator: ", ")) } }
            GridRow { Text("Tamaño").foregroundStyle(.secondary); Text(m.size.formatted(.byteCount(style: .file))) }
        }.font(.callout).textSelection(.enabled)
    }

    private var actions: some View {
        HStack(spacing: 10) {
            Button { model.respond(.reply, to: m) } label: { Image(systemName: "arrowshape.turn.up.left") }.help("Responder")
            Button { model.respond(.forward, to: m) } label: { Image(systemName: "arrowshape.turn.up.right") }.help("Reenviar")
            Menu {
                Button("Responder a todos") { model.respond(.replyAll, to: m) }
                Button(m.isFlagged ? "Quitar destacado" : "Destacar") { Task { try? await model.service.setFlags([m.id], add: !m.isFlagged, .flagged) } }
                Button(m.isUnread ? "Marcar como leído" : "Marcar como no leído") { Task { try? await model.service.setFlags([m.id], add: m.isUnread, .seen) } }
                AgendaButton(address: m.from)
                Divider()
                Button("Imprimir…") { printMessage() }.disabled(item.parsed == nil)
                Button("Guardar como .eml…") { exportEML() }
                Button("Ver código fuente") { showSource = true }
                if unsubscribeURL != nil { Divider(); Button("Darse de baja…") { confirmUnsubscribe = true } }
            } label: { Image(systemName: "ellipsis.circle") }.menuIndicator(.hidden).help("Más acciones")
        }.buttonStyle(.borderless).menuStyle(.borderlessButton).fixedSize()
    }

    @ViewBuilder private var content: some View {
        if let p = item.parsed {
            if let html = p.html, !allowRemote, MessageHTML.hasRemoteContent(html) {
                HStack(spacing: 10) {
                    Image(systemName: "eye.slash")
                    Text("Se han bloqueado las imágenes remotas para proteger tu privacidad.")
                    Spacer()
                    Button("Cargar") { reader.allowRemote(m.id) }
                    Button("Siempre de este remitente") { withAnimation(Motion.smooth) { _ = model.prefs.trustedSenders.insert(m.from.email.lowercased()) } }
                }
                .font(.callout).controlSize(.small).foregroundStyle(.secondary)
                .padding(.horizontal, 10).padding(.vertical, 6).background(.quaternary.opacity(0.5), in: .rect(cornerRadius: 8)).transition(.opacity)
            }
            if m.isBulk, unsubscribeURL != nil {
                HStack { Text("Esto es un boletín.").foregroundStyle(.secondary); Button("Darse de baja…") { confirmUnsubscribe = true }.buttonStyle(.link) }.font(.callout)
            }
            MessageWebView(html: MessageHTML.document(p, allowRemote: allowRemote, fontSize: model.prefs.readerFontSize, dark: model.prefs.darkMessages), height: $height)
                .frame(height: height).clipShape(.rect(cornerRadius: 8)).animation(toggled ? Motion.smooth : nil, value: height)
            if !p.visibleAttachments.isEmpty { AttachmentBar(attachments: p.visibleAttachments) }
        } else if let e = item.error {
            HStack { Label(e, systemImage: "exclamationmark.triangle").foregroundStyle(.secondary); Button("Reintentar") { reader.retry(m.id) } }
        } else { PatientSpinner().frame(maxWidth: .infinity, minHeight: 60) }
    }

    private var unsubscribeURL: URL? {
        let urls = HeaderCoding.messageIDs(m.listUnsubscribe).compactMap { URL(string: $0) }
        return urls.first { $0.scheme?.lowercased() == "https" } ?? urls.first { $0.scheme?.lowercased() == "mailto" }
    }
    private func unsubscribe() {
        guard let u = unsubscribeURL else { return }
        if u.scheme?.lowercased() == "mailto" { model.compose(url: u) } else { NSWorkspace.shared.open(u) }
    }

    private func exportEML() {
        Task {
            guard let raw = try? await model.service.body(of: m) else { return }
            let p = NSSavePanel()
            p.nameFieldStringValue = ParsedMessage.safeFilename(m.subject.isEmpty ? "mensaje" : m.subject) + ".eml"
            if p.runModal() == .OK, let u = p.url { do { try raw.write(to: u) } catch { model.errorMessage = error.localizedDescription } }
        }
    }

    private func printMessage() {
        guard let p = item.parsed else { return }
        var copy = p
        let e = HTMLText.escape
        copy.html = "<h2>\(e(m.subject))</h2><p><b>De:</b> \(e(m.from.full))<br><b>Para:</b> \(e(m.to.map(\.full).joined(separator: ", ")))<br><b>Fecha:</b> \(e(m.date.formatted(date: .long, time: .shortened)))</p><hr>" + (p.html ?? HTMLText.fromPlain(p.text ?? ""))
        MessagePrinter.shared.print(MessageHTML.document(copy, allowRemote: allowRemote, fontSize: 12, dark: false))
    }
}

struct SourceView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss
    let message: MessageSummary
    @State private var text = "Cargando…"
    var body: some View {
        NavigationStack {
            ScrollView([.vertical, .horizontal]) { Text(text).font(.system(.callout, design: .monospaced)).textSelection(.enabled).padding().frame(maxWidth: .infinity, alignment: .leading) }
                .navigationTitle("Código fuente")
                .toolbar { ToolbarItem(placement: .confirmationAction) { Button("Cerrar") { dismiss() } } }
        }
        .frame(width: 760, height: 560)
        .task { if let d = try? await model.service.body(of: message) { text = String(decoding: d.prefix(400_000), as: UTF8.self) } }
    }
}

struct AttachmentBar: View {
    @Environment(AppModel.self) private var model
    let attachments: [MessageAttachment]
    @State private var preview: URL?
    @State private var urls: [Int: URL] = [:]

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text(attachments.count == 1 ? "1 adjunto" : "\(attachments.count) adjuntos").font(.callout).foregroundStyle(.secondary)
                Button(attachments.count == 1 ? "Guardar…" : "Guardar todos…") { save(attachments) }.buttonStyle(.link).font(.callout)
            }
            FlowLayout(spacing: 8) {
                ForEach(attachments) { a in
                    Button { preview = file(a) } label: {
                        HStack(spacing: 8) {
                            Image(nsImage: NSWorkspace.shared.icon(for: .init(filenameExtension: (a.filename as NSString).pathExtension) ?? .data)).resizable().frame(width: 28, height: 28)
                            VStack(alignment: .leading, spacing: 1) {
                                Text(a.filename).lineLimit(1).truncationMode(.middle)
                                Text(a.data.count.formatted(.byteCount(style: .file))).font(.caption).foregroundStyle(.secondary)
                            }.frame(maxWidth: 170, alignment: .leading)
                        }
                        .padding(8).background(.background, in: .rect(cornerRadius: 8)).overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(.separator))
                    }
                    .buttonStyle(PressableStyle()).help("Vista rápida")
                    .onDrag { file(a).flatMap { NSItemProvider(contentsOf: $0) } ?? NSItemProvider() }
                    .contextMenu {
                        Button("Vista rápida") { preview = file(a) }
                        Button("Guardar…") { save([a]) }
                    }
                }
            }
        }
        .quickLookPreview($preview, in: attachments.compactMap { urls[$0.id] })
    }

    private func file(_ a: MessageAttachment) -> URL? {
        if let u = urls[a.id] { return u }
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("adjuntos/\(UUID().uuidString)")
        let u = dir.appendingPathComponent(a.filename)
        do {
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            try a.data.write(to: u)
            urls[a.id] = u
            return u
        } catch { model.errorMessage = error.localizedDescription; return nil }
    }

    private func save(_ list: [MessageAttachment]) {
        do {
            if list.count == 1 {
                let p = NSSavePanel(); p.nameFieldStringValue = list[0].filename
                if p.runModal() == .OK, let u = p.url { try list[0].data.write(to: u) }
                return
            }
            let p = NSOpenPanel(); p.canChooseDirectories = true; p.canChooseFiles = false; p.canCreateDirectories = true; p.prompt = "Guardar aquí"
            guard p.runModal() == .OK, let dir = p.url else { return }
            for a in list {
                var u = dir.appendingPathComponent(a.filename), n = 2
                while FileManager.default.fileExists(atPath: u.path) { // nunca se sobrescribe
                    let base = (a.filename as NSString).deletingPathExtension, ext = (a.filename as NSString).pathExtension
                    u = dir.appendingPathComponent("\(base) \(n)" + (ext.isEmpty ? "" : ".\(ext)")); n += 1
                }
                try a.data.write(to: u)
            }
        } catch { model.errorMessage = error.localizedDescription }
    }
}

struct FlowLayout: Layout {
    var spacing: CGFloat = 8
    private func arrange(_ width: CGFloat, _ subviews: Subviews) -> ([CGPoint], CGSize) {
        var points: [CGPoint] = [], x: CGFloat = 0, y: CGFloat = 0, row: CGFloat = 0, maxX: CGFloat = 0
        for s in subviews {
            let size = s.sizeThatFits(.unspecified)
            if x > 0, x + size.width > width { x = 0; y += row + spacing; row = 0 }
            points.append(CGPoint(x: x, y: y))
            x += size.width + spacing; row = max(row, size.height); maxX = max(maxX, x - spacing)
        }
        return (points, CGSize(width: maxX, height: y + row))
    }
    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize { arrange(proposal.width ?? .infinity, subviews).1 }
    func placeSubviews(in b: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        for (s, p) in zip(subviews, arrange(b.width, subviews).0) { s.place(at: CGPoint(x: b.minX + p.x, y: b.minY + p.y), proposal: .unspecified) }
    }
}
