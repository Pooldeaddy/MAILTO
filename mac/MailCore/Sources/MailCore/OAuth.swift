import CryptoKit
import Foundation
import Network

public struct OAuthClient: Codable, Hashable, Sendable {
    public var clientID: String
    /// Google lo exige en clientes de escritorio aunque, según su propia documentación, ahí no se considera secreto.
    public var clientSecret: String
    public init(clientID: String = "", clientSecret: String = "") { self.clientID = clientID; self.clientSecret = clientSecret }
}

public struct OAuthTokens: Codable, Sendable {
    public var accessToken: String
    public var refreshToken: String
    public var expiresAt: Date
}

public struct OAuthProvider: Sendable {
    public let name: String
    let authorize: URL
    let token: URL
    let scope: String
    let redirectHost: String
    let extra: [String: String]

    public static let google = OAuthProvider(
        name: "Google",
        authorize: URL(string: "https://accounts.google.com/o/oauth2/v2/auth")!,
        token: URL(string: "https://oauth2.googleapis.com/token")!,
        scope: "https://mail.google.com/ openid email", redirectHost: "127.0.0.1",
        extra: ["access_type": "offline", "prompt": "consent"])

    public static let microsoft = OAuthProvider(
        name: "Microsoft",
        authorize: URL(string: "https://login.microsoftonline.com/common/oauth2/v2.0/authorize")!,
        token: URL(string: "https://login.microsoftonline.com/common/oauth2/v2.0/token")!,
        scope: "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access openid email",
        redirectHost: "localhost", extra: ["prompt": "select_account"])

    public static func provider(for auth: AuthMethod) -> OAuthProvider? {
        switch auth {
        case .oauthGoogle: .google
        case .oauthMicrosoft: .microsoft
        case .password: nil
        }
    }
}

public enum OAuthFlow {
    static func randomToken() -> String { base64url(Data((0..<32).map { _ in UInt8.random(in: 0...255) })) }
    static func base64url(_ d: Data) -> String {
        d.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }
    static func challenge(_ verifier: String) -> String { base64url(Data(SHA256.hash(data: Data(verifier.utf8)))) }

    /// Autorización en el navegador del sistema con PKCE y retorno por loopback (RFC 8252).
    public static func signIn(provider: OAuthProvider, client: OAuthClient, email: String,
                              openURL: @Sendable (URL) async -> Void) async throws -> (tokens: OAuthTokens, email: String?) {
        guard !client.clientID.isEmpty else { throw MailError.oauthNotConfigured(provider.name) }
        let verifier = randomToken(), state = randomToken()
        let listener = try LoopbackListener()
        let port = try await listener.start()
        defer { listener.stop() }
        let redirect = "http://\(provider.redirectHost):\(port)"
        var comps = URLComponents(url: provider.authorize, resolvingAgainstBaseURL: false)!
        var q = ["client_id": client.clientID, "redirect_uri": redirect, "response_type": "code", "scope": provider.scope,
                 "state": state, "code_challenge": challenge(verifier), "code_challenge_method": "S256", "login_hint": email]
        q.merge(provider.extra) { a, _ in a }
        comps.queryItems = q.map { URLQueryItem(name: $0.key, value: $0.value) }
        await openURL(comps.url!)
        let params = try await listener.waitForCallback(timeout: 300)
        guard params["state"] == state else { throw MailError.oauth("la respuesta no corresponde a esta solicitud") }
        if let e = params["error"] { throw MailError.oauth(params["error_description"] ?? e) }
        guard let code = params["code"] else { throw MailError.oauth("no se recibió el código de autorización") }
        let r = try await request(provider, client, ["grant_type": "authorization_code", "code": code, "redirect_uri": redirect, "code_verifier": verifier])
        guard let refresh = r.refresh_token else { throw MailError.oauth("el proveedor no concedió acceso permanente") }
        let tokens = OAuthTokens(accessToken: r.access_token, refreshToken: refresh, expiresAt: Date().addingTimeInterval(r.expires_in))
        return (tokens, r.id_token.flatMap(emailClaim))
    }

