import Foundation

/// Ficha de la agenda.
public struct ContactCard: Codable, Hashable, Sendable, Identifiable {
    public var id = UUID().uuidString
    public var given = ""
    public var family = ""
    public var company = ""
    public var job = ""
    public var emails: [String] = []
    public var phones: [String] = []
    public var notes = ""
    /// Líneas de vCard que la app no edita (dirección, cumpleaños, foto…): se guardan para devolverlas al exportar.
    public var extra: [String] = []
    public init() {}
    public init(given: String = "", family: String = "", emails: [String] = []) { self.given = given; self.family = family; self.emails = emails }

    public var fullName: String { [given, family].filter { !$0.isEmpty }.joined(separator: " ") }
    public var title: String { [fullName, company, emails.first ?? "", phones.first ?? ""].first { !$0.isEmpty } ?? "Sin nombre" }
    public var isEmpty: Bool { fullName.isEmpty && company.isEmpty && emails.isEmpty && phones.isEmpty }
    public var addresses: [MailAddress] { emails.map { MailAddress(name: fullName.isEmpty ? company : fullName, email: $0) } }
    public var sortKey: String { SQLiteDB.fold([family, given, company, emails.first ?? ""].filter { !$0.isEmpty }.joined(separator: " ")) }

    public func matches(_ text: String) -> Bool {
        let all = SQLiteDB.fold(([fullName, company, job, notes] + emails + phones).joined(separator: " "))
        return SQLiteDB.fold(text).split(separator: " ").allSatisfy { all.contains($0) }
    }

    fileprivate var emailKeys: Set<String> { Set(emails.map { $0.lowercased() }) }
    /// Los últimos nueve dígitos: con y sin prefijo internacional son el mismo teléfono.
    fileprivate var phoneKeys: Set<String> { Set(phones.map { String($0.filter(\.isNumber).suffix(9)) }.filter { $0.count >= 6 }) }

    /// Quita espacios, vacíos y repetidos.
    public func cleaned() -> ContactCard {
        func t(_ s: String) -> String { s.trimmingCharacters(in: .whitespacesAndNewlines) }
        func unique(_ l: [String], _ key: (String) -> String) -> [String] { var seen = Set<String>(); return l.map(t).filter { !$0.isEmpty && seen.insert(key($0)).inserted } }
        var c = self
        (c.given, c.family, c.company, c.job, c.notes) = (t(given), t(family), t(company), t(job), t(notes))
        c.emails = unique(emails) { $0.lowercased() }
        c.phones = unique(phones) { $0.filter { $0.isNumber || $0 == "+" } }
        return c
    }

    /// Completa lo que falta con lo de la otra ficha, sin pisar nada.
    fileprivate func merged(with o: ContactCard) -> ContactCard {
        var c = self
        if c.fullName.isEmpty { (c.given, c.family) = (o.given, o.family) }
        if c.company.isEmpty { c.company = o.company }
        if c.job.isEmpty { c.job = o.job }
        if c.notes.isEmpty { c.notes = o.notes }
        let mails = c.emailKeys, tels = c.phoneKeys
        c.emails += o.emails.filter { !mails.contains($0.lowercased()) }
        c.phones += o.phones.filter { !tels.contains(String($0.filter(\.isNumber).suffix(9))) }
        func kind(_ l: String) -> Substring { l.prefix { $0 != ";" && $0 != ":" } }
        let kinds = Set(c.extra.map(kind))
        c.extra += o.extra.filter { !kinds.contains(kind($0)) }
        return c.cleaned()
    }
}

public struct ImportSummary: Sendable, Equatable {
    public var added = 0, updated = 0, unchanged = 0
    public var text: String {
        var p: [String] = []
        if added > 0 { p.append(added == 1 ? "1 contacto añadido" : "\(added) contactos añadidos") }
        if updated > 0 { p.append(updated == 1 ? "1 completado con datos nuevos" : "\(updated) completados con datos nuevos") }
        if unchanged > 0 { p.append(unchanged == 1 ? "1 ya estaba" : "\(unchanged) ya estaban") }
        return p.isEmpty ? "No había contactos en el archivo." : p.joined(separator: ", ") + "."
    }
}

