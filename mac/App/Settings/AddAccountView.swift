import MailCore
import SwiftUI

struct AddAccountView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss

    /// Dentro del asistente ocupa lo que le den y avisa a quien lo contiene, en lugar de cerrar una hoja.
    struct Host { var back: () -> Void; var skip: () -> Void; var done: (Account) -> Void }
    var host: Host?

    private enum Step { case address, credentials }
    @State private var step = Step.address
    @State private var name = NSFullUserName()
    @State private var email = ""
    @State private var preset = ProviderPreset.other
    @State private var auth = AuthMethod.password
    @State private var password = ""
    @State private var imap = ProviderPreset.other.imap
    @State private var smtp = ProviderPreset.other.smtp
    @State private var allowInvalid = false
    @State private var showServers = false
    @State private var clientID = ""
    @State private var clientSecret = ""
    @State private var hasClient = false
    @State private var busy: String?
    @State private var error: String?
    @State private var work: Task<Void, Never>?

    private static let colors = ["#0A84FF", "#30A14E", "#E8710A", "#A142F4", "#D93025", "#00897B", "#B8860B"]
    private var validEmail: Bool { email.trimmingCharacters(in: .whitespaces).range(of: #"^[^@\s]+@[^@\s]+\.[^@\s]+$"#, options: .regularExpression) != nil }

    var body: some View {
        VStack(spacing: 0) {
            // Los dos pasos conviven un instante mientras uno sale y entra el otro.
            ZStack {
                switch step {
                case .address:
                    VStack(spacing: 0) {
                        page(.address) { addressStep }.frame(height: host == nil ? nil : error == nil ? 128 : 190)
                        if host != nil { promises; Spacer(minLength: 0) }
                    }.transition(turn(.leading))
                case .credentials: page(.credentials) { credentialsStep }.transition(turn(.trailing))
                }
            }.frame(maxWidth: host == nil ? .infinity : 600).clipped()
            if host == nil { Divider() }
            HStack {
                if host != nil { Button("Atrás", action: goBack).controlSize(.large) }
                if let busy { HStack { ProgressView().controlSize(.small); Text(busy).foregroundStyle(.secondary).font(.callout).contentTransition(.opacity) }.padding(.horizontal, 4).transition(.opacity) }
                Spacer()
                if let host { Button("Ahora no") { stop(); host.skip() }.keyboardShortcut(.cancelAction).controlSize(.large) }
                else {
                    Button("Cancelar") { stop(); dismiss() }.keyboardShortcut(.cancelAction)
                    if step == .credentials { Button("Atrás", action: goBack) }
                }
                primary.controlSize(host == nil ? .regular : .large)
            }
            .animation(Motion.fade, value: busy)
            .padding(host == nil ? 14 : 20)
        }
        .frame(width: host == nil ? 520 : nil, height: host == nil ? (step == .address ? 330 : 520) : nil)
        .interactiveDismissDisabled(busy != nil)
    }

    private func page(_ s: Step, @ViewBuilder _ content: () -> some View) -> some View {
        Form {
            // Arriba: con los servidores desplegados, al final del formulario no se vería.
            if let error, step == s { Section { Label(error, systemImage: "exclamationmark.triangle.fill").foregroundStyle(.red).textSelection(.enabled) } }
            content()
        }
        .formStyle(.grouped).scrollContentBackground(host == nil ? .automatic : .hidden)
        .animation(Motion.fade, value: error)
    }
    private var promises: some View {
        HStack(alignment: .top, spacing: 20) {
            promise("magnifyingglass", "Sin configurar nada", "Gmail, Outlook, iCloud, Yahoo y empresa: los servidores se detectan solos.")
            promise("key.fill", "Tu contraseña, en casa", "Se guarda en el llavero de este Mac y en ningún otro sitio.")
            promise("arrow.left.arrow.right", "Sin intermediarios", "El correo va directo de tu proveedor a este equipo.")
        }.padding(.horizontal, 24).padding(.top, error == nil ? 22 : 8)
    }
    private func promise(_ symbol: String, _ title: String, _ text: String) -> some View {
        VStack(spacing: 6) {
            Image(systemName: symbol).font(.system(size: 20, weight: .medium)).foregroundStyle(.tint).frame(width: 46, height: 46).background(.tint.opacity(0.13), in: .circle).padding(.bottom, 2)
            Text(title).fontWeight(.semibold)
            Text(text).font(.callout).foregroundStyle(.secondary).multilineTextAlignment(.center).fixedSize(horizontal: false, vertical: true)
        }.frame(maxWidth: .infinity)
    }
    private func turn(_ edge: Edge) -> AnyTransition {
        guard !Motion.reduced else { return .opacity }
        return .asymmetric(insertion: .offset(x: edge == .leading ? -70 : 70).combined(with: .opacity).animation(.smooth(duration: 0.3).delay(0.1)), removal: .opacity.animation(.easeOut(duration: 0.12)))
    }
    private func go(_ s: Step) { withAnimation(Motion.smooth ?? Motion.fade) { step = s } }
    private func stop() { work?.cancel(); busy = nil }
    private func goBack() {
        stop(); error = nil
        if step == .credentials { go(.address) } else { host?.back() }
    }

    @ViewBuilder private var primary: some View {
        switch step {
        case .address: Button("Continuar") { discover() }.keyboardShortcut(.defaultAction).disabled(!validEmail || busy != nil)
        case .credentials:
            Button(auth == .password ? "Conectar" : "Iniciar sesión con \(OAuthProvider.provider(for: auth)?.name ?? "")") { connect() }
                .keyboardShortcut(.defaultAction)
                .disabled(busy != nil || (auth == .password ? password.isEmpty || imap.host.isEmpty || smtp.host.isEmpty : !hasClient && clientID.isEmpty))
        }
    }

    private var addressStep: some View {
        Section {
            TextField("Tu nombre", text: $name)
            TextField("Correo electrónico", text: $email, prompt: Text(verbatim: "nombre@empresa.com")).textContentType(.emailAddress)
        } header: { if host == nil { Text("Añadir cuenta").font(.title2.bold()) } } footer: {
            if host == nil { Text("Gmail, Outlook, Hotmail, iCloud, Yahoo y cuentas de empresa. Los servidores se detectan a partir del dominio.") }
        }
    }

    @ViewBuilder private var credentialsStep: some View {
        Section {
            LabeledContent("Cuenta", value: email)
            LabeledContent("Servicio") { Label(preset.name, systemImage: preset.symbol) }
            if preset.auth.count > 1 {
                Picker("Acceso", selection: $auth) {
                    ForEach(preset.auth, id: \.self) { Text($0 == .password ? "Contraseña de aplicación" : "Iniciar sesión en el navegador").tag($0) }
                }.onChange(of: auth) { checkClient() }
            }
            if auth == .password { SecureField("Contraseña", text: $password) }
        } footer: {
            VStack(alignment: .leading, spacing: 4) {
                if let h = preset.help { Text(h) }
                if let u = preset.helpURL.flatMap(URL.init(string:)) { Link("Abrir la página de configuración", destination: u) }
            }
        }
        if auth != .password && !hasClient {
            Section {
                TextField("Identificador de cliente", text: $clientID)
                if auth == .oauthGoogle { SecureField("Secreto de cliente", text: $clientSecret) }
            } header: { Text("Registro de la aplicación") } footer: {
                Text("\(OAuthProvider.provider(for: auth)?.name ?? "") exige que Mailto esté registrado con un identificador propio. Se hace una sola vez; los pasos están en docs/OAUTH.md.")
            }
        }
        Section(isExpanded: $showServers) {
            ServerFields(title: "Entrada (IMAP)", config: $imap)
            ServerFields(title: "Salida (SMTP)", config: $smtp)
            Toggle("Aceptar certificados no válidos", isOn: $allowInvalid)
            if allowInvalid { Label("Cualquiera en la red podría suplantar al servidor. Úsalo solo con un servidor propio.", systemImage: "exclamationmark.shield").foregroundStyle(.orange).font(.callout) }
        } header: { Text("Servidores") }
    }

    private func discover() {
        error = nil; busy = "Buscando la configuración…"
        email = email.trimmingCharacters(in: .whitespaces)
        guard !model.accounts.contains(where: { $0.email.lowercased() == email.lowercased() }) else { busy = nil; error = "Esa cuenta ya está añadida."; return }
        work = Task {
            let found = await Autoconfig.discover(email: email)
            guard !Task.isCancelled else { return }
            preset = found ?? .other
            imap = preset.imap; smtp = preset.smtp
            auth = preset.auth.first ?? .password
            showServers = found == nil
            if found == nil { error = "No se encontró la configuración de \(Autoconfig.domain(of: email)). Escribe los servidores que te haya dado tu empresa." }
            checkClient()
            busy = nil; go(.credentials)
        }
    }

    private func checkClient() {
        let a = auth
        Task { hasClient = await !model.service.credentials.client(for: a).clientID.isEmpty }
    }

    private func connect() {
        error = nil
        var a = Account(label: preset.id == "other" ? Autoconfig.domain(of: email) : email, displayName: name, email: email, providerID: preset.id,
                        auth: auth, imap: imap, smtp: smtp, appendSent: preset.appendSent)
        a.allowInvalidCertificate = allowInvalid
        a.colorHex = Self.colors[model.accounts.count % Self.colors.count]
        let account = a
        work = Task {
            let creds = model.service.credentials
            do {
                if let provider = OAuthProvider.provider(for: account.auth) {
                    if !hasClient {
                        let c = OAuthClient(clientID: clientID.trimmingCharacters(in: .whitespaces), clientSecret: clientSecret.trimmingCharacters(in: .whitespaces))
                        let key = account.auth == .oauthGoogle ? "google" : "microsoft"
                        UserDefaults.standard.set(c.clientID, forKey: "oauth.\(key).id")
                        if !c.clientSecret.isEmpty { UserDefaults.standard.set(c.clientSecret, forKey: "oauth.\(key).secret") }
                        await creds.setClient(c, for: account.auth)
                    }
                    busy = "Continúa en el navegador…"
                    let (tokens, signedIn) = try await OAuthFlow.signIn(provider: provider, client: await creds.client(for: account.auth), email: account.email) { url in
                        await MainActor.run { _ = NSWorkspace.shared.open(url) }
                    }
                    if let signedIn, signedIn.lowercased() != account.email.lowercased() {
                        throw MailError.oauth("has iniciado sesión con \(signedIn), no con \(account.email)")
                    }
                    try creds.setTokens(tokens, account: account.id)
                    NSApp.activate()
                } else { try creds.setPassword(password, account: account.id) }
                busy = "Comprobando la conexión…"
                try await model.service.verify(account)
                try await model.service.save(account)
                password = ""
                // El asistente pide el permiso de avisos al final, cuando ya ha explicado para qué es.
                if let host { host.done(account); step = .address; email = "" } else { Notifier.shared.requestPermission(); dismiss() }
            } catch {
                creds.forget(account: account.id)
                if !Task.isCancelled { self.error = error.localizedDescription; if case MailError.connection = error { showServers = true } }
            }
            busy = nil
        }
    }
}

struct ServerFields: View {
    let title: String
    @Binding var config: ServerConfig
    var body: some View {
        LabeledContent(title) {
            HStack {
                TextField("Servidor", text: $config.host, prompt: Text("servidor")).frame(minWidth: 150)
                TextField("Puerto", value: $config.port, format: .number.grouping(.never)).frame(width: 56)
                Picker("Seguridad", selection: $config.security) { ForEach(ConnectionSecurity.allCases, id: \.self) { Text($0.title) } }.fixedSize()
            }.labelsHidden()
        }
        TextField("Usuario", text: Binding(get: { config.username ?? "" }, set: { config.username = $0.isEmpty ? nil : $0 }), prompt: Text("si es distinto del correo"))
        if config.security == .none { Label("Tu contraseña viajará sin cifrar.", systemImage: "lock.open").foregroundStyle(.red).font(.callout) }
    }
}