    public static func refresh(provider: OAuthProvider, client: OAuthClient, tokens: OAuthTokens) async throws -> OAuthTokens {
        guard !client.clientID.isEmpty else { throw MailError.oauthNotConfigured(provider.name) }
        let r = try await request(provider, client, ["grant_type": "refresh_token", "refresh_token": tokens.refreshToken])
        return OAuthTokens(accessToken: r.access_token, refreshToken: r.refresh_token ?? tokens.refreshToken,
                           expiresAt: Date().addingTimeInterval(r.expires_in))
    }

    private struct TokenResponse: Decodable {
        var access_token: String; var refresh_token: String?; var expires_in: Double; var id_token: String?
    }
    private struct ErrorResponse: Decodable { var error: String; var error_description: String? }

    static func formEncode(_ p: [String: String]) -> Data {
        var ok = CharacterSet.alphanumerics; ok.insert(charactersIn: "-._~")
        return Data(p.map { "\($0.key)=\($0.value.addingPercentEncoding(withAllowedCharacters: ok) ?? "")" }.joined(separator: "&").utf8)
    }

    private static func request(_ provider: OAuthProvider, _ client: OAuthClient, _ params: [String: String]) async throws -> TokenResponse {
        var p = params
        p["client_id"] = client.clientID
        if !client.clientSecret.isEmpty { p["client_secret"] = client.clientSecret }
        var req = URLRequest(url: provider.token)
        req.httpMethod = "POST"
        req.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        req.httpBody = formEncode(p)
        let (data, response): (Data, URLResponse)
        do { (data, response) = try await URLSession(configuration: .ephemeral).data(for: req) }
        catch { throw MailError.connection(error.localizedDescription) }
        guard (response as? HTTPURLResponse)?.statusCode == 200 else {
            let e = try? JSONDecoder().decode(ErrorResponse.self, from: data)
            if e?.error == "invalid_grant" { throw MailError.authentication("la sesión ha caducado; vuelve a iniciar sesión") }
            throw MailError.oauth(e?.error_description ?? e?.error ?? "respuesta no válida")
        }
        do { return try JSONDecoder().decode(TokenResponse.self, from: data) }
        catch { throw MailError.oauth("respuesta no válida") }
    }

    /// Solo informativo (comprobar qué cuenta se eligió); llega por TLS directamente del emisor.
    static func emailClaim(_ jwt: String) -> String? {
        let parts = jwt.split(separator: ".")
        guard parts.count == 3 else { return nil }
        let b64 = parts[1].replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        guard let o = try? JSONSerialization.jsonObject(with: TransferEncoding.decodeBase64(Data(b64.utf8))) as? [String: Any] else { return nil }
        return (o["email"] as? String) ?? (o["preferred_username"] as? String)
    }
}

/// Servidor HTTP mínimo, solo en loopback, que recibe una única redirección.
final class LoopbackListener: @unchecked Sendable {
    private let listener: NWListener
    private let queue = DispatchQueue(label: "mailto.oauth")
    private var callback: CheckedContinuation<[String: String], Error>?
    private var early: [String: String]?

    init() throws {
        let p = NWParameters.tcp
        p.requiredInterfaceType = .loopback
        listener = try NWListener(using: p)
    }

    func start() async throws -> UInt16 {
        try await withCheckedThrowingContinuation { (c: CheckedContinuation<UInt16, Error>) in
            nonisolated(unsafe) var resumed = false
            listener.newConnectionHandler = { [weak self] in self?.handle($0) }
            listener.stateUpdateHandler = { [listener] state in
                guard !resumed else { return }
                switch state {
                case .ready: resumed = true; c.resume(returning: listener.port?.rawValue ?? 0)
                case .failed(let e): resumed = true; c.resume(throwing: MailError.oauth(e.localizedDescription))
                default: break
                }
            }
            listener.start(queue: queue)
        }
    }

    func stop() { listener.cancel() }

