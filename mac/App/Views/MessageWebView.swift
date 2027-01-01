import MailCore
import SwiftUI
import WebKit

enum MessageHTML {
    /// El contenido de un correo no es de fiar: sin scripts, sin formularios y sin nada remoto salvo permiso.
    static func document(_ p: ParsedMessage, allowRemote: Bool, fontSize: Double, dark: Bool) -> String {
        var html = p.html ?? "<div style=\"white-space:normal\">\(HTMLText.fromPlain(p.text ?? ""))</div>"
        // <link> puede provocar conexiones (preconnect, dns-prefetch) que la política de contenido no cubre.
        html = html.replacingOccurrences(of: "<(link|base|meta)\\b[^>]*>", with: "", options: [.regularExpression, .caseInsensitive])
        for a in p.attachments where a.isInline {
            if let c = a.contentID, a.mimeType.hasPrefix("image/") {
                html = html.replacingOccurrences(of: "cid:\(c)", with: "data:\(a.mimeType);base64,\(a.data.base64EncodedString())")
            }
        }
        let remote = allowRemote ? " https: http:" : ""
        let csp = "default-src 'none'; img-src data:\(remote); style-src 'unsafe-inline'\(remote); font-src data:\(remote); form-action 'none'; frame-src 'none'; base-uri 'none'"
        // Solo se oscurecen los mensajes que no fijan sus propios colores de fondo.
        let canDark = dark && html.range(of: "bgcolor|background(-\\w+)?\\s*:|background=", options: [.regularExpression, .caseInsensitive]) == nil
        // Los demás van sobre blanco: que no se activen además sus estilos para modo oscuro, pensados para otro fondo.
        if !canDark { html = html.replacingOccurrences(of: "prefers-color-scheme\\s*:\\s*dark", with: "prefers-color-scheme:none", options: [.regularExpression, .caseInsensitive]) }
        return """
        <!DOCTYPE html><html\(canDark ? "" : " data-fondo-propio")><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="\(csp)">
        <meta name="color-scheme" content="\(canDark ? "light dark" : "light")">
        <style>:root{color-scheme:\(canDark ? "light dark" : "light")}
        html{overflow:auto hidden} /* la altura ya es la del contenido: sin barra vertical mientras crece */
        body{font:\(fontSize)px -apple-system,system-ui,sans-serif;line-height:1.5;margin:0;padding:\(canDark ? "2px 0" : "14px");overflow-wrap:break-word;\(canDark ? "" : "background:#fff;color:#1d1d1f;")}
        img{max-width:100%;height:auto}table{max-width:100%}pre{white-space:pre-wrap}
        blockquote{margin:0 0 0 .6em;padding-left:.8em;border-left:2px solid #8886;color:color-mix(in srgb,currentColor 72%,transparent)}blockquote blockquote{color:inherit}
        a{color:LinkText}</style></head><body>\(html)</body></html>
        """
    }

    static func hasRemoteContent(_ html: String) -> Bool {
        html.range(of: "(src|background|srcset)\\s*=\\s*[\"']?\\s*(https?:)?//|url\\(\\s*[\"']?\\s*(https?:)?//", options: [.regularExpression, .caseInsensitive]) != nil
    }

    static func sanitizedForPreview(_ fragment: String, fontSize: Double, attachments: [DraftAttachment], allowRemote: Bool = false, dark: Bool = true) -> String {
        var p = ParsedMessage(headers: HeaderList())
        p.html = fragment
        p.attachments = attachments.enumerated().map { MessageAttachment(id: $0, filename: $1.filename, mimeType: $1.mimeType, contentID: $1.id, isInline: fragment.contains("cid:\($1.id)"), data: $1.data) }
        return document(p, allowRemote: allowRemote, fontSize: fontSize, dark: dark)
    }
}

/// Arranca WebKit nada más abrir la app: si no, el primer mensaje tarda cerca de un segundo en pintarse.
enum WebWarmup {
    private static var view: WKWebView?
    static func start() {
        let c = WKWebViewConfiguration()
        c.websiteDataStore = .nonPersistent()
        view = WKWebView(frame: NSRect(x: 0, y: 0, width: 10, height: 10), configuration: c)
        view?.loadHTMLString("<p>.</p>", baseURL: nil)
    }
}

