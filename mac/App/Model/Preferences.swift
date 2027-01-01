import MailCore
import SwiftUI

enum ReadingLayout: String, Codable, CaseIterable { case right, bottom, hidden
    var title: String { switch self { case .right: "A la derecha"; case .bottom: "Debajo"; case .hidden: "Oculto" } }
    var symbol: String { switch self { case .right: "rectangle.split.2x1"; case .bottom: "rectangle.split.1x2"; case .hidden: "rectangle" } }
}
enum ListStyleKind: String, Codable, CaseIterable { case rows, table
    var title: String { self == .rows ? "Tarjetas" : "Columnas" }
}
enum Density: String, Codable, CaseIterable { case compact, normal, roomy
    var title: String { switch self { case .compact: "Compacta"; case .normal: "Normal"; case .roomy: "Amplia" } }
    var padding: CGFloat { switch self { case .compact: 2; case .normal: 6; case .roomy: 11 } }
}
enum Appearance: String, Codable, CaseIterable { case system, light, dark
    var title: String { switch self { case .system: "Sistema"; case .light: "Claro"; case .dark: "Oscuro" } }
    var nsAppearance: NSAppearance? { switch self { case .system: nil; case .light: NSAppearance(named: .aqua); case .dark: NSAppearance(named: .darkAqua) } }
}
enum GroupBy: String, Codable, CaseIterable { case none, date, sender, account
    var title: String { switch self { case .none: "Sin agrupar"; case .date: "Por fecha"; case .sender: "Por remitente"; case .account: "Por cuenta" } }
}
enum MarkRead: String, Codable, CaseIterable { case immediately, delayed, manual
    var title: String { switch self { case .immediately: "Al abrirlo"; case .delayed: "Tras unos segundos"; case .manual: "Solo a mano" } }
}
enum RemoteImages: String, Codable, CaseIterable { case ask, always
    var title: String { self == .ask ? "Bloquear y preguntar" : "Cargar siempre" }
}
enum BadgeMode: String, Codable, CaseIterable { case inbox, none
    var title: String { self == .inbox ? "No leídos en bandejas" : "Ninguno" }
}

enum MessageAction: String, Codable, CaseIterable, Identifiable {
    case none, archive, delete, toggleRead, flag, pin, snooze, junk
    var id: String { rawValue }
    var title: String {
        switch self {
        case .none: "Ninguna"
        case .archive: "Archivar"
        case .delete: "Eliminar"
        case .toggleRead: "Leído / no leído"
        case .flag: "Destacar"
        case .pin: "Fijar"
        case .snooze: "Posponer a mañana"
        case .junk: "Correo no deseado"
        }
    }
    var symbol: String {
        switch self {
        case .none: "circle.slash"
        case .archive: "archivebox"
        case .delete: "trash"
        case .toggleRead: "envelope.badge"
        case .flag: "star"
        case .pin: "pin"
        case .snooze: "clock"
        case .junk: "xmark.bin"
        }
    }
    var tint: Color {
        switch self {
        case .delete: .red
        case .archive: .green
        case .toggleRead: .blue
        case .flag: .orange
        case .pin: .yellow
        case .snooze: .purple
        case .junk: .brown
        case .none: .gray
        }
    }
}

struct SortSettings: Codable, Hashable {
    var key: SortKey = .date
    var ascending = false
    var group: GroupBy = .date
    var threaded = true
    var unreadFirst = false
}

struct Template: Codable, Hashable, Identifiable {
    var id = UUID().uuidString
    var name = "Plantilla"
    var subject = ""
    var html = ""
}

struct Preferences: Codable, Hashable {
    var appearance: Appearance = .system
    var accentHex = ""

