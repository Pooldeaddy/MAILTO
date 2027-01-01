import CoreFoundation
import Foundation

public enum Charset {
    public static func decode(_ data: Data, charset: String?) -> String {
        let name = (charset ?? "utf-8").trimmingCharacters(in: CharacterSet(charactersIn: "\"' ")).lowercased()
        if name.isEmpty || name == "utf-8" || name == "utf8" || name == "us-ascii" {
            if let s = String(data: data, encoding: .utf8) { return s }
            // Muchos clientes mienten al declarar la codificación: windows-1252 es la alternativa habitual.
            return String(data: data, encoding: .windowsCP1252) ?? String(decoding: data, as: UTF8.self)
        }
        // iso-8859-1 se trata como windows-1252, igual que hacen los navegadores.
        let effective = (name == "iso-8859-1" || name == "latin1") ? "windows-1252" : name
        let cf = CFStringConvertIANACharSetNameToEncoding(effective as CFString)
        if cf != kCFStringEncodingInvalidId {
            let enc = String.Encoding(rawValue: CFStringConvertEncodingToNSStringEncoding(cf))
            if let s = String(data: data, encoding: enc) { return s }
        }
        return String(data: data, encoding: .utf8) ?? String(data: data, encoding: .isoLatin1) ?? ""
    }
}

public enum TransferEncoding {
    public static func decodeBase64(_ data: Data) -> Data {
        Data(base64Encoded: data, options: .ignoreUnknownCharacters) ?? {
            // Relleno ausente o mensaje truncado: se recorta al último bloque completo.
            var clean = data.filter { b in
                (b >= 65 && b <= 90) || (b >= 97 && b <= 122) || (b >= 48 && b <= 57) || b == 43 || b == 47
            }
            if clean.count % 4 == 1 { clean.removeLast() }
            while clean.count % 4 != 0 { clean.append(61) }
            return Data(base64Encoded: clean) ?? Data()
        }()
    }

    private static func hex(_ b: UInt8) -> UInt8? {
        switch b {
        case 48...57: b - 48
        case 65...70: b - 55
        case 97...102: b - 87
        default: nil
        }
    }

    public static func decodeQuotedPrintable(_ data: Data, header: Bool = false) -> Data {
        let b = [UInt8](data)
        var out = [UInt8]()
        out.reserveCapacity(b.count)
        var i = 0
        while i < b.count {
            if b[i] == 61 { // =
                if i + 2 < b.count, let h = hex(b[i + 1]), let l = hex(b[i + 2]) {
                    out.append(h << 4 | l); i += 3; continue
                }
                // Salto de línea suave, tolerando espacios sobrantes.
                var j = i + 1
                while j < b.count, b[j] == 32 || b[j] == 9 { j += 1 }
                if j < b.count, b[j] == 13 { j += 1; if j < b.count, b[j] == 10 { j += 1 }; i = j; continue }
                if j < b.count, b[j] == 10 { i = j + 1; continue }
                if j >= b.count { break }
                out.append(61); i += 1
            } else if header && b[i] == 95 { out.append(32); i += 1 }
            else { out.append(b[i]); i += 1 }
        }
        return Data(out)
    }

    public static func encodeQuotedPrintable(_ text: String) -> String {
        var result = ""
        for (n, line) in text.replacingOccurrences(of: "\r\n", with: "\n").split(separator: "\n", omittingEmptySubsequences: false).enumerated() {
            if n > 0 { result += "\r\n" }
            let bytes = Array(line.utf8)
            var length = 0
            for (i, b) in bytes.enumerated() {
                let isTrailingSpace = (b == 32 || b == 9) && i == bytes.count - 1
                let token = (b >= 33 && b <= 126 && b != 61) || ((b == 32 || b == 9) && !isTrailingSpace)
                    ? String(UnicodeScalar(b)) : String(format: "=%02X", b)
                if length + token.count > 75 { result += "=\r\n"; length = 0 }
                result += token
                length += token.count
            }
        }
        return result
    }

    public static func encodeBase64Lines(_ data: Data) -> String {
        data.base64EncodedString(options: [.lineLength76Characters, .endLineWithCarriageReturn, .endLineWithLineFeed])
    }
}

