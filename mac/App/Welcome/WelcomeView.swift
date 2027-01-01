import MailCore
import SwiftUI

/// Asistente del primer arranque: qué hace Mailto, a tu gusto y tu primera cuenta. Se puede volver a abrir desde el menú Ayuda.
struct WelcomeView: View {
    @Environment(AppModel.self) private var model

    enum Page: Int, CaseIterable { case hello, unified, tidy, compose, taste, account, done }
    @State private var page = Page.hello
    @State private var added: Account?

    var body: some View {
        ZStack(alignment: .bottom) {
            // Todas las páginas existen siempre y solo cambian de sitio: así entran y salen por el lado correcto
            // en los dos sentidos, y lo escrito en la cuenta sigue ahí al volver.
            ZStack {
                ForEach(Page.allCases, id: \.self) { p in
                    let distance = CGFloat(p.rawValue - page.rawValue)
                    content(p, active: p == page)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                        .padding(.bottom, p == .account ? 0 : 68)
                        .offset(x: Motion.reduced ? 0 : max(-1, min(1, distance)) * 110)
                        // La que sale se apaga antes de que la otra se lea, para que los textos no se pisen.
                        .animation(Motion.reduced ? Motion.fade : p == page ? .easeOut(duration: 0.3).delay(0.12) : .easeOut(duration: 0.13)) { $0.opacity(p == page ? 1 : 0) }
                        .disabled(p != page).allowsHitTesting(p == page).accessibilityHidden(p != page)
                }
            }
            if page != .account { footer.transition(.opacity.animation(.easeOut(duration: 0.13))) }
        }
        .frame(width: 720, height: 560)
        .background(alignment: .top) {
            LinearGradient(colors: [.accentColor.opacity(0.16), .clear], startPoint: .top, endPoint: .bottom).frame(height: 300).ignoresSafeArea()
        }
        #if DEBUG
        .onAppear { // -paginaBienvenida 6: abre una página concreta para revisarla
            if let p = Page(rawValue: UserDefaults.standard.integer(forKey: "paginaBienvenida")), p != .hello { added = model.accounts.first; page = p }
        }
        #endif
        .onMoveCommand { d in
            if d == .right, page.rawValue < Page.taste.rawValue { step(1) } else if d == .left, page != .hello, page != .done { step(-1) }
        }
    }

    private func go(_ p: Page) { withAnimation(Motion.smooth.map { _ in .smooth(duration: 0.42) } ?? Motion.fade) { page = p } }
    private func step(_ n: Int) { if let p = Page(rawValue: page.rawValue + n) { go(p) } }

    @ViewBuilder private func content(_ p: Page, active: Bool) -> some View {
        switch p {
        case .hello: HelloPage(active: active)
        case .unified: FeaturePage(title: "Todas tus cuentas, una sola bandeja", text: "Gmail, Outlook, iCloud, Yahoo o el correo de tu empresa. Cada una con su color, y juntas o por separado cuando quieras.") { UnifiedScene(active: active) }
        case .tidy: FeaturePage(title: "Una bandeja despejada en dos gestos", text: "Desliza para archivar, pospón lo que no toca hoy, fija lo importante y deja que las reglas ordenen el resto. Y si te equivocas, lo deshaces.") { TidyScene(active: active) }
        case .compose: FeaturePage(title: "Escribe con red de seguridad", text: "Unos segundos para arrepentirte de cada envío, mensajes programados, plantillas y firmas con tu logotipo.") { ComposeScene(active: active) }
        case .taste: TastePage()
        case .account:
            VStack(spacing: 0) {
                PageTitle(title: added == nil && model.accounts.isEmpty ? "Tu primera cuenta" : "Añade otra cuenta",
                          text: "Escribe tu dirección y Mailto se encarga del resto.").padding(.top, 34).padding(.bottom, 10)
                AddAccountView(host: .init(back: { step(-1) }, skip: { added == nil ? model.closeWelcome() : go(.done) }, done: { added = $0; go(.done) }))
            }
        case .done: DonePage(active: active, account: added) { go(.account) }
        }
    }