public enum Agenda {
    /// Une lo importado con lo que hay: coincide quien comparte dirección o, a falta de ella, nombre y teléfono. Devuelve solo las fichas que cambian.
    public static func merge(_ incoming: [ContactCard], into existing: [ContactCard]) -> (changed: [ContactCard], summary: ImportSummary) {
        var all = existing, byMail: [String: Int] = [:], byName: [String: [Int]] = [:]
        func index(_ i: Int) {
            for k in all[i].emailKeys { byMail[k] = i }
            let n = SQLiteDB.fold(all[i].fullName)
            if !n.isEmpty, byName[n]?.contains(i) != true { byName[n, default: []].append(i) }
        }
        all.indices.forEach(index)
        var touched = Set<Int>(), unchanged = 0
        for raw in incoming {
            let c = raw.cleaned()
            guard !c.isEmpty else { continue }
            let known = c.emailKeys.lazy.compactMap { byMail[$0] }.first ?? byName[SQLiteDB.fold(c.fullName)]?.first { i in
                let o = all[i]
                return !o.phoneKeys.isDisjoint(with: c.phoneKeys) || (o.emails.isEmpty && o.phones.isEmpty) || (c.emails.isEmpty && c.phones.isEmpty)
            }
            if let i = known {
                let m = all[i].merged(with: c)
                if m == all[i] { unchanged += 1; continue }
                all[i] = m; touched.insert(i); index(i)
            } else {
                all.append(c); touched.insert(all.count - 1); index(all.count - 1)
            }
        }
        let added = touched.filter { $0 >= existing.count }.count
        return (touched.sorted().map { all[$0] }, ImportSummary(added: added, updated: touched.count - added, unchanged: unchanged))
    }

    /// Reconoce vCard y CSV por su contenido, no por la extensión.
    public static func parse(_ data: Data) -> [ContactCard] {
        let text = decode(data)
        return text.range(of: "BEGIN:VCARD", options: .caseInsensitive) != nil ? VCard.parse(text) : ContactCSV.parse(text)
    }

    static func decode(_ d: Data) -> String {
        if d.starts(with: [0xFF, 0xFE]) || d.starts(with: [0xFE, 0xFF]) { return String(data: d, encoding: .utf16) ?? "" }
        let body = d.starts(with: [0xEF, 0xBB, 0xBF]) ? d.dropFirst(3) : d
        // Excel en Windows guarda los CSV en la codificación antigua.
        return String(data: body, encoding: .utf8) ?? String(data: body, encoding: .windowsCP1252) ?? String(decoding: body, as: UTF8.self)
    }
}

public enum VCard {
    private static let kept: Set<String> = ["ADR", "BDAY", "URL", "NICKNAME", "CATEGORIES", "PHOTO"]

    public static func parse(_ text: String) -> [ContactCard] {
        var out: [ContactCard] = [], card: ContactCard?, formatted = "", version = ""
        for line in unfold(text) {
            guard let (name, params, raw) = split(line) else { continue }
            let value = params.contains("QUOTED-PRINTABLE") || params.contains("ENCODING=QUOTED-PRINTABLE") ? quoted(raw, latin: params.contains { $0.contains("8859") || $0.contains("1252") }) : raw
            switch name {
            case "BEGIN": card = ContactCard(); formatted = ""; version = ""
            case "END":
                guard var c = card else { continue }
                if c.fullName.isEmpty, formatted != c.company { c.given = formatted }
                c = c.cleaned()
                if !c.isEmpty { out.append(c) }
                card = nil
            case "VERSION": version = value
            case "N": let p = fields(value, ";"); card?.family = p.first ?? ""; card?.given = [p.count > 1 ? p[1] : "", p.count > 2 ? p[2] : ""].filter { !$0.isEmpty }.joined(separator: " ")
            case "FN": formatted = unescape(value)
            case "ORG": card?.company = fields(value, ";").filter { !$0.isEmpty }.joined(separator: ", ")
            case "TITLE": card?.job = unescape(value)
            case "EMAIL": card?.emails.append(unescape(value).replacingOccurrences(of: "mailto:", with: "", options: [.caseInsensitive, .anchored]))
            case "TEL": card?.phones.append(unescape(value).replacingOccurrences(of: "tel:", with: "", options: [.caseInsensitive, .anchored]))
            case "NOTE": card?.notes = unescape(value)
            default:
                // Las fotos de la versión 4 van de otra forma y no valdrían en el archivo exportado.
                guard kept.contains(name), name != "PHOTO" || version == "3.0", value == raw else { continue }
                card?.extra.append(line[..<line.firstIndex(where: { $0 == ";" || $0 == ":" })!].contains(".") ? String(line[line.index(after: line.firstIndex(of: ".")!)...]) : line)
            }
        }
        return out
    }

