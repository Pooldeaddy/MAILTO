import dnssd
import Foundation

public struct ProviderPreset: Codable, Identifiable, Hashable, Sendable {
    public var id: String
    public var name: String
    public var symbol: String
    public var domains: [String]
    public var mx: [String]
    public var auth: [AuthMethod]
    public var appendSent: Bool
    public var imap: ServerConfig
    public var smtp: ServerConfig
    public var help: String?
    public var helpURL: String?

    private struct File: Codable { var providers: [ProviderPreset] }
    public static let all: [ProviderPreset] = {
        guard let url = Bundle.module.url(forResource: "providers", withExtension: "json"), let d = try? Data(contentsOf: url),
              let f = try? JSONDecoder().decode(File.self, from: d) else { return [] }
        return f.providers
    }()
    public static var other: ProviderPreset { all.last! }
    public static func byID(_ id: String) -> ProviderPreset { all.first { $0.id == id } ?? other }
}

public enum Autoconfig {
    public static func domain(of email: String) -> String {
        email.split(separator: "@").last.map { $0.lowercased().trimmingCharacters(in: .whitespaces) } ?? ""
    }

    public static func preset(forDomain domain: String) -> ProviderPreset? {
        ProviderPreset.all.first { $0.domains.contains(domain) }
    }

    static func preset(forMX hosts: [String]) -> ProviderPreset? {
        ProviderPreset.all.first { p in p.mx.contains { suffix in hosts.contains { $0 == suffix || $0.hasSuffix("." + suffix) } } }
    }

    /// Proveedor conocido → registros MX → autoconfig del dominio → base de datos de Thunderbird → nombres habituales.
    /// Solo se consulta el dominio; la dirección nunca sale del equipo.
    public static func discover(email: String) async -> ProviderPreset? {
        let domain = domain(of: email)
        guard domain.contains("."), domain.allSatisfy({ $0.isLetter || $0.isNumber || $0 == "." || $0 == "-" }) else { return nil }
        if let p = preset(forDomain: domain) { return p }
        if let p = preset(forMX: await mxHosts(domain)) { return p }
        for url in ["https://autoconfig.\(domain)/mail/config-v1.1.xml",
                    "https://\(domain)/.well-known/autoconfig/mail/config-v1.1.xml",
                    "https://autoconfig.thunderbird.net/v1.1/\(domain)"] {
            guard let u = URL(string: url) else { continue }
            var req = URLRequest(url: u); req.timeoutInterval = 6
            if let (d, r) = try? await URLSession(configuration: .ephemeral).data(for: req),
               (r as? HTTPURLResponse)?.statusCode == 200, let p = parse(d, email: email) { return p }
        }
        return await probe(domain)
    }

    private static func probe(_ domain: String) async -> ProviderPreset? {
        async let imap = firstReachable(["imap", "mail"].map { ServerConfig(host: "\($0).\(domain)", port: 993, security: .tls) }, greeting: "* OK")
        async let smtp = firstReachable(["smtp", "mail"].flatMap {
            [ServerConfig(host: "\($0).\(domain)", port: 465, security: .tls), ServerConfig(host: "\($0).\(domain)", port: 587, security: .startTLS)]
        }, greeting: "220")
        guard let i = await imap else { return nil }
        var p = ProviderPreset.other
        p.imap = i
        p.smtp = await smtp ?? ServerConfig(host: i.host, port: 587, security: .startTLS)
        return p
    }

    private static func firstReachable(_ configs: [ServerConfig], greeting: String) async -> ServerConfig? {
        await withTaskGroup(of: (Int, Bool).self) { g in
            for (n, c) in configs.enumerated() {
                g.addTask {
                    let s = SocketStream(config: c, allowInvalidCertificate: false)
                    defer { s.close() }
                    guard (try? await s.open()) != nil, let d = try? await s.read(timeout: 6) else { return (n, false) }
                    return (n, String(decoding: d, as: UTF8.self).hasPrefix(greeting))
                }
            }
            var ok: [Int] = []
            for await (n, good) in g where good { ok.append(n) }
            return ok.min().map { configs[$0] }
        }
    }

    // MARK: XML de autoconfiguración

