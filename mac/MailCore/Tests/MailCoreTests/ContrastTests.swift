import AppKit
import Testing
import WebKit
@testable import MailCore

/// Correos con letra pensada para papel blanco, pintados por WebKit de verdad.
@MainActor struct ContrastTests {
    /// Color calculado de cada elemento con `id`, como [r, g, b].
    private func colors(_ body: String, dark: Bool, root: String = "") async throws -> [String: [Double]] {
        let w = WKWebView(frame: NSRect(x: 0, y: 0, width: 600, height: 400))
        w.appearance = NSAppearance(named: dark ? .darkAqua : .aqua)
        w.loadHTMLString("<!DOCTYPE html><html \(root)><head><style>:root{color-scheme:light dark}blockquote{color:color-mix(in srgb,currentColor 72%,transparent)}</style></head><body>\(body)</body></html>", baseURL: nil)
        for _ in 0..<200 where w.isLoading { try await Task.sleep(for: .milliseconds(25)) }
        let r = try await w.callAsyncJavaScript(ContrastScript.source + """
        ;contraste(document);contraste(document);const o={};
        for(const e of document.querySelectorAll('[id]'))o[e.id]=(getComputedStyle(e).color.match(/[\\d.]+/g)||[]).map(Number);
        return o
        """, contentWorld: .defaultClient)
        return try #require(r as? [String: [Double]])
    }
    private func light(_ c: [Double]?) -> Double { guard let c, c.count >= 3 else { return -1 }; return (0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2]) / 255 }

    @Test func seIncluyeElGuion() { #expect(ContrastScript.source.contains("prefers-color-scheme")) }

    @Test func letraOscuraEnModoOscuro() async throws {
        let c = try await colors("""
        <p id=negro style="color:black !important">a</p><p id=azul style="color:rgb(12,53,94)">a</p><font id=font color="#1F497D">a</font>
        <style>.g{color:#444!important}</style><p id=clase class=g>a</p><p id=claro style="color:#ffd0a0">a</p><p id=normal>a</p>
        """, dark: true)
        for k in ["negro", "azul", "font", "clase"] { #expect(light(c[k]) > 0.5, "\(k): \(c[k] ?? [])") }
        #expect(try #require(c["azul"])[2] > #require(c["azul"])[0]) // sigue siendo azul
        #expect(c["claro"]?.prefix(3) == [255, 208, 160]) // lo que ya se lee no se toca
        #expect(c["normal"]?.prefix(3) == [255, 255, 255])
    }

    @Test func enClaroSoloLoInvisible() async throws {
        let c = try await colors("<p id=blanco style='color:#fff'>a</p><p id=gris style='color:#888'>a</p><p id=azul style='color:rgb(12,53,94)'>a</p>", dark: false)
        #expect(light(c["blanco"]) < 0.5)
        #expect(c["gris"]?.prefix(3) == [136, 136, 136])
        #expect(c["azul"]?.prefix(3) == [12, 53, 94])
    }

    @Test func conFondoPropioNoSeToca() async throws {
        let c = try await colors("<p id=negro style='color:#000'>a</p>", dark: true, root: "data-fondo-propio")
        #expect(c["negro"]?.prefix(3) == [0, 0, 0])
    }
}
