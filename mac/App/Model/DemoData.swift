import AppKit
import MailCore

/// Datos de ejemplo para `Mailto --demo`: base temporal, sin red.
enum DemoData {
    /// Con logotipo y tabla, como las de empresa.
    private static var signature: String {
        let logo = NSImage(size: NSSize(width: 64, height: 64), flipped: false) { r in
            NSColor(srgbRed: 0.18, green: 0.44, blue: 0.9, alpha: 1).setFill()
            NSBezierPath(roundedRect: r, xRadius: 12, yRadius: 12).fill()
            NSAttributedString(string: "EE", attributes: [.font: NSFont.systemFont(ofSize: 28, weight: .semibold), .foregroundColor: NSColor.white]).draw(at: NSPoint(x: 13, y: 15))
            return true
        }
        let png = logo.tiffRepresentation.flatMap { NSBitmapImageRep(data: $0) }?.representation(using: .png, properties: [:]) ?? Data()
        return """
        <table cellpadding="0" cellspacing="0" border="0"><tbody><tr><td valign="middle" style="padding:0px 14px 0px 0px;border-right:2px solid #2f6fe4"><img src="data:image/png;base64,\(png.base64EncodedString())" alt="Logotipo" width="64" height="64"></td>\
        <td valign="middle" style="padding:0px 0px 0px 14px;font-family:Arial,Helvetica,sans-serif;font-size:13px;color:#6e6e73"><div style="font-size:15px;color:#1d1d1f"><b>Alex Demo</b></div><div>Estudio Ejemplo</div><div><a href="https://ejemplo.es">ejemplo.es</a></div></td></tr></tbody></table>
        """
    }

