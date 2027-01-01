import Foundation
import Testing
@testable import MailCore

/// Conexión real, sin credenciales, a los servidores de los proveedores. Se activa con MAILTO_TEST_PUBLIC=1.
@Suite(.enabled(if: ProcessInfo.processInfo.environment["MAILTO_TEST_PUBLIC"] != nil)) struct PublicServerTests {
    @Test(arguments: ProviderPreset.all.filter { !$0.imap.host.isEmpty }) func imap(_ p: ProviderPreset) async throws {
        let s = SocketStream(config: p.imap, allowInvalidCertificate: false)
        defer { s.close() }
        try await s.open()
        #expect(String(decoding: try await s.read(timeout: 15), as: UTF8.self).hasPrefix("* OK"))
    }

    @Test(arguments: ProviderPreset.all.filter { !$0.smtp.host.isEmpty }) func smtp(_ p: ProviderPreset) async throws {
        let s = SocketStream(config: p.smtp, allowInvalidCertificate: false)
        defer { s.close() }
        try await s.open()
        #expect(String(decoding: try await s.read(timeout: 15), as: UTF8.self).hasPrefix("220"))
        if p.smtp.security == .startTLS {
            try await s.write(Data("EHLO [127.0.0.1]\r\n".utf8)); _ = try await s.read(timeout: 15)
            try await s.write(Data("STARTTLS\r\n".utf8)); _ = try await s.read(timeout: 15)
            try await s.startTLS()
        }
        try await s.write(Data("EHLO [127.0.0.1]\r\n".utf8))
        #expect(String(decoding: try await s.read(timeout: 15), as: UTF8.self).contains("250"))
    }

    @Test func dominiosCorporativos() async {
        #expect(await Autoconfig.discover(email: "x@mozilla.com")?.id == "google")
        #expect(await Autoconfig.discover(email: "x@microsoft.com")?.id == "microsoft365")
        #expect(await Autoconfig.discover(email: "x@dominio-inexistente-mailto.invalid") == nil)
    }
}
