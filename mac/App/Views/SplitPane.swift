import SwiftUI

/// Lista y lectura con un divisor cuya posición solo cambia el usuario y se recuerda.
/// `HSplitView` recalcula el reparto cuando cambia el contenido, y la lista se encogía al abrir un mensaje.
struct SplitPane<First: View, Second: View>: View {
    let axis: Axis
    let minFirst: CGFloat
    let minSecond: CGFloat
    @ViewBuilder let first: First
    @ViewBuilder let second: Second

    @AppStorage private var stored: Double
    @State private var dragStart: Double?

    init(axis: Axis, key: String, initial: Double, minFirst: CGFloat, minSecond: CGFloat, @ViewBuilder first: () -> First, @ViewBuilder second: () -> Second) {
        self.axis = axis; self.minFirst = minFirst; self.minSecond = minSecond
        self.first = first(); self.second = second()
        _stored = AppStorage(wrappedValue: initial, key)
    }

    private func clamp(_ v: Double, _ total: CGFloat) -> CGFloat { max(minFirst, min(v, total - minSecond)) }

    var body: some View {
        GeometryReader { g in
            let total = axis == .horizontal ? g.size.width : g.size.height
            let size = clamp(stored, total)
            let layout = axis == .horizontal ? AnyLayout(HStackLayout(spacing: 0)) : AnyLayout(VStackLayout(spacing: 0))
            layout {
                first.frame(width: axis == .horizontal ? size : nil, height: axis == .vertical ? size : nil)
                Divider().overlay {
                    Color.clear
                        .frame(width: axis == .horizontal ? 9 : nil, height: axis == .vertical ? 9 : nil)
                        .contentShape(.rect)
                        .pointerStyle(axis == .horizontal ? .columnResize : .rowResize)
                        .gesture(DragGesture(minimumDistance: 1, coordinateSpace: .global)
                            .onChanged { v in
                                let start = dragStart ?? size
                                dragStart = start
                                stored = clamp(start + (axis == .horizontal ? v.translation.width : v.translation.height), total)
                            }
                            .onEnded { _ in dragStart = nil })
                        .accessibilityLabel("Ajustar el tamaño de la lista")
                }.zIndex(1)
                second.frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
    }
}
