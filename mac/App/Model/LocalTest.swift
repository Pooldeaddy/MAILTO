#if DEBUG
import MailCore
import Foundation

/// `Mailto --local-test`: cuenta contra el servidor de pruebas de localhost (véase docs/DESARROLLO.md), con datos temporales.
enum LocalTest {
    static var isActive: Bool { CommandLine.arguments.contains("--local-test") }

    static func addAccountIfNeeded(_ model: AppModel) async {
        guard isActive else { return }
        var a = Account(id: "prueba-local", label: "Prueba local", displayName: "Prueba", email: "demouser@localhost.test", providerID: "other", auth: .password,
                        imap: ServerConfig(host: "localhost", port: 11143, security: .startTLS, username: "demouser"),
                        smtp: ServerConfig(host: "localhost", port: 11587, security: .startTLS, username: "demouser"))
        a.allowInvalidCertificate = true
        a.signature = "<div><b>Prueba</b></div>"
        do {
            try model.service.credentials.setPassword("demopass", account: a.id)
            try await model.service.verify(a)
            try await model.store.save(account: a)
        } catch { model.errorMessage = "Prueba local: \(error.localizedDescription)" }
    }
}
#endif
