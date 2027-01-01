import Foundation

/// Formato mbox (variante «rd»), el que abren Mail, Thunderbird y casi cualquier programa de correo.
/// Cada mensaje sale byte a byte como llegó; leído, destacado y respondido van en cabeceras aparte, que se quitan al importar.
public enum Mbox {
    private static let fromMark = Data("From ".utf8), marker = "X-Mailto-Status"

    public static func entry(_ raw: Data, flags: MessageFlags, date: Date) -> Data {
        let crlf = raw.range(of: Data("\r\n".utf8), in: raw.startIndex..<min(raw.endIndex, raw.startIndex + 2000)) != nil, eol = Data((crlf ? "\r\n" : "\n").utf8)
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX"); f.timeZone = TimeZone(identifier: "UTC"); f.dateFormat = "EEE MMM dd HH:mm:ss yyyy"
        var out = Data("From MAILTO \(f.string(from: date))".utf8) + eol
        // `Status` y `X-Status` los entienden otros programas; la tercera señala que las tres son añadidas.
        out += Data("\(marker): 1".utf8) + eol + Data("Status: \(flags.contains(.seen) ? "RO" : "O")".utf8) + eol
        out += Data("X-Status: \(flags.contains(.answered) ? "A" : "")\(flags.contains(.flagged) ? "F" : "")".utf8) + eol
        var line = raw.startIndex
        while line < raw.endIndex {
            let end = raw[line...].firstIndex(of: 10).map { raw.index(after: $0) } ?? raw.endIndex
            if isFromLine(raw[line..<end], quoted: true) { out.append(62) }
            out += raw[line..<end]
            line = end
        }
        if raw.last != 10 { out += eol }
        return out + eol
    }

    /// «From » precedido de los «>» que sean.
    private static func isFromLine(_ l: Data, quoted: Bool) -> Bool {
        var i = l.startIndex
        if quoted { while i < l.endIndex, l[i] == 62 { i += 1 } }
        return l[i...].starts(with: fromMark)
    }

    /// Recorre un archivo sin cargarlo entero en memoria.
    public static func read(_ data: Data, _ each: (LocalMail) throws -> Void) rethrows {
        var current = Data(), open = false, blank = true, line = data.startIndex
        func flush() throws { if open, let m = decode(current) { try each(m) }; current = Data() }
        while line < data.endIndex {
            let end = data[line...].firstIndex(of: 10).map { data.index(after: $0) } ?? data.endIndex
            let l = data[line..<end]
            if blank, isFromLine(l, quoted: false) { try flush(); open = true } else if open {
                current += l.first == 62 && isFromLine(l, quoted: true) ? l.dropFirst() : l
            }
            blank = l.allSatisfy { $0 == 10 || $0 == 13 }
            line = end
        }
        try flush()
    }

    private static func decode(_ entry: Data) -> LocalMail? {
        // La línea en blanco que separa del siguiente no es del mensaje.
        var raw = entry
        if raw.suffix(4) == Data("\r\n\r\n".utf8) { raw.removeLast(2) } else if raw.suffix(2) == Data("\n\n".utf8) { raw.removeLast(1) }
        guard !raw.isEmpty else { return nil }
        let head = HeaderList(parsing: ParsedMessage.split(raw).0)
        var flags: MessageFlags = []
        let status = head["Status"], more = head["X-Status"] ?? ""
        // Sin esa cabecera viene de otro programa: que un archivo antiguo no aparezca como cientos de mensajes por leer.
        if status?.contains("R") ?? true { flags.insert(.seen) }
        if more.contains("A") { flags.insert(.answered) }
        if more.contains("F") { flags.insert(.flagged) }
        if head.fields.first?.name == marker {
            var i = raw.startIndex
            for _ in 0..<3 { if let n = raw[i...].firstIndex(of: 10) { i = raw.index(after: n) } }
            raw = Data(raw[i...])
        }
        return LocalMail(raw: raw, flags: flags)
    }

