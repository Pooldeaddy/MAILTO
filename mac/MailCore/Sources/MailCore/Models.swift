import Foundation

// MARK: - Cuentas

public enum AuthMethod: String, Codable, Sendable, CaseIterable {
    case password, oauthGoogle, oauthMicrosoft
}

public enum ConnectionSecurity: String, Codable, Sendable, CaseIterable {
    case tls, startTLS, none

    public var title: String {
        switch self {
        case .tls: "SSL/TLS"
        case .startTLS: "STARTTLS"
        case .none: "Sin cifrar"
        }
    }
}

public struct ServerConfig: Codable, Hashable, Sendable {
    public var host: String
    public var port: Int
    public var security: ConnectionSecurity
    /// Si es nil se usa la dirección de correo.
    public var username: String?

    public init(host: String, port: Int, security: ConnectionSecurity, username: String? = nil) {
        self.host = host; self.port = port; self.security = security; self.username = username
    }
}

public struct Account: Identifiable, Codable, Hashable, Sendable {
    public var id: String
    public var label: String
    public var displayName: String
    public var email: String
    public var aliases: [String] = []
    public var providerID: String
    public var auth: AuthMethod
    public var imap: ServerConfig
    public var smtp: ServerConfig
    /// Gmail y Microsoft guardan solos la copia en Enviados.
    public var appendSent: Bool = true
    /// Solo para migrar a `SignatureBook`.
    public var signature: String = ""
    public var signatureOnReplies: Bool = true
    public var colorHex: String = "#0A84FF"
    public var initialSyncCount: Int = 500
    public var checkIntervalMinutes: Int = 5
    public var isEnabled: Bool = true
    public var notificationsEnabled: Bool = true
    /// Solo para servidores corporativos con certificado propio; se activa a mano.
    public var allowInvalidCertificate: Bool = false

    public init(id: String = UUID().uuidString, label: String, displayName: String, email: String,
                providerID: String, auth: AuthMethod, imap: ServerConfig, smtp: ServerConfig, appendSent: Bool = true) {
        self.id = id; self.label = label; self.displayName = displayName; self.email = email
        self.providerID = providerID; self.auth = auth; self.imap = imap; self.smtp = smtp
        self.appendSent = appendSent
    }

    public var imapUser: String { imap.username.flatMap { $0.isEmpty ? nil : $0 } ?? email }
    public var smtpUser: String { smtp.username.flatMap { $0.isEmpty ? nil : $0 } ?? email }
    public var allAddresses: [String] { [email] + aliases }
}

// MARK: - Carpetas

public enum FolderRole: String, Codable, Sendable, CaseIterable {
    case inbox, drafts, sent, archive, junk, trash, all, flagged, other

    public var order: Int { Self.allCases.firstIndex(of: self) ?? 99 }
}

public struct Folder: Identifiable, Hashable, Sendable {
    public var id: Int64
    public var accountID: String
    public var path: String
    public var name: String
    public var delimiter: String
    public var role: FolderRole
    public var selectable: Bool
    public var uidValidity: UInt32
    public var highestModSeq: UInt64
    public var serverCount: Int
    public var unread: Int
    public var total: Int

    public var parentPath: String? {
        guard !delimiter.isEmpty, let r = path.range(of: delimiter, options: .backwards) else { return nil }
        return String(path[..<r.lowerBound])
    }
}

// MARK: - Mensajes

public struct MailAddress: Codable, Hashable, Sendable, Identifiable {
    public var name: String
    public var email: String
    public init(name: String = "", email: String) { self.name = name; self.email = email }
    public var id: String { email.lowercased() + "|" + name }
    public var display: String { name.isEmpty ? email : name }
    public var full: String { name.isEmpty ? email : "\(name) <\(email)>" }
}

public struct MessageFlags: OptionSet, Codable, Hashable, Sendable {
    public let rawValue: Int
    public init(rawValue: Int) { self.rawValue = rawValue }
    public static let seen = MessageFlags(rawValue: 1)
    public static let answered = MessageFlags(rawValue: 2)
    public static let flagged = MessageFlags(rawValue: 4)
    public static let draft = MessageFlags(rawValue: 8)
    public static let forwarded = MessageFlags(rawValue: 16)

    static let imapNames: [(MessageFlags, String)] = [
        (.seen, "\\Seen"), (.answered, "\\Answered"), (.flagged, "\\Flagged"),
        (.draft, "\\Draft"), (.forwarded, "$Forwarded"),
    ]

    public init(imap names: [String]) {
        var f: MessageFlags = []
        for (flag, name) in Self.imapNames where names.contains(where: { $0.caseInsensitiveCompare(name) == .orderedSame }) {
            f.insert(flag)
        }
        self = f
    }

    public var imapNames: [String] { Self.imapNames.filter { contains($0.0) }.map(\.1) }
}

public struct MessageSummary: Identifiable, Hashable, Sendable {
    public var id: Int64
    public var folderID: Int64
    public var accountID: String
    public var uid: UInt32
    public var messageID: String
    public var threadID: Int64
    public var subject: String
    public var from: MailAddress
    public var to: [MailAddress]
    public var cc: [MailAddress]
    public var date: Date
    public var size: Int
    public var flags: MessageFlags
    public var hasAttachments: Bool
    public var snippet: String
    public var isPinned: Bool
    public var snoozedUntil: Date?
    public var listUnsubscribe: String
    public var hasBody: Bool
    /// Mensajes de la conversación visibles en la consulta actual (1 si no se agrupa).
    public var threadCount: Int = 1
    public var threadUnread: Int = 0

    public var isUnread: Bool { !flags.contains(.seen) }
    public var isFlagged: Bool { flags.contains(.flagged) }
    public var isBulk: Bool { !listUnsubscribe.isEmpty }
}