public enum HeaderCoding {
    /// RFC 2047: decodifica palabras codificadas, uniendo las contiguas aunque partan un carácter por la mitad.
    public static func decodeWords(_ s: String) -> String {
        guard s.contains("=?") else { return s }
        guard let regex = try? NSRegularExpression(pattern: #"=\?([^?\s]+)\?([bBqQ])\?([^?]*)\?="#) else { return s }
        let ns = s as NSString
        var out = "", last = 0
        var pending = Data(), pendingCharset: String?
        func flush() {
            if !pending.isEmpty { out += Charset.decode(pending, charset: pendingCharset) }
            pending = Data(); pendingCharset = nil
        }
        for m in regex.matches(in: s, range: NSRange(location: 0, length: ns.length)) {
            let between = ns.substring(with: NSRange(location: last, length: m.range.location - last))
            let isBlank = between.allSatisfy(\.isWhitespace)
            if !(isBlank && pendingCharset != nil) { flush(); out += between }
            var charset = ns.substring(with: m.range(at: 1)).lowercased()
            if let star = charset.firstIndex(of: "*") { charset = String(charset[..<star]) }
            let payload = Data(ns.substring(with: m.range(at: 3)).utf8)
            let bytes = ns.substring(with: m.range(at: 2)).lowercased() == "b"
                ? TransferEncoding.decodeBase64(payload)
                : TransferEncoding.decodeQuotedPrintable(payload, header: true)
            if let c = pendingCharset, c != charset { flush() }
            pendingCharset = charset
            pending.append(bytes)
            last = m.range.location + m.range.length
        }
        flush()
        return out + ns.substring(from: last)
    }

    public static func encodeWord(_ s: String) -> String {
        guard s.utf8.contains(where: { $0 > 126 || $0 < 32 }) else { return s }
        var words: [String] = [], chunk = ""
        for ch in s where ch != "\r" && ch != "\n" && ch != "\r\n" {
            if chunk.utf8.count + String(ch).utf8.count > 42 { words.append(chunk); chunk = "" }
            chunk.append(ch)
        }
        if !chunk.isEmpty { words.append(chunk) }
        return words.map { "=?UTF-8?B?\(Data($0.utf8).base64EncodedString())?=" }.joined(separator: "\r\n ")
    }

    public static func encodeAddress(_ a: MailAddress) -> String {
        let email = a.email.filter { !$0.isNewline && $0 != "<" && $0 != ">" }
        guard !a.name.isEmpty else { return email }
        let encoded = encodeWord(a.name)
        if encoded != a.name { return "\(encoded) <\(email)>" }
        let escaped = a.name.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"")
        return "\"\(escaped)\" <\(email)>"
    }

    /// Lista de direcciones RFC 5322, incluidos grupos, comentarios y nombres entre comillas con comas.
    public static func parseAddresses(_ raw: String) -> [MailAddress] {
        var result: [MailAddress] = []
        var phrase = "", angle: String?, comment = "", inQuote = false, depth = 0, escaped = false
        func commit() {
            let name = decodeWords(phrase.trimmingCharacters(in: .whitespacesAndNewlines))
            if let a = angle?.trimmingCharacters(in: .whitespaces), !a.isEmpty {
                result.append(MailAddress(name: name == a ? "" : name, email: a))
            } else if name.contains("@") {
                result.append(MailAddress(name: decodeWords(comment), email: name))
            }
            phrase = ""; angle = nil; comment = ""
        }
        var inAngle = false
        for ch in raw {
            if escaped { if depth > 0 { comment.append(ch) } else { phrase.append(ch) }; escaped = false; continue }
            if ch == "\\" && (inQuote || depth > 0) { escaped = true; continue }
            if ch == "\"" && depth == 0 && !inAngle { inQuote.toggle(); continue }
            if inQuote { phrase.append(ch); continue }
            if ch == "(" && !inAngle { depth += 1; if depth == 1 { continue } }
            if ch == ")" && depth > 0 { depth -= 1; continue }
            if depth > 0 { comment.append(ch); continue }
            switch ch {
            case "<": inAngle = true; angle = ""
            case ">": inAngle = false
            case ",", ";": if inAngle { angle?.append(ch) } else { commit() }
            case ":" where !inAngle: phrase = "" // nombre de grupo
            default: if inAngle { angle?.append(ch) } else { phrase.append(ch) }
            }
        }
        commit()
        return result
    }