    // Bandeja
    var layout: ReadingLayout = .right
    var listStyle: ListStyleKind = .rows
    var density: Density = .normal
    var previewLines = 2
    var showAvatars = true
    var showAccountColor = true
    var showSize = false
    var subjectFirst = false
    var fullDates = false
    var listFontSize = 13.0
    var showFilterBar = true
    var filters: [QuickFilter] = [.unread, .flagged, .attachments, .people, .newsletters]
    var sort = SortSettings()
    var rememberPerFolder = true
    var folderSort: [String: SortSettings] = [:]
    var swipeLeading: MessageAction = .toggleRead
    var swipeTrailing: MessageAction = .archive
    var hoverActions: [MessageAction] = [.archive, .delete, .flag]
    var showUnified = true
    var hiddenFolders: Set<String> = []
    /// Carpetas favoritas, en el orden en que se muestran (`FolderKey`).
    var favorites: [String] = []
    /// Grupos desplegados de la primera sección: «inbox», «sent».
    var expandedGroups: Set<String> = []
    var moves = MoveHistory()
    /// Ya sabe que mover a una carpeta local quita el mensaje del servidor.
    var localExplained = false

    // Teclado
    var singleKeys = true
    /// Solo las cambiadas; vacía es «sin tecla».
    var keys: [String: String] = [:]

    // Lectura
    var markRead: MarkRead = .delayed
    var markReadDelay = 2.0
    var remoteImages: RemoteImages = .ask
    var trustedSenders: Set<String> = []
    var readerFontSize = 14.0
    var darkMessages = true
    var selectNextAfterAction = true

    // Redacción
    var undoSendSeconds = 10
    var composeFontSize = 14.0
    var defaultAccountID = ""
    var templates: [Template] = []
    var warnMissingAttachment = true

    // Avisos
    var notifications = true
    var notificationSound = true
    /// «» es el del sistema (ver `Sounds`).
    var sound = ""
    /// Sonido propio de un buzón; si no figura, el general.
    var accountSounds: [String: String] = [:]
    var badge: BadgeMode = .inbox

    var generalSound: String {
        get { notificationSound ? sound : Sounds.none }
        set { notificationSound = newValue != Sounds.none; if notificationSound { sound = newValue } }
    }
    func sound(for accountID: String) -> String { accountSounds[accountID] ?? generalSound }

    /// Altura fija de fila: la lista no salta cuando llega el extracto y se desplaza con fluidez.
    var rowHeight: CGFloat {
        func line(_ size: Double) -> CGFloat { NSLayoutManager().defaultLineHeight(for: .systemFont(ofSize: size)) }
        let gap: CGFloat = density == .compact ? 1 : 2
        let small = line(listFontSize - 1)
        let text = line(listFontSize) + small + gap + (previewLines > 0 ? small * CGFloat(previewLines) + gap : 0)
        return ceil(max(text, showAvatars ? (density == .compact ? 24 : 32) : 0)) + 2 * density.padding + 1
    }

    private static let storageKey = "preferencias"

    /// Superpone lo guardado sobre los valores por defecto, para que añadir opciones no borre las existentes.
    static func load() -> Preferences {
        let base = Preferences()
        guard let stored = UserDefaults.standard.data(forKey: storageKey),
              let saved = try? JSONSerialization.jsonObject(with: stored) as? [String: Any],
              let baseData = try? JSONEncoder().encode(base),
              var merged = try? JSONSerialization.jsonObject(with: baseData) as? [String: Any] else { return base }
        merged.merge(saved) { $1 }
        guard let d = try? JSONSerialization.data(withJSONObject: merged) else { return base }
        return (try? JSONDecoder().decode(Preferences.self, from: d)) ?? base
    }

    func save() {
        if let d = try? JSONEncoder().encode(self) { UserDefaults.standard.set(d, forKey: Self.storageKey) }
    }
}

extension Color {
    init?(hex: String) {
        guard hex.count == 7, let v = UInt32(hex.dropFirst(), radix: 16) else { return nil }
        self.init(red: Double(v >> 16 & 255) / 255, green: Double(v >> 8 & 255) / 255, blue: Double(v & 255) / 255)
    }
    var hex: String {
        guard let c = NSColor(self).usingColorSpace(.sRGB) else { return "#0A84FF" }
        return String(format: "#%02X%02X%02X", Int(round(c.redComponent * 255)), Int(round(c.greenComponent * 255)), Int(round(c.blueComponent * 255)))
    }
}
