import AppKit
import MailCore
import SwiftUI
import UniformTypeIdentifiers

/// Convierte lo escrito en HTML de correo limpio, sin las hojas de estilo que genera Cocoa.
enum HTMLExporter {
    static func export(_ s: NSAttributedString, baseSize: CGFloat) -> (html: String, images: [DraftAttachment]) {
        var html = "", images: [DraftAttachment] = [], openLists: [String] = []
        let ns = s.string as NSString
        func closeLists(to depth: Int) { while openLists.count > depth { html += "</\(openLists.removeLast())>" } }
        var location = 0
        while location < ns.length {
            let range = ns.paragraphRange(for: NSRange(location: location, length: 0))
            location = NSMaxRange(range)
            var content = range
            while content.length > 0, let u = Unicode.Scalar(ns.character(at: NSMaxRange(content) - 1)), CharacterSet.newlines.contains(u) { content.length -= 1 }
            let style = s.attribute(.paragraphStyle, at: range.location, effectiveRange: nil) as? NSParagraphStyle
            let lists = style?.textLists ?? []
            if !lists.isEmpty {
                closeLists(to: lists.count)
                while openLists.count < lists.count {
                    let tag = lists[openLists.count].markerFormat == .decimal ? "ol" : "ul"
                    openLists.append(tag); html += "<\(tag)>"
                }
                // NSTextView escribe la viñeta como texto: «\t•\t».
                let text = ns.substring(with: content)
                if text.hasPrefix("\t"), let second = text.dropFirst().firstIndex(of: "\t") {
                    let skip = text[...second].utf16.count
                    content.location += skip; content.length -= skip
                }
                html += "<li>\(runs(s, content, baseSize, &images))</li>"
            } else {
                closeLists(to: 0)
                let align = switch style?.alignment { case .center: " style=\"text-align:center\""; case .right: " style=\"text-align:right\""; case .justified: " style=\"text-align:justify\""; default: "" }
                let inner = runs(s, content, baseSize, &images)
                html += "<div\(align)>\(inner.isEmpty ? "<br>" : inner)</div>"
            }
        }
        closeLists(to: 0)
        return (html, images)
    }

    private static func runs(_ s: NSAttributedString, _ range: NSRange, _ baseSize: CGFloat, _ images: inout [DraftAttachment]) -> String {
        guard range.length > 0 else { return "" }
        var out = ""
        var collected: [DraftAttachment] = []
        s.enumerateAttributes(in: range) { a, r, _ in
            if let att = a[.attachment] as? NSTextAttachment {
                if let (data, type, ext) = imageData(att) {
                    var d = DraftAttachment(filename: "imagen.\(ext)", mimeType: type, data: data)
                    d.id = (att.fileWrapper?.preferredFilename).flatMap { $0.hasPrefix("cid-") ? String($0.dropFirst(4)) : nil } ?? d.id
                    collected.append(d)
                    out += "<img src=\"cid:\(d.id)\" style=\"max-width:100%\">"
                }
                return
            }
            var t = HTMLText.escape((s.string as NSString).substring(with: r)).replacingOccurrences(of: "\u{2028}", with: "<br>").replacingOccurrences(of: "\t", with: "&emsp;")
            while let two = t.range(of: "  ") { t.replaceSubrange(two, with: " &nbsp;") }
            var css: [String] = []
            if let f = a[.font] as? NSFont {
                let traits = f.fontDescriptor.symbolicTraits
                if traits.contains(.bold) { t = "<b>\(t)</b>" }
                if traits.contains(.italic) { t = "<i>\(t)</i>" }
                if traits.contains(.monoSpace) { css.append("font-family:monospace") }
                if abs(f.pointSize - baseSize) > 0.5 { css.append("font-size:\(Int(f.pointSize))px") }
            }
            if (a[.underlineStyle] as? Int ?? 0) != 0, a[.link] == nil { t = "<u>\(t)</u>" }
            if (a[.strikethroughStyle] as? Int ?? 0) != 0 { t = "<s>\(t)</s>" }
            if let c = a[.foregroundColor] as? NSColor, a[.link] == nil, c.type != .catalog { css.append("color:\(Color(nsColor: c).hex)") }
            if let c = a[.backgroundColor] as? NSColor, c.type != .catalog { css.append("background-color:\(Color(nsColor: c).hex)") }
            if !css.isEmpty { t = "<span style=\"\(css.joined(separator: ";"))\">\(t)</span>" }
            if let link = (a[.link] as? URL)?.absoluteString ?? a[.link] as? String { t = "<a href=\"\(HTMLText.escape(link))\">\(t)</a>" }
            out += t
        }
        images += collected
        return out
    }

