import Foundation

// MARK: - Condiciones (reglas y buzones inteligentes)

public struct Condition: Codable, Hashable, Sendable, Identifiable {
    public enum Field: String, Codable, CaseIterable, Sendable {
        case from, recipients, subject, body, unread, flagged, attachment, newsletter, largerThanMB, olderThanDays, newerThanDays
        public var title: String {
            switch self {
            case .from: "Remitente"
            case .recipients: "Destinatarios"
            case .subject: "Asunto"
            case .body: "Contenido"
            case .unread: "No leído"
            case .flagged: "Destacado"
            case .attachment: "Tiene adjuntos"
            case .newsletter: "Es un boletín"
            case .largerThanMB: "Ocupa más de (MB)"
            case .olderThanDays: "Más antiguo que (días)"
            case .newerThanDays: "De los últimos (días)"
            }
        }
        public var isText: Bool { [.from, .recipients, .subject, .body].contains(self) }
        public var isNumber: Bool { [.largerThanMB, .olderThanDays, .newerThanDays].contains(self) }
    }
    public enum Op: String, Codable, CaseIterable, Sendable {
        case contains, notContains, equals, beginsWith, endsWith
        public var title: String {
            switch self {
            case .contains: "contiene"
            case .notContains: "no contiene"
            case .equals: "es igual a"
            case .beginsWith: "empieza por"
            case .endsWith: "termina en"
            }
        }
    }
    public var id = UUID().uuidString
    public var field: Field
    public var op: Op
    public var value: String
    /// Para los campos de sí o no.
    public var isTrue: Bool = true
    public init(field: Field = .from, op: Op = .contains, value: String = "", isTrue: Bool = true) {
        self.field = field; self.op = op; self.value = value; self.isTrue = isTrue
    }

    func sql(_ args: inout [SQLValue]) -> String? {
        func flag(_ s: String) -> String { isTrue ? "(\(s))" : "NOT (\(s))" }
        if field.isNumber {
            guard let n = Double(value.replacingOccurrences(of: ",", with: ".")) else { return nil }
            switch field {
            case .largerThanMB: args.append(.real(n * 1_048_576)); return "m.size > ?"
            case .olderThanDays: args.append(.real(Date().timeIntervalSince1970 - n * 86400)); return "m.date < ?"
            default: args.append(.real(Date().timeIntervalSince1970 - n * 86400)); return "m.date >= ?"
            }
        }
        switch field {
        case .unread: return flag("m.flags & 1 = 0")
        case .flagged: return flag("m.flags & 4 != 0")
        case .attachment: return flag("m.has_attachments = 1")
        case .newsletter: return flag("m.list_unsub != ''")
        default: break
        }
        let v = SQLiteDB.fold(value.trimmingCharacters(in: .whitespaces))
        guard !v.isEmpty else { return nil }
        let esc = v.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "%", with: "\\%").replacingOccurrences(of: "_", with: "\\_")
        let pattern = switch op {
        case .contains, .notContains: "%\(esc)%"
        case .equals: esc
        case .beginsWith: "\(esc)%"
        case .endsWith: "%\(esc)"
        }
        let columns: [String] = switch field {
        case .from: ["m.from_email", "m.from_name"]
        case .recipients: ["m.to_text"]
        case .body: ["(SELECT f.body FROM messages_fts f WHERE f.rowid = m.id)"]
        default: ["m.subject"]
        }
        let positive = columns.map { args.append(.text(pattern)); return "ifnull(fold(\($0)),'') LIKE ? ESCAPE '\\'" }.joined(separator: " OR ")
        return op == .notContains ? "NOT (\(positive))" : "(\(positive))"
    }

    static func combine(_ c: [Condition], matchAll: Bool, _ args: inout [SQLValue]) -> String? {
        let parts = c.compactMap { $0.sql(&args) }
        return parts.isEmpty ? nil : "(" + parts.joined(separator: matchAll ? " AND " : " OR ") + ")"
    }
}

