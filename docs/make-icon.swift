// Genera el icono de la app: cuadrado redondeado en Mac y el mismo dibujo en un círculo en Windows.
// Uso: swift docs/make-icon.swift <carpeta appiconset> [archivo.ico]
import AppKit
import SwiftUI

func rgb(_ hex: UInt32, _ a: CGFloat = 1) -> CGColor {
    CGColor(srgbRed: CGFloat(hex >> 16 & 255) / 255, green: CGFloat(hex >> 8 & 255) / 255, blue: CGFloat(hex & 255) / 255, alpha: a)
}
func gradient(_ c: [CGColor], _ at: [CGFloat]? = nil) -> CGGradient { CGGradient(colorsSpace: CGColorSpace(name: CGColorSpace.sRGB), colors: c as CFArray, locations: at)! }

/// Dibuja en un lienzo de 1024 puntos con el origen abajo, escalado al tamaño pedido.
func draw(_ px: Int, mac: Bool) -> Data {
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px, bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    let g = NSGraphicsContext(bitmapImageRep: rep)!.cgContext
    let k = CGFloat(px) / 1024, small = px <= 48
    g.interpolationQuality = .high
    g.scaleBy(x: k, y: k)
    // Las sombras de CoreGraphics no siguen la escala del contexto.
    func shadow(_ dy: CGFloat, _ blur: CGFloat, _ alpha: CGFloat) { g.setShadow(offset: CGSize(width: 0, height: -dy * k), blur: blur * k, color: rgb(0x04122E, alpha)) }

    // Base: plantilla de iconos de macOS (824 de 1024) o círculo casi a sangre.
    let body = mac ? CGRect(x: 100, y: 100, width: 824, height: 824) : CGRect(x: 16, y: 16, width: 992, height: 992)
    let base = mac ? RoundedRectangle(cornerRadius: 186, style: .continuous).path(in: body).cgPath : CGPath(ellipseIn: body, transform: nil)
    if mac { g.saveGState(); shadow(12, 28, 0.35); g.addPath(base); g.setFillColor(rgb(0x1B62E0)); g.fillPath(); g.restoreGState() }
    g.saveGState()
    g.addPath(base); g.clip()
    g.drawLinearGradient(gradient([rgb(0x4CC2FF), rgb(0x1F7BF6), rgb(0x1846C8)], [0, 0.52, 1]), start: CGPoint(x: 512, y: body.maxY), end: CGPoint(x: 512, y: body.minY), options: [])
    g.drawRadialGradient(gradient([rgb(0xFFFFFF, 0.28), rgb(0xFFFFFF, 0)]), startCenter: CGPoint(x: 512, y: body.maxY + 40), startRadius: 0, endCenter: CGPoint(x: 512, y: body.maxY + 40), endRadius: 620, options: [])
    // Canto iluminado
    if !small { g.addPath(base); g.setStrokeColor(rgb(0xFFFFFF, 0.30)); g.setLineWidth(8); g.strokePath() }
    g.restoreGState()

    // Sobre, algo más grande en tamaños pequeños para que se distinga
    let w: CGFloat = small ? 640 : 596, h: CGFloat = small ? 440 : 408
    let e = CGRect(x: 512 - w / 2, y: 512 - h / 2 - 4, width: w, height: h), r: CGFloat = 52
    let envelope = CGPath(roundedRect: e, cornerWidth: r, cornerHeight: r, transform: nil)
    g.saveGState(); shadow(22, 44, 0.42); g.addPath(envelope); g.setFillColor(rgb(0xF4F8FF)); g.fillPath(); g.restoreGState()
    g.saveGState()
    g.addPath(envelope); g.clip()
    g.drawLinearGradient(gradient([rgb(0xFFFFFF), rgb(0xD9E6FB)]), start: CGPoint(x: 512, y: e.maxY), end: CGPoint(x: 512, y: e.minY), options: [])
    let tip = CGPoint(x: 512, y: e.minY + h * 0.40)
    // Pliegues inferiores
    g.setStrokeColor(rgb(0x9DB9E6, small ? 1 : 0.85)); g.setLineWidth(small ? 26 : 11); g.setLineCap(.round)
    g.move(to: CGPoint(x: e.minX + 8, y: e.minY + 8)); g.addLine(to: CGPoint(x: 512 - w * 0.13, y: tip.y + h * 0.10)); g.strokePath()
    g.move(to: CGPoint(x: e.maxX - 8, y: e.minY + 8)); g.addLine(to: CGPoint(x: 512 + w * 0.13, y: tip.y + h * 0.10)); g.strokePath()
    // Solapa con la punta redondeada
    let flap = CGMutablePath()
    flap.move(to: CGPoint(x: e.minX - 20, y: e.maxY + 30)); flap.addLine(to: CGPoint(x: e.minX, y: e.maxY - 26))
    flap.addArc(tangent1End: tip, tangent2End: CGPoint(x: e.maxX, y: e.maxY - 26), radius: 74)
    flap.addLine(to: CGPoint(x: e.maxX, y: e.maxY - 26)); flap.addLine(to: CGPoint(x: e.maxX + 20, y: e.maxY + 30)); flap.closeSubpath()
    g.saveGState(); shadow(small ? 20 : 12, small ? 34 : 26, small ? 0.75 : 0.40); g.addPath(flap); g.setFillColor(rgb(0xFFFFFF)); g.fillPath(); g.restoreGState()
    g.addPath(flap); g.clip()
    g.drawLinearGradient(gradient([rgb(0xFFFFFF), rgb(0xEAF2FF)]), start: CGPoint(x: 512, y: e.maxY), end: tip, options: [.drawsAfterEndLocation])
    g.restoreGState()
    g.flush()
    return rep.representation(using: .png, properties: [:])!
}

let dir = CommandLine.arguments[1]
var images: [String] = []
for pt in [16, 32, 128, 256, 512] { for scale in [1, 2] {
    let f = "icon_\(pt)@\(scale)x.png"
    try! draw(pt * scale, mac: true).write(to: URL(fileURLWithPath: "\(dir)/\(f)"))
    images.append("{\"idiom\":\"mac\",\"size\":\"\(pt)x\(pt)\",\"scale\":\"\(scale)x\",\"filename\":\"\(f)\"}")
} }
try! "{\"images\":[\(images.joined(separator: ","))],\"info\":{\"author\":\"xcode\",\"version\":1}}".write(toFile: "\(dir)/Contents.json", atomically: true, encoding: .utf8)
if CommandLine.arguments.count > 2 {
    // .ico con PNG incrustados
    let sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256], pngs = sizes.map { draw($0, mac: false) }
    func le(_ v: Int, _ n: Int) -> Data { Data((0..<n).map { UInt8(v >> (8 * $0) & 255) }) }
    var ico = le(0, 2) + le(1, 2) + le(sizes.count, 2), offset = 6 + 16 * sizes.count
    for (s, p) in zip(sizes, pngs) { ico += le(s % 256, 1) + le(s % 256, 1) + le(0, 2) + le(1, 2) + le(32, 2) + le(p.count, 4) + le(offset, 4); offset += p.count }
    pngs.forEach { ico += $0 }
    try! ico.write(to: URL(fileURLWithPath: CommandLine.arguments[2]))
}