    private static func imageData(_ a: NSTextAttachment) -> (Data, String, String)? {
        if let d = a.fileWrapper?.regularFileContents {
            let ext = ((a.fileWrapper?.filename ?? a.fileWrapper?.preferredFilename ?? "") as NSString).pathExtension.lowercased()
            if let t = UTType(filenameExtension: ext), t.conforms(to: .image), !t.conforms(to: .tiff) { return (d, t.preferredMIMEType ?? "image/png", ext) }
            if let rep = NSBitmapImageRep(data: d), let png = rep.representation(using: .png, properties: [:]) { return (png, "image/png", "png") }
        }
        if let t = a.image?.tiffRepresentation, let rep = NSBitmapImageRep(data: t), let png = rep.representation(using: .png, properties: [:]) { return (png, "image/png", "png") }
        return nil
    }

    static func importHTML(_ html: String, images: [DraftAttachment], baseSize: CGFloat) -> NSAttributedString {
        guard !html.isEmpty else { return NSAttributedString() }
        // El importador de Cocoa descarga lo remoto sin preguntar: se quita antes.
        var clean = html.replacingOccurrences(of: "<(img|link|script|iframe|object|embed|video|audio|source|input)\\b(?![^>]*cid:)[^>]*>", with: "", options: [.regularExpression, .caseInsensitive])
        clean = clean.replacingOccurrences(of: "url\\([^)]*\\)", with: "none", options: [.regularExpression, .caseInsensitive])
        var placeholders: [(String, DraftAttachment)] = []
        for i in images where clean.contains("cid:\(i.id)") {
            let token = "\u{FFFC}IMG\(placeholders.count)\u{FFFC}"
            clean = clean.replacingOccurrences(of: "<img\\b[^>]*cid:\(NSRegularExpression.escapedPattern(for: i.id))[^>]*>", with: token, options: [.regularExpression, .caseInsensitive])
            placeholders.append((token, i))
        }
        clean = clean.replacingOccurrences(of: "<img\\b[^>]*>", with: "", options: [.regularExpression, .caseInsensitive])
        let doc = "<meta charset=utf-8><style>body{font:\(baseSize)px -apple-system}</style>\(clean)"
        guard let s = try? NSMutableAttributedString(data: Data(doc.utf8), options: [.documentType: NSAttributedString.DocumentType.html, .characterEncoding: String.Encoding.utf8.rawValue], documentAttributes: nil) else {
            return NSAttributedString(string: HTMLText.plainText(html))
        }
        let all = NSRange(location: 0, length: s.length)
        // Negro explícito → color dinámico, o no se leería en modo oscuro.
        s.enumerateAttribute(.foregroundColor, in: all) { v, r, _ in
            if let c = (v as? NSColor)?.usingColorSpace(.sRGB), c.redComponent + c.greenComponent + c.blueComponent < 0.05 { s.addAttribute(.foregroundColor, value: NSColor.textColor, range: r) }
            if v == nil { s.addAttribute(.foregroundColor, value: NSColor.textColor, range: r) }
        }
        for (token, img) in placeholders {
            let w = FileWrapper(regularFileWithContents: img.data)
            w.preferredFilename = "cid-\(img.id)"
            w.filename = img.filename
            let att = NSTextAttachment(fileWrapper: w)
            att.image = NSImage(data: img.data)
            let r = (s.string as NSString).range(of: token)
            if r.location != NSNotFound { s.replaceCharacters(in: r, with: NSAttributedString(attachment: att)) }
        }
        if s.string.hasSuffix("\n") { s.deleteCharacters(in: NSRange(location: s.length - 1, length: 1)) }
        return s
    }
}

