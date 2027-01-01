import AppKit
import WebKit

final class MessagePrinter: NSObject, WKNavigationDelegate {
    static let shared = MessagePrinter()
    private var web: WKWebView?

    func print(_ html: String) {
        let c = WKWebViewConfiguration()
        c.websiteDataStore = .nonPersistent()
        c.defaultWebpagePreferences.allowsContentJavaScript = false
        let w = WKWebView(frame: NSRect(x: 0, y: 0, width: 595, height: 842), configuration: c)
        w.navigationDelegate = self
        web = w
        w.loadHTMLString(html, baseURL: nil)
    }

    func webView(_ w: WKWebView, didFinish navigation: WKNavigation!) {
        let info = NSPrintInfo.shared.copy() as! NSPrintInfo
        info.horizontalPagination = .fit
        info.isVerticallyCentered = false
        let op = w.printOperation(with: info)
        op.view?.frame = NSRect(x: 0, y: 0, width: info.paperSize.width, height: info.paperSize.height)
        guard let window = NSApp.keyWindow ?? NSApp.windows.first else { return }
        op.runModal(for: window, delegate: self, didRun: #selector(done), contextInfo: nil)
    }
    @objc private func done(_ op: NSPrintOperation, success: Bool, context: UnsafeMutableRawPointer?) { web = nil }
}
