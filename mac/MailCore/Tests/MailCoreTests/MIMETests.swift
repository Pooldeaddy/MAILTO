import Foundation
import Testing
@testable import MailCore

@Suite struct MIMETests {
    @Test func palabrasCodificadas() {
        #expect(HeaderCoding.decodeWords("=?UTF-8?Q?Facturaci=C3=B3n_de_a=C3=B1o?=") == "Facturación de año")
        #expect(HeaderCoding.decodeWords("=?iso-8859-1?B?RXNwYfFh?= hola") == "España hola")
        // El carácter «ñ» partido entre dos palabras contiguas
        #expect(HeaderCoding.decodeWords("=?utf-8?B?YcM=?= =?utf-8?B?sW8=?=") == "año")
        #expect(HeaderCoding.decodeWords("texto normal =? raro") == "texto normal =? raro")
    }

    @Test func idaYVueltaDeCabeceras() {
        for s in ["Reunión mañana a las 9 ☕️ con todo el equipo de Producción y Administración", "Plain ASCII", "日本語の件名とても長いテキストですよろしくお願いします"] {
            let encoded = HeaderCoding.encodeWord(s)
            #expect(HeaderCoding.decodeWords(encoded.replacingOccurrences(of: "\r\n ", with: " ")) == s)
            #expect(encoded.components(separatedBy: "\r\n ").allSatisfy { $0.count <= 75 } || encoded == s)
        }
    }

    @Test func direcciones() {
        let a = HeaderCoding.parseAddresses(#""Pérez, Ana" <ana@ejemplo.es>, luis@ejemplo.es (Luis), Equipo: x@y.com, z@y.com;"#)
        #expect(a.map(\.email) == ["ana@ejemplo.es", "luis@ejemplo.es", "x@y.com", "z@y.com"])
        #expect(a[0].name == "Pérez, Ana")
        #expect(a[1].name == "Luis")
        let round = HeaderCoding.parseAddresses(HeaderCoding.encodeAddress(MailAddress(name: #"Ana "La Jefa" Pérez, Dir."#, email: "a@b.c")))
        #expect(round.first?.name == #"Ana "La Jefa" Pérez, Dir."#)
    }

    @Test func inyeccionDeCabeceras() {
        var d = Draft(accountID: "a", fromAddress: "yo@ejemplo.es")
        d.subject = "Hola\r\nBcc: victima@ejemplo.es"
        d.to = [MailAddress(name: "Ana\r\nX-Mal: 1", email: "ana@ejemplo.es")]
        let h = ParsedMessage(raw: MIMEBuilder.build(d, displayName: "Yo", messageID: "x@y")).headers
        #expect(h["Bcc"] == nil)
        #expect(h["X-Mal"] == nil)
    }

    @Test func fechas() {
        #expect(HeaderCoding.parseDate("Mon, 28 Dec 2026 10:30:00 +0100 (CET)")?.timeIntervalSince1970 == 1798450200)
        #expect(HeaderCoding.parseDate("28 Dec 26 09:30 GMT")?.timeIntervalSince1970 == 1798450200)
        #expect(HeaderCoding.parseDate("basura") == nil)
        #expect(IMAPClient.parseInternalDate("28-Dec-2026 10:30:00 +0100")?.timeIntervalSince1970 == 1798450200)
    }

    @Test func parametrosRFC2231() {
        let (v, p) = HeaderCoding.parseParameters("attachment; filename*0*=UTF-8''informe%20a%C3%B1; filename*1*=o.pdf")
        #expect(v == "attachment")
        #expect(p["filename"] == "informe año.pdf")
    }

    @Test func construirYLeer() throws {
        var d = Draft(accountID: "a", fromAddress: "yo@ejemplo.es")
        d.to = [MailAddress(name: "Ñandú", email: "n@ejemplo.es")]
        d.bcc = [MailAddress(email: "oculto@ejemplo.es")]
        d.subject = "Presupuesto año 2027"
        var img = DraftAttachment(filename: "logo.png", mimeType: "image/png", data: Data([1, 2, 3])); img.id = "logo1"
        d.attachments = [img, DraftAttachment(filename: "Año fiscal.pdf", mimeType: "application/pdf", data: Data((0..<5000).map { UInt8($0 % 256) }))]
        d.bodyHTML = "<p>Hola <b>señor</b>, línea = larga \(String(repeating: "palabra ", count: 40))</p><img src=\"cid:logo1\">\n.\n..punto"
        let raw = MIMEBuilder.build(d, displayName: "José", messageID: "id@ejemplo.es")
        let p = ParsedMessage(raw: raw)
        #expect(p.headers.decoded("Subject") == d.subject)
        #expect(p.headers.addresses("From").first?.name == "José")
        #expect(p.headers["Bcc"] == nil)
        #expect(p.html?.contains(d.bodyHTML.replacingOccurrences(of: "\n", with: "\r\n")) == true)
        #expect(p.text?.contains("Hola señor") == true)
        #expect(p.visibleAttachments.map(\.filename) == ["Año fiscal.pdf"])
        #expect(p.visibleAttachments.first?.data == d.attachments[1].data)
        #expect(p.attachments.first { $0.isInline }?.contentID == "logo1")
        #expect(String(decoding: raw, as: UTF8.self).components(separatedBy: "\r\n").allSatisfy { $0.utf8.count <= 998 })
        #expect(ParsedMessage(raw: MIMEBuilder.build(d, displayName: "", messageID: "x", includeBcc: true)).headers["Bcc"] == "oculto@ejemplo.es")
    }

    @Test func mensajesDefectuosos() {
        for s in ["", "\r\n\r\n", "Subject: x", "Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\n\r\nsin cierre",
                  "Content-Type: multipart/mixed\r\n\r\nsin delimitador", "Content-Transfer-Encoding: base64\r\n\r\n!!!=", "Content-Transfer-Encoding: quoted-printable\r\n\r\nfin="] {
            _ = ParsedMessage(raw: Data(s.utf8)).plainText
        }
        #expect(ParsedMessage(raw: Data("Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\n\r\nsin cierre".utf8)).text == "sin cierre")
    }

    @Test func nombresDeAdjuntoPeligrosos() {
        #expect(ParsedMessage.safeFilename("../../.ssh/authorized_keys") == "_.._.ssh_authorized_keys")
        #expect(ParsedMessage.safeFilename("factura\u{202E}fdp.exe") == "facturafdp.exe")
        #expect(ParsedMessage.safeFilename("...") == "adjunto")
    }

    @Test func htmlATexto() {
        #expect(HTMLText.plainText("<style>p{}</style><p>Hola&nbsp;&amp; adi&oacute;s</p><!-- x --><p>Dos<br>tres</p>") == "Hola & adiós\nDos\ntres")
        #expect(HTMLText.bodyFragment("<html><head><title>x</title></head><body class='a'><p>Hola</p><script>alert(1)</script></body></html>") == "<p>Hola</p>")
        #expect(HTMLText.fromPlain("Ver https://ejemplo.es/a?b=1&c=2 <ya>").contains("<a href=\"https://ejemplo.es/a?b=1&amp;c=2\">"))
    }
}
