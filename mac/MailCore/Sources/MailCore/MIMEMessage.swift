import Foundation

public struct HeaderList: Sendable {
    public var fields: [(name: String, value: String)] = []

    public init(fields: [(name: String, value: String)] = []) { self.fields = fields }

    public init(parsing data: Data) {
        let text = String(data: data, encoding: .utf8) ?? String(data: data, encoding: .windowsCP1252) ?? ""
        for line in text.replacingOccurrences(of: "\r\n", with: "\n").split(separator: "\n", omittingEmptySubsequences: true) {
            if let c = line.first, c == " " || c == "\t" {
                if !fields.isEmpty { fields[fields.count - 1].value += " " + line.trimmingCharacters(in: .whitespaces) }
            } else if let colon = line.firstIndex(of: ":") {
                fields.append((String(line[..<colon]).trimmingCharacters(in: .whitespaces),
                               line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)))
            }
        }
    }

    public subscript(_ name: String) -> String? {
        fields.first { $0.name.caseInsensitiveCompare(name) == .orderedSame }?.value
    }
    public func decoded(_ name: String) -> String { HeaderCoding.decodeWords(self[name] ?? "") }
    public func addresses(_ name: String) -> [MailAddress] {
        fields.filter { $0.name.caseInsensitiveCompare(name) == .orderedSame }.flatMap { HeaderCoding.parseAddresses($0.value) }
    }
}

public struct MessageAttachment: Identifiable, Hashable, Sendable {
    public var id: Int
    public var filename: String
    public var mimeType: String
    public var contentID: String?
    public var isInline: Bool
    public var data: Data

    public init(id: Int, filename: String, mimeType: String, contentID: String?, isInline: Bool, data: Data) {
        self.id = id; self.filename = filename; self.mimeType = mimeType; self.contentID = contentID; self.isInline = isInline; self.data = data
    }
}

public struct ParsedMessage: Sendable {
    public var headers: HeaderList
    public var html: String?
    public var text: String?
    /// Incluye también las imágenes incrustadas (`isInline`).
    public var attachments: [MessageAttachment] = []

    public var visibleAttachments: [MessageAttachment] { attachments.filter { !$0.isInline } }