@Observable final class RichTextController {
    @ObservationIgnored weak var view: NSTextView?
    var bold = false
    var italic = false
    var underline = false
    var strike = false
    var baseSize: CGFloat = 14
    /// Avanza con cada edición, para guardar el borrador con retardo.
    var revision = 0

    func refresh() {
        guard let v = view else { return }
        let a = v.typingAttributes
        let t = (a[.font] as? NSFont)?.fontDescriptor.symbolicTraits ?? []
        bold = t.contains(.bold); italic = t.contains(.italic)
        underline = (a[.underlineStyle] as? Int ?? 0) != 0
        strike = (a[.strikethroughStyle] as? Int ?? 0) != 0
    }

    private func edit(_ change: (inout [NSAttributedString.Key: Any]) -> Void) {
        guard let v = view, let storage = v.textStorage else { return }
        let r = v.selectedRange()
        if r.length > 0, v.shouldChangeText(in: r, replacementString: nil) {
            storage.beginEditing()
            storage.enumerateAttributes(in: r) { a, sub, _ in var n = a; change(&n); storage.setAttributes(n, range: sub) }
            storage.endEditing()
            v.didChangeText()
        }
        var t = v.typingAttributes; change(&t); v.typingAttributes = t
        refresh()
        v.window?.makeFirstResponder(v)
    }

    private func toggle(_ trait: NSFontTraitMask, _ on: Bool) {
        edit { a in
            let f = a[.font] as? NSFont ?? .systemFont(ofSize: self.baseSize)
            a[.font] = on ? NSFontManager.shared.convert(f, toHaveTrait: trait) : NSFontManager.shared.convert(f, toNotHaveTrait: trait)
        }
    }
    func toggleBold() { toggle(.boldFontMask, !bold) }
    func toggleItalic() { toggle(.italicFontMask, !italic) }
    func toggleUnderline() { let on = !underline; edit { $0[.underlineStyle] = on ? NSUnderlineStyle.single.rawValue : nil } }
    func toggleStrike() { let on = !strike; edit { $0[.strikethroughStyle] = on ? NSUnderlineStyle.single.rawValue : nil } }
    func setColor(_ c: NSColor?) { edit { $0[.foregroundColor] = c ?? NSColor.textColor } }
    func setSize(_ s: CGFloat) { edit { a in a[.font] = NSFontManager.shared.convert(a[.font] as? NSFont ?? .systemFont(ofSize: s), toSize: s) } }
    func setLink(_ url: String) {
        guard let v = view, let u = URL(string: url.contains(":") ? url : "https://" + url) else { return }
        if v.selectedRange().length == 0 { v.insertText(NSAttributedString(string: url, attributes: v.typingAttributes.merging([.link: u]) { $1 }), replacementRange: v.selectedRange()) }
        else { edit { $0[.link] = u } }
        v.typingAttributes[.link] = nil
    }
    func clearFormatting() {
        edit { a in a = [.font: NSFont.systemFont(ofSize: self.baseSize), .foregroundColor: NSColor.textColor] }
    }
    func align(_ a: NSTextAlignment) { guard let v = view else { return }; v.setAlignment(a, range: v.selectedRange()); revision += 1 }

    func toggleList(ordered: Bool) {
        guard let v = view, let s = v.textStorage else { return }
        let range = (s.string as NSString).paragraphRange(for: v.selectedRange())
        let current = range.location < s.length ? s.attribute(.paragraphStyle, at: range.location, effectiveRange: nil) as? NSParagraphStyle : nil
        let format: NSTextList.MarkerFormat = ordered ? .decimal : .disc
        let remove = current?.textLists.first?.markerFormat == format
        let list = NSTextList(markerFormat: format, options: 0)
        let out = NSMutableAttributedString()
        var n = 1
        let text = s.attributedSubstring(from: range)
        let pieces = (text.string as NSString)
        var loc = 0
        repeat {
            let pr = pieces.length == 0 ? NSRange(location: 0, length: 0) : pieces.paragraphRange(for: NSRange(location: loc, length: 0))
            let para = NSMutableAttributedString(attributedString: text.attributedSubstring(from: pr))
            if para.string.hasPrefix("\t"), let second = para.string.dropFirst().firstIndex(of: "\t") {
                para.deleteCharacters(in: NSRange(location: 0, length: para.string[...second].utf16.count))
            }
            let style = NSMutableParagraphStyle()
            if !remove {
                style.textLists = [list]; style.headIndent = 28; style.tabStops = [NSTextTab(textAlignment: .left, location: 11), NSTextTab(textAlignment: .left, location: 28)]
                para.insert(NSAttributedString(string: "\t\(list.marker(forItemNumber: n))\(ordered ? "." : "")\t", attributes: v.typingAttributes), at: 0)
            }
            para.addAttribute(.paragraphStyle, value: style, range: NSRange(location: 0, length: para.length))
            out.append(para); n += 1; loc = NSMaxRange(pr)
        } while loc < pieces.length
        if v.shouldChangeText(in: range, replacementString: out.string) {
            s.replaceCharacters(in: range, with: out); v.didChangeText()
            v.setSelectedRange(NSRange(location: range.location + max(0, out.length - (out.string.hasSuffix("\n") ? 1 : 0)), length: 0))
        }
        v.window?.makeFirstResponder(v)
    }

