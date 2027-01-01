import AppKit
import MailCore
import UserNotifications

final class Notifier: NSObject, UNUserNotificationCenterDelegate {
    static let shared = Notifier()
    weak var app: AppModel?

    func activate(app: AppModel) {
        self.app = app
        let c = UNUserNotificationCenter.current()
        c.delegate = self
        c.setNotificationCategories([UNNotificationCategory(identifier: "correo", actions: [
            UNNotificationAction(identifier: "read", title: "Marcar como leído"),
            UNNotificationAction(identifier: "archive", title: "Archivar"),
            UNNotificationAction(identifier: "reply", title: "Responder", options: .foreground),
        ], intentIdentifiers: [])])
    }

    func requestPermission() { UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound, .badge]) { _, _ in } }

    func notify(_ list: [MessageSummary], sound: (String) -> String, prefix: String = "") {
        var heard = Set<String>()
        for m in list.prefix(5) {
            let c = UNMutableNotificationContent()
            c.title = prefix + m.from.display
            c.subtitle = m.subject
            c.body = m.snippet
            c.categoryIdentifier = "correo"
            c.threadIdentifier = m.accountID
            c.userInfo = ["id": m.id]
            // Una tanda de varios mensajes suena una vez por buzón, no cinco seguidas.
            let id = sound(m.accountID)
            if id != Sounds.none, heard.insert(m.accountID).inserted { c.sound = Sounds.fileName(id).map { UNNotificationSound(named: UNNotificationSoundName($0)) } ?? .default }
            UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: "m\(m.id)", content: c, trigger: nil))
        }
    }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent n: UNNotification) async -> UNNotificationPresentationOptions { [.banner, .sound, .list] }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive r: UNNotificationResponse) async {
        guard let id = (r.notification.request.content.userInfo["id"] as? NSNumber)?.int64Value else { return }
        let action = r.actionIdentifier
        await MainActor.run {
            guard let app = Notifier.shared.app else { return }
            Task {
                switch action {
                case "read": try? await app.service.setFlags([id], add: true, .seen)
                case "archive": _ = try? await app.service.move([id], toRole: .archive, undoWindow: 0)
                case "reply": if let m = try? await app.store.message(id: id) { app.respond(.reply, to: m) }
                default:
                    guard let m = try? await app.store.message(id: id) else { return }
                    NSApp.activate()
                    app.search = ""
                    app.selectedItem = .folder(m.folderID)
                    try? await Task.sleep(for: .milliseconds(400))
                    app.selection = [app.messages.first { $0.threadID == m.threadID }?.id ?? id]
                }
            }
        }
    }
}
