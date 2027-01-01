import Foundation
import Testing
@testable import MailCore

func temporaryDirectory() -> URL {
    let u = FileManager.default.temporaryDirectory.appendingPathComponent("mailto-\(UUID().uuidString)")
    try? FileManager.default.createDirectory(at: u, withIntermediateDirectories: true)
    return u
}
func sampleAccount(_ id: String = "a") -> Account {
    Account(id: id, label: "Prueba", displayName: "Yo", email: "yo@ejemplo.es", providerID: "other", auth: .password,
            imap: ServerConfig(host: "x", port: 993, security: .tls), smtp: ServerConfig(host: "x", port: 465, security: .tls))
}
func sampleMessage(_ uid: UInt32, _ subject: String, from: String = "ana@ejemplo.es", name: String = "Ana", daysAgo: Double = 0,
                   id: String? = nil, refs: [String] = [], flags: MessageFlags = [], size: Int = 1000, unsub: String = "", attach: Bool = false) -> FetchedMessage {
    FetchedMessage(uid: uid, flags: flags, date: Date().addingTimeInterval(-daysAgo * 86400 - Double(uid)), size: size, subject: subject,
                   from: MailAddress(name: name, email: from), to: [MailAddress(email: "yo@ejemplo.es")], cc: [],
                   messageID: id ?? "m\(uid)@x", references: refs, listUnsubscribe: unsub, hasAttachments: attach)
}

