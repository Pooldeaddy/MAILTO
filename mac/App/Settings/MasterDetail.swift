import SwiftUI

/// Lista con botones a la izquierda y detalle a la derecha, para los ajustes.
/// `HSplitView` no sirve aquí: su divisor sube por debajo de la barra de pestañas y la parte en dos.
struct MasterDetail<Items: View, Buttons: View, Detail: View>: View {
    @ViewBuilder let list: Items
    @ViewBuilder let buttons: Buttons
    @ViewBuilder let detail: Detail

    var body: some View {
        HStack(spacing: 0) {
            VStack(spacing: 0) {
                list.listStyle(.inset).scrollContentBackground(.hidden).alternatingRowBackgrounds(.disabled)
                Divider()
                HStack(spacing: 4) { buttons }.buttonStyle(.borderless).padding(.horizontal, 6).frame(height: 30)
            }
            .frame(width: 220)
            .background(.quaternary.opacity(0.35), in: .rect(cornerRadius: 10))
            .clipShape(.rect(cornerRadius: 10))
            .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.separator))
            .padding([.leading, .vertical], 20)
            // Separado un punto de la barra: si un formulario la toca, macOS oscurece solo ese trozo de la barra.
            detail.frame(maxWidth: .infinity, maxHeight: .infinity).clipped().padding(.top, 1)
        }
    }
}

/// Botón de «+» o «−» con una zona de pulsación cómoda.
struct ListButton: View {
    let title: String
    let symbol: String
    let action: () -> Void
    var body: some View {
        Button(action: action) { Image(systemName: symbol).frame(width: 24, height: 24).contentShape(.rect) }.help(title).accessibilityLabel(title)
    }
}
