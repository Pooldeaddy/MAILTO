import Foundation
import Testing
@testable import MailCore

/// Contra un servidor real en local (pymap + aiosmtpd). Se activan con MAILTO_TEST_SERVER=<carpeta de salida SMTP>.
private let smtpOut = ProcessInfo.processInfo.environment["MAILTO_TEST_SERVER"]

private func liveAccount(_ id: String = UUID().uuidString, trust: Bool = true) -> Account {
    var a = Account(id: id, label: "Local", displayName: "José Prueba", email: "demouser@localhost.test", providerID: "other", auth: .password,
                    imap: ServerConfig(host: "localhost", port: 11143, security: .startTLS, username: "demouser"),
                    smtp: ServerConfig(host: "localhost", port: 11587, security: .startTLS, username: "demouser"))
    a.allowInvalidCertificate = trust
    return a
}

func eventually(_ seconds: Double = 15, _ what: String, _ check: () async throws -> Bool) async throws {
    let end = Date().addingTimeInterval(seconds)
    while Date() < end { if try await check() { return }; try await Task.sleep(for: .milliseconds(150)) }
    Issue.record("no se cumplió: \(what)")
}

@Suite(.serialized, .enabled(if: smtpOut != nil)) struct IntegrationTests {
    @Test func certificadoNoFiableSeRechaza() async throws {
        let c = IMAPClient(account: liveAccount(trust: false))
        await #expect(throws: MailError.self) { try await c.connect(user: "demouser", credential: .password("demopass")) }
        c.close()
    }

    @Test func contrasenaIncorrecta() async throws {
        let c = IMAPClient(account: liveAccount())
        do { try await c.connect(user: "demouser", credential: .password("mala")); Issue.record("debía fallar") }
        catch MailError.authentication { } catch { Issue.record("\(error)") }
        c.close()
    }

    @Test func cicloCompleto() async throws {
        let account = liveAccount()
        let secrets = MemorySecrets()
        let service = try MailService(directory: temporaryDirectory(), secrets: secrets)
        try service.credentials.setPassword("demopass", account: account.id)
        try await service.verify(account)
        try await service.save(account)
        try await service.start()
        let store = service.store

        let side = IMAPClient(account: account)
        try await side.connect(user: "demouser", credential: .password("demopass"))

        try await eventually(20, "llegan las carpetas y el correo") { try await store.folder(accountID: account.id, role: .inbox)?.total ?? 0 > 0 }
        let inbox = try #require(try await store.folder(accountID: account.id, role: .inbox))

        // Aviso inmediato (IDLE) de un mensaje entregado por otro cliente
        try await Task.sleep(for: .seconds(3))
        let subject = "Aviso \(UUID().uuidString.prefix(6)) ñ"
        var d = Draft(accountID: "", fromAddress: "ana@ejemplo.es"); d.to = [MailAddress(email: account.email)]; d.subject = subject
        d.bodyHTML = "<p>Contenido único zarzuela</p>"
        d.attachments = [DraftAttachment(filename: "a.txt", mimeType: "text/plain", data: Data("hola".utf8))]
        try await side.append(MIMEBuilder.build(d, displayName: "Ana", messageID: "\(UUID().uuidString)@x"), to: "INBOX", flags: [])
        func find() async throws -> MessageSummary? { try await store.messages(MessageQuery(scope: .folder(inbox.id))).first { $0.subject == subject } }
        try await eventually(10, "IDLE trae el mensaje nuevo") { try await find() != nil }
        let m = try #require(try await find())
        #expect(m.isUnread && m.from.name == "Ana")
        let parsed = ParsedMessage(raw: try await service.body(of: m))
        #expect(parsed.visibleAttachments.first?.data == Data("hola".utf8))

        // Marcar como leído y destacar llega al servidor
        try await service.setFlags([m.id], add: true, [.seen, .flagged])
        try await eventually(10, "marcas en el servidor") {
            _ = try await side.select("INBOX")
            return try await side.fetchFlags("\(m.uid)")[m.uid]?.isSuperset(of: [.seen, .flagged]) ?? false
        }

        // Carpeta con acentos, mover y comprobar en el servidor
        let name = "Año \(Int.random(in: 1000...9999))"
        try await service.createFolder(named: name, accountID: account.id, parent: nil)
        let target = try #require(try await store.folders(accountID: account.id).first { $0.name == name })
        _ = try await service.move([m.id], to: target, undoWindow: 0)
        try await eventually(10, "mensaje movido") { try await store.messages(MessageQuery(scope: .folder(target.id))).contains { $0.subject == subject } }
        #expect(try await find() == nil)
        #expect(try await side.select(target.path).exists == 1)

        // Regla sobre correo entrante
        var rule = MailRule(); rule.conditions = [Condition(field: .subject, value: "boletin")]; rule.actions = [RuleAction(kind: .markRead), RuleAction(kind: .move, folderPath: target.path)]
        try await store.setValue([rule], for: "rules")
        d.subject = "Boletín semanal"
        try await side.append(MIMEBuilder.build(d, displayName: "Ana", messageID: "\(UUID().uuidString)@x"), to: "INBOX", flags: [])
        try await eventually(12, "la regla mueve el boletín") { try await store.messages(MessageQuery(scope: .folder(target.id))).contains { $0.subject == "Boletín semanal" && !$0.isUnread } }

        // Envío real con STARTTLS y autenticación
        var out = ComposeFactory.response(.reply, to: try #require(try await store.message(id: store.messages(MessageQuery(scope: .folder(target.id))).first { $0.subject == subject }!.id)), parsed: parsed, account: account)
        out.bodyHTML = "<p>Respuesta\n.\ncon punto</p>"; out.bcc = [MailAddress(email: "oculto@ejemplo.es")]
        try await service.send(out, at: Date())
        try await eventually(12, "la bandeja de salida se vacía") { try await store.outbox().isEmpty }
        let files = try FileManager.default.contentsOfDirectory(atPath: smtpOut!).sorted()
        let eml = try #require(files.last { $0.hasSuffix(".eml") }), base = String(eml.dropLast(4))
        let sent = ParsedMessage(raw: try Data(contentsOf: URL(fileURLWithPath: "\(smtpOut!)/\(eml)")))
        #expect(sent.headers.decoded("Subject") == "Re: " + subject)
        #expect(sent.html?.contains("\r\n.\r\n") == true)
        #expect(sent.headers["Bcc"] == nil)
        #expect(try String(contentsOfFile: "\(smtpOut!)/\(base).rcpt", encoding: .utf8).split(separator: "\n") == ["demouser@localhost.test", "ana@ejemplo.es", "oculto@ejemplo.es"])

        // Un destinatario rechazado deja el mensaje en la bandeja con su error
        out.id = UUID().uuidString; out.to = [MailAddress(email: "rechazado@ejemplo.es")]
        try await service.send(out, at: Date())
        try await eventually(12, "el envío rechazado queda como fallido") { try await store.outbox().first?.state == .failed }

        // Papelera y borrado definitivo
        #expect(try await service.searchServer("zarzuela", folderID: target.id) == 0)
        await side.logout()

        // Renombrar y borrar la carpeta que está abierta
        try await service.rename(target, to: name + " bis")
        let renamed = try #require(try await store.folders(accountID: account.id).first { $0.name == name + " bis" })
        _ = try await service.searchServer("zarzuela", folderID: renamed.id)
        try await service.delete(folder: renamed)
        #expect(try await store.folder(id: renamed.id) == nil)
        try await service.remove(accountID: account.id)
        #expect(try await store.folders(accountID: account.id).isEmpty)
    }

    @Test func almacenLocal() async throws {
        let account = liveAccount(), secrets = MemorySecrets()
        let service = try MailService(directory: temporaryDirectory(), secrets: secrets), store = service.store
        try service.credentials.setPassword("demopass", account: account.id)
        try await service.save(account)
        let side = IMAPClient(account: account)
        try await side.connect(user: "demouser", credential: .password("demopass"))
        let mid = "\(UUID().uuidString)@x", raw = rawMail("Para guardar", id: mid)
        try await side.append(raw, to: "INBOX", flags: .flagged, date: Date(timeIntervalSince1970: 1_772_445_600))
        try await service.refresh()
        func inServer() async throws -> [UInt32] { _ = try await side.select("INBOX", force: true); return try await side.search([.raw("HEADER"), .raw("Message-ID"), .string(mid)]) }
        func find() async throws -> MessageSummary? { try await store.messages(MessageQuery(scope: .everything)).first { $0.messageID == mid } }
        try await eventually(20, "llega") { try await find() != nil }
        let m = try #require(try await find()), f = try await store.createLocalFolder(named: "Guardado")
        #expect(try await inServer().count == 1)

        let r = try await service.stash([m.id], to: f, undoWindow: 0)
        #expect(r.saved == 1 && r.failure == nil)
        try await eventually(10, "sale del servidor") { try await inServer().isEmpty }
        let kept = try #require(try await find())
        #expect(kept.isLocal && kept.isFlagged)
        #expect(await store.body(id: kept.id) == raw)

        // Y de vuelta a la cuenta, con su fecha y sus marcas.
        let inbox = try #require(try await store.folder(accountID: account.id, role: .inbox))
        #expect(try await service.upload([kept.id], to: inbox) == 1)
        try await eventually(10, "vuelve") { try await find()?.isLocal == false }
        #expect(try await inServer().count == 1)
        #expect(try await find()?.isFlagged == true)
        #expect(try await store.ids(folderID: f.id).isEmpty)

        // Sin carpeta de borradores en el servidor, se crea.
        if let old = try await store.folder(accountID: account.id, role: .drafts) { try await service.delete(folder: old) }
        #expect(try await store.folder(accountID: account.id, role: .drafts) == nil)
        var draft = ComposeFactory.new(account: account); draft.subject = "A medias"
        try await service.saveDraft(draft)
        #expect(try await store.messages(MessageQuery(scope: .role(.drafts))).map(\.subject) == ["A medias"])
        #expect(try await store.localDrafts().isEmpty)
        await side.logout()
    }
}