    static func looksLikeMbox(_ u: URL) -> Bool {
        guard let h = try? FileHandle(forReadingFrom: u) else { return false }
        defer { try? h.close() }
        return (try? h.read(upToCount: 5)) == fromMark
    }
}

/// Un archivo que se puede importar y la carpeta local a la que irá.
public struct ImportSource: Sendable, Equatable {
    public var url: URL
    public var folder: [String]
}

public struct BackupResult: Sendable, Equatable {
    public var messages = 0
    public var folders = 0
    public var repeated = 0
    public var failed = 0
}

public enum LocalBackup {
    private static func clean(_ name: String) -> String {
        let n = name.replacingOccurrences(of: "/", with: "-").trimmingCharacters(in: .whitespacesAndNewlines)
        return n.hasPrefix("#") ? String(n.drop { $0 == "#" }) : n
    }
    private static func fileName(_ name: String) -> String {
        let n = String(name.map { "\\/:*?\"<>|".contains($0) || $0.isNewline ? "-" : $0 }).trimmingCharacters(in: CharacterSet(charactersIn: ". "))
        return n.isEmpty ? "Carpeta" : n
    }

    /// Qué hay que importar en lo elegido: archivos .mbox y .eml, y carpetas de esta app, de Mail (`X.mbox/mbox`) o de Thunderbird (`X`, `X.sbd/`).
    public static func sources(_ urls: [URL]) -> [ImportSource] {
        let fm = FileManager.default
        func scan(_ u: URL, _ parents: [String], top: Bool) -> [ImportSource] {
            var isDir: ObjCBool = false
            guard fm.fileExists(atPath: u.path, isDirectory: &isDir) else { return [] }
            let ext = u.pathExtension.lowercased(), base = ["mbox", "sbd"].contains(ext) ? clean(u.deletingPathExtension().lastPathComponent) : clean(u.lastPathComponent)
            guard isDir.boolValue else {
                if ext == "eml" { return [ImportSource(url: u, folder: parents.isEmpty ? ["Importados"] : parents)] }
                return ext == "mbox" || Mbox.looksLikeMbox(u) ? [ImportSource(url: u, folder: parents + [base])] : []
            }
            let inner = u.appendingPathComponent("mbox")
            if ext == "mbox", fm.fileExists(atPath: inner.path) { return [ImportSource(url: inner, folder: parents + [base])] }
            let list = ((try? fm.contentsOfDirectory(at: u, includingPropertiesForKeys: nil, options: .skipsHiddenFiles)) ?? []).sorted { $0.lastPathComponent < $1.lastPathComponent }
            // La carpeta de una copia de seguridad es solo el envoltorio; una con mensajes sueltos sí da nombre a la suya.
            let wrapper = top && !list.contains { $0.pathExtension.lowercased() == "eml" }
            return list.flatMap { scan($0, wrapper ? parents : parents + [base], top: false) }
        }
        return urls.flatMap { scan($0, [], top: true) }
    }

    /// Escribe un archivo .mbox por carpeta, con las subcarpetas en directorios. Devuelve dónde ha quedado.
    public static func export(_ folders: [Folder], from store: MailStore, to directory: URL, name: String, progress: MailProgress? = nil) async throws -> (URL, BackupResult) {
        let fm = FileManager.default
        // Nunca encima de una copia anterior.
        var root = directory.appendingPathComponent(name, isDirectory: true), n = 2
        while fm.fileExists(atPath: root.path) { root = directory.appendingPathComponent("\(name) (\(n))", isDirectory: true); n += 1 }
        try fm.createDirectory(at: root, withIntermediateDirectories: true)
        var r = BackupResult(), done = 0
        let total = folders.map(\.total).reduce(0, +)
        var places: [String: URL] = [:]
        do {
            for f in folders.sorted(by: { $0.path < $1.path }) {
                let parent = f.parentPath.flatMap { places[$0] } ?? root
                var base = f.role == .trash ? "Papelera" : fileName(f.name), k = 2
                let plain = base
                while fm.fileExists(atPath: parent.appendingPathComponent(base + ".mbox").path) { base = "\(plain) (\(k))"; k += 1 }
                places[f.path] = parent.appendingPathComponent(base, isDirectory: true)
                try fm.createDirectory(at: parent, withIntermediateDirectories: true)
                let file = parent.appendingPathComponent(base + ".mbox")
                try Data().write(to: file)
                let h = try FileHandle(forWritingTo: file)
                defer { try? h.close() }
                for id in try await store.ids(folderID: f.id) {
                    try Task.checkCancellation()
                    if done % 20 == 0 { await progress?(done, total) }
                    done += 1
                    guard let m = try await store.message(id: id), let raw = await store.body(id: id) else { r.failed += 1; continue }
                    try h.write(contentsOf: Mbox.entry(raw, flags: m.flags, date: m.date))
                    r.messages += 1
                }
                try h.synchronize()
                r.folders += 1
            }
        } catch {
            try? fm.removeItem(at: root) // una copia a medias parecería una copia buena
            throw error
        }
        await progress?(total, total)
        return (root, r)
    }