    private final class Parser: NSObject, XMLParserDelegate {
        struct Server { var kind = "", type = "", host = "", port = 0, socket = "", user = "", auth: [String] = [] }
        var servers: [Server] = [], current: Server?, text = ""
        func parser(_ p: XMLParser, didStartElement e: String, namespaceURI: String?, qualifiedName: String?, attributes a: [String: String]) {
            text = ""
            if e == "incomingServer" || e == "outgoingServer" { current = Server(kind: e, type: a["type"] ?? "") }
        }
        func parser(_ p: XMLParser, foundCharacters s: String) { text += s }
        func parser(_ p: XMLParser, didEndElement e: String, namespaceURI: String?, qualifiedName: String?) {
            let v = text.trimmingCharacters(in: .whitespacesAndNewlines)
            switch e {
            case "hostname": current?.host = v
            case "port": current?.port = Int(v) ?? 0
            case "socketType": current?.socket = v
            case "username": current?.user = v
            case "authentication": current?.auth.append(v)
            case "incomingServer", "outgoingServer": if let c = current { servers.append(c) }; current = nil
            default: break
            }
        }
    }

    static func parse(_ data: Data, email: String) -> ProviderPreset? {
        let d = Parser(), x = XMLParser(data: data)
        x.delegate = d
        guard x.parse() else { return nil }
        func convert(_ s: Parser.Server) -> ServerConfig? {
            // Nunca se acepta en automático una configuración sin cifrar.
            let sec: ConnectionSecurity
            switch s.socket { case "SSL": sec = .tls; case "STARTTLS": sec = .startTLS; default: return nil }
            let parts = email.split(separator: "@").map(String.init)
            let user = s.user.replacingOccurrences(of: "%EMAILADDRESS%", with: email)
                .replacingOccurrences(of: "%EMAILLOCALPART%", with: parts.first ?? "").replacingOccurrences(of: "%EMAILDOMAIN%", with: parts.last ?? "")
            return s.host.isEmpty || s.port == 0 ? nil : ServerConfig(host: s.host, port: s.port, security: sec, username: user == email || user.isEmpty ? nil : user)
        }
        guard let i = d.servers.filter({ $0.kind == "incomingServer" && $0.type == "imap" }).lazy.compactMap(convert).first,
              let o = d.servers.filter({ $0.kind == "outgoingServer" }).lazy.compactMap(convert).first else { return nil }
        if let known = ProviderPreset.all.first(where: { !$0.imap.host.isEmpty && $0.imap.host == i.host }) { return known }
        var p = ProviderPreset.other
        p.imap = i; p.smtp = o
        return p
    }

    // MARK: MX

    private final class MXBox: @unchecked Sendable {
        var hosts: [(Int, String)] = []
        var ref: DNSServiceRef?
        var done: CheckedContinuation<[String], Never>?
        func finish() {
            guard let c = done else { return }
            done = nil
            if let ref { DNSServiceRefDeallocate(ref) }
            ref = nil
            c.resume(returning: hosts.sorted { $0.0 < $1.0 }.map(\.1))
        }
    }

    static func mxHosts(_ domain: String) async -> [String] {
        let queue = DispatchQueue(label: "mailto.mx"), box = MXBox()
        return await withCheckedContinuation { c in
            queue.async {
                box.done = c
                let cb: DNSServiceQueryRecordReply = { _, flags, _, err, _, _, _, len, rdata, _, ctx in
                    let box = Unmanaged<MXBox>.fromOpaque(ctx!).takeUnretainedValue()
                    guard err == kDNSServiceErr_NoError, let rdata, len > 3 else { return box.finish() }
                    let b = [UInt8](UnsafeRawBufferPointer(start: rdata, count: Int(len)))
                    var i = 2, labels: [String] = []
                    while i < b.count, b[i] > 0, i + 1 + Int(b[i]) <= b.count {
                        labels.append(String(decoding: b[(i + 1)..<(i + 1 + Int(b[i]))], as: UTF8.self)); i += 1 + Int(b[i])
                    }
                    box.hosts.append((Int(b[0]) << 8 | Int(b[1]), labels.joined(separator: ".").lowercased()))
                    if flags & DNSServiceFlags(kDNSServiceFlagsMoreComing) == 0 { box.finish() }
                }
                let e = DNSServiceQueryRecord(&box.ref, DNSServiceFlags(kDNSServiceFlagsReturnIntermediates), 0, domain,
                                              UInt16(kDNSServiceType_MX), UInt16(kDNSServiceClass_IN), cb, Unmanaged.passUnretained(box).toOpaque())
                guard e == kDNSServiceErr_NoError, let ref = box.ref else { return box.finish() }
                DNSServiceSetDispatchQueue(ref, queue)
                queue.asyncAfter(deadline: .now() + 5) { box.finish() }
            }
        }
    }
}
