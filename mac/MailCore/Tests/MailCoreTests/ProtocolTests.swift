import Foundation
import Testing
@testable import MailCore

@Suite struct ProtocolTests {
    @Test func respuestaConLiteral() throws {
        let raw = "* 12 FETCH (UID 345 FLAGS (\\Seen $Forwarded) BODY[HEADER.FIELDS (SUBJECT FROM)] {15}\r\nSubject: (a)\r\n RFC822.SIZE 99)\r\n"
        guard case .data(let name, let n, let v) = try IMAPParser.parse([UInt8](raw.utf8)) else { Issue.record("tipo"); return }
        #expect(name == "FETCH" && n == 12)
        let items = try #require(v.first?.items)
        #expect(items[1].text == "345")
        #expect(items[5].text == "Subject: (a)\r\n ")
        #expect(items[7].text == "99")
    }

    @Test func respuestasCorruptas() {
        for s in ["* 1 FETCH (UID 1 BODY[] {999}\r\nabc)\r\n", "* 1 FETCH (((\r\n", "??\r\n", "* LIST (\\HasNoChildren) \"/\" \"sin cerrar\r\n", String(repeating: "* X " + String(repeating: "(", count: 500), count: 1)] {
            _ = try? IMAPParser.parse([UInt8](s.utf8))
        }
    }

    @Test func literalFinal() {
        #expect(IMAPParser.trailingLiteral([UInt8]("* 1 FETCH (BODY[] {42}\r\n".utf8)) == 42)
        #expect(IMAPParser.trailingLiteral([UInt8]("algo {42+}\r\n".utf8)) == 42)
        #expect(IMAPParser.trailingLiteral([UInt8]("algo {x}\r\n".utf8)) == nil)
        #expect(IMAPParser.trailingLiteral([UInt8]("}\r\n".utf8)) == nil)
    }

    @Test func buzonesUTF7() {
        #expect(MailboxName.decode("Correo &- m&AOE-s") == "Correo & más")
        for s in ["Año 2026/Facturación", "R&D", "日本", "normal"] { #expect(MailboxName.decode(MailboxName.encode(s)) == s) }
    }

    @Test func conjuntosUID() {
        #expect(IMAPClient.uidSet([5, 1, 2, 3, 9, 8]) == "1:3,5,8:9")
        #expect(IMAPClient.uidSet([]) == "")
    }

    @Test func adjuntoEnBodystructure() throws {
        let raw = #"* 1 FETCH (BODYSTRUCTURE (("text" "plain" ("charset" "utf-8") NIL NIL "7bit" 5 1 NIL NIL NIL)("application" "pdf" NIL NIL NIL "base64" 99 NIL ("attachment" ("filename" "a.pdf")) NIL) "mixed"))"#
        guard case .data(_, _, let v) = try IMAPParser.parse([UInt8]((raw + "\r\n").utf8)) else { return }
        #expect(IMAPClient.hasAttachment(v.first))
        #expect(!IMAPClient.hasAttachment(.list([.string(Data("text".utf8))])))
    }

    @Test func puntoInicialSMTP() {
        #expect(SMTPClient.dotStuff(Data(".a\r\n..b\nfin".utf8)) == Data("..a\r\n...b\r\nfin\r\n".utf8))
    }

    @Test func autoconfiguracion() throws {
        #expect(Autoconfig.preset(forDomain: "hotmail.es")?.id == "outlook")
        #expect(Autoconfig.preset(forMX: ["empresa-es.mail.protection.outlook.com"])?.id == "microsoft365")
        #expect(Autoconfig.preset(forMX: ["aspmx.l.google.com"])?.id == "google")
        #expect(Autoconfig.preset(forMX: ["fakegoogle.com"]) == nil)
        let xml = """
        <clientConfig><emailProvider id="e.es"><incomingServer type="pop3"><hostname>pop.e.es</hostname><port>995</port><socketType>SSL</socketType></incomingServer>
        <incomingServer type="imap"><hostname>imap.e.es</hostname><port>143</port><socketType>plain</socketType></incomingServer>
        <incomingServer type="imap"><hostname>imap.e.es</hostname><port>993</port><socketType>SSL</socketType><username>%EMAILLOCALPART%</username></incomingServer>
        <outgoingServer type="smtp"><hostname>smtp.e.es</hostname><port>587</port><socketType>STARTTLS</socketType><username>%EMAILADDRESS%</username></outgoingServer></emailProvider></clientConfig>
        """
        let p = try #require(Autoconfig.parse(Data(xml.utf8), email: "ana@e.es"))
        #expect(p.imap == ServerConfig(host: "imap.e.es", port: 993, security: .tls, username: "ana"))
        #expect(p.smtp == ServerConfig(host: "smtp.e.es", port: 587, security: .startTLS))
    }

    @Test func pkce() {
        // Vector del apéndice B de RFC 7636
        #expect(OAuthFlow.challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk") == "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM")
    }

    @Test func retornoOAuth() async throws {
        let l = try LoopbackListener()
        let port = try await l.start()
        defer { l.stop() }
        async let r = l.waitForCallback(timeout: 10)
        for host in ["127.0.0.1", "localhost"] {
            let (_, resp) = try await URLSession.shared.data(from: URL(string: "http://\(host):\(port)/favicon.ico")!)
            #expect((resp as? HTTPURLResponse)?.statusCode == 404)
        }
        let (d, _) = try await URLSession.shared.data(from: URL(string: "http://localhost:\(port)/?code=abc%2F1&state=s")!)
        #expect(String(decoding: d, as: UTF8.self).contains("Listo"))
        let p = try await r
        #expect(p["code"] == "abc/1" && p["state"] == "s")
    }
}