/// Cabeceras recién descargadas del servidor, antes de guardarse.
public struct FetchedMessage: Sendable {
    public var uid: UInt32
    public var flags: MessageFlags
    public var date: Date
    public var size: Int
    public var subject: String
    public var from: MailAddress
    public var to: [MailAddress]
    public var cc: [MailAddress]
    public var messageID: String
    public var references: [String]
    public var listUnsubscribe: String
    public var hasAttachments: Bool

    public init(uid: UInt32, flags: MessageFlags, date: Date, size: Int, subject: String, from: MailAddress,
                to: [MailAddress], cc: [MailAddress], messageID: String, references: [String],
                listUnsubscribe: String, hasAttachments: Bool) {
        self.uid = uid; self.flags = flags; self.date = date; self.size = size; self.subject = subject
        self.from = from; self.to = to; self.cc = cc; self.messageID = messageID; self.references = references
        self.listUnsubscribe = listUnsubscribe; self.hasAttachments = hasAttachments
    }

    /// - Parameter received: cuándo llegó al buzón, si se sabe.
    init(uid: UInt32, flags: MessageFlags, received: Date?, size: Int, headers h: HeaderList, hasAttachments: Bool) {
        var date = h["Date"].flatMap(HeaderCoding.parseDate) ?? received ?? Date()
        // Una fecha falseada en el futuro dejaría el mensaje siempre arriba.
        if let received, date > received.addingTimeInterval(86400) { date = received }
        var refs = HeaderCoding.messageIDs(h["References"] ?? "")
        for r in HeaderCoding.messageIDs(h["In-Reply-To"] ?? "") where !refs.contains(r) { refs.append(r) }
        self.init(uid: uid, flags: flags, date: date, size: size, subject: h.decoded("Subject"),
                  from: h.addresses("From").first ?? h.addresses("Sender").first ?? MailAddress(email: ""), to: h.addresses("To"), cc: h.addresses("Cc"),
                  messageID: HeaderCoding.messageIDs(h["Message-ID"] ?? "").first ?? "", references: refs,
                  listUnsubscribe: h["List-Unsubscribe"] ?? "", hasAttachments: hasAttachments)
    }
}

// MARK: - Borradores y envío

public struct DraftAttachment: Codable, Hashable, Sendable, Identifiable {
    public var id: String = UUID().uuidString
    public var filename: String
    public var mimeType: String
    public var data: Data
    public init(filename: String, mimeType: String, data: Data) {
        self.filename = filename; self.mimeType = mimeType; self.data = data
    }
}

public struct Draft: Codable, Hashable, Sendable, Identifiable {
    public enum Kind: String, Codable, Sendable { case new, reply, replyAll, forward, edit }

    public var id: String = UUID().uuidString
    public var kind: Kind = .new
    public var accountID: String
    public var fromAddress: String
    public var to: [MailAddress] = []
    public var cc: [MailAddress] = []
    public var bcc: [MailAddress] = []
    public var subject: String = ""
    /// Lo que escribe el usuario.
    public var bodyHTML: String = ""
    /// Firma elegida; aparte del texto para conservar su diseño y poder cambiarla.
    public var signatureHTML: String?
    public var signatureID: String?
    /// Original citado; se conserva intacto y aparte para no estropear su formato.
    public var quotedHTML: String = ""
    public var includeQuote: Bool = true
    public var attachments: [DraftAttachment] = []
    public var inReplyTo: String?
    public var references: [String] = []
    public var originalMessageRow: Int64?
    /// Borrador del servidor al que sustituye.
    public var serverDraftRow: Int64?
    public var highPriority: Bool = false
    public var requestReceipt: Bool = false

    public init(accountID: String, fromAddress: String) {
        self.accountID = accountID; self.fromAddress = fromAddress
    }
}

public struct OutboxItem: Identifiable, Sendable, Hashable {
    public enum State: String, Sendable { case queued, sending, failed }
    public var id: String
    public var draft: Draft
    public var sendAt: Date
    public var state: State
    public var error: String?
}

public struct Contact: Hashable, Sendable, Identifiable {
    public var email: String
    public var name: String
    public var uses: Int
    public var id: String { email }
    public var address: MailAddress { MailAddress(name: name, email: email) }
    public init(email: String, name: String, uses: Int) { self.email = email; self.name = name; self.uses = uses }
}

// MARK: - Errores

public enum MailError: LocalizedError, Sendable, Equatable {
    case connection(String)
    case authentication(String)
    case server(String)
    case protocolError(String)
    case oauth(String)
    case oauthNotConfigured(String)
    case storage(String)
    case invalidRecipient(String)
    case notFound(String)

    public var errorDescription: String? {
        switch self {
        case .connection(let m): "No se pudo conectar: \(m)"
        case .authentication(let m): "El servidor rechazó el inicio de sesión: \(m)"
        case .server(let m): "El servidor respondió con un error: \(m)"
        case .protocolError(let m): "Respuesta inesperada del servidor: \(m)"
        case .oauth(let m): "No se pudo completar el inicio de sesión: \(m)"
        case .oauthNotConfigured(let p): "Falta el identificador OAuth de \(p). Añádelo en Ajustes › Avanzado."
        case .storage(let m): "Error de almacenamiento: \(m)"
        case .invalidRecipient(let m): "Destinatario no aceptado: \(m)"
        case .notFound(let m): "No encontrado: \(m)"
        }
    }
}

extension Array where Element: Equatable {
    /// Lleva un elemento al sitio que ocupa otro; los de en medio se corren.
    public func moving(_ e: Element, to target: Element) -> [Element] {
        guard e != target, let from = firstIndex(of: e), let to = firstIndex(of: target) else { return self }
        var r = self
        r.insert(r.remove(at: from), at: to)
        return r
    }
}
