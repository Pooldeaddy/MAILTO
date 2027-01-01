import Foundation
import Testing
@testable import MailCore

func rawMail(_ subject: String, id: String, body: String = "Hola", from: String = "ana@ejemplo.es") -> Data {
    Data("From: Ana <\(from)>\r\nTo: yo@ejemplo.es\r\nSubject: \(subject)\r\nMessage-ID: <\(id)>\r\nDate: Mon, 02 Mar 2026 10:00:00 +0000\r\n\r\n\(body)\r\n".utf8)
}

@Suite struct LocalStoreTests {
    func make(_ n: Int = 3) async throws -> (MailService, Folder, [Int64]) {
        let dir = temporaryDirectory()
        let service = try MailService(directory: dir, secrets: MemorySecrets(), offline: true), s = service.store
        try await s.save(account: sampleAccount())
        try await s.syncFolderList(accountID: "a", remote: [RemoteFolder(path: "INBOX", name: "INBOX", delimiter: "/", role: .inbox, selectable: true),
                                                           RemoteFolder(path: "Trash", name: "Trash", delimiter: "/", role: .trash, selectable: true)])
        let inbox = try #require(try await s.folder(accountID: "a", role: .inbox))
        let ids = try await s.insert((1...n).map { sampleMessage(UInt32($0), "Asunto \($0)", id: "m\($0)@x", flags: .flagged) }, folder: inbox)
        for (i, id) in ids.enumerated() { try await s.saveBody(id: id, raw: rawMail("Asunto \(i + 1)", id: "m\(i + 1)@x", body: "cuerpo\(i + 1)")) }
        return (service, inbox, ids)
    }

    @Test func noEsUnaCuentaVisible() async throws {
        let (service, _, _) = try await make()
        #expect(try await service.store.accounts().map(\.id) == ["a"])
        #expect(try await service.store.folders(accountID: "local").map(\.role) == [.trash])
        try await service.store.delete(accountID: "local")
        #expect(try await service.store.folders(accountID: "local").count == 1)
    }

