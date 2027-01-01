import Foundation

public enum IMAPValue: Sendable, Equatable {
    case atom(String)
    case string(Data)
    case list([IMAPValue])
    case null

    public var text: String? {
        switch self {
        case .atom(let s): s
        case .string(let d): String(data: d, encoding: .utf8) ?? String(data: d, encoding: .isoLatin1)
        default: nil
        }
    }
    public var data: Data? {
        switch self {
        case .atom(let s): Data(s.utf8)
        case .string(let d): d
        default: nil
        }
    }
    public var items: [IMAPValue]? { if case .list(let l) = self { l } else { nil } }
}

public enum IMAPResponse: Sendable {
    case continuation(String)
    case tagged(tag: String, status: String, code: String?, text: String)
    case status(String, code: String?, text: String)
    case data(name: String, number: UInt32?, values: [IMAPValue])
}

/// Analiza una respuesta completa cuyos literales `{n}\r\n…` siguen dentro del propio búfer.
public struct IMAPParser {
    private let b: [UInt8]
    private var i = 0

    public init(_ bytes: [UInt8]) { b = bytes }

    public static func parse(_ bytes: [UInt8]) throws -> IMAPResponse {
        var p = IMAPParser(bytes)
        return try p.response()
    }

    /// Longitud del literal anunciado al final de la línea, si lo hay.
    public static func trailingLiteral(_ line: [UInt8]) -> Int? {
        var e = line.count
        while e > 0, line[e - 1] == 10 || line[e - 1] == 13 { e -= 1 }
        guard e > 2, line[e - 1] == 125 else { return nil }
        var s = e - 2, value = 0, mult = 1
        if line[s] == 43 { s -= 1 }
        var digits = 0
        while s >= 0, line[s] >= 48, line[s] <= 57, digits < 10 { value += Int(line[s] - 48) * mult; mult *= 10; s -= 1; digits += 1 }
        return digits > 0 && s >= 0 && line[s] == 123 ? value : nil
    }

    private mutating func skipSpaces() { while i < b.count, b[i] == 32 { i += 1 } }

    private mutating func word() -> String {
        skipSpaces()
        let s = i
        while i < b.count, b[i] != 32, b[i] != 13, b[i] != 10 { i += 1 }
        return String(decoding: b[s..<i], as: UTF8.self)
    }

    private mutating func restOfLine() -> String {
        skipSpaces()
        var e = b.count
        while e > i, b[e - 1] == 13 || b[e - 1] == 10 { e -= 1 }
        defer { i = b.count }
        return String(decoding: b[i..<max(i, e)], as: UTF8.self)
    }

    private mutating func statusText() -> (String?, String) {
        let rest = restOfLine()
        guard rest.hasPrefix("["), let close = rest.firstIndex(of: "]") else { return (nil, rest) }
        return (String(rest[rest.index(after: rest.startIndex)..<close]),
                rest[rest.index(after: close)...].trimmingCharacters(in: .whitespaces))
    }

    private mutating func response() throws -> IMAPResponse {
        let first = word()
        if first == "+" { return .continuation(restOfLine()) }
        let second = word().uppercased()
        let statuses = ["OK", "NO", "BAD", "BYE", "PREAUTH"]
        if statuses.contains(second) {
            let (code, text) = statusText()
            return first == "*" ? .status(second, code: code, text: text) : .tagged(tag: first, status: second, code: code, text: text)
        }
        guard first == "*" else { throw MailError.protocolError(String(decoding: b.prefix(120), as: UTF8.self)) }
        if let n = UInt32(second) {
            let name = word().uppercased()
            return .data(name: name, number: n, values: try values())
        }
        return .data(name: second, number: nil, values: try values())
    }

    private mutating func values() throws -> [IMAPValue] {
        var out: [IMAPValue] = []
        while true {
            skipSpaces()
            guard i < b.count, b[i] != 13, b[i] != 10 else { return out }
            if b[i] == 41 { i += 1; continue } // paréntesis suelto de un servidor descuidado
            out.append(try value(depth: 0))
        }
    }

    private mutating func value(depth: Int) throws -> IMAPValue {
        guard depth < 100 else { throw MailError.protocolError("anidamiento excesivo") }
        skipSpaces()
        guard i < b.count else { throw MailError.protocolError("respuesta truncada") }
        switch b[i] {
        case 40: // (
            i += 1
            var items: [IMAPValue] = []
            while true {
                skipSpaces()
                guard i < b.count else { throw MailError.protocolError("lista sin cerrar") }
                if b[i] == 41 { i += 1; return .list(items) }
                items.append(try value(depth: depth + 1))
            }
        case 34: // "
            i += 1
            var s = [UInt8]()
            while i < b.count, b[i] != 34 {
                if b[i] == 92, i + 1 < b.count { i += 1 }
                s.append(b[i]); i += 1
            }
            i += 1
            return .string(Data(s))
        case 123: // {n}
            var j = i + 1, n = 0
            while j < b.count, b[j] >= 48, b[j] <= 57 { n = n * 10 + Int(b[j] - 48); j += 1 }
            while j < b.count, b[j] != 10 { j += 1 }
            let start = j + 1
            guard start <= b.count, n <= b.count - start else { throw MailError.protocolError("literal truncado") }
            i = start + n
            return .string(Data(b[start..<i]))
        default:
            let s = i
            while i < b.count {
                let c = b[i]
                if c == 91 { // BODY[HEADER.FIELDS (…)]
                    while i < b.count, b[i] != 93 { i += 1 }
                    if i < b.count { i += 1 }
                    continue
                }
                if c == 32 || c == 40 || c == 41 || c == 13 || c == 10 { break }
                i += 1
            }
            if i == s { i += 1 }
            let a = String(decoding: b[s..<min(i, b.count)], as: UTF8.self)
            return a.uppercased() == "NIL" ? .null : .atom(a)
        }
    }
}

/// Nombres de buzón en UTF-7 modificado (RFC 3501 §5.1.3).
public enum MailboxName {
    public static func decode(_ s: String) -> String {
        var out = "", it = s[...]
        while let amp = it.firstIndex(of: "&") {
            out += it[..<amp]
            guard let dash = it[amp...].firstIndex(of: "-") else { return out + it[amp...] }
            let code = it[it.index(after: amp)..<dash]
            if code.isEmpty { out += "&" } else {
                let data = TransferEncoding.decodeBase64(Data(code.replacingOccurrences(of: ",", with: "/").utf8))
                out += String(data: data, encoding: .utf16BigEndian) ?? String(it[amp...dash])
            }
            it = it[it.index(after: dash)...]
        }
        return out + it
    }

    public static func encode(_ s: String) -> String {
        var out = "", run = ""
        func flush() {
            guard !run.isEmpty else { return }
            let b64 = run.data(using: .utf16BigEndian)!.base64EncodedString()
                .replacingOccurrences(of: "/", with: ",").replacingOccurrences(of: "=", with: "")
            out += "&\(b64)-"; run = ""
        }
        for u in s.unicodeScalars {
            if u.value >= 0x20 && u.value <= 0x7E { flush(); out += u == "&" ? "&-" : String(u) } else { run.unicodeScalars.append(u) }
        }
        flush()
        return out
    }
}
