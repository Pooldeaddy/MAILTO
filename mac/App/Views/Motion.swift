import AppKit
import SwiftUI

/// Un solo sitio para el ritmo de la app: movimientos cortos, sin rebotes, y que desaparecen con «Reducir movimiento» del sistema.
enum Motion {
    static var reduced: Bool {
        #if DEBUG
        if UserDefaults.standard.bool(forKey: "reducirMovimiento") { return true } // -reducirMovimiento YES
        #endif
        return NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
    }
    /// Respuesta directa a un clic o al cursor.
    static var quick: Animation? { reduced ? nil : .snappy(duration: 0.2) }
    /// Cosas que cambian de sitio o de tamaño.
    static var smooth: Animation? { reduced ? nil : .smooth(duration: 0.3) }
    /// Fundidos: no mueven nada, así que se conservan siempre.
    static let fade = Animation.easeOut(duration: 0.16)

    static func slide(_ edge: Edge) -> AnyTransition { reduced ? .opacity : .move(edge: edge).combined(with: .opacity) }
    static var pop: AnyTransition { reduced ? .opacity : .scale(scale: 0.6).combined(with: .opacity) }
}

/// Entra con un fundido y un leve ascenso al aparecer.
private struct Entrance: ViewModifier {
    let offset: CGFloat
    let delay: Double
    @State private var shown = false
    func body(content: Content) -> some View {
        content
            .opacity(shown ? 1 : 0)
            .offset(y: shown || Motion.reduced ? 0 : offset)
            .onAppear { withAnimation((Motion.reduced ? Motion.fade : .smooth(duration: 0.26)).delay(delay)) { shown = true } }
    }
}

/// Repite la entrada cada vez que cambia `key`, sin reconstruir la vista.
private struct Refresh: ViewModifier {
    let key: Int
    func body(content: Content) -> some View {
        let rise: CGFloat = Motion.reduced ? 0 : 8
        return content.keyframeAnimator(initialValue: 1.0, trigger: key) { v, p in
            v.opacity(p).offset(y: (1 - p) * rise)
        } keyframes: { _ in
            MoveKeyframe(0)
            CubicKeyframe(1, duration: 0.24)
        }
    }
}

extension View {
    func entrance(offset: CGFloat = 8, delay: Double = 0) -> some View { modifier(Entrance(offset: offset, delay: delay)) }
    func refreshes(on key: Int) -> some View { modifier(Refresh(key: key)) }
}

/// Se hunde un poco al pulsar.
struct PressableStyle: ButtonStyle {
    func makeBody(configuration c: Configuration) -> some View {
        c.label.scaleEffect(c.isPressed && !Motion.reduced ? 0.95 : 1).opacity(c.isPressed ? 0.85 : 1).animation(Motion.quick, value: c.isPressed)
    }
}

/// Indicador de espera que solo aparece si de verdad hay que esperar: en cargas de milisegundos sería un parpadeo.
struct PatientSpinner: View {
    @State private var visible = false
    var body: some View {
        ProgressView().controlSize(.small).opacity(visible ? 1 : 0)
            .task { try? await Task.sleep(for: .milliseconds(300)); if !Task.isCancelled { withAnimation(Motion.fade) { visible = true } } }
    }
}

/// Tiempo que queda para deshacer.
struct CountdownRing: View {
    let until: Date
    @State private var left = 1.0
    var body: some View {
        Circle().trim(from: 0, to: left)
            .stroke(.tint, style: StrokeStyle(lineWidth: 2, lineCap: .round))
            .rotationEffect(.degrees(-90))
            .background(Circle().stroke(.quaternary, lineWidth: 2))
            .frame(width: 14, height: 14)
            .onAppear { withAnimation(.linear(duration: max(0, until.timeIntervalSinceNow))) { left = 0 } }
            .accessibilityHidden(true)
    }
}

/// Ventana que contiene la vista, para lo que SwiftUI no deja animar.
struct WindowReader: NSViewRepresentable {
    let found: (NSWindow?) -> Void
    private final class Probe: NSView {
        var found: ((NSWindow?) -> Void)?
        override func viewDidMoveToWindow() { super.viewDidMoveToWindow(); found?(window) }
    }
    func makeNSView(context: Context) -> NSView { let v = Probe(); v.found = found; return v }
    func updateNSView(_ v: NSView, context: Context) {}
}

/// Mueve algo fotograma a fotograma, al ritmo de la pantalla.
@MainActor private final class Flight: NSObject {
    private let duration: Double
    private let step: (Double) -> Void
    private var link: CADisplayLink?
    private var last: CFTimeInterval?
    private var calm = 0, waited = 0.0, elapsed = 0.0
    private var done: CheckedContinuation<Void, Never>?

    private init(_ duration: Double, _ step: @escaping (Double) -> Void) { self.duration = duration; self.step = step }

