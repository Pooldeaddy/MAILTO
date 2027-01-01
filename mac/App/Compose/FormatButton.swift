import SwiftUI

/// Botón de las barras de formato, resaltado cuando el formato está activo.
struct FormatButton: View {
    let symbol: String
    let help: String
    var on = false
    let action: () -> Void
    var body: some View {
        Button(action: action) {
            Image(systemName: symbol).frame(width: 26, height: 22)
                .background(on ? AnyShapeStyle(.tint.opacity(0.25)) : AnyShapeStyle(.clear), in: .rect(cornerRadius: 5)).contentShape(.rect)
        }.buttonStyle(.plain).help(help).accessibilityLabel(help).accessibilityAddTraits(on ? .isSelected : [])
    }
}