    static func fillIfNeeded(_ model: AppModel) async {
        guard model.isDemo else { return }
        let store = model.store
        func account(_ id: String, _ label: String, _ email: String, _ color: String) -> Account {
            var a = Account(id: id, label: label, displayName: "Alex Demo", email: email, providerID: "other", auth: .password,
                            imap: ServerConfig(host: "demo.invalid", port: 993, security: .tls), smtp: ServerConfig(host: "demo.invalid", port: 465, security: .tls))
            a.colorHex = color
            a.signature = id == "trabajo" ? signature : "<div>Un abrazo,<br>Alex</div>"
            return a
        }
        do {
            let work = account("trabajo", "Trabajo", "alex@ejemplo.es", "#0A84FF"), home = account("personal", "Personal", "alex.demo@ejemplo.com", "#30A14E")
            for a in [work, home] {
                try await store.save(account: a)
                let list: [(String, String, FolderRole)] = [
                    ("INBOX", "INBOX", .inbox), ("Drafts", "Drafts", .drafts), ("Sent", "Sent", .sent), ("Archive", "Archive", .archive), ("Junk", "Junk", .junk), ("Trash", "Trash", .trash),
                    ("Clientes", "Clientes", .other), ("Clientes/Norte", "Norte", .other), ("Clientes/Sur", "Sur", .other), ("Facturas", "Facturas", .other),
                ]
                try await store.syncFolderList(accountID: a.id, remote: list.map { RemoteFolder(path: $0.0, name: $0.1, delimiter: "/", role: $0.2, selectable: true) })
            }
            var uid: UInt32 = 0
            func add(_ acc: Account, _ role: FolderRole, _ from: (String, String), _ subject: String, _ html: String, hours: Double, flags: MessageFlags = .seen,
                     id: String? = nil, refs: [String] = [], unsub: String = "", files: [DraftAttachment] = [], path: String? = nil) async throws {
                uid += 1
                let folder: Folder? = if let path { try await store.folder(accountID: acc.id, path: path) } else { try await store.folder(accountID: acc.id, role: role) }
                guard let folder else { return }
                let mid = id ?? "demo\(uid)@ejemplo.es", date = Date().addingTimeInterval(-hours * 3600)
                var d = Draft(accountID: acc.id, fromAddress: from.1)
                d.to = [MailAddress(name: role == .sent ? "Marta Ruiz" : "Alex Demo", email: role == .sent ? "marta@ejemplo.org" : acc.email)]
                d.subject = subject; d.bodyHTML = html; d.attachments = files; d.references = refs
                let raw = MIMEBuilder.build(d, displayName: from.0, messageID: mid, date: date)
                let ids = try await store.insert([FetchedMessage(uid: uid, flags: flags, date: date, size: raw.count, subject: subject, from: MailAddress(name: from.0, email: from.1),
                                                                 to: d.to, cc: [], messageID: mid, references: refs, listUnsubscribe: unsub, hasAttachments: !files.isEmpty)], folder: folder)
                if let i = ids.first { try await store.saveBody(id: i, raw: raw) }
            }
            let pdf = DraftAttachment(filename: "Presupuesto reforma v3.pdf", mimeType: "application/pdf", data: Data(count: 248_000))
            let xls = DraftAttachment(filename: "Mediciones.xlsx", mimeType: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", data: Data(count: 61_000))
            let marta = ("Marta Ruiz", "marta@ejemplo.org"), me = ("Alex Demo", "alex@ejemplo.es")
            try await add(work, .inbox, marta, "Presupuesto de la reforma", "<p>Hola, Alex:</p><p>¿Podemos cerrar el presupuesto esta semana? El cliente quiere empezar en enero.</p>", hours: 50, id: "p1@x")
            try await add(work, .sent, me, "Re: Presupuesto de la reforma", "<p>Hola, Marta:</p><p>Sí. Mañana te paso la versión con las mediciones corregidas.</p>", hours: 27, id: "p2@x", refs: ["p1@x"])
            try await add(work, .inbox, marta, "Re: Presupuesto de la reforma", "<p>Perfecto. Te adjunto la <b>versión 3</b> con los cambios que comentamos:</p><ul><li>Partida de carpintería actualizada</li><li>Plazo de entrega: 6 semanas</li><li>IVA desglosado</li></ul><p>Si te encaja, lo envío hoy mismo.</p><p>Un saludo,<br>Marta</p>", hours: 0.6, flags: [], id: "p3@x", refs: ["p1@x", "p2@x"], files: [pdf, xls])
            try await add(work, .inbox, ("Iván Solís", "ivan@ejemplo.net"), "Reunión de seguimiento, jueves a las 10:00", "<p>Buenos días:</p><p>Propongo revisar el estado de los tres proyectos abiertos. Orden del día:</p><ol><li>Avance de obra</li><li>Pagos pendientes</li><li>Calendario de enero</li></ol>", hours: 2.2, flags: .flagged)
            try await add(home, .inbox, ("Lucía Campos", "lucia@ejemplo.com"), "Cena del sábado", "<p>¡Hola! Al final somos ocho. ¿Reservo en el sitio de siempre a las 21:30?</p>", hours: 3.4, flags: [])
            try await add(work, .inbox, ("Semanario Diseño", "boletin@ejemplo.info"), "Diez ideas para espacios pequeños", "<table bgcolor=\"#f4f1ea\" width=\"100%\" cellpadding=\"24\"><tr><td><h1 style=\"font-family:Georgia\">Espacios pequeños</h1><p>Esta semana, diez soluciones para ganar luz y almacenamiento.</p><img src=\"https://ejemplo.info/cabecera.jpg\" width=\"400\"><p><a href=\"https://ejemplo.info\">Leer el número completo</a></p></td></tr></table>", hours: 5, flags: [], unsub: "<https://ejemplo.info/baja>")
            try await add(work, .inbox, ("Administración", "facturas@ejemplo.org"), "Factura 2026-1184", "<p>Adjuntamos la factura correspondiente al mes de diciembre.</p><p>Vencimiento: 15 de enero.</p>", hours: 25, flags: [], files: [DraftAttachment(filename: "Factura 2026-1184.pdf", mimeType: "application/pdf", data: Data(count: 92_000))])
            try await add(home, .inbox, ("Biblioteca Municipal", "avisos@ejemplo.gal"), "Tu préstamo vence en 3 días", "<p>Puedes renovarlo desde la web o en el mostrador.</p>", hours: 29)
            try await add(work, .inbox, ("Óscar Vidal", "oscar@ejemplo.net"), "Fotos de la obra", "<p>Van las fotos de esta mañana. La fachada norte ya está rematada.</p>", hours: 52, flags: [.seen, .answered])
            try await add(home, .inbox, ("Taller Rueda", "citas@ejemplo.biz"), "Cita confirmada", "<p>Te esperamos el martes a las 9:15.</p>", hours: 76)
            for (i, t) in ["Acta de la última visita", "Muestras de pintura", "Cambio de horario", "Consulta sobre la garantía", "Planos revisados", "Pedido recibido", "Confirmación de asistencia", "Propuesta de colaboración"].enumerated() {
                let who = [("Nadia Ferrer", "nadia@ejemplo.org"), ("Ángel Prieto", "angel@ejemplo.net"), ("Proveedor Sur", "ventas@ejemplo.biz")][i % 3]
                try await add(i % 3 == 1 ? home : work, .inbox, who, t, "<p>Hola:</p><p>Te escribo por el asunto indicado. Quedo pendiente de tu respuesta.</p><p>Gracias.</p>", hours: 100 + Double(i * i) * 26)
            }
            try await add(work, .other, ("Constructora Norte", "obra@ejemplo.org"), "Contrato firmado", "<p>Recibido y archivado.</p>", hours: 200, path: "Clientes/Norte")
            if let first = try await store.messages(MessageQuery(scope: .role(.inbox))).first(where: { $0.subject.contains("Reunión") }) { try await store.setPinned([first.id], true) }
            var s = SmartMailbox(); s.name = "Facturas"; s.symbol = "eurosign.circle"; s.conditions = [Condition(field: .subject, value: "factura")]
            try await store.setValue([s], for: "smart")
            try await store.save(cards: [
                ContactCard(given: "Marta", family: "Ruiz", emails: ["marta@ejemplo.org"]), ContactCard(given: "Iván", family: "Solís", emails: ["ivan@ejemplo.net"]),
                ContactCard(given: "Lucía", family: "Campos", emails: ["lucia@ejemplo.com"]), ContactCard(given: "Óscar", family: "Vidal", emails: ["oscar@ejemplo.net"]),
            ])
            model.prefs.favorites = ["trabajo/Clientes/Norte", "personal/Facturas"]
        } catch { model.errorMessage = error.localizedDescription }
    }
}