    /// Texto plano para el índice de búsqueda y el extracto.
    public var plainText: String {
        if let t = text, !t.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return t }
        return html.map(HTMLText.plainText) ?? ""
    }

    public init(headers: HeaderList) { self.headers = headers }

    public init(raw: Data) {
        let (head, body) = Self.split(raw)
        self.init(headers: HeaderList(parsing: head))
        var htmlParts: [String] = [], textParts: [String] = []
        walk(headers: headers, body: body, depth: 0, html: &htmlParts, text: &textParts)
        html = htmlParts.isEmpty ? nil : htmlParts.joined(separator: "<br>")
        text = textParts.isEmpty ? nil : textParts.joined(separator: "\n")
        // Una parte con Content-ID solo es «incrustada» si el HTML la usa de verdad.
        if let html {
            for i in attachments.indices {
                attachments[i].isInline = attachments[i].contentID.map { html.contains("cid:\($0)") } ?? false
            }
        } else {
            for i in attachments.indices { attachments[i].isInline = false }
        }
    }

    static func split(_ raw: Data) -> (Data, Data) {
        let crlf = raw.range(of: Data("\r\n\r\n".utf8)), lf = raw.range(of: Data("\n\n".utf8))
        if raw.starts(with: Data("\r\n".utf8)) { return (Data(), raw.dropFirst(2)) }
        if raw.starts(with: Data("\n".utf8)) { return (Data(), raw.dropFirst(1)) }
        let r: Range<Data.Index>? = switch (crlf, lf) {
        case let (a?, b?): a.lowerBound < b.lowerBound ? a : b
        case let (a?, nil): a
        case let (nil, b?): b
        default: nil
        }
        guard let r else { return (raw, Data()) }
        return (raw[raw.startIndex..<r.lowerBound], raw[r.upperBound...])
    }

    private mutating func walk(headers: HeaderList, body: Data, depth: Int, html: inout [String], text: inout [String]) {
        guard depth < 30 else { return }
        let (type, params) = HeaderCoding.parseParameters(headers["Content-Type"] ?? "text/plain")
        let (disposition, dparams) = HeaderCoding.parseParameters(headers["Content-Disposition"] ?? "")

        if type.hasPrefix("multipart/"), let boundary = params["boundary"], !boundary.isEmpty {
            let parts = Self.splitMultipart(body, boundary: boundary)
            if type == "multipart/alternative" {
                // Se quedan ambas versiones; varias partes HTML alternativas: gana la última (la preferida).
                var h: [String] = [], t: [String] = []
                for p in parts {
                    var ph: [String] = [], pt: [String] = []
                    let (head, inner) = Self.split(p)
                    walk(headers: HeaderList(parsing: head), body: inner, depth: depth + 1, html: &ph, text: &pt)
                    if !ph.isEmpty { h = ph }
                    if !pt.isEmpty && t.isEmpty { t = pt }
                }
                html += h; text += t
            } else {
                for p in parts {
                    let (head, inner) = Self.split(p)
                    walk(headers: HeaderList(parsing: head), body: inner, depth: depth + 1, html: &html, text: &text)
                }
            }
            return
        }

        let encoding = (headers["Content-Transfer-Encoding"] ?? "").trimmingCharacters(in: .whitespaces).lowercased()
        let data: Data = switch encoding {
        case "base64": TransferEncoding.decodeBase64(body)
        case "quoted-printable": TransferEncoding.decodeQuotedPrintable(body)
        default: Data(body)
        }
        let filename = dparams["filename"] ?? params["name"]
        let isBody = disposition != "attachment" && filename == nil
        if isBody && type == "text/html" {
            html.append(Charset.decode(data, charset: params["charset"]))
        } else if isBody && (type == "text/plain" || type.isEmpty) {
            var s = Charset.decode(data, charset: params["charset"])
            if params["format"]?.lowercased() == "flowed" { s = Self.unflow(s) }
            text.append(s)
        } else {
            let cid = headers["Content-ID"].map { $0.trimmingCharacters(in: CharacterSet(charactersIn: "<> ")) }
            var name = filename ?? ""
            if name.isEmpty {
                if type == "message/rfc822" {
                    let subject = ParsedMessage.split(data).0
                    let s = HeaderList(parsing: subject).decoded("Subject")
                    name = (s.isEmpty ? "Mensaje reenviado" : s) + ".eml"
                } else if type == "text/calendar" { name = "invitación.ics" }
                else { name = "adjunto-\(attachments.count + 1)" }
            }
            attachments.append(MessageAttachment(id: attachments.count, filename: Self.safeFilename(name),
                                                 mimeType: type, contentID: cid, isInline: false, data: data))
        }
    }

    /// Un nombre de adjunto llega de fuera: nunca debe poder escapar de la carpeta elegida.
    public static func safeFilename(_ s: String) -> String {
        var name = s.replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "\\", with: "_")
            .replacingOccurrences(of: ":", with: "_")
        name = String(name.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) && !(0x202A...0x202E).contains($0.value) && !(0x2066...0x2069).contains($0.value) })
        while name.hasPrefix(".") { name.removeFirst() }
        name = name.trimmingCharacters(in: .whitespaces)
        return name.isEmpty ? "adjunto" : String(name.prefix(200))
    }

    static func splitMultipart(_ body: Data, boundary: String) -> [Data] {
        let marker = Data(("--" + boundary).utf8)
        var parts: [Data] = [], start: Data.Index?, cursor = body.startIndex
        while let r = body.range(of: marker, in: cursor..<body.endIndex) {
            cursor = r.upperBound
            guard r.lowerBound == body.startIndex || body[r.lowerBound - 1] == 10 else { continue }
            // El delimitador ocupa la línea entera: evita confundir "abc" con "abcdef".
            var lineEnd = r.upperBound
            while lineEnd < body.endIndex, body[lineEnd] != 10 { lineEnd = body.index(after: lineEnd) }
            let rest = String(decoding: body[r.upperBound..<lineEnd], as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
            guard rest.isEmpty || rest.hasPrefix("--") else { continue }
            if let s = start {
                var end = r.lowerBound
                if end > s, body[end - 1] == 10 { end -= 1 }
                if end > s, body[end - 1] == 13 { end -= 1 }
                parts.append(body[s..<end])
            }
            if rest.hasPrefix("--") { return parts }
            start = min(lineEnd + 1, body.endIndex)
            cursor = start!
        }
        if let s = start, s < body.endIndex { parts.append(body[s...]) }
        return parts
    }

    static func unflow(_ s: String) -> String {
        var out = "", joining = false
        for raw in s.replacingOccurrences(of: "\r\n", with: "\n").split(separator: "\n", omittingEmptySubsequences: false) {
            var line = String(raw)
            if line.hasPrefix(" ") { line.removeFirst() }
            if !joining && !out.isEmpty { out += "\n" }
            out += line
            joining = line.hasSuffix(" ") && line != "-- "
        }
        return out
    }
}

