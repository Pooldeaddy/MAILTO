// Fondo de la ventana del DMG, a 1x y 2x. Uso: swift fondo.swift <salida.tiff>
import AppKit
let (w, h) = (600.0, 400.0)
let reps = [1.0, 2.0].map { s -> NSBitmapImageRep in
    let r = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(w * s), pixelsHigh: Int(h * s), bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    r.size = NSSize(width: w, height: h)
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: r)
    // Claro a propósito: Finder escribe los nombres de los iconos en negro sobre un fondo de imagen.
    NSGradient(starting: NSColor(srgbRed: 0.97, green: 0.98, blue: 1, alpha: 1), ending: NSColor(srgbRed: 0.87, green: 0.92, blue: 0.99, alpha: 1))!.draw(in: NSRect(x: 0, y: 0, width: w, height: h), angle: -90)
    let p = NSBezierPath()
    p.move(to: NSPoint(x: 262, y: 210)); p.line(to: NSPoint(x: 336, y: 210))
    p.move(to: NSPoint(x: 316, y: 230)); p.line(to: NSPoint(x: 337, y: 210)); p.line(to: NSPoint(x: 316, y: 190))
    p.lineWidth = 6; p.lineCapStyle = .round; p.lineJoinStyle = .round
    NSColor(srgbRed: 0.18, green: 0.45, blue: 0.9, alpha: 0.75).setStroke(); p.stroke()
    let t = NSAttributedString(string: "Arrastra Mailto a Aplicaciones", attributes: [.font: NSFont.systemFont(ofSize: 15, weight: .medium), .foregroundColor: NSColor(white: 0.25, alpha: 1)])
    t.draw(at: NSPoint(x: (w - t.size().width) / 2, y: 62))
    NSGraphicsContext.restoreGraphicsState()
    return r
}
try NSBitmapImageRep.representationOfImageReps(in: reps, using: .tiff, properties: [:])!.write(to: URL(fileURLWithPath: CommandLine.arguments[1]))