@Suite struct StoreTests {
    func make() async throws -> (MailStore, Folder, Folder) {
        let s = try MailStore(directory: temporaryDirectory())
        try await s.save(account: sampleAccount())
        try await s.syncFolderList(accountID: "a", remote: [
            RemoteFolder(path: "INBOX", name: "INBOX", delimiter: "/", role: .inbox, selectable: true),
            RemoteFolder(path: "Papelera", name: "Papelera", delimiter: "/", role: .trash, selectable: true),
        ])
        return (s, try #require(try await s.folder(accountID: "a", role: .inbox)), try #require(try await s.folder(accountID: "a", role: .trash)))
    }

    @Test func conversaciones() async throws {
        let (s, inbox, _) = try await make()
        // La respuesta llega antes que el original; un tercero une ambos hilos.
        try await s.insert([sampleMessage(3, "Re: Obra", id: "c", refs: ["b"])], folder: inbox)
        try await s.insert([sampleMessage(1, "Obra", daysAgo: 2, id: "a1"), sampleMessage(9, "Otro", id: "z")], folder: inbox)
        try await s.insert([sampleMessage(2, "Re: Obra", daysAgo: 1, id: "b", refs: ["a1"])], folder: inbox)
        var q = MessageQuery(scope: .folder(inbox.id))
        var list = try await s.messages(q)
        #expect(list.count == 2)
        let obra = try #require(list.first { $0.subject.contains("Obra") })
        #expect(obra.threadCount == 3 && obra.uid == 3)
        #expect(try await s.thread(of: obra.id).map(\.uid) == [1, 2, 3])
        q.threaded = false
        list = try await s.messages(q)
        #expect(list.count == 4)
    }

    @Test func ordenDeBuzones() async throws {
        // Ocupa el sitio del otro, hacia arriba y hacia abajo.
        #expect(["a", "b", "c"].moving("c", to: "a") == ["c", "a", "b"])
        #expect(["a", "b", "c"].moving("a", to: "c") == ["b", "c", "a"])
        #expect(["a", "b", "c"].moving("a", to: "b") == ["b", "a", "c"])
        #expect(["a", "b"].moving("a", to: "a") == ["a", "b"])
        #expect(["a", "b"].moving("x", to: "a") == ["a", "b"])
    }

    @Test func ordenacion() async throws {
        let (s, inbox, _) = try await make()
        try await s.insert([
            sampleMessage(1, "Re: Zeta", from: "b@x.es", name: "Óscar", daysAgo: 0, flags: .seen, size: 10),
            sampleMessage(2, "alfa", from: "c@x.es", name: "ana", daysAgo: 1, flags: [.seen, .flagged], size: 3000),
            sampleMessage(3, "Fwd: Beta", from: "d@x.es", name: "Pepe", daysAgo: 2, size: 200, attach: true),
        ], folder: inbox)
        func order(_ k: SortKey, _ asc: Bool? = nil, unreadFirst: Bool = false) async throws -> [UInt32] {
            var q = MessageQuery(scope: .role(.inbox)); q.sort = k; q.ascending = asc ?? k.defaultAscending; q.unreadFirst = unreadFirst
            return try await s.messages(q).map(\.uid)
        }
        #expect(try await order(.date) == [1, 2, 3])
        #expect(try await order(.date, true) == [3, 2, 1])
        #expect(try await order(.sender) == [2, 1, 3])   // ana, Óscar, Pepe
        #expect(try await order(.subject) == [2, 3, 1])  // alfa, beta, zeta: sin contar Re:/Fwd:
        #expect(try await order(.size) == [2, 3, 1])
        #expect(try await order(.unread) == [3, 1, 2])
        #expect(try await order(.flagged) == [2, 1, 3])
        #expect(try await order(.attachments) == [3, 1, 2])
        #expect(try await order(.date, unreadFirst: true) == [3, 1, 2])
        let id = try #require(try await s.messages(MessageQuery(scope: .role(.inbox))).last?.id)
        try await s.setPinned([id], true)
        #expect(try await order(.date).first == 3)
    }

    @Test func busqueda() async throws {
        let (s, inbox, _) = try await make()
        let ids = try await s.insert([sampleMessage(1, "Facturación de marzo", attach: true), sampleMessage(2, "Comida", from: "luis@x.es", name: "Luis")], folder: inbox)
        try await s.saveBody(id: ids[1], raw: Data("Subject: Comida\r\n\r\nQuedamos en el restaurante Botín".utf8))
        func find(_ t: String) async throws -> [UInt32] { var q = MessageQuery(scope: .everything); q.search = t; return try await s.messages(q).map(\.uid) }
        #expect(try await find("facturacion") == [1])
        #expect(try await find("botin") == [2])
        #expect(try await find("de:luis comida") == [2])
        #expect(try await find("asunto:factu") == [1])
        #expect(try await find("de:luis asunto:marzo") == [])
        #expect(try await find("tiene:adjunto") == [1])
        #expect(try await find("despues:2099-01-01") == [])
        #expect(try await find("\"; DROP TABLE messages; --") == [])
        #expect(try await find("* ( AND") .isEmpty)
    }

    @Test func deshacerYCola() async throws {
        let (s, inbox, trash) = try await make()
        let ids = try await s.insert([sampleMessage(1, "a"), sampleMessage(2, "b")], folder: inbox)
        let ops = try await s.move([ids[0]], to: trash.path, undoWindow: 100)
        #expect(try await s.messages(MessageQuery(scope: .folder(inbox.id))).count == 1)
        #expect(try await s.pending(accountID: "a").isEmpty) // aún en plazo
        try await s.undo(ops)
        #expect(try await s.messages(MessageQuery(scope: .folder(inbox.id))).count == 2)
        let again = try await s.move([ids[0]], to: trash.path, undoWindow: 0)
        let item = try #require(try await s.pending(accountID: "a").first)
        #expect(try await s.begin(item))
        try await s.undo(again) // ya en curso: no puede deshacerse
        #expect(try await s.messages(MessageQuery(scope: .folder(inbox.id))).count == 1)
        try await s.reject(item)
        #expect(try await s.messages(MessageQuery(scope: .folder(inbox.id))).count == 2)
    }

    @Test func conciliacionRespetaCambiosLocales() async throws {
        let (s, inbox, _) = try await make()
        let ids = try await s.insert([sampleMessage(1, "a"), sampleMessage(2, "b"), sampleMessage(3, "c")], folder: inbox)
        try await s.setFlags([ids[0]], add: true, flags: .seen)
        try await s.reconcile(folderID: inbox.id, server: [1: [], 2: .flagged])
        #expect(try await s.message(id: ids[0])?.flags == .seen)
        #expect(try await s.message(id: ids[1])?.flags == .flagged)
        #expect(try await s.message(id: ids[2]) == nil)
    }

    @Test func condiciones() async throws {
        let (s, inbox, _) = try await make()
        let ids = try await s.insert([sampleMessage(1, "Oferta 50%", unsub: "<https://x>"), sampleMessage(2, "Acta", size: 5_000_000), sampleMessage(3, "Vieja", daysAgo: 40)], folder: inbox)
        func hits(_ c: [Condition], all: Bool = true) async throws -> [Int64] {
            var r = MailRule(); r.conditions = c; r.matchAll = all
            return try await s.matching(r, among: ids).sorted()
        }
        #expect(try await hits([Condition(field: .subject, op: .contains, value: "50%")]) == [ids[0]])
        #expect(try await hits([Condition(field: .subject, op: .contains, value: "%")]) == [ids[0]])
        #expect(try await hits([Condition(field: .newsletter, isTrue: false)]) == [ids[1], ids[2]])
        #expect(try await hits([Condition(field: .largerThanMB, value: "2")]) == [ids[1]])
        #expect(try await hits([Condition(field: .olderThanDays, value: "30"), Condition(field: .subject, op: .equals, value: "acta")], all: false) == [ids[1], ids[2]])
        #expect(try await hits([Condition(field: .subject, value: "")]) == []) // una regla vacía no puede afectar a todo
        #expect(try await hits([Condition(field: .from, op: .notContains, value: "ana")]) == [])
    }

    @Test func envioUnaSolaVez() async throws {
        let dir = temporaryDirectory()
        var s: MailStore? = try MailStore(directory: dir)
        try await s!.save(account: sampleAccount())
        var d = Draft(accountID: "a", fromAddress: "yo@ejemplo.es"); d.to = [MailAddress(email: "x@y.z")]
        try await s!.queue(d, at: Date().addingTimeInterval(60))
        #expect(try await s!.claimDue() == nil)
        #expect(try await s!.cancelSend(id: d.id) != nil)
        try await s!.queue(d, at: Date())
        #expect(try await s!.claimDue()?.id == d.id)
        #expect(try await s!.claimDue() == nil)
        #expect(try await s!.cancelSend(id: d.id) == nil)
        s = nil
        let reopened = try MailStore(directory: dir) // cierre a mitad del envío
        #expect(try await reopened.outbox().first?.state == .failed)
    }

    @Test func respuestas() async throws {
        let (s, inbox, _) = try await make()
        var m = sampleMessage(1, "Obra", id: "o@x"); m.cc = [MailAddress(email: "luis@x.es"), MailAddress(email: "YO@ejemplo.es")]
        let id = try await s.insert([m], folder: inbox)[0]
        let sum = try #require(try await s.message(id: id))
        let p = ParsedMessage(raw: Data("From: ana@ejemplo.es\r\nReply-To: soporte@ejemplo.es\r\nReferences: <r1@x>\r\n\r\nHola <b>".utf8))
        let r = ComposeFactory.response(.replyAll, to: sum, parsed: p, account: sampleAccount())
        #expect(r.to.map(\.email) == ["soporte@ejemplo.es"])
        #expect(r.cc.map(\.email) == ["luis@x.es"])
        #expect(r.subject == "Re: Obra" && r.inReplyTo == "o@x" && r.references == ["r1@x", "o@x"])
        #expect(r.quotedHTML.contains("Hola &lt;b&gt;"))
        let mt = try #require(ComposeFactory.mailto(URL(string: "mailto:a@b.c?cc=d@e.f&subject=Hola%20t%C3%BA&body=L%C3%ADnea&attach=/etc/passwd")!, account: sampleAccount()))
        #expect(mt.to.first?.email == "a@b.c" && mt.cc.first?.email == "d@e.f" && mt.subject == "Hola tú" && mt.attachments.isEmpty)
    }

    @Test func borradorConCita() async throws {
        let (s, inbox, _) = try await make()
        let id = try await s.insert([sampleMessage(1, "Obra", id: "o@x")], folder: inbox)[0]
        let sum = try #require(try await s.message(id: id))
        let original = ParsedMessage(raw: Data("From: ana@ejemplo.es\r\nContent-Type: text/html\r\n\r\n<html><body><div><div>Hola</div></div></body></html>".utf8))
        var d = ComposeFactory.response(.reply, to: sum, parsed: original, account: sampleAccount())
        d.bodyHTML = "<p>Mi respuesta</p>"; d.bcc = [MailAddress(email: "oculto@ejemplo.es")]
        // Guardar y reabrir dos veces: ni la cita crece ni se mezcla con lo escrito.
        for _ in 0..<2 {
            let raw = MIMEBuilder.build(d, displayName: "Yo", messageID: "d@x", includeBcc: true)
            let again = ComposeFactory.edit(sum, parsed: ParsedMessage(raw: raw), account: sampleAccount())
            #expect(again.bodyHTML == d.bodyHTML)
            #expect(again.quotedHTML == d.quotedHTML)
            #expect(again.bcc == d.bcc && again.inReplyTo == "o@x" && again.references == d.references)
            d = again
        }
    }

    private static let logo = Data([0x89, 0x50, 0x4E, 0x47, 1, 2, 3])
    private static var firma: MailSignature {
        let src = "data:image/png;base64,\(logo.base64EncodedString())"
        return MailSignature(name: "Obra", html: "<table><tr><td><img src=\"\(src)\" width=\"80\"></td><td><div>Ana</div><img src=\"\(src)\"></td></tr></table>")
    }

    @Test func firmaConImagenes() throws {
        var d = ComposeFactory.new(account: sampleAccount(), signature: Self.firma)
        // La misma imagen dos veces viaja una sola.
        #expect(d.attachments.count == 1 && d.attachments[0].data == Self.logo && d.signatureID != nil)
        #expect(d.signatureHTML?.contains("data:") == false)
        d.bodyHTML = "<div>Hola</div>"
        d.attachments.append(DraftAttachment(filename: "plano.pdf", mimeType: "application/pdf", data: Data([1])))
        let sent = ParsedMessage(raw: MIMEBuilder.build(d, displayName: "Yo", messageID: "f@x"))
        #expect(sent.attachments.filter(\.isInline).count == 1 && sent.visibleAttachments.map(\.filename) == ["plano.pdf"])
        #expect(sent.html?.contains("width=\"80\"") == true)
        // Cambiarla o quitarla retira su imagen y no toca los adjuntos.
        d.setSignature(MailSignature(name: "Corta", html: "<div>Ana</div>"))
        #expect(d.attachments.map(\.filename) == ["plano.pdf"] && d.signatureHTML == "<div>Ana</div>")
        d.setSignature(nil)
        #expect(d.signatureHTML == nil && d.signatureID == nil && d.attachments.count == 1)
    }

    @Test func borradorConFirma() async throws {
        let (s, inbox, _) = try await make()
        let id = try await s.insert([sampleMessage(1, "Obra", id: "o@x")], folder: inbox)[0]
        let sum = try #require(try await s.message(id: id))
        let original = ParsedMessage(raw: Data("From: ana@ejemplo.es\r\nContent-Type: text/html\r\n\r\n<div id=\"mailto-firma\">Firma ajena</div>".utf8))
        var d = ComposeFactory.response(.reply, to: sum, parsed: original, account: sampleAccount(), signature: Self.firma)
        d.bodyHTML = "<div>Vale</div>"
        for _ in 0..<2 {
            let again = ComposeFactory.edit(sum, parsed: ParsedMessage(raw: MIMEBuilder.build(d, displayName: "Yo", messageID: "d@x")), account: sampleAccount())
            #expect(again.bodyHTML == d.bodyHTML && again.signatureHTML == d.signatureHTML && again.quotedHTML == d.quotedHTML)
            #expect(again.attachments.map(\.id) == d.attachments.map(\.id))
            d = again
        }
        // Con texto detrás de la firma (escrito en otro programa) no se separa: nada se pierde.
        d.quotedHTML = ""; d.signatureHTML = nil
        d.bodyHTML = "<div>Hola</div><div id=\"mailto-firma\"><div>Ana</div></div><div>P. D.: gracias</div>"
        let mixed = ComposeFactory.edit(sum, parsed: ParsedMessage(raw: MIMEBuilder.build(d, displayName: "Yo", messageID: "d@x")), account: sampleAccount())
        #expect(mixed.signatureHTML == nil && mixed.bodyHTML == d.bodyHTML)
    }

    @Test func firmasPorCuenta() async throws {
        var a = sampleAccount(); a.signature = "<b>Ana</b>"; a.signatureOnReplies = false
        var b = a; b.id = "otra"; b.signatureOnReplies = true
        var book = SignatureBook(migrating: [a, b])
        #expect(book.items.count == 1 && book.signature(for: a.id, isReply: false)?.html == "<b>Ana</b>")
        #expect(book.signature(for: a.id, isReply: true) == nil && book.signature(for: b.id, isReply: true) != nil)
        let (s, _, _) = try await make()
        try await s.setValue(book, for: "signatures")
        #expect(await s.value(SignatureBook.self, for: "signatures") == book)
        book.remove(book.items[0].id)
        #expect(book.items.isEmpty && book.forNew.isEmpty && book.forReplies.isEmpty)
        // Los borradores guardados antes de existir las firmas se siguen leyendo.
        var old = try JSONSerialization.jsonObject(with: JSONEncoder().encode(Draft(accountID: "x", fromAddress: "a@b.c"))) as! [String: Any]
        old["signatureHTML"] = nil; old["signatureID"] = nil
        #expect(try JSONDecoder().decode(Draft.self, from: JSONSerialization.data(withJSONObject: old)).accountID == "x")
        #expect(SignatureEditorPage.html().contains("window.firma"))
    }
}

@Suite struct MoveHistoryTests {
    @Test func sugiereDesdeLaSegundaVez() {
        var h = MoveHistory(); let now = Date()
        h.record("a/Obras", at: now)
        #expect(h.suggestions(now: now) { _ in true }.isEmpty)
        h.record("a/Obras", at: now)
        h.record("a/Sur", at: now.addingTimeInterval(1)); h.record("a/Sur", at: now.addingTimeInterval(2))
        #expect(h.suggestions(now: now) { _ in true } == ["a/Sur", "a/Obras"])
        #expect(h.suggestions(now: now) { $0 != "a/Sur" } == ["a/Obras"])
        h.takeBack("a/Sur")
        #expect(h.suggestions(now: now) { _ in true } == ["a/Obras"])
    }
    @Test func olvidaLasCostumbresAntiguas() {
        var h = MoveHistory(); let now = Date()
        h.record("a/x", at: now.addingTimeInterval(-60 * 86400)); h.record("a/x", at: now.addingTimeInterval(-50 * 86400))
        #expect(h.suggestions(now: now) { _ in true }.isEmpty)
        h.record("a/x", at: now)
        #expect(h.entries.first?.times == 1)
    }
    @Test func cambioDeNombre() {
        #expect(FolderKey.renamed("a/Clientes/Norte", from: "a/Clientes", to: "a/Obras", delimiter: "/") == "a/Obras/Norte")
        #expect(FolderKey.renamed("a/Clientes2", from: "a/Clientes", to: "a/Obras", delimiter: "/") == "a/Clientes2")
        #expect(FolderKey.renamed("a/Clientes", from: "a/Clientes", to: "a/Obras", delimiter: "") == "a/Obras")
    }
}

@Suite struct AgendaTests {
    @Test func vCardDeVariasVersiones() throws {
        let text = "BEGIN:VCARD\r\nVERSION:3.0\r\nN:García López;José Manuel;;;\r\nFN:José Manuel García López\r\nORG:Obras\\, S.L.;Taller\r\nitem1.EMAIL;type=INTERNET;type=pref:jm@ejemplo.es\r\nitem1.X-ABLabel:Trabajo\r\nTEL;type=CELL:+34 600 11 22 33\r\nNOTE:Línea uno\\nlínea\r\n  dos\r\nBDAY:1980-05-01\r\nEND:VCARD\r\n"
            + "BEGIN:VCARD\nVERSION:2.1\nN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:Mu=C3=B1oz;Bego=C3=\n=B1a;;;\nEMAIL;INTERNET:bego@ejemplo.org\nEND:VCARD\n"
            + "BEGIN:VCARD\nVERSION:4.0\nFN:Taller Rueda\nEMAIL:citas@ejemplo.biz\nTEL;VALUE=uri:tel:+34-981-000-111\nPHOTO:data:image/png;base64,AAAA\nEND:VCARD\n"
        let c = Agenda.parse(Data(text.utf8))
        #expect(c.count == 3)
        #expect(c[0].given == "José Manuel" && c[0].family == "García López" && c[0].company == "Obras, S.L., Taller")
        #expect(c[0].emails == ["jm@ejemplo.es"] && c[0].notes == "Línea uno\nlínea dos" && c[0].extra == ["BDAY:1980-05-01"])
        #expect(c[1].fullName == "Begoña Muñoz")
        #expect(c[2].given == "Taller Rueda" && c[2].phones == ["+34-981-000-111"] && c[2].extra.isEmpty)
        // Ida y vuelta, con líneas largas y acentos.
        var long = c[0]; long.notes = String(repeating: "ñandú; coma, ", count: 30).trimmingCharacters(in: .whitespaces)
        let out = VCard.write([long, c[1]])
        #expect(out.components(separatedBy: "\r\n").allSatisfy { $0.utf8.count <= 75 })
        let back = VCard.parse(out)
        #expect(back[0].notes == long.notes && back[0].extra == long.extra && back[0].company == long.company && back[1].fullName == "Begoña Muñoz")
    }
    @Test func csvDeGoogleOutlookYExcel() {
        let google = "First Name,Last Name,Organization Name,E-mail 1 - Label,E-mail 1 - Value,Phone 1 - Label,Phone 1 - Value\nAna,Ruiz,\"Estudio \"\"A\"\"\",* ,ana@ejemplo.es ::: ana2@ejemplo.es,Mobile,600111222\n"
        let g = ContactCSV.parse(google)
        #expect(g.count == 1 && g[0].emails == ["ana@ejemplo.es", "ana2@ejemplo.es"] && g[0].company == "Estudio \"A\"" && g[0].phones == ["600111222"])
        let excel = "Nombre;Correo electrónico;Teléfono\r\nÓscar Vidal;oscar@ejemplo.net;981 1\r\n;;\r\n"
        let e = Agenda.parse(excel.data(using: .windowsCP1252)!)
        #expect(e.count == 1 && e[0].given == "Óscar Vidal" && e[0].emails == ["oscar@ejemplo.net"])
        #expect(ContactCSV.parse("Marta,marta@ejemplo.org\nLucía,lucia@ejemplo.com\n").map(\.given) == ["Marta", "Lucía"])
        #expect(ContactCSV.parse("a,b\n1,2").isEmpty)
        var c = ContactCard(given: "Ana", family: "Ruiz, hija", emails: ["1@x.es", "2@x.es", "3@x.es", "4@x.es"]); c.notes = "dos\nlíneas"
        let back = ContactCSV.parse(ContactCSV.write([c]))
        #expect(back.count == 1 && back[0].family == c.family && back[0].emails == c.emails && back[0].notes == c.notes)
    }
    @Test func importarNoDuplica() async throws {
        let s = try MailStore(directory: temporaryDirectory())
        var ana = ContactCard(given: "Ana", family: "Ruiz", emails: ["ana@ejemplo.es"]); ana.notes = "mía"
        try await s.save(cards: [ana, ContactCard(given: "Pepe")])
        var again = ContactCard(given: "Anita", emails: ["ANA@ejemplo.es", "ana2@ejemplo.es"]); again.notes = "otra"; again.phones = ["600 111 222"]
        let r = Agenda.merge([again, ContactCard(given: "Pepe"), ContactCard(given: "Nuevo", emails: ["n@x.es"]), ContactCard(emails: ["n@x.es"]), ContactCard()], into: try await s.agenda())
        #expect(r.summary == ImportSummary(added: 1, updated: 1, unchanged: 2))
        try await s.save(cards: r.changed)
        let now = try await s.agenda()
        #expect(now.count == 3)
        let a = try #require(now.first { $0.id == ana.id })
        #expect(a.given == "Ana" && a.notes == "mía" && a.emails == ["ana@ejemplo.es", "ana2@ejemplo.es"] && a.phones == ["600 111 222"])
        #expect(a.matches("ruiz 600") && !a.matches("ruiz 700"))
        try await s.delete(cards: [ana.id])
        #expect(try await s.agenda().count == 2)
    }
}