    /// Versión 3.0, la que entienden todos: Contactos de Apple, Google, Outlook y los teléfonos.
    public static func write(_ cards: [ContactCard]) -> String {
        cards.map { c in
            var l = ["BEGIN:VCARD", "VERSION:3.0", "PRODID:-//Mailto//ES", "N:\(escape(c.family));\(escape(c.given));;;", "FN:\(escape(c.title))"]
            if !c.company.isEmpty { l.append("ORG:\(escape(c.company))") }
            if !c.job.isEmpty { l.append("TITLE:\(escape(c.job))") }
            l += c.emails.map { "EMAIL;TYPE=INTERNET:\(escape($0))" } + c.phones.map { "TEL;TYPE=VOICE:\(escape($0))" }
            if !c.notes.isEmpty { l.append("NOTE:\(escape(c.notes))") }
            l += c.extra + ["END:VCARD"]
            return l.map(fold).joined(separator: "\r\n") + "\r\n"
        }.joined()
    }

    private static func unfold(_ text: String) -> [String] {
        var out: [String] = [], soft = false
        for l in text.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n").split(separator: "\n", omittingEmptySubsequences: false).map(String.init) {
            if soft, !out.isEmpty { out[out.count - 1] = String(out[out.count - 1].dropLast()) + l }
            else if let f = l.first, f == " " || f == "\t", !out.isEmpty { out[out.count - 1] += l.dropFirst() }
            else { out.append(l) }
            // En la versión 2.1, un «=» al final continúa en la línea siguiente.
            soft = out[out.count - 1].hasSuffix("=") && out[out.count - 1].range(of: "QUOTED-PRINTABLE", options: .caseInsensitive) != nil
        }
        return out.filter { !$0.isEmpty }
    }

    private static func split(_ l: String) -> (String, [String], String)? {
        var quoted = false
        guard let colon = l.indices.first(where: { i in if l[i] == "\"" { quoted.toggle() }; return l[i] == ":" && !quoted }) else { return nil }
        var head = l[..<colon].split(separator: ";").map { $0.uppercased() }
        guard !head.isEmpty else { return nil }
        let name = head.removeFirst()
        return (name.split(separator: ".").last.map(String.init) ?? name, head, String(l[l.index(after: colon)...]))
    }

    private static func fields(_ s: String, _ sep: Character) -> [String] {
        var out = [""], esc = false
        for c in s {
            if esc { out[out.count - 1] += "\\" + String(c); esc = false } else if c == "\\" { esc = true } else if c == sep { out.append("") } else { out[out.count - 1].append(c) }
        }
        return out.map(unescape)
    }
    private static func unescape(_ s: String) -> String {
        var o = "", esc = false
        for c in s { if esc { o += c == "n" || c == "N" ? "\n" : String(c); esc = false } else if c == "\\" { esc = true } else { o.append(c) } }
        return o
    }
    private static func escape(_ s: String) -> String {
        s.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\n", with: "\\n").replacingOccurrences(of: ",", with: "\\,").replacingOccurrences(of: ";", with: "\\;")
    }
    /// Líneas de 75 bytes como mucho, sin partir un carácter.
    private static func fold(_ l: String) -> String {
        guard l.utf8.count > 75 else { return l }
        var out = "", n = 0
        for u in l.unicodeScalars {
            let k = String(u).utf8.count
            if n + k > 73 { out += "\r\n "; n = 0 }
            out.unicodeScalars.append(u); n += k
        }
        return out
    }
    private static func quoted(_ s: String, latin: Bool) -> String {
        var d = Data(), b = Array(s.utf8)[...]
        while let c = b.popFirst() {
            if c == 0x3D, b.count >= 2, let v = UInt8(String(decoding: b.prefix(2), as: UTF8.self), radix: 16) { d.append(v); b.removeFirst(2) } else { d.append(c) }
        }
        return latin ? String(data: d, encoding: .windowsCP1252) ?? "" : Agenda.decode(d)
    }
}

public enum ContactCSV {
    private enum Column { case given, family, full, company, job, email, phone, notes }