    private var footer: some View {
        ZStack {
            HStack(spacing: 7) {
                ForEach(Page.allCases, id: \.self) { p in
                    Capsule().fill(p == page ? AnyShapeStyle(.tint) : AnyShapeStyle(.quaternary)).frame(width: p == page ? 20 : 7, height: 7)
                }
            }.accessibilityElement().accessibilityLabel("Paso \(page.rawValue + 1) de \(Page.allCases.count)")
            HStack {
                switch page {
                case .hello: Button("Omitir la presentación") { go(.account) }.buttonStyle(.link)
                case .done: EmptyView()
                default: Button("Atrás") { step(-1) }
                }
                Spacer()
                if page == .done { Button("Abrir la bandeja") { model.closeWelcome() }.keyboardShortcut(.defaultAction).buttonStyle(.borderedProminent) }
                else { Button(page == .hello ? "Empezar" : "Continuar") { step(1) }.keyboardShortcut(.defaultAction).buttonStyle(.borderedProminent) }
            }.controlSize(.large)
        }
        .padding(20)
    }
}

private struct PageTitle: View {
    let title: String
    let text: String
    var body: some View {
        VStack(spacing: 8) {
            Text(title).font(.system(size: 26, weight: .bold))
            Text(text).font(.title3).foregroundStyle(.secondary).multilineTextAlignment(.center).lineSpacing(2).frame(maxWidth: 520).fixedSize(horizontal: false, vertical: true)
        }
    }
}

private struct FeaturePage<Scene: View>: View {
    let title: String
    let text: String
    @ViewBuilder let scene: Scene
    var body: some View {
        VStack(spacing: 26) {
            scene.frame(width: 460, height: 270).accessibilityHidden(true)
            PageTitle(title: title, text: text)
        }.padding(.top, 34).frame(maxHeight: .infinity, alignment: .top)
    }
}

// MARK: - Bienvenida

private struct HelloPage: View {
    let active: Bool
    @State private var shown = false
    var body: some View {
        VStack(spacing: 22) {
            Image(nsImage: NSApp.applicationIconImage).resizable().frame(width: 148, height: 148)
                .shadow(color: .black.opacity(0.2), radius: 18, y: 8)
                .scaleEffect(shown || Motion.reduced ? 1 : 0.7).opacity(shown ? 1 : 0)
                .animation(Motion.reduced ? Motion.fade : .spring(duration: 0.7, bounce: 0.28), value: shown)
            VStack(spacing: 10) {
                Text("Te damos la bienvenida a Mailto").font(.system(size: 32, weight: .bold))
                Text("Tu correo, rápido y a tu manera. En un minuto lo tienes en marcha.").font(.title3).foregroundStyle(.secondary)
            }
            .opacity(shown ? 1 : 0).offset(y: shown || Motion.reduced ? 0 : 14)
            .animation(Motion.reduced ? Motion.fade : .smooth(duration: 0.5).delay(0.22), value: shown)
        }
        .padding(.top, 30)
        .onAppear { shown = true }
    }
}

// MARK: - Escenas

/// Repite un pequeño guion mientras la página está a la vista. Con «Reducir movimiento» muestra solo la imagen final.
private struct Script: ViewModifier {
    let active: Bool
    let steps: [Double]
    let still: Int
    @Binding var beat: Int
    func body(content: Content) -> some View {
        content.task(id: active) {
            guard active else { return }
            if Motion.reduced { beat = still; return }
            while !Task.isCancelled {
                var first = Transaction(); first.disablesAnimations = beat == 0
                withTransaction(first) { beat = 0 }
                for (i, wait) in steps.enumerated() {
                    try? await Task.sleep(for: .seconds(wait))
                    if Task.isCancelled { return }
                    withAnimation(.smooth(duration: 0.45)) { beat = i + 1 }
                }
                try? await Task.sleep(for: .seconds(2.6))
                if Task.isCancelled { return }
                withAnimation(.smooth(duration: 0.4)) { beat = 0 }
                try? await Task.sleep(for: .seconds(0.5))
            }
        }
    }
}