    /// Añade lo importado a las carpetas locales. Lo que ya estaba en la misma carpeta no se repite.
    public static func `import`(_ list: [ImportSource], into store: MailStore, progress: MailProgress? = nil) async throws -> BackupResult {
        var r = BackupResult()
        let sizes = list.map { (try? FileManager.default.attributesOfItem(atPath: $0.url.path)[.size] as? Int) ?? 0 }
        let total = sizes.reduce(0, +)
        var before = 0, touched: Set<Int64> = []
        for (i, s) in list.enumerated() {
            try Task.checkCancellation()
            let data = try Data(contentsOf: s.url, options: .mappedIfSafe)
            let trash = s.folder == ["Papelera"] ? try await store.folder(accountID: LocalStore.accountID, role: .trash) : nil
            let folder: Folder = if let trash { trash } else { try await store.localFolder(s.folder) }
            touched.insert(folder.id)
            var known = try await store.messageIDs(folderID: folder.id)
            var batch: [LocalMail] = [], size = 0, read = 0
            func isNew(_ m: LocalMail) -> Bool {
                let id = HeaderCoding.messageIDs(ParsedMessage(raw: m.raw).headers["Message-ID"] ?? "").first ?? ""
                return id.isEmpty || known.insert(id).inserted
            }
            func add(_ m: LocalMail) { if isNew(m) { batch.append(m); size += m.raw.count } else { r.repeated += 1 } }
            if s.url.pathExtension.lowercased() == "eml" { add(LocalMail(raw: data, flags: .seen)) } else {
                // Se lee por tramos: la lectura no puede esperar a que se guarde cada tanda.
                for chunk in Mbox.chunks(data) {
                    try Task.checkCancellation()
                    Mbox.read(chunk) { add($0) }
                    read += chunk.count
                    if size > 8_000_000 { try await store.addLocal(batch, to: folder); r.messages += batch.count; batch = []; size = 0 }
                    await progress?((before + read) >> 10, total >> 10)
                }
            }
            if !batch.isEmpty { try await store.addLocal(batch, to: folder); r.messages += batch.count }
            before += sizes[i]
            await progress?(before >> 10, total >> 10)
        }
        r.folders = touched.count
        return r
    }
}

extension Mbox {
    /// Tramos de varios megas cortados siempre entre dos mensajes.
    static func chunks(_ data: Data, size: Int = 4_000_000) -> [Data] {
        var out: [Data] = [], start = data.startIndex
        while start < data.endIndex {
            var from = start + size, cut = data.endIndex
            while from < data.endIndex, let r = data.range(of: Data("\nFrom ".utf8), in: from..<data.endIndex) {
                let i = r.lowerBound // solo separa si la línea anterior está en blanco
                if data[i - 1] == 10 || (data[i - 1] == 13 && data[i - 2] == 10) { cut = i + 1; break }
                from = i + 1
            }
            out.append(data[start..<cut])
            start = cut
        }
        return out
    }
}