    public static func parse(_ text: String) -> [ContactCard] {
        let rows = read(text)
        guard let head = rows.first else { return [] }
        var columns = head.map(kind)
        var body = rows.dropFirst()
        if !columns.contains(where: { $0 == .email || $0 == .phone || $0 == .full || $0 == .given }) {
            // Sin cabecera reconocible: la columna con arrobas es la dirección y la primera de las demás, el nombre.
            guard let mail = head.indices.first(where: { i in rows.contains { $0.count > i && $0[i].contains("@") } }) else { return [] }
            columns = head.indices.map { $0 == mail ? .email : nil }
            if let n = head.indices.first(where: { $0 != mail }) { columns[n] = .full }
            body = head[mail].contains("@") ? rows[...] : body
        }
        // «Nombre» a secas es el nombre completo si no hay una columna de apellidos.
        if !columns.contains(.family) { columns = columns.map { $0 == .given ? .full : $0 } }
        return body.compactMap { r in
            var c = ContactCard(), full = ""
            for (i, v) in r.enumerated() where i < columns.count {
                let v = v.trimmingCharacters(in: .whitespaces)
                if v.isEmpty { continue }
                switch columns[i] {
                case .given: c.given = v
                case .family: c.family = v
                case .full: full = v
                case .company: if c.company.isEmpty { c.company = v }
                case .job: if c.job.isEmpty { c.job = v }
                // Google junta varios valores en una casilla.
                case .email: c.emails += v.components(separatedBy: ":::").filter { $0.contains("@") }
                case .phone: c.phones += v.components(separatedBy: ":::")
                case .notes: c.notes = v
                case nil: break
                }
            }
            if c.fullName.isEmpty { c.given = full }
            c = c.cleaned()
            return c.isEmpty ? nil : c
        }
    }

    /// Las cabeceras de Outlook, que también reconocen Google y los demás.
    public static func write(_ cards: [ContactCard]) -> String {
        let mails = max(3, cards.map(\.emails.count).max() ?? 0), tels = max(2, cards.map(\.phones.count).max() ?? 0)
        let head = ["First Name", "Last Name"] + (0..<mails).map { $0 == 0 ? "E-mail Address" : "E-mail \($0 + 1) Address" } + ["Company", "Job Title"] + (0..<tels).map { $0 == 0 ? "Mobile Phone" : "Phone \($0 + 1)" } + ["Notes"]
        func pad(_ l: [String], _ n: Int) -> [String] { l + Array(repeating: "", count: n - l.count) }
        let rows = [head] + cards.map { [$0.given, $0.family] + pad($0.emails, mails) + [$0.company, $0.job] + pad($0.phones, tels) + [$0.notes] }
        return "\u{FEFF}" + rows.map { $0.map(cell).joined(separator: ",") + "\r\n" }.joined()
    }
    private static func cell(_ s: String) -> String { s.contains { ",;\"\n\r".contains($0) } ? "\"" + s.replacingOccurrences(of: "\"", with: "\"\"") + "\"" : s }

    private static func kind(_ title: String) -> Column? {
        let t = SQLiteDB.fold(title).trimmingCharacters(in: .whitespaces)
        func has(_ l: String...) -> Bool { l.contains { t.contains($0) } }
        if has("label", "type", "etiqueta", "tipo", "yomi", "phonetic", "display name for", "file as") { return nil }
        if has("e-mail", "email", "correo") { return has("display name", "nombre") ? nil : .email }
        if has("phone", "telefono", "movil", "mobile", "tel.") { return .phone }
        switch t {
        case "first name", "given name", "nombre", "nombre de pila": return .given
        case "last name", "family name", "surname", "apellidos", "apellido": return .family
        case "name", "full name", "display name", "nombre completo", "nombre para mostrar", "nombre y apellidos", "contacto": return .full
        case "company", "organization", "organization name", "organization 1 - name", "empresa", "organizacion", "compania": return .company
        case "job title", "organization title", "organization 1 - title", "cargo", "puesto": return .job
        case "notes", "notas", "observaciones": return .notes
        default: return nil
        }
    }

    static func read(_ text: String) -> [[String]] {
        let t = Array(text.replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n").replacingOccurrences(of: "\u{FEFF}", with: ""))
        // Excel en español separa con punto y coma.
        let first = t.prefix { $0 != "\n" }
        let sep = ([",", ";", "\t"] as [Character]).max { a, b in first.filter { $0 == a }.count < first.filter { $0 == b }.count } ?? ","
        var rows: [[String]] = [], row: [String] = [], cell = "", quoted = false, i = 0
        func endRow() { row.append(cell); cell = ""; if row.contains(where: { !$0.isEmpty }) { rows.append(row) }; row = [] }
        while i < t.count {
            let c = t[i]
            if quoted {
                if c != "\"" { cell.append(c) } else if i + 1 < t.count, t[i + 1] == "\"" { cell.append(c); i += 1 } else { quoted = false }
            } else if c == "\"", cell.isEmpty { quoted = true } else if c == sep { row.append(cell); cell = "" } else if c == "\n" { endRow() } else { cell.append(c) }
            i += 1
        }
        endRow()
        return rows
    }
}
