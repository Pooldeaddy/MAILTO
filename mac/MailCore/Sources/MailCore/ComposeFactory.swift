import Foundation

/// Prepara respuestas, reenvíos y borradores a partir de un mensaje.
public enum ComposeFactory {
    /// Separa lo escrito de la cita para poder recuperarla intacta al reabrir un borrador.
    static let quoteMarker = "<br><div id=\"mailto-cita\">"

    static func prefixed(_ subject: String, _ prefix: String) -> String {
        let known = prefix == "Re: " ? ["re:", "rv:", "aw:"] : ["fwd:", "fw:", "rv:"]
        return known.contains { subject.lowercased().hasPrefix($0) } && !(prefix == "Re: " && subject.lowercased().hasPrefix("rv:")) ? subject : prefix + subject
    }

    /// Elige como remitente la dirección propia que recibió el mensaje.
    static func fromAddress(_ m: MessageSummary, _ account: Account) -> String {
        let received = Set((m.to + m.cc).map { $0.email.lowercased() })
        return account.allAddresses.first { received.contains($0.lowercased()) } ?? account.email
    }

    public static func new(account: Account, signature: MailSignature? = nil) -> Draft {
        var d = Draft(accountID: account.id, fromAddress: account.email)
        d.setSignature(signature)
        return d
    }

    public static func response(_ kind: Draft.Kind, to m: MessageSummary, parsed: ParsedMessage, account: Account, signature: MailSignature? = nil) -> Draft {
        var d = Draft(accountID: account.id, fromAddress: fromAddress(m, account))
        d.kind = kind
        d.originalMessageRow = m.id
        let mine = Set(account.allAddresses.map { $0.lowercased() })
        let when = DateFormatter.localizedString(from: m.date, dateStyle: .full, timeStyle: .short)
        let original = parsed.html.map(HTMLText.bodyFragment) ?? HTMLText.fromPlain(parsed.text ?? "")
        // Las imágenes incrustadas del original viajan con la cita.
        d.attachments = parsed.attachments.filter(\.isInline).map {
            var a = DraftAttachment(filename: $0.filename, mimeType: $0.mimeType, data: $0.data)
            a.id = $0.contentID ?? a.id
            return a
        }
        d.setSignature(signature)
        let e = HTMLText.escape
        if kind == .forward {
            d.subject = prefixed(m.subject, "Fwd: ")
            d.attachments += parsed.visibleAttachments.map { DraftAttachment(filename: $0.filename, mimeType: $0.mimeType, data: $0.data) }
            var head = "<b>De:</b> \(e(m.from.full))<br><b>Fecha:</b> \(e(when))<br><b>Asunto:</b> \(e(m.subject))<br><b>Para:</b> \(e(m.to.map(\.full).joined(separator: ", ")))"
            if !m.cc.isEmpty { head += "<br><b>Cc:</b> \(e(m.cc.map(\.full).joined(separator: ", ")))" }
            d.quotedHTML = "<div>---------- Mensaje reenviado ----------<br>\(head)</div><br>\(original)"
        } else {
            d.subject = prefixed(m.subject, "Re: ")
            let replyTo = parsed.headers.addresses("Reply-To")
            let isOwn = mine.contains(m.from.email.lowercased())
            d.to = isOwn ? m.to : (replyTo.isEmpty ? [m.from] : replyTo)
            if kind == .replyAll {
                var seen = mine.union(d.to.map { $0.email.lowercased() })
                d.cc = ((isOwn ? [] : m.to) + m.cc).filter { seen.insert($0.email.lowercased()).inserted }
            }
            d.inReplyTo = m.messageID.isEmpty ? nil : m.messageID
            d.references = HeaderCoding.messageIDs(parsed.headers["References"] ?? "") + (m.messageID.isEmpty ? [] : [m.messageID])
            d.quotedHTML = "<div>El \(e(when)), \(e(m.from.full)) escribió:</div><blockquote type=\"cite\" style=\"margin:0 0 0 .8ex;border-left:2px solid #ccc;padding-left:1ex\">\(original)</blockquote>"
        }
        return d
    }

    public static func edit(_ m: MessageSummary, parsed: ParsedMessage, account: Account) -> Draft {
        var d = Draft(accountID: account.id, fromAddress: account.allAddresses.contains(m.from.email) ? m.from.email : account.email)
        d.kind = .edit
        d.serverDraftRow = m.id
        d.to = m.to; d.cc = m.cc; d.bcc = parsed.headers.addresses("Bcc"); d.subject = m.subject
        d.bodyHTML = parsed.html.map(HTMLText.bodyFragment) ?? HTMLText.fromPlain(parsed.text ?? "")
        if let r = d.bodyHTML.range(of: quoteMarker) {
            var quote = String(d.bodyHTML[r.upperBound...])
            if quote.hasSuffix("</div>") { quote.removeLast(6) }
            d.quotedHTML = quote
            d.bodyHTML = String(d.bodyHTML[..<r.lowerBound])
        }
        d.detachSignature()
        d.inReplyTo = HeaderCoding.messageIDs(parsed.headers["In-Reply-To"] ?? "").first
        d.references = HeaderCoding.messageIDs(parsed.headers["References"] ?? "")
        d.attachments = parsed.attachments.map {
            var a = DraftAttachment(filename: $0.filename, mimeType: $0.mimeType, data: $0.data)
            if $0.isInline, let c = $0.contentID { a.id = c }
            return a
        }
        return d
    }

    /// `mailto:ana@ejemplo.com?subject=Hola&body=…` (RFC 6068). Los adjuntos por URL se ignoran a propósito.
    public static func mailto(_ url: URL, account: Account, signature: MailSignature? = nil) -> Draft? {
        guard url.scheme?.lowercased() == "mailto", let c = URLComponents(url: url, resolvingAgainstBaseURL: false) else { return nil }
        var d = new(account: account, signature: signature)
        d.to = HeaderCoding.parseAddresses(c.path)
        for i in c.queryItems ?? [] {
            let v = i.value ?? ""
            switch i.name.lowercased() {
            case "to": d.to += HeaderCoding.parseAddresses(v)
            case "cc": d.cc += HeaderCoding.parseAddresses(v)
            case "bcc": d.bcc += HeaderCoding.parseAddresses(v)
            case "subject": d.subject = v
            case "body": d.bodyHTML = HTMLText.fromPlain(v) + d.bodyHTML
            case "in-reply-to": d.inReplyTo = HeaderCoding.messageIDs(v).first
            default: break
            }
        }
        return d
    }
}