    static func run(on screen: NSScreen, _ duration: Double, step: @escaping (Double) -> Void) async {
        let f = Flight(duration, step)
        await withCheckedContinuation { c in
            f.done = c
            // El reloj es de la pantalla y no de la ventana: el de una ventana que está fuera de la vista se para.
            f.link = screen.displayLink(target: f, selector: #selector(tick))
            f.link?.add(to: .main, forMode: .common)
            Task { try? await Task.sleep(for: .seconds(duration + 1.5)); f.finish() } // por si la pantalla se apaga a mitad
        }
    }

    @objc private func tick() {
        let now = CACurrentMediaTime(), gap = now - (last ?? now - 1)
        last = now
        // Montar la ventana atasca unos fotogramas: se espera a que vayan seguidos, y un atasco a mitad pausa el movimiento en vez de saltárselo.
        if calm < 2, waited < 0.4 { calm = gap < 0.03 ? calm + 1 : 0; waited += min(gap, 0.1); return }
        elapsed += min(gap, 0.034)
        let t = min(1, elapsed / duration)
        step(t)
        if t >= 1 { finish() }
    }

    private func finish() {
        guard let c = done else { return }
        done = nil
        link?.invalidate()
        c.resume()
    }
}

/// macOS no deja que una ventana con título pase de la barra de menús ni se esconda del todo por abajo. Aquí se levanta ese límite solo para la que está volando.
@MainActor private enum OpenSky {
    static weak var flying: NSWindow? { didSet { _ = installed } }
    private static let installed: Void = {
        let name = #selector(NSWindow.constrainFrameRect(_:to:))
        guard let m = class_getInstanceMethod(NSWindow.self, name) else { return }
        typealias Original = @convention(c) (NSWindow, Selector, NSRect, NSScreen?) -> NSRect
        let original = unsafeBitCast(method_getImplementation(m), to: Original.self)
        let open: @convention(block) (NSWindow, NSRect, NSScreen?) -> NSRect = { w, r, s in w === flying ? r : original(w, name, r, s) }
        method_setImplementation(m, imp_implementationWithBlock(open))
    }()
}

extension NSWindow {
    private var canFly: Bool { !Motion.reduced && !styleMask.contains(.fullScreen) }

    private func fade(to alpha: CGFloat) { NSAnimationContext.runAnimationGroup { c in c.duration = 0.18; animator().alphaValue = alpha } }

    /// Hay que llamarlo antes de que la ventana salga en pantalla. Sin esto asomaba un instante en su sitio, y la animación de apertura del sistema
    /// (que la agranda un poco) se mezclaba con el vuelo: se veía como un parpadeo.
    func prepareToFly() {
        // Sin vuelo se abre como cualquier otra: si parte de transparente, la vista web de la firma no llega a pintarse.
        guard canFly else { return }
        animationBehavior = .none
        alphaValue = 0
    }

    /// El mensaje nuevo entra desde debajo de la pantalla y frena al llegar a su sitio. Espera a que `ready` diga que su contenido está cargado,
    /// pero no más de medio segundo: si no, la subida se atascaba y la firma aparecía de golpe a mitad de camino.
    func flyIn(when ready: @escaping () -> Bool) async {
        guard canFly else { alphaValue = 1; return }
        // Hasta que no está en pantalla, el sistema todavía puede recolocarla.
        for _ in 0..<60 where !isVisible { try? await Task.sleep(for: .milliseconds(8)) }
        guard isVisible, let screen else { alphaValue = 1; return }
        let home = frame.origin, below = screen.frame.minY - frame.height + 1 // un punto a la vista: WebKit no pinta en una ventana oculta del todo
        OpenSky.flying = self
        defer { if OpenSky.flying === self { OpenSky.flying = nil } }
        setFrameOrigin(NSPoint(x: home.x, y: below))
        alphaValue = 1
        // macOS 27 la funde y la agranda al abrirse aunque se le pida que no: que termine ahí abajo, donde no se ve.
        try? await Task.sleep(for: .milliseconds(120))
        let limit = Date.now + 0.5
        while !ready(), Date.now < limit { try? await Task.sleep(for: .milliseconds(8)) }
        try? await Task.sleep(for: .milliseconds(50)) // tres fotogramas para que llegue a pintarse
        await Flight.run(on: screen, 0.5) { t in self.setFrameOrigin(NSPoint(x: home.x, y: home.y + (below - home.y) * pow(1 - t, 3.5))) }
        setFrameOrigin(home)
    }

    /// Al enviar, despega: arranca despacio, acelera y se pierde por arriba. Después recupera su sitio, que el sistema recuerda para la siguiente.
    func flyAway() async {
        guard isVisible else { return }
        guard canFly, let screen else {
            fade(to: 0)
            try? await Task.sleep(for: .milliseconds(190))
            return
        }
        let home = frame.origin, distance = screen.frame.maxY - home.y + 40
        OpenSky.flying = self
        await Flight.run(on: screen, 0.6) { t in self.setFrameOrigin(NSPoint(x: home.x, y: home.y + distance * pow(t, 3))) }
        alphaValue = 0
        if OpenSky.flying === self { OpenSky.flying = nil }
        setFrameOrigin(home)
    }
}