/// WKWebView que cede el desplazamiento vertical a la lista que lo contiene.
private final class PassthroughWebView: WKWebView {
    override func scrollWheel(with event: NSEvent) {
        if abs(event.scrollingDeltaX) > abs(event.scrollingDeltaY) { super.scrollWheel(with: event) } else { nextResponder?.scrollWheel(with: event) }
    }
}

struct MessageWebView: NSViewRepresentable {
    let html: String
    @Binding var height: CGFloat
    /// Si se indica, la vista sale sin fundido y avisa cuando está cargada, con sus imágenes: hay quien espera por ella para moverse.
    var onReady: (() -> Void)?

    private static let world = WKContentWorld.world(name: "mailto")

    final class Coordinator: NSObject, WKNavigationDelegate, WKScriptMessageHandler {
        var parent: MessageWebView
        var loaded = ""
        init(_ p: MessageWebView) { parent = p }

        func userContentController(_ c: WKUserContentController, didReceive m: WKScriptMessage) {
            if let h = m.body as? Double, h > 0, abs(parent.height - h) > 1 { parent.height = min(h, 60000) }
            reveal(m.webView)
        }

        /// El mensaje aparece ya maquetado y con su altura, no a medio cargar.
        private func reveal(_ w: WKWebView?) {
            guard let w, w.alphaValue == 0 else { return }
            if parent.onReady != nil { w.alphaValue = 1; return }
            NSAnimationContext.runAnimationGroup { c in c.duration = 0.18; w.animator().alphaValue = 1 }
        }
        func webView(_ w: WKWebView, didFinish _: WKNavigation!) { reveal(w); parent.onReady?() }

        func webView(_ w: WKWebView, decidePolicyFor a: WKNavigationAction) async -> WKNavigationActionPolicy {
            if a.navigationType == .other, a.request.url?.absoluteString == "about:blank" { return .allow }
            if a.navigationType == .linkActivated, let url = a.request.url { open(url) }
            return .cancel
        }

        private func open(_ url: URL) {
            switch url.scheme?.lowercased() {
            case "mailto": AppDelegate.model?.compose(url: url)
            case "http", "https":
                // Dominios con caracteres de otros alfabetos: truco habitual de suplantación.
                if url.host()?.contains("xn--") == true {
                    let a = NSAlert()
                    a.messageText = "¿Abrir este enlace?"
                    a.informativeText = "El dominio usa caracteres especiales que pueden imitar a otro sitio:\n\n\(url.host() ?? "")"
                    a.addButton(withTitle: "Cancelar"); a.addButton(withTitle: "Abrir")
                    guard a.runModal() == .alertSecondButtonReturn else { return }
                }
                NSWorkspace.shared.open(url)
            default: break
            }
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator(self) }

    func makeNSView(context: Context) -> WKWebView {
        let c = WKWebViewConfiguration()
        c.websiteDataStore = .nonPersistent()
        c.defaultWebpagePreferences.allowsContentJavaScript = false
        c.preferences.javaScriptCanOpenWindowsAutomatically = false
        // Script propio en un mundo aislado: mide la altura y corrige los colores que no se leerían.
        c.userContentController.addUserScript(WKUserScript(source: ContrastScript.source + """

        const colores=()=>contraste(document);colores();addEventListener('load',colores);matchMedia('(prefers-color-scheme:dark)').addEventListener('change',colores);
        const send=()=>webkit.messageHandlers.height.postMessage(Math.ceil(document.body.getBoundingClientRect().height));
        new ResizeObserver(send).observe(document.body);addEventListener('load',send);send();
        """, injectionTime: .atDocumentEnd, forMainFrameOnly: true, in: Self.world))
        c.userContentController.add(context.coordinator, contentWorld: Self.world, name: "height")
        let w = PassthroughWebView(frame: .zero, configuration: c)
        w.navigationDelegate = context.coordinator
        w.underPageBackgroundColor = .clear
        w.setValue(false, forKey: "drawsBackground")
        w.alphaValue = 0
        return w
    }

    func updateNSView(_ w: WKWebView, context: Context) {
        context.coordinator.parent = self
        if context.coordinator.loaded != html { context.coordinator.loaded = html; w.loadHTMLString(html, baseURL: nil) }
    }

    static func dismantleNSView(_ w: WKWebView, coordinator: Coordinator) {
        w.configuration.userContentController.removeAllScriptMessageHandlers()
    }
}