    func insert(html: String) {
        guard let v = view else { return }
        v.insertText(HTMLExporter.importHTML(html, images: [], baseSize: baseSize), replacementRange: v.selectedRange())
    }
    var plainText: String { view?.string ?? "" }
    func export() -> (html: String, images: [DraftAttachment]) { HTMLExporter.export(view?.attributedString() ?? NSAttributedString(), baseSize: baseSize) }
}

private final class ComposeTextView: NSTextView {
    var onFiles: (([URL]) -> Void)?
    /// Las imágenes soltadas se incrustan; el resto de archivos se adjuntan.
    override func performDragOperation(_ sender: any NSDraggingInfo) -> Bool {
        let urls = sender.draggingPasteboard.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL] ?? []
        let others = urls.filter { !(UTType(filenameExtension: $0.pathExtension)?.conforms(to: .image) ?? false) }
        if !others.isEmpty { onFiles?(urls); return true }
        return super.performDragOperation(sender)
    }
}

struct RichTextEditor: NSViewRepresentable {
    let controller: RichTextController
    var focused = false
    let initial: () -> NSAttributedString
    let onFiles: ([URL]) -> Void

    final class Coordinator: NSObject, NSTextViewDelegate {
        let controller: RichTextController
        init(_ c: RichTextController) { controller = c }
        func textDidChange(_ n: Notification) { controller.revision += 1 }
        func textViewDidChangeSelection(_ n: Notification) { let c = controller; DispatchQueue.main.async { c.refresh() } }
    }
    func makeCoordinator() -> Coordinator { Coordinator(controller) }

    func makeNSView(context: Context) -> NSScrollView {
        let v = ComposeTextView(usingTextLayoutManager: false)
        v.delegate = context.coordinator
        v.onFiles = onFiles
        v.isRichText = true; v.importsGraphics = true; v.allowsUndo = true
        v.isContinuousSpellCheckingEnabled = true; v.isAutomaticLinkDetectionEnabled = true
        v.isAutomaticQuoteSubstitutionEnabled = false
        v.usesFindBar = true
        v.drawsBackground = false
        v.textContainerInset = NSSize(width: 14, height: 12)
        v.autoresizingMask = [.width]; v.isVerticallyResizable = true
        v.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: .greatestFiniteMagnitude)
        v.textContainer?.widthTracksTextView = true
        v.typingAttributes = [.font: NSFont.systemFont(ofSize: controller.baseSize), .foregroundColor: NSColor.textColor]
        let start = initial()
        if start.length > 0 { v.textStorage?.setAttributedString(start) }
        v.setSelectedRange(NSRange(location: 0, length: 0))
        v.typingAttributes = [.font: NSFont.systemFont(ofSize: controller.baseSize), .foregroundColor: NSColor.textColor]
        controller.view = v
        let s = NSScrollView()
        if focused { DispatchQueue.main.asyncAfter(deadline: .now() + 0.15) { v.window?.makeFirstResponder(v) } }
        s.documentView = v; s.hasVerticalScroller = true; s.autohidesScrollers = true; s.drawsBackground = false
        return s
    }
    func updateNSView(_ s: NSScrollView, context: Context) {}
}
