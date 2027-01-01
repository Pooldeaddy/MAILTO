import AppKit
import SwiftUI

/// Acciones con una sola tecla en la ventana principal, además de los atajos con ⌘ de los menús.
enum KeyCommand: String, CaseIterable, Identifiable {
    case compose, reply, replyAll, forward
    case archive, junk, toggleRead, flag, pin, snooze, moveAgain, undo
    case next, previous, open, search, refresh, help

    var id: String { rawValue }
    static let groups: [(String, [KeyCommand])] = [
        ("Escribir", [.compose, .reply, .replyAll, .forward]),
        ("Mensajes seleccionados", [.archive, .junk, .toggleRead, .flag, .pin, .snooze, .moveAgain, .undo]),
        ("Moverse", [.next, .previous, .open, .search, .refresh, .help]),
    ]

    var title: String {
        switch self {
        case .compose: "Mensaje nuevo"
        case .reply: "Responder"
        case .replyAll: "Responder a todos"
        case .forward: "Reenviar"
        case .archive: "Archivar"
        case .junk: "No deseado"
        case .toggleRead: "Leído / no leído"
        case .flag: "Destacar"
        case .pin: "Fijar arriba"
        case .snooze: "Posponer hasta mañana"
        case .moveAgain: "Mover a la última carpeta usada"
        case .undo: "Deshacer la última acción"
        case .next: "Mensaje siguiente"
        case .previous: "Mensaje anterior"
        case .open: "Abrir en su ventana"
        case .search: "Buscar"
        case .refresh: "Recibir correo"
        case .help: "Ver las teclas"
        }
    }
    var standard: String {
        switch self {
        case .compose: "n"
        case .reply: "r"
        case .replyAll: "t"
        case .forward: "f"
        case .archive: "a"
        case .junk: "x"
        case .toggleRead: "l"
        case .flag: "d"
        case .pin: "p"
        case .snooze: "o"
        case .moveAgain: "m"
        case .undo: "z"
        case .next: "j"
        case .previous: "k"
        case .open: "\r"
        case .search: "b"
        case .refresh: "c"
        case .help: "?"
        }
    }
    /// Se puede mantener pulsada; las demás actúan una vez por pulsación, para no archivar media bandeja de un descuido.
    var repeats: Bool { self == .next || self == .previous }

    static func name(_ key: String) -> String { key == "\r" ? "Intro" : key == " " ? "Espacio" : key.uppercased() }
}

extension Preferences {
    func key(for c: KeyCommand) -> String { keys[c.rawValue] ?? c.standard }
    func command(for key: String) -> KeyCommand? { key.isEmpty ? nil : KeyCommand.allCases.first { self.key(for: $0) == key } }
    /// Una tecla es de una sola acción: la que la tuviera se queda sin ninguna.
    mutating func set(_ key: String, for c: KeyCommand) {
        for other in KeyCommand.allCases where other != c && self.key(for: other) == key && !key.isEmpty { keys[other.rawValue] = "" }
        keys[c.rawValue] = key == c.standard ? nil : key
    }
}

extension NSEvent {
    /// La tecla suelta, o nada si lleva modificadores (⇧ solo cuenta para símbolos como «?») o no es un carácter.
    var plainKey: String? {
        guard modifierFlags.intersection([.command, .control, .option]).isEmpty, let c = characters?.lowercased(), c.count == 1, let u = c.unicodeScalars.first else { return nil }
        if c == "\r" || c == "\u{3}" { return "\r" }
        if modifierFlags.contains(.shift), CharacterSet.letters.contains(u) { return nil }
        // Las flechas y las teclas de función llegan como caracteres de uso privado.
        return u.value > 32 && u.value != 127 && !(0xF700...0xF8FF).contains(u.value) ? c : nil
    }
    /// ⌫ o Supr
    var isDelete: Bool { (keyCode == 51 || keyCode == 117) && modifierFlags.intersection([.command, .control, .option, .shift]).isEmpty }
}

@MainActor enum KeyMonitor {
    private static var token: Any?
    static var openKeySettings: (() -> Void)?

    static func start(_ model: AppModel) {
        guard token == nil else { return }
        token = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { e in
            nonisolated(unsafe) let event = e // los monitores locales avisan siempre en el hilo principal
            return MainActor.assumeIsolated { handle(event, model) } ? nil : e
        }
    }

    private static func handle(_ e: NSEvent, _ model: AppModel) -> Bool {
        guard model.prefs.singleKeys, let w = e.window, w.identifier?.rawValue.hasPrefix("main") == true, w.attachedSheet == nil, model.isReady,
              !(w.firstResponder is NSText) else { return false } // escribiendo en un campo: son letras
        if e.isDelete {
            if !model.selection.isEmpty, !e.isARepeat { model.perform(.delete) }
            return !model.selection.isEmpty || e.isARepeat
        }
        guard let k = e.plainKey, let c = model.prefs.command(for: k) else { return false }
        if !e.isARepeat || c.repeats { run(c, model, w) }
        return true
    }

    private static func run(_ c: KeyCommand, _ m: AppModel, _ w: NSWindow) {
        let one = m.selection.count == 1, ids = Array(m.selection)
        func act(_ a: MessageAction) { if ids.isEmpty { NSSound.beep() } else { m.perform(a) } }
        switch c {
        case .compose: m.compose()
        case .reply: if one { m.respond(.reply) } else { NSSound.beep() }
        case .replyAll: if one { m.respond(.replyAll) } else { NSSound.beep() }
        case .forward: if one { m.respond(.forward) } else { NSSound.beep() }
        case .archive: act(.archive)
        case .junk: act(.junk)
        case .toggleRead: act(.toggleRead)
        case .flag: act(.flag)
        case .pin: act(.pin)
        case .snooze: act(.snooze)
        case .moveAgain: if let f = m.lastFolder(for: ids) { m.move(ids, to: f) } else { NSSound.beep() }
        case .undo: if m.toast?.canUndo == true { m.undoToast() } else { NSSound.beep() }
        case .next: m.selectNext(1)
        case .previous: m.selectNext(-1)
        case .open: if let s = m.selectedMessages.first, one { m.openDraftOrMessage(s) } else { NSSound.beep() }
        case .search: m.focusSearch = true
        case .refresh: m.refresh()
        case .help: openKeySettings?()
        }
    }
}