private struct SceneCard<Content: View>: View {
    @ViewBuilder let content: Content
    var body: some View {
        content
            .background(.background, in: .rect(cornerRadius: 14))
            .clipShape(.rect(cornerRadius: 14))
            .overlay(RoundedRectangle(cornerRadius: 14).strokeBorder(.separator))
            .shadow(color: .black.opacity(0.14), radius: 16, y: 6)
    }
}

private struct SampleRow: View {
    let who: String
    let subject: String
    let time: String
    var color: Color?
    var unread = true
    var starred = false
    var body: some View {
        HStack(spacing: 10) {
            if let color { Capsule().fill(color).frame(width: 3, height: 30) }
            Avatar(address: MailAddress(name: who, email: who + "@ejemplo.com"), size: 30)
            VStack(alignment: .leading, spacing: 2) {
                Text(who).fontWeight(unread ? .semibold : .regular)
                Text(subject).font(.callout).foregroundStyle(.secondary)
            }.lineLimit(1)
            Spacer(minLength: 6)
            if starred { Image(systemName: "star.fill").foregroundStyle(.orange).imageScale(.small).transition(Motion.pop) }
            Text(time).font(.callout).foregroundStyle(.secondary).monospacedDigit()
        }
        .padding(.horizontal, 14).frame(height: 54)
    }
}

/// Los mensajes de tres cuentas llegan y se reúnen en una lista.
private struct UnifiedScene: View {
    let active: Bool
    @State private var beat = 0
    private let accounts: [(String, String, Color)] = [("Trabajo", "briefcase.fill", .blue), ("Personal", "house.fill", .green), ("Tienda", "bag.fill", .orange)]
    private let rows: [(String, String, String, Int)] = [("Lucía Ferrer", "Presupuesto aprobado", "8:30", 0), ("Mamá", "¿Venís el domingo?", "8:57", 1), ("Pedidos", "Nuevo pedido n.º 1042", "9:20", 2), ("Marcos Gil", "Acta de la reunión", "9:41", 0)]
    var body: some View {
        HStack(spacing: 22) {
            VStack(spacing: 14) {
                ForEach(accounts.indices, id: \.self) { i in
                    let on = beat > 0 && beat <= rows.count && rows[beat - 1].3 == i
                    Label(accounts[i].0, systemImage: accounts[i].1).font(.callout.weight(.medium)).foregroundStyle(accounts[i].2)
                        .frame(width: 104, height: 40).background(accounts[i].2.opacity(on ? 0.28 : 0.13), in: .capsule)
                        .scaleEffect(on ? 1.06 : 1)
                }
            }
            SceneCard {
                VStack(spacing: 0) {
                    ForEach(rows.indices.reversed(), id: \.self) { i in
                        if beat > i {
                            SampleRow(who: rows[i].0, subject: rows[i].1, time: rows[i].2, color: accounts[rows[i].3].2)
                                .transition(.asymmetric(insertion: .offset(x: -120, y: 0).combined(with: .opacity), removal: .opacity))
                        }
                    }
                }.frame(width: 320, height: 236, alignment: .top)
            }
        }
        .frame(maxHeight: .infinity)
        .modifier(Script(active: active, steps: [0.5, 0.6, 0.6, 0.6], still: 4, beat: $beat))
    }
}

/// Una fila se desliza y se archiva, sale el aviso para deshacer y otra se destaca.
private struct TidyScene: View {
    let active: Bool
    @State private var beat = 0
    var body: some View {
        let swiped = beat == 1, gone = beat >= 2
        SceneCard {
            VStack(spacing: 0) {
                SampleRow(who: "Lucía Ferrer", subject: "Presupuesto aprobado", time: "9:41", starred: beat >= 3)
                Divider().padding(.leading, 54)
                if !gone {
                    ZStack(alignment: .trailing) {
                        Label("Archivar", systemImage: "archivebox.fill").labelStyle(.iconOnly).font(.title3).foregroundStyle(.white)
                            .frame(width: 92, height: 54).background(.green).opacity(swiped ? 1 : 0)
                        SampleRow(who: "Boletín de viajes", subject: "Escapadas para el puente", time: "9:12").background(.background).offset(x: swiped ? -92 : 0)
                    }
                    .clipped()
                    .transition(.asymmetric(insertion: .opacity, removal: .move(edge: .leading).combined(with: .opacity)))
                    Divider().padding(.leading, 54)
                }
                SampleRow(who: "Marcos Gil", subject: "Acta de la reunión", time: "8:30", unread: false)
                Divider().padding(.leading, 54)
                SampleRow(who: "Ana Prieto", subject: "Fotos del taller", time: "Ayer", unread: false)
            }.frame(width: 400, height: 226, alignment: .top)
        }
        .overlay(alignment: .bottom) { if beat >= 2 { SampleToast(text: "Archivado").offset(y: 14).transition(Motion.slide(.bottom)) } }
        .frame(maxHeight: .infinity)
        .modifier(Script(active: active, steps: [0.9, 0.8, 1.0], still: 3, beat: $beat))
    }
}