public struct RuleAction: Codable, Hashable, Sendable, Identifiable {
    public enum Kind: String, Codable, CaseIterable, Sendable {
        case move, markRead, flag, pin, archive, trash, mute
        public var title: String {
            switch self {
            case .move: "Mover a la carpeta"
            case .markRead: "Marcar como leído"
            case .flag: "Destacar"
            case .pin: "Fijar arriba"
            case .archive: "Archivar"
            case .trash: "Mover a la papelera"
            case .mute: "No notificar"
            }
        }
    }
    public var id = UUID().uuidString
    public var kind: Kind
    /// Ruta de la carpeta en `move`.
    public var folderPath: String = ""
    public init(kind: Kind = .markRead, folderPath: String = "") { self.kind = kind; self.folderPath = folderPath }
}

public struct MailRule: Codable, Hashable, Sendable, Identifiable {
    public var id = UUID().uuidString
    public var name = "Regla nueva"
    public var isEnabled = true
    /// nil: todas las cuentas.
    public var accountID: String?
    public var matchAll = true
    public var conditions: [Condition] = [Condition()]
    public var actions: [RuleAction] = [RuleAction()]
    public var stopProcessing = false
    public init() {}
}

public struct SmartMailbox: Codable, Hashable, Sendable, Identifiable {
    public var id = UUID().uuidString
    public var name = "Buzón inteligente"
    public var symbol = "gearshape"
    public var matchAll = true
    public var conditions: [Condition] = [Condition()]
    public init() {}
}

// MARK: - Consulta de la lista

public enum SortKey: String, Codable, CaseIterable, Sendable {
    case date, sender, recipient, subject, size, unread, flagged, attachments, account
    public var title: String {
        switch self {
        case .date: "Fecha"
        case .sender: "Remitente"
        case .recipient: "Destinatario"
        case .subject: "Asunto"
        case .size: "Tamaño"
        case .unread: "No leídos"
        case .flagged: "Destacados"
        case .attachments: "Adjuntos"
        case .account: "Cuenta"
        }
    }
    var column: String {
        switch self {
        case .date: "date"
        case .sender: "sender_sort"
        case .recipient: "fold(to_text)"
        case .subject: "subject_sort"
        case .size: "size"
        case .unread: "(tu > 0)"
        case .flagged: "(flags & 4 != 0)"
        case .attachments: "has_attachments"
        case .account: "account_id"
        }
    }
    /// Sentido natural: lo reciente, grande o pendiente primero; los nombres de la A a la Z.
    public var defaultAscending: Bool { [.sender, .recipient, .subject, .account].contains(self) }
}

public enum QuickFilter: String, Codable, CaseIterable, Sendable, Identifiable {
    case unread, flagged, attachments, people, newsletters, today
    public var id: String { rawValue }
    public var title: String {
        switch self {
        case .unread: "No leídos"
        case .flagged: "Destacados"
        case .attachments: "Con adjuntos"
        case .people: "Personas"
        case .newsletters: "Boletines"
        case .today: "Hoy"
        }
    }
    public var symbol: String {
        switch self {
        case .unread: "envelope.badge"
        case .flagged: "star"
        case .attachments: "paperclip"
        case .people: "person.2"
        case .newsletters: "newspaper"
        case .today: "calendar"
        }
    }
    func sql(_ args: inout [SQLValue]) -> String {
        switch self {
        case .unread: return "m.flags & 1 = 0"
        case .flagged: return "m.flags & 4 != 0"
        case .attachments: return "m.has_attachments = 1"
        case .people: return "m.list_unsub = '' AND fold(m.from_email) NOT LIKE '%no%reply%'"
        case .newsletters: return "m.list_unsub != ''"
        case .today: args.append(.date(Calendar.current.startOfDay(for: Date()))); return "m.date >= ?"
        }
    }
}

public struct MessageQuery: Hashable, Sendable {
    public enum Scope: Hashable, Sendable {
        case folder(Int64)
        case role(FolderRole)
        case flagged, snoozed, everything
        case smart(SmartMailbox)
    }
    public var scope: Scope
    public var search = ""
    public var filters: Set<QuickFilter> = []
    public var sort: SortKey = .date
    public var ascending = false
    public var unreadFirst = false
    public var threaded = true
    public var limit = 300
    public init(scope: Scope) { self.scope = scope }
}

