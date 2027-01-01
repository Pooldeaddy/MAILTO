import Foundation

public struct MailSignature: Identifiable, Codable, Hashable, Sendable {
    public var id: String = UUID().uuidString
    public var name: String
    /// Autocontenida: las imágenes van dentro, como `data:`.
    public var html: String
    public init(name: String, html: String = "") { self.name = name; self.html = html }
}

/// Las firmas del usuario y cuál usa cada cuenta.
public struct SignatureBook: Codable, Hashable, Sendable {
    public var items: [MailSignature] = []
    /// Cuenta → firma.
    public var forNew: [String: String] = [:]
    public var forReplies: [String: String] = [:]
    public init() {}

    /// Las primeras versiones guardaban una sola firma dentro de cada cuenta.
    public init(migrating accounts: [Account]) {
        for a in accounts where !a.signature.isEmpty {
            let s = items.first { $0.html == a.signature } ?? MailSignature(name: a.label, html: a.signature)
            if !items.contains(s) { items.append(s) }
            forNew[a.id] = s.id
            if a.signatureOnReplies { forReplies[a.id] = s.id }
        }
    }

    public func signature(for accountID: String, isReply: Bool) -> MailSignature? {
        let id = (isReply ? forReplies : forNew)[accountID]
        return items.first { $0.id == id && !$0.html.isEmpty }
    }

    public mutating func remove(_ id: String) {
        items.removeAll { $0.id == id }
        forNew = forNew.filter { $0.value != id }
        forReplies = forReplies.filter { $0.value != id }
    }
}

extension Draft {
    static let signatureOpening = "<div id=\"mailto-firma\">"

    /// Cambia la firma del borrador; `nil` la quita. Sus imágenes pasan a ser adjuntos con identificador, que es como viajan en el correo.
    public mutating func setSignature(_ s: MailSignature?) {
        if let old = signatureHTML { attachments.removeAll { old.contains("cid:\($0.id)") && !bodyHTML.contains("cid:\($0.id)") && !quotedHTML.contains("cid:\($0.id)") } }
        signatureID = s?.id
        signatureHTML = nil
        guard let s, !s.html.isEmpty else { return }
        let ns = s.html as NSString
        var html = "", last = 0, seen: [String: String] = [:]
        let images = try! NSRegularExpression(pattern: "data:(image/(png|jpeg|gif|webp));base64,([A-Za-z0-9+/=]+)")
        for m in images.matches(in: s.html, range: NSRange(location: 0, length: ns.length)) {
            html += ns.substring(with: NSRange(location: last, length: m.range.location - last))
            last = NSMaxRange(m.range)
            let whole = ns.substring(with: m.range)
            if let id = seen[whole] { html += "cid:\(id)"; continue }
            guard let data = Data(base64Encoded: ns.substring(with: m.range(at: 3))) else { continue }
            let ext = ns.substring(with: m.range(at: 2)).replacingOccurrences(of: "jpeg", with: "jpg")
            let a = DraftAttachment(filename: "firma-\(seen.count + 1).\(ext)", mimeType: ns.substring(with: m.range(at: 1)), data: data)
            attachments.append(a); seen[whole] = a.id
            html += "cid:\(a.id)"
        }
        signatureHTML = html + ns.substring(from: last)
    }

    /// Al reabrir un borrador, separa la firma de lo escrito. Si otro programa la ha movido o partido, se queda como texto normal.
    mutating func detachSignature() {
        guard let r = bodyHTML.range(of: Self.signatureOpening) else { return }
        var rest = String(bodyHTML[r.upperBound...]).trimmingCharacters(in: .whitespacesAndNewlines)
        guard rest.hasSuffix("</div>") else { return }
        rest.removeLast(6)
        // El cierre final debe ser el de la firma y no el de algo escrito detrás.
        var depth = 0, cursor = rest.startIndex
        while let tag = rest.range(of: "</?div\\b", options: [.regularExpression, .caseInsensitive], range: cursor..<rest.endIndex) {
            depth += rest[tag].hasPrefix("</") ? -1 : 1
            if depth < 0 { return }
            cursor = tag.upperBound
        }
        guard depth == 0 else { return }
        signatureHTML = rest
        bodyHTML = String(bodyHTML[..<r.lowerBound])
        if bodyHTML.hasSuffix("<br>") { bodyHTML.removeLast(4) }
    }

    /// Lo escrito, la firma y la cita, tal como se envían.
    var fullHTML: String {
        var html = bodyHTML
        if let s = signatureHTML, !s.isEmpty { html += "<br>" + Self.signatureOpening + s + "</div>" }
        if includeQuote && !quotedHTML.isEmpty { html += ComposeFactory.quoteMarker + quotedHTML + "</div>" }
        return html
    }
}

/// Define `contraste(documento)`, que hace legibles los correos con letra pensada para papel blanco (`shared/contraste.js`).
public enum ContrastScript {
    public static let source = Bundle.module.url(forResource: "contraste", withExtension: "js").flatMap { try? String(contentsOf: $0, encoding: .utf8) } ?? "const contraste=()=>{};"
}

/// Página del editor de firmas, común a Mac y Windows.
public enum SignatureEditorPage {
    public static func html() -> String {
        guard let u = Bundle.module.url(forResource: "editor-firma", withExtension: "html"), let s = try? String(contentsOf: u, encoding: .utf8) else { return "" }
        return s.replacingOccurrences(of: "NONCE", with: UUID().uuidString.replacingOccurrences(of: "-", with: ""))
    }
}