/// El mensaje se escribe, sale volando y queda la opción de recuperarlo.
private struct ComposeScene: View {
    let active: Bool
    @State private var beat = 0
    private let lines: [CGFloat] = [300, 260, 180]
    var body: some View {
        let sent = beat >= 5
        ZStack {
            SceneCard {
                VStack(alignment: .leading, spacing: 12) {
                    HStack {
                        Text("Para").foregroundStyle(.secondary)
                        Text("Lucía Ferrer").padding(.horizontal, 9).padding(.vertical, 3).background(.tint.opacity(0.18), in: .capsule)
                        Spacer()
                        Image(systemName: "paperplane.fill").foregroundStyle(.white).padding(8).background(.tint, in: .circle).scaleEffect(beat == 5 ? 0.85 : 1)
                    }
                    Divider()
                    ForEach(lines.indices, id: \.self) { i in
                        Capsule().fill(.quaternary).frame(width: beat > i ? lines[i] : 0, height: 9).frame(maxWidth: .infinity, alignment: .leading)
                    }
                    Spacer(minLength: 0)
                    HStack(spacing: 10) {
                        RoundedRectangle(cornerRadius: 8).fill(.tint).frame(width: 34, height: 34).overlay { Text("EE").font(.callout.bold()).foregroundStyle(.white) }
                        Rectangle().fill(.tint).frame(width: 2, height: 30)
                        VStack(alignment: .leading, spacing: 1) { Text("Alex Demo").fontWeight(.semibold); Text("Estudio Ejemplo").font(.callout).foregroundStyle(.secondary) }
                    }.opacity(beat >= 4 ? 1 : 0).offset(y: beat >= 4 ? 0 : 8)
                }.padding(16).frame(width: 400, height: 226)
            }
            .scaleEffect(sent ? 0.75 : 1).offset(x: sent ? 60 : 0, y: sent ? -90 : 0).opacity(sent ? 0 : 1)
            if sent { SampleToast(text: "Enviando…").scaleEffect(1.25).transition(Motion.slide(.bottom)) }
        }
        .frame(maxHeight: .infinity)
        .modifier(Script(active: active, steps: [0.5, 0.35, 0.35, 0.45, 1.5], still: 4, beat: $beat))
    }
}

private struct SampleToast: View {
    let text: String
    var body: some View {
        HStack(spacing: 10) { Text(text); Text("Deshacer").fontWeight(.semibold).foregroundStyle(.tint) }
            .padding(.horizontal, 16).padding(.vertical, 8).background(.regularMaterial, in: .capsule).overlay(Capsule().strokeBorder(.separator)).shadow(color: .black.opacity(0.18), radius: 10, y: 4)
    }
}

// MARK: - A tu gusto

