import AppKit
import MailCore
import SwiftUI

/// Campo nativo de direcciones con fichas y autocompletado.
struct RecipientField: NSViewRepresentable {
    @Binding var recipients: [MailAddress]
    let contacts: () -> [Contact]

    final class Coordinator: NSObject, NSTokenFieldDelegate {
        var parent: RecipientField
        init(_ p: RecipientField) { parent = p }

        func tokenField(_ f: NSTokenField, completionsForSubstring s: String, indexOfToken: Int, indexOfSelectedItem sel: UnsafeMutablePointer<Int>?) -> [Any]? {
            let q = s.folding(options: [.caseInsensitive, .diacriticInsensitive], locale: nil)
            guard !q.isEmpty else { return nil }
            sel?.pointee = 0
            return parent.contacts().lazy.filter { c in
                let name = c.name.folding(options: [.caseInsensitive, .diacriticInsensitive], locale: nil)
                return c.email.hasPrefix(q) || name.hasPrefix(q) || name.contains(" " + q)
            }.prefix(8).map(\.address.full)
        }
        func tokenField(_ f: NSTokenField, representedObjectForEditing s: String) -> Any? { HeaderCoding.parseAddresses(s).first.map(Box.init) ?? s }
        func tokenField(_ f: NSTokenField, displayStringForRepresentedObject o: Any) -> String? { (o as? Box)?.address.display ?? o as? String }
        func tokenField(_ f: NSTokenField, editingStringForRepresentedObject o: Any) -> String? { (o as? Box)?.address.full ?? o as? String }
        func tokenField(_ f: NSTokenField, shouldAdd tokens: [Any], at i: Int) -> [Any] {
            // Una lista pegada se reparte en fichas.
            tokens.flatMap { t -> [Any] in
                guard let s = t as? String else { return [t] }
                let list = HeaderCoding.parseAddresses(s)
                return list.isEmpty ? [s] : list.map(Box.init)
            }
        }
        func controlTextDidChange(_ n: Notification) { if let f = n.object as? NSTokenField { sync(f) } }
        func controlTextDidEndEditing(_ n: Notification) { if let f = n.object as? NSTokenField { sync(f) } }
        private func sync(_ f: NSTokenField) {
            let list = (f.objectValue as? [Any] ?? []).flatMap { o -> [MailAddress] in
                if let b = o as? Box { return [b.address] }
                guard let s = o as? String else { return [] }
                let p = HeaderCoding.parseAddresses(s)
                // Se conserva lo incompleto para poder avisar antes de enviar.
                return p.isEmpty && !s.trimmingCharacters(in: .whitespaces).isEmpty ? [MailAddress(email: s)] : p
            }
            if list != parent.recipients { parent.recipients = list }
        }
        final class Box: NSObject { let address: MailAddress; init(_ a: MailAddress) { address = a } }
    }

    func makeCoordinator() -> Coordinator { Coordinator(self) }

    func makeNSView(context: Context) -> NSTokenField {
        let f = NSTokenField()
        f.delegate = context.coordinator
        f.isBordered = false; f.drawsBackground = false; f.focusRingType = .none
        f.font = .systemFont(ofSize: 13)
        f.tokenizingCharacterSet = CharacterSet(charactersIn: ",;")
        f.completionDelay = 0.05
        f.setContentHuggingPriority(.defaultLow, for: .horizontal)
        f.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        f.objectValue = recipients.map(Coordinator.Box.init)
        return f
    }
    func updateNSView(_ f: NSTokenField, context: Context) {
        context.coordinator.parent = self
        // Solo se reescribe si cambió desde fuera, para no interrumpir lo que se está escribiendo.
        if f.currentEditor() == nil { f.objectValue = recipients.map(Coordinator.Box.init) }
    }
}
