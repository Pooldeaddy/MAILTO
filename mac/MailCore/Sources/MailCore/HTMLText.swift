import Foundation

public enum HTMLText {
    public static func escape(_ s: String) -> String {
        s.replacingOccurrences(of: "&", with: "&amp;").replacingOccurrences(of: "<", with: "&lt;")
            .replacingOccurrences(of: ">", with: "&gt;").replacingOccurrences(of: "\"", with: "&quot;")
    }

    private static let entities: [String: String] = [
        "amp": "&", "lt": "<", "gt": ">", "quot": "\"", "apos": "'", "nbsp": " ", "copy": "©", "reg": "®", "euro": "€",
        "aacute": "á", "eacute": "é", "iacute": "í", "oacute": "ó", "uacute": "ú", "ntilde": "ñ", "uuml": "ü",
        "Aacute": "Á", "Eacute": "É", "Iacute": "Í", "Oacute": "Ó", "Uacute": "Ú", "Ntilde": "Ñ", "ccedil": "ç",
        "iquest": "¿", "iexcl": "¡", "ndash": "–", "mdash": "—", "hellip": "…", "laquo": "«", "raquo": "»",
        "lsquo": "‘", "rsquo": "’", "ldquo": "“", "rdquo": "”", "bull": "•", "middot": "·", "zwnj": "", "shy": "",
    ]

    /// Conversión a texto en una pasada; suficiente para extractos, búsqueda y la alternativa text/plain.
    public static func plainText(_ html: String) -> String {
        var out = String.UnicodeScalarView()
        let s = Array(html.unicodeScalars)
        var i = 0, skipUntil: String?
        var lastWasSpace = true
        func newline() {
            while out.last == " " { out.removeLast() }
            out.append("\n"); lastWasSpace = true
        }
        while i < s.count {
            if s[i] == "<" {
                if i + 3 < s.count, s[i + 1] == "!", s[i + 2] == "-", s[i + 3] == "-" {
                    var j = i + 4
                    while j + 2 < s.count, !(s[j] == "-" && s[j + 1] == "-" && s[j + 2] == ">") { j += 1 }
                    i = min(j + 3, s.count); continue
                }
                var j = i + 1, quote: Unicode.Scalar?
                while j < s.count {
                    if let q = quote { if s[j] == q { quote = nil } }
                    else if s[j] == "\"" || s[j] == "'" { quote = s[j] }
                    else if s[j] == ">" { break }
                    j += 1
                }
                if j >= s.count { break }
                var name = "", k = i + 1
                while k < j, name.count < 12, s[k] == "/" || CharacterSet.alphanumerics.contains(s[k]) { name.unicodeScalars.append(s[k]); k += 1 }
                name = name.lowercased()
                i = j + 1
                if let u = skipUntil { if name == u { skipUntil = nil }; continue }
                switch name {
                case "style", "script", "head", "title": skipUntil = "/" + name
                case "br", "/p", "/div", "/tr", "/h1", "/h2", "/h3", "/h4", "/li", "/ul", "/ol", "/blockquote", "hr": newline()
                case "li": out.append(contentsOf: "• ".unicodeScalars)
                case "/td", "/th": if !lastWasSpace { out.append(" "); lastWasSpace = true }
                default: break
                }
                continue
            }
            if skipUntil != nil { i += 1; continue }
            if s[i] == "&", let end = s[i..<min(i + 12, s.count)].firstIndex(of: ";") {
                let name = String(String.UnicodeScalarView(s[(i + 1)..<end]))
                var rep: String?
                if name.hasPrefix("#x") || name.hasPrefix("#X") { rep = UInt32(name.dropFirst(2), radix: 16).flatMap(Unicode.Scalar.init).map { String($0) } }
                else if name.hasPrefix("#") { rep = UInt32(name.dropFirst()).flatMap(Unicode.Scalar.init).map { String($0) } }
                else { rep = entities[name] }
                if let rep {
                    for u in rep.unicodeScalars {
                        let isSpace = u == " " || u == "\u{A0}"
                        if isSpace { if !lastWasSpace { out.append(" ") }; lastWasSpace = true }
                        else if !isInvisible(u) { out.append(u); lastWasSpace = false }
                    }
                    i = end + 1; continue
                }
            }
            let c = s[i]
            if c == " " || c == "\n" || c == "\r" || c == "\t" || c == "\u{A0}" {
                if !lastWasSpace { out.append(" "); lastWasSpace = true }
            } else if !isInvisible(c) { out.append(c); lastWasSpace = false }
            i += 1
        }
        var result = String(out)
        while result.contains("\n\n\n") { result = result.replacingOccurrences(of: "\n\n\n", with: "\n\n") }
        return result.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// Relleno invisible con el que los boletines manipulan el extracto.
    private static func isInvisible(_ u: Unicode.Scalar) -> Bool {
        switch u.value { case 0x200B...0x200F, 0x034F, 0x00AD, 0xFEFF, 0x2060, 0x2007: true; default: false }
    }

    public static func snippet(_ text: String, limit: Int = 280) -> String {
        var words: [Substring] = [], length = 0
        for line in text.split(whereSeparator: \.isNewline) {
            let l = line.trimmingCharacters(in: .whitespaces)
            if l.hasPrefix(">") { continue }
            for w in l.split(whereSeparator: \.isWhitespace) {
                words.append(w); length += w.count + 1
                if length > limit { return words.joined(separator: " ") }
            }
        }
        return words.joined(separator: " ")
    }

    /// Texto plano a HTML con enlaces activos y citas marcadas.
    public static func fromPlain(_ text: String) -> String {
        let detector = try? NSDataDetector(types: NSTextCheckingResult.CheckingType.link.rawValue)
        var out = "", level = 0
        for raw in text.replacingOccurrences(of: "\r\n", with: "\n").split(separator: "\n", omittingEmptySubsequences: false) {
            var line = Substring(raw), depth = 0
            while line.hasPrefix(">") { depth += 1; line = line.dropFirst(); if line.hasPrefix(" ") { line = line.dropFirst() } }
            while level < depth { out += "<blockquote>"; level += 1 }
            while level > depth { out += "</blockquote>"; level -= 1 }
            let str = String(line), ns = str as NSString
            var last = 0, html = ""
            for m in detector?.matches(in: str, range: NSRange(location: 0, length: ns.length)) ?? [] {
                guard let url = m.url, ["http", "https", "mailto"].contains(url.scheme?.lowercased() ?? "") else { continue }
                html += escape(ns.substring(with: NSRange(location: last, length: m.range.location - last)))
                html += "<a href=\"\(escape(url.absoluteString))\">\(escape(ns.substring(with: m.range)))</a>"
                last = m.range.location + m.range.length
            }
            html += escape(ns.substring(from: last))
            out += html + "<br>\n"
        }
        while level > 0 { out += "</blockquote>"; level -= 1 }
        return out
    }

    /// Contenido de <body>, sin scripts, para citar un original dentro de otro mensaje.
    public static func bodyFragment(_ html: String) -> String {
        var s = html
        for tag in ["script", "title", "head(?![a-z])"] {
            s = s.replacingOccurrences(of: "<\(tag)[^>]*>[\\s\\S]*?</\(tag)\\s*>", with: "", options: [.regularExpression, .caseInsensitive])
        }
        s = s.replacingOccurrences(of: "<!DOCTYPE[^>]*>|</?(html|body|meta|link|base)(\\s[^>]*)?>", with: "", options: [.regularExpression, .caseInsensitive])
        return s.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}
