import Foundation

/// Carpeta identificada por cuenta y ruta: a diferencia del número de fila, sobrevive a una resincronización.
public enum FolderKey {
    public static func make(_ f: Folder) -> String { f.accountID + "/" + f.path }

    /// Clave tras cambiar de nombre una carpeta; alcanza también a sus subcarpetas.
    public static func renamed(_ key: String, from old: String, to new: String, delimiter: String) -> String {
        if key == old { return new }
        return !delimiter.isEmpty && key.hasPrefix(old + delimiter) ? new + key.dropFirst(old.count) : key
    }
}

/// Recuerda a qué carpetas se mueven los mensajes para ofrecerlas directamente a partir de la segunda vez.
public struct MoveHistory: Codable, Hashable, Sendable {
    public struct Entry: Codable, Hashable, Sendable {
        public var folder: String
        public var times: Int
        public var last: Date
    }
    public private(set) var entries: [Entry] = []
    public init() {}

    private static let life: TimeInterval = 30 * 86400

    public mutating func record(_ folder: String, at now: Date = Date()) {
        // Una costumbre de hace meses no cuenta: se empieza de nuevo.
        let old = entries.first { $0.folder == folder && now.timeIntervalSince($0.last) < Self.life }
        entries.removeAll { $0.folder == folder }
        entries.insert(Entry(folder: folder, times: (old?.times ?? 0) + 1, last: now), at: 0)
        entries = Array(entries.prefix(60))
    }
    /// Al deshacer, ese movimiento deja de contar.
    public mutating func takeBack(_ folder: String) {
        guard let i = entries.firstIndex(where: { $0.folder == folder }) else { return }
        entries[i].times -= 1
        if entries[i].times < 1 { entries.remove(at: i) }
    }
    public mutating func rename(from old: String, to new: String, delimiter: String) {
        for i in entries.indices { entries[i].folder = FolderKey.renamed(entries[i].folder, from: old, to: new, delimiter: delimiter) }
    }
    public mutating func remove(_ folder: String) { entries.removeAll { $0.folder == folder } }

    /// Las más recientes de entre las que se han usado dos veces o más.
    public func suggestions(limit: Int = 3, now: Date = Date(), where valid: (String) -> Bool) -> [String] {
        Array(entries.filter { $0.times >= 2 && now.timeIntervalSince($0.last) < Self.life && valid($0.folder) }.sorted { $0.last > $1.last }.map(\.folder).prefix(limit))
    }
}