    @Test func carpetas() async throws {
        let (service, _, _) = try await make()
        let s = service.store
        let a = try await s.createLocalFolder(named: "Clientes & más"), b = try await s.createLocalFolder(named: "2025", parent: a)
        #expect(a.name == "Clientes & más" && b.parentPath == a.path)
        await #expect(throws: MailError.self) { try await s.createLocalFolder(named: "2025", parent: a) }
        for bad in ["", "a/b", "#papelera"] { await #expect(throws: MailError.self) { try await s.createLocalFolder(named: bad) } }
        try await s.renameLocalFolder(a, to: "Antiguos")
        #expect(try await s.folder(id: b.id)?.path == "Antiguos/2025")
        #expect(try await s.localFolder(["Antiguos", "2025"]).id == b.id)
        #expect(try await s.localFolder(["Antiguos", "2024"]).name == "2024")
    }

    @Test func guardaEnteroYBorraDelServidorDespues() async throws {
        let (service, inbox, ids) = try await make()
        let s = service.store, f = try await s.createLocalFolder(named: "Archivo 2026")
        let r = try await service.stash(ids, to: f, undoWindow: 0)
        #expect(r.saved == 3 && r.failure == nil && r.ops.count == 1)
        let kept = try await s.messages(MessageQuery(scope: .folder(f.id)))
        #expect(kept.count == 3 && kept.allSatisfy { $0.isFlagged && $0.hasBody && $0.isLocal })
        let one = try #require(kept.first { $0.subject == "Asunto 2" })
        #expect(await s.body(id: one.id) == rawMail("Asunto 2", id: "m2@x", body: "cuerpo2"))
        #expect(try await s.messages(MessageQuery(scope: .folder(inbox.id))).isEmpty)
        // En el servidor es un borrado definitivo, con los UID correctos.
        let p = try #require(try await s.pending(accountID: "a").first)
        #expect(p.uids.sorted() == [1, 2, 3])
        guard case .stash(let copies) = p.op else { Issue.record("operación equivocada"); return }
        #expect(copies.sorted() == kept.map(\.id).sorted())
        #expect(try await s.begin(p)); try await s.finish(p)
        #expect(await s.body(id: one.id) != nil)
        // Se busca como el resto.
        var q = MessageQuery(scope: .everything); q.search = "cuerpo3"
        #expect(try await s.messages(q).map(\.subject) == ["Asunto 3"])
        // Los cambios de aquí no se envían a ningún sitio.
        try await service.setFlags([one.id], add: true, .seen)
        #expect(try await s.pending(accountID: "local").isEmpty)
        // Quitar la cuenta no toca el almacén.
        try await s.delete(accountID: "a")
        #expect(try await s.messages(MessageQuery(scope: .folder(f.id))).count == 3)
        #expect(await s.body(id: one.id) != nil)
    }

    @Test func deshacer() async throws {
        let (service, inbox, ids) = try await make()
        let s = service.store, f = try await s.createLocalFolder(named: "Local")
        let r = try await service.stash([ids[0]], to: f, undoWindow: 60)
        try await service.undo(r.ops)
        #expect(try await s.messages(MessageQuery(scope: .folder(f.id))).isEmpty)
        #expect(try await s.messages(MessageQuery(scope: .folder(inbox.id))).count == 3)
        #expect(await s.body(id: ids[0]) != nil)
        #expect(try await s.pending(accountID: "a", ignoringDelay: true).isEmpty)
        // Una vez empezado el borrado en el servidor, la copia es la única: ya no se deshace.
        let again = try await service.stash([ids[0]], to: f, undoWindow: 0)
        #expect(try await s.begin(try #require(try await s.pending(accountID: "a").first)))
        try await service.undo(again.ops)
        #expect(try await s.messages(MessageQuery(scope: .folder(f.id))).count == 1)
    }

    @Test func sinContenidoNoSeBorraNada() async throws {
        let (service, inbox, _) = try await make(1)
        let s = service.store, f = try await s.createLocalFolder(named: "Local")
        // Uno sin descargar y otro cuyo archivo no es el suyo.
        let more = try await s.insert([sampleMessage(8, "Sin bajar"), sampleMessage(9, "Cambiado", id: "nueve@x")], folder: inbox)
        try await s.saveBody(id: more[1], raw: rawMail("Otro", id: "ajeno@x"))
        let bad = try await service.stash([more[1]], to: f, undoWindow: 0)
        #expect(bad.saved == 0 && bad.failed == 1 && bad.failure != nil)
        let off = try await service.stash([more[0]], to: f, undoWindow: 0)
        #expect(off.saved == 0 && off.failure != nil)
        #expect(try await s.messages(MessageQuery(scope: .folder(inbox.id))).count == 3)
        #expect(try await s.pending(accountID: "a", ignoringDelay: true).isEmpty)
        #expect(try await s.messages(MessageQuery(scope: .folder(f.id))).isEmpty)
    }

    @Test func entreCarpetasYPapelera() async throws {
        let (service, _, ids) = try await make()
        let s = service.store, a = try await s.createLocalFolder(named: "A"), b = try await s.createLocalFolder(named: "B", parent: a)
        _ = try await service.stash(ids, to: a, undoWindow: 0)
        let mine = try await s.ids(folderID: a.id)
        let ops = try await service.move([mine[0]], to: b)
        #expect(try await s.ids(folderID: b.id) == [mine[0]])
        try await service.undo(ops)
        #expect(try await s.ids(folderID: a.id).count == 3)
        // Eliminar lleva a la papelera local; desde ella, es definitivo.
        _ = try await service.delete([mine[0]], undoWindow: 0)
        let trash = try #require(try await s.folder(accountID: "local", role: .trash))
        #expect(try await s.ids(folderID: trash.id) == [mine[0]])
        _ = try await service.delete([mine[0]], undoWindow: 0)
        try await eventually(5, "papelera vacía") { try await s.message(id: mine[0]) == nil }
        #expect(await s.body(id: mine[0]) == nil)
        // Borrar una carpeta no destruye su correo.
        _ = try await service.move([mine[1]], to: b)
        try await service.delete(folder: a)
        #expect(try await s.folders(accountID: "local").map(\.role) == [.trash])
        #expect(try await s.ids(folderID: trash.id).count == 2)
        await #expect(throws: MailError.self) { try await service.move([mine[1]], toRole: .archive) }
    }

    @Test func respuestaCOPYUID() {
        #expect(IMAPClient.copiedUIDs([nil, "COPYUID 38505 304,319:320 3956:3958"]) == [3956, 3957, 3958])
        #expect(IMAPClient.copiedUIDs(["UIDNEXT 4"]) == [])
        #expect(IMAPClient.internalDate(Date(timeIntervalSince1970: 0)) == "01-Jan-1970 00:00:00 +0000")
    }

    @Test func mboxIdaYVuelta() throws {
        let odd = Data("Subject: x\r\nMessage-ID: <q@x>\r\n\r\nHola\r\n\r\nFrom aquí\r\n>From allá\r\n>>From más\r\n\r\n\r\n".utf8)
        let unix = Data("Subject: y\n\nsin salto final".utf8)
        let list: [(Data, MessageFlags)] = [(odd, .seen), (rawMail("A", id: "a@x"), [.flagged, .answered]), (unix, [])]
        let file = list.map { Mbox.entry($0.0, flags: $0.1, date: Date(timeIntervalSince1970: 0)) }.reduce(Data(), +)
        var back: [LocalMail] = []
        Mbox.read(file) { back.append($0) }
        #expect(back.count == 3)
        #expect(back[0].raw == odd && back[1].raw == list[1].0 && back[2].raw == unix + Data("\n".utf8))
        #expect(back.map(\.flags) == list.map(\.1))
        // Cortado en tramos sale lo mismo.
        var parts = 0
        for c in Mbox.chunks(file, size: 10) { Mbox.read(c) { _ in parts += 1 } }
        #expect(parts == 3)
        // De otro programa: sin marcas propias, conserva sus cabeceras y entra como leído.
        var other: [LocalMail] = []
        Mbox.read(Data("From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\nSubject: z\n\nhola\n\n".utf8)) { other.append($0) }
        #expect(other.first?.raw == Data("X-Mozilla-Status: 0001\nSubject: z\n\nhola\n".utf8) && other.first?.flags == .seen)
    }

    @Test func exportarEImportar() async throws {
        let (service, _, ids) = try await make()
        let s = service.store, a = try await s.createLocalFolder(named: "Obras: 2025"), b = try await s.createLocalFolder(named: "Norte", parent: a)
        _ = try await service.stash([ids[0], ids[1]], to: a, undoWindow: 0)
        _ = try await service.stash([ids[2]], to: b, undoWindow: 0)
        let dir = temporaryDirectory()
        let (root, out) = try await LocalBackup.export([a, b], from: s, to: dir, name: "Copia")
        #expect(out == BackupResult(messages: 3, folders: 2))
        #expect(try await LocalBackup.export([a], from: s, to: dir, name: "Copia").0.lastPathComponent == "Copia (2)")
        let found = LocalBackup.sources([root])
        #expect(found.map(\.folder) == [["Obras- 2025", "Norte"], ["Obras- 2025"]] || found.map(\.folder) == [["Obras- 2025"], ["Obras- 2025", "Norte"]])

        let (other, _, _) = try await make(1)
        let r = try await LocalBackup.import(found, into: other.store)
        #expect(r == BackupResult(messages: 3, folders: 2))
        let again = try await LocalBackup.import(found, into: other.store)
        #expect(again.messages == 0 && again.repeated == 3)
        let norte = try await other.store.localFolder(["Obras- 2025", "Norte"])
        let m = try #require(try await other.store.messages(MessageQuery(scope: .folder(norte.id))).first)
        #expect(m.subject == "Asunto 3" && m.isFlagged)
        #expect(await other.store.body(id: m.id) == rawMail("Asunto 3", id: "m3@x", body: "cuerpo3"))
    }

    @Test func fuentesDeOtrosProgramas() throws {
        let d = temporaryDirectory(), fm = FileManager.default
        func put(_ path: String, _ text: String) throws {
            let u = d.appendingPathComponent(path)
            try fm.createDirectory(at: u.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data(text.utf8).write(to: u)
        }
        try put("Mail/Clientes.mbox/mbox", "From x\n"); try put("Mail/Clientes.mbox/table_of_contents", "no")
        try put("Thunder/Facturas", "From x\n"); try put("Thunder/Facturas.msf", "no"); try put("Thunder/Facturas.sbd/2024", "From x\n")
        try put("Sueltos/uno.eml", "Subject: x\n\n")
        func names(_ p: String) -> [[String]] { LocalBackup.sources([d.appendingPathComponent(p)]).map(\.folder) }
        #expect(names("Mail") == [["Clientes"]])
        #expect(names("Mail/Clientes.mbox") == [["Clientes"]])
        #expect(names("Thunder") == [["Facturas"], ["Facturas", "2024"]])
        #expect(names("Sueltos") == [["Sueltos"]])
        #expect(names("Sueltos/uno.eml") == [["Importados"]])
    }
}