private struct TastePage: View {
    @Environment(AppModel.self) private var model
    private let accents = ["", "#0A84FF", "#30A14E", "#E8710A", "#A142F4", "#D93025", "#00897B"]
    var body: some View {
        VStack(spacing: 26) {
            PageTitle(title: "Déjalo a tu gusto", text: "Se aplica al momento, y siempre puedes cambiarlo en Ajustes.")
            HStack(spacing: 18) {
                ForEach(Appearance.allCases, id: \.self) { a in
                    choice(a.title, on: model.prefs.appearance == a) { model.prefs.appearance = a } picture: { ThemePicture(appearance: a) }
                }
            }
            HStack(spacing: 12) {
                Text("Color").foregroundStyle(.secondary)
                ForEach(accents, id: \.self) { hex in
                    let on = model.prefs.accentHex == hex
                    Button { withAnimation(Motion.quick) { model.prefs.accentHex = hex } } label: {
                        Group { if let c = Color(hex: hex) { Circle().fill(c) } else { Circle().fill(AngularGradient(colors: [.red, .orange, .yellow, .green, .blue, .purple, .red], center: .center)) } }
                            .frame(width: 22, height: 22).padding(4)
                            .overlay { Circle().strokeBorder(.primary.opacity(on ? 0.7 : 0), lineWidth: 2) }
                    }.buttonStyle(PressableStyle()).help(hex.isEmpty ? "El del sistema" : "").accessibilityLabel(hex.isEmpty ? "Color del sistema" : "Color \(hex)").accessibilityAddTraits(on ? .isSelected : [])
                }
            }
            HStack(spacing: 18) {
                ForEach(ReadingLayout.allCases, id: \.self) { l in
                    choice(l == .hidden ? "Solo la lista" : "Lectura \(l.title.lowercased())", on: model.prefs.layout == l) { model.prefs.layout = l } picture: { LayoutPicture(layout: l) }
                }
            }
        }.padding(.top, 34).frame(maxHeight: .infinity, alignment: .top)
    }

    private func choice(_ title: String, on: Bool, action: @escaping () -> Void, @ViewBuilder picture: () -> some View) -> some View {
        Button { withAnimation(Motion.quick) { action() } } label: {
            VStack(spacing: 7) {
                picture().frame(width: 132, height: 84).clipShape(.rect(cornerRadius: 9))
                    .overlay(RoundedRectangle(cornerRadius: 9).strokeBorder(.separator))
                    .padding(3)
                    .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(on ? AnyShapeStyle(.tint) : AnyShapeStyle(.clear), lineWidth: 2.5))
                Text(title).font(.callout).fontWeight(on ? .semibold : .regular)
            }.contentShape(.rect)
        }.buttonStyle(PressableStyle()).accessibilityAddTraits(on ? .isSelected : [])
    }
}

private struct ThemePicture: View {
    let appearance: Appearance
    var body: some View {
        switch appearance {
        case .light: mini(dark: false)
        case .dark: mini(dark: true)
        case .system: ZStack { mini(dark: false); mini(dark: true).mask(alignment: .trailing) { Rectangle().frame(width: 66) } }
        }
    }
    private func mini(dark: Bool) -> some View {
        let ink = dark ? Color.white : .black
        return HStack(spacing: 0) {
            Rectangle().fill(ink.opacity(dark ? 0.1 : 0.06)).frame(width: 34).overlay(alignment: .top) {
                VStack(alignment: .leading, spacing: 6) { ForEach(0..<4) { i in Capsule().fill(i == 0 ? AnyShapeStyle(.tint) : AnyShapeStyle(ink.opacity(0.2))).frame(width: 22, height: 4) } }.padding(.top, 14)
            }
            VStack(alignment: .leading, spacing: 9) {
                ForEach(0..<4) { i in HStack(spacing: 5) { Circle().fill(ink.opacity(0.25)).frame(width: 9); Capsule().fill(ink.opacity(0.2)).frame(width: i % 2 == 0 ? 62 : 48, height: 4) } }
            }.frame(maxWidth: .infinity, maxHeight: .infinity)
        }.background(dark ? Color(white: 0.13) : .white)
    }
}

private struct LayoutPicture: View {
    let layout: ReadingLayout
    var body: some View {
        let list = VStack(alignment: .leading, spacing: 6) { ForEach(0..<(layout == .bottom ? 3 : 6), id: \.self) { _ in Capsule().fill(.secondary.opacity(0.4)).frame(height: 4) } }.padding(9)
        let reader = Rectangle().fill(.tint.opacity(0.22)).overlay(alignment: .topLeading) {
            VStack(alignment: .leading, spacing: 5) { Capsule().fill(.tint).frame(width: 40, height: 5); Capsule().fill(.tint.opacity(0.4)).frame(width: 56, height: 4) }.padding(8)
        }
        Group {
            switch layout {
            case .right: HStack(spacing: 0) { list.frame(width: 50).frame(maxHeight: .infinity, alignment: .top); reader }
            case .bottom: VStack(spacing: 0) { list; reader }
            case .hidden: list.frame(maxHeight: .infinity, alignment: .top)
            }
        }.background(.background)
    }
}