    /// Valor principal y parámetros, con continuaciones y codificación RFC 2231.
    public static func parseParameters(_ raw: String) -> (value: String, params: [String: String]) {
        var parts: [String] = [], current = "", inQuote = false, escaped = false
        for ch in raw {
            if escaped { current.append(ch); escaped = false; continue }
            if ch == "\\" && inQuote { escaped = true; continue }
            if ch == "\"" { inQuote.toggle(); continue }
            if ch == ";" && !inQuote { parts.append(current); current = "" } else { current.append(ch) }
        }
        parts.append(current)
        let value = parts.removeFirst().trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        var simple: [String: String] = [:]
        var segments: [String: [(Int, Bool, String)]] = [:]
        for p in parts {
            guard let eq = p.firstIndex(of: "=") else { continue }
            var key = p[..<eq].trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            let val = p[p.index(after: eq)...].trimmingCharacters(in: .whitespacesAndNewlines)
            if key.contains("*") {
                let encoded = key.hasSuffix("*")
                if encoded { key.removeLast() }
                let comps = key.split(separator: "*", maxSplits: 1)
                let index = comps.count > 1 ? Int(comps[1]) ?? 0 : 0
                segments[String(comps.first ?? ""), default: []].append((index, encoded, val))
            } else { simple[key] = decodeWords(val) }
        }
        for (key, segs) in segments {
            var data = Data(), charset: String?
            for (i, seg) in segs.sorted(by: { $0.0 < $1.0 }).enumerated() {
                var v = seg.2
                if seg.1 {
                    if i == 0 {
                        let q = v.split(separator: "'", maxSplits: 2, omittingEmptySubsequences: false)
                        if q.count == 3 { charset = String(q[0]); v = String(q[2]) }
                    }
                    data.append(percentDecode(v))
                } else { data.append(Data(v.utf8)) }
            }
            simple[key] = Charset.decode(data, charset: charset)
        }
        return (value, simple)
    }

    private static func percentDecode(_ s: String) -> Data {
        var out = Data(), it = Array(s.utf8)[...]
        while let b = it.popFirst() {
            if b == 37, it.count >= 2, let v = UInt8(String(decoding: it.prefix(2), as: UTF8.self), radix: 16) {
                out.append(v); it = it.dropFirst(2)
            } else { out.append(b) }
        }
        return out
    }

    public static func parseDate(_ raw: String) -> Date? {
        var s = raw
        if let p = s.firstIndex(of: "(") { s = String(s[..<p]) }
        s = s.trimmingCharacters(in: .whitespacesAndNewlines)
        if let comma = s.firstIndex(of: ",") { s = String(s[s.index(after: comma)...]) }
        let f = s.split(whereSeparator: \.isWhitespace).map(String.init)
        guard f.count >= 4, let day = Int(f[0]), var year = Int(f[2]) else { return nil }
        let months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"]
        guard let month = months.firstIndex(of: String(f[1].lowercased().prefix(3))) else { return nil }
        if year < 50 { year += 2000 } else if year < 100 { year += 1900 }
        let t = f[3].split(separator: ":").compactMap { Int($0) }
        guard t.count >= 2 else { return nil }
        var offset = 0
        if f.count > 4 {
            let z = f[4]
            if let sign = z.first, sign == "+" || sign == "-", z.count == 5, let n = Int(z.dropFirst()) {
                offset = (n / 100 * 3600 + n % 100 * 60) * (sign == "-" ? -1 : 1)
            } else {
                offset = ["EST": -5, "EDT": -4, "CST": -6, "CDT": -5, "MST": -7, "MDT": -6, "PST": -8, "PDT": -7][z.uppercased(), default: 0] * 3600
            }
        }
        var c = DateComponents()
        c.year = year; c.month = month + 1; c.day = day; c.hour = t[0]; c.minute = t[1]; c.second = t.count > 2 ? t[2] : 0
        c.timeZone = TimeZone(secondsFromGMT: offset)
        return Calendar(identifier: .gregorian).date(from: c)
    }

    public static func formatDate(_ date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "EEE, dd MMM yyyy HH:mm:ss Z"
        return f.string(from: date)
    }

    /// Extrae los `<id>` de References / In-Reply-To.
    public static func messageIDs(_ raw: String) -> [String] {
        var out: [String] = [], cur: String?
        for ch in raw {
            if ch == "<" { cur = "" }
            else if ch == ">" { if let c = cur, !c.isEmpty { out.append(c) }; cur = nil }
            else if !ch.isWhitespace { cur?.append(ch) }
        }
        return out
    }
}