// MARK: - Construcción

public enum MIMEBuilder {
    public static func makeMessageID(domain: String) -> String {
        "\(UUID().uuidString.lowercased())@\(domain.isEmpty ? "localhost" : domain)"
    }

    /// - Parameter includeBcc: solo para borradores; nunca al enviar.
    public static func build(_ draft: Draft, displayName: String, messageID: String, date: Date = Date(), includeBcc: Bool = false) -> Data {
        var head: [(String, String)] = []
        head.append(("From", HeaderCoding.encodeAddress(MailAddress(name: displayName, email: draft.fromAddress))))
        func list(_ n: String, _ a: [MailAddress]) {
            if !a.isEmpty { head.append((n, a.map(HeaderCoding.encodeAddress).joined(separator: ",\r\n "))) }
        }
        list("To", draft.to); list("Cc", draft.cc)
        if includeBcc { list("Bcc", draft.bcc) }
        head.append(("Subject", HeaderCoding.encodeWord(draft.subject.replacingOccurrences(of: "\n", with: " ").replacingOccurrences(of: "\r", with: ""))))
        head.append(("Date", HeaderCoding.formatDate(date)))
        head.append(("Message-ID", "<\(messageID)>"))
        if let r = draft.inReplyTo { head.append(("In-Reply-To", "<\(r)>")) }
        if !draft.references.isEmpty { head.append(("References", draft.references.suffix(20).map { "<\($0)>" }.joined(separator: "\r\n "))) }
        if draft.highPriority { head.append(("X-Priority", "1")); head.append(("Importance", "high")) }
        if draft.requestReceipt { head.append(("Disposition-Notification-To", draft.fromAddress)) }
        head.append(("User-Agent", "Mailto"))
        head.append(("MIME-Version", "1.0"))

        let html = draft.fullHTML
        var inline: [DraftAttachment] = [], regular: [DraftAttachment] = []
        for a in draft.attachments { if html.contains("cid:\(a.id)") { inline.append(a) } else { regular.append(a) } }

        let page = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>\(html)</body></html>"
        var content = multipart("alternative", [
            leaf("text/plain; charset=utf-8", "quoted-printable", TransferEncoding.encodeQuotedPrintable(HTMLText.plainText(html))),
            leaf("text/html; charset=utf-8", "quoted-printable", TransferEncoding.encodeQuotedPrintable(page)),
        ])
        if !inline.isEmpty { content = multipart("related", [content] + inline.map { attachment($0, inline: true) }) }
        if !regular.isEmpty { content = multipart("mixed", [content] + regular.map { attachment($0, inline: false) }) }
        return Data((head.map { "\($0.0): \($0.1)\r\n" }.joined() + content).utf8)
    }

    private static func leaf(_ type: String, _ encoding: String, _ body: String) -> String {
        "Content-Type: \(type)\r\nContent-Transfer-Encoding: \(encoding)\r\n\r\n\(body)"
    }

    private static func multipart(_ kind: String, _ parts: [String]) -> String {
        let b = "=_mailto_\(UUID().uuidString)"
        return "Content-Type: multipart/\(kind); boundary=\"\(b)\"\r\n\r\n"
            + parts.map { "--\(b)\r\n\($0)\r\n" }.joined() + "--\(b)--\r\n"
    }

    private static func attachment(_ a: DraftAttachment, inline: Bool) -> String {
        let name = ParsedMessage.safeFilename(a.filename)
        let ascii = name.unicodeScalars.map { $0.isASCII && $0 != "\"" && $0 != "\\" ? String($0) : "_" }.joined()
        let encoded = name.addingPercentEncoding(withAllowedCharacters: CharacterSet(charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._")) ?? ascii
        let star = ascii == name ? "" : ";\r\n filename*=UTF-8''\(encoded)"
        var h = "Content-Type: \(a.mimeType); name=\"\(ascii)\"\r\n"
        h += "Content-Disposition: \(inline ? "inline" : "attachment"); filename=\"\(ascii)\"\(star)\r\n"
        if inline { h += "Content-ID: <\(a.id)>\r\n" }
        return h + "Content-Transfer-Encoding: base64\r\n\r\n" + TransferEncoding.encodeBase64Lines(a.data)
    }
}