    func waitForCallback(timeout: TimeInterval) async throws -> [String: String] {
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { c in
                queue.async {
                    if let e = self.early { c.resume(returning: e); return }
                    self.callback = c
                    self.queue.asyncAfter(deadline: .now() + timeout) { self.fail(MailError.oauth("se agotó el tiempo de espera")) }
                }
            }
        } onCancel: { queue.async { self.fail(CancellationError()) } }
    }

    private func fail(_ e: Error) { callback?.resume(throwing: e); callback = nil }

    private func handle(_ conn: NWConnection) {
        conn.start(queue: queue)
        conn.receive(minimumIncompleteLength: 1, maximumLength: 16384) { [weak self] data, _, _, _ in
            guard let self, let data, let line = String(decoding: data, as: UTF8.self).split(separator: "\r\n").first else { conn.cancel(); return }
            let target = line.split(separator: " ").dropFirst().first.map(String.init) ?? "/"
            var params: [String: String] = [:]
            for i in URLComponents(string: target)?.queryItems ?? [] { params[i.name] = i.value?.replacingOccurrences(of: "+", with: " ") }
            let valid = params["code"] != nil || params["error"] != nil
            let body = valid
                ? "<!DOCTYPE html><meta charset=utf-8><title>Mailto</title><body style='font:17px -apple-system,Segoe UI,sans-serif;display:grid;place-items:center;height:90vh'><div><h2>Listo</h2><p>Ya puedes cerrar esta pestaña y volver a Mailto.</p></div>"
                : ""
            let head = "HTTP/1.1 \(valid ? "200 OK" : "404 Not Found")\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n"
            conn.send(content: Data((head + body).utf8), completion: .contentProcessed { _ in conn.cancel() })
            guard valid else { return }
            if let c = self.callback { c.resume(returning: params); self.callback = nil } else { self.early = params }
        }
    }
}

/// Entrega credenciales vigentes y renueva los tokens una sola vez aunque haya varias conexiones pidiéndolos.
public actor CredentialProvider {
    private let secrets: SecretStore
    private var clients: [AuthMethod: OAuthClient]
    private var refreshing: [String: Task<OAuthTokens, Error>] = [:]

    public init(secrets: SecretStore, clients: [AuthMethod: OAuthClient] = [:]) { self.secrets = secrets; self.clients = clients }

    public func setClient(_ c: OAuthClient, for auth: AuthMethod) { clients[auth] = c }
    public func client(for auth: AuthMethod) -> OAuthClient { clients[auth] ?? OAuthClient() }

    public nonisolated func setPassword(_ p: String, account: String, smtp: Bool = false) throws {
        try secrets.set(p, for: account + (smtp ? ".smtp" : ".password"))
    }
    public nonisolated func setTokens(_ t: OAuthTokens, account: String) throws {
        try secrets.set(String(decoding: JSONEncoder().encode(t), as: UTF8.self), for: account + ".oauth")
    }
    public nonisolated func forget(account: String) {
        for s in [".password", ".smtp", ".oauth"] { try? secrets.set(nil, for: account + s) }
    }

    public func credential(for account: Account, smtp: Bool = false) async throws -> Credential {
        guard let provider = OAuthProvider.provider(for: account.auth) else {
            if smtp, let p = secrets.get(account.id + ".smtp"), !p.isEmpty { return .password(p) }
            guard let p = secrets.get(account.id + ".password") else { throw MailError.authentication("falta la contraseña") }
            return .password(p)
        }
        guard let raw = secrets.get(account.id + ".oauth"), let tokens = try? JSONDecoder().decode(OAuthTokens.self, from: Data(raw.utf8)) else {
            throw MailError.authentication("inicia sesión de nuevo")
        }
        if tokens.expiresAt > Date().addingTimeInterval(120) { return .accessToken(tokens.accessToken) }
        if let t = refreshing[account.id] { return .accessToken(try await t.value.accessToken) }
        let client = client(for: account.auth)
        let task = Task { try await OAuthFlow.refresh(provider: provider, client: client, tokens: tokens) }
        refreshing[account.id] = task
        defer { refreshing[account.id] = nil }
        let fresh = try await task.value
        try setTokens(fresh, account: account.id)
        return .accessToken(fresh.accessToken)
    }
}