/// `de:ana asunto:"cierre anual" tiene:adjunto es:noleido despues:2026-01-01 presupuesto`
public struct SearchExpression: Sendable, Equatable {
    public var from: [String] = [], to: [String] = [], subject: [String] = [], words: [String] = []
    public var hasAttachment = false, unread = false, flagged = false
    public var before: Date?, after: Date?

    public init(_ text: String) {
        var tokens: [String] = [], cur = "", quoted = false
        for c in text {
            if c == "\"" || c == "“" || c == "”" { quoted.toggle() }
            else if c.isWhitespace && !quoted { if !cur.isEmpty { tokens.append(cur) }; cur = "" }
            else { cur.append(c) }
        }
        if !cur.isEmpty { tokens.append(cur) }
        let df = DateFormatter(); df.locale = Locale(identifier: "en_US_POSIX"); df.dateFormat = "yyyy-MM-dd"
        for t in tokens {
            guard let colon = t.firstIndex(of: ":"), colon != t.startIndex else { words.append(t); continue }
            let key = SQLiteDB.fold(String(t[..<colon])), v = String(t[t.index(after: colon)...])
            guard !v.isEmpty else { continue }
            switch (key, SQLiteDB.fold(v)) {
            case ("de", _), ("from", _): from.append(v)
            case ("para", _), ("to", _): to.append(v)
            case ("asunto", _), ("subject", _): subject.append(v)
            case ("tiene", let f) where f.hasPrefix("adjunto"), ("has", let f) where f.hasPrefix("attach"): hasAttachment = true
            case ("es", let f) where f.hasPrefix("noleid"), ("is", let f) where f == "unread": unread = true
            case ("es", let f) where f.hasPrefix("destacad"), ("is", let f) where f == "flagged" || f == "starred": flagged = true
            case ("antes", _), ("before", _): before = df.date(from: v)
            case ("despues", _), ("after", _): after = df.date(from: v)
            default: words.append(t)
            }
        }
    }

    /// Consulta FTS5; cada palabra se busca por prefijo.
    var fts: String? {
        func q(_ s: String) -> String { "\"" + s.replacingOccurrences(of: "\"", with: "\"\"") + "\"*" }
        let parts = from.map { "sender : \(q($0))" } + to.map { "recipients : \(q($0))" } + subject.map { "subject : \(q($0))" } + words.map(q)
        return parts.isEmpty ? nil : parts.joined(separator: " AND ")
    }

    func sql(_ args: inout [SQLValue]) -> [String] {
        var out: [String] = []
        if let fts { args.append(.text(fts)); out.append("m.id IN (SELECT rowid FROM messages_fts WHERE messages_fts MATCH ?)") }
        if hasAttachment { out.append("m.has_attachments = 1") }
        if unread { out.append("m.flags & 1 = 0") }
        if flagged { out.append("m.flags & 4 != 0") }
        if let before { args.append(.date(before)); out.append("m.date < ?") }
        if let after { args.append(.date(after)); out.append("m.date >= ?") }
        return out
    }

    /// Criterios equivalentes para UID SEARCH.
    public var imapCriteria: [IMAPClient.Arg] {
        var out: [IMAPClient.Arg] = []
        let all = from + to + subject + words
        if all.contains(where: { !$0.utf8.allSatisfy { $0 < 128 } }) { out += [.raw("CHARSET UTF-8")] }
        for v in from { out += [.raw("FROM"), .string(v)] }
        for v in to { out += [.raw("TO"), .string(v)] }
        for v in subject { out += [.raw("SUBJECT"), .string(v)] }
        for v in words { out += [.raw("TEXT"), .string(v)] }
        if unread { out.append(.raw("UNSEEN")) }
        if flagged { out.append(.raw("FLAGGED")) }
        let df = DateFormatter(); df.locale = Locale(identifier: "en_US_POSIX"); df.dateFormat = "d-MMM-yyyy"
        if let before { out.append(.raw("SENTBEFORE \(df.string(from: before))")) }
        if let after { out.append(.raw("SENTSINCE \(df.string(from: after))")) }
        return out.isEmpty ? [.raw("ALL")] : out
    }
}