// MARK: - Final

private struct DonePage: View {
    @Environment(AppModel.self) private var model
    let active: Bool
    let account: Account?
    let another: () -> Void
    @State private var isDefault = true
    private var drawn: Bool { active }

    var body: some View {
        @Bindable var model = model
        VStack(spacing: 22) {
            ZStack {
                Circle().fill(.green.gradient).scaleEffect(drawn || Motion.reduced ? 1 : 0.4).opacity(drawn ? 1 : 0)
                    .animation(Motion.reduced ? Motion.fade : .spring(duration: 0.55, bounce: 0.3).delay(drawn ? 0.15 : 0), value: drawn)
                CheckShape().trim(from: 0, to: drawn ? 1 : 0).stroke(.white, style: StrokeStyle(lineWidth: 8, lineCap: .round, lineJoin: .round)).padding(26)
                    .animation(Motion.reduced ? nil : .easeOut(duration: 0.35).delay(drawn ? 0.45 : 0), value: drawn)
            }.frame(width: 92, height: 92).geometryGroup().accessibilityHidden(true) // agrupado: el retraso es del dibujo, no del deslizamiento de la página
            PageTitle(title: "Todo listo", text: account.map { "\($0.email) ya está descargando tu correo. Los mensajes irán apareciendo solos." } ?? "Ya puedes empezar a usar Mailto.")
            VStack(spacing: 0) {
                row("bell.badge.fill", .red, "Avisarme de los mensajes nuevos", "macOS te pedirá permiso al terminar.") { Toggle("", isOn: $model.prefs.notifications).toggleStyle(.switch).labelsHidden() }
                Divider().padding(.leading, 54)
                row("envelope.fill", .blue, "Usar Mailto para los enlaces de correo", "Se abrirá al pulsar una dirección en cualquier app.") {
                    if isDefault { Image(systemName: "checkmark.circle.fill").foregroundStyle(.green).font(.title3).transition(Motion.pop) }
                    else { Button("Activar") { Task { try? await NSWorkspace.shared.setDefaultApplication(at: Bundle.main.bundleURL, toOpenURLsWithScheme: "mailto"); check() } } }
                }
                Divider().padding(.leading, 54)
                row("person.crop.circle.fill.badge.plus", .green, "¿Tienes más cuentas?", "Se reúnen todas en la misma bandeja.") { Button("Añadir otra", action: another) }
            }
            .background(.background.opacity(0.6), in: .rect(cornerRadius: 12)).overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(.separator))
            .frame(width: 500)
        }
        .padding(.top, 34).frame(maxHeight: .infinity, alignment: .top)
        .onAppear(perform: check)
    }

    private func check() {
        let on = NSWorkspace.shared.urlForApplication(toOpen: URL(string: "mailto:a@b.c")!)?.standardizedFileURL == Bundle.main.bundleURL.standardizedFileURL
        withAnimation(Motion.quick) { isDefault = on }
    }

    private func row(_ symbol: String, _ color: Color, _ title: String, _ detail: String, @ViewBuilder _ control: () -> some View) -> some View {
        HStack(spacing: 12) {
            Image(systemName: symbol).foregroundStyle(color).font(.title3).frame(width: 28)
            VStack(alignment: .leading, spacing: 1) { Text(title); Text(detail).font(.callout).foregroundStyle(.secondary) }
            Spacer()
            control()
        }.padding(.horizontal, 14).padding(.vertical, 10)
    }
}

nonisolated private struct CheckShape: Shape {
    func path(in r: CGRect) -> Path {
        Path { p in
            p.move(to: CGPoint(x: r.minX, y: r.midY + r.height * 0.08))
            p.addLine(to: CGPoint(x: r.minX + r.width * 0.36, y: r.maxY - r.height * 0.1))
            p.addLine(to: CGPoint(x: r.maxX, y: r.minY + r.height * 0.12))
        }
    }
}
