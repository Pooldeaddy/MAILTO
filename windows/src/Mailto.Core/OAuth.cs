using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mailto.Core;

/// <param name="ClientSecret">Google lo exige en clientes de escritorio aunque, según su documentación, ahí no se considera secreto.</param>
public sealed record OAuthClient(string ClientId = "", string ClientSecret = "");
public sealed record OAuthTokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt);

public sealed record OAuthProvider(string Name, string Authorize, string Token, string Scope, string RedirectHost, IReadOnlyDictionary<string, string> Extra)
{
    public static readonly OAuthProvider Google = new("Google", "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token",
        "https://mail.google.com/ openid email", "127.0.0.1", new Dictionary<string, string> { ["access_type"] = "offline", ["prompt"] = "consent" });
    public static readonly OAuthProvider Microsoft = new("Microsoft", "https://login.microsoftonline.com/common/oauth2/v2.0/authorize", "https://login.microsoftonline.com/common/oauth2/v2.0/token",
        "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access openid email", "localhost",
        new Dictionary<string, string> { ["prompt"] = "select_account" });

    public static OAuthProvider? For(AuthMethod a) => a switch { AuthMethod.OauthGoogle => Google, AuthMethod.OauthMicrosoft => Microsoft, _ => null };
}

public static class OAuthFlow
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    internal static string RandomToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    internal static string Challenge(string verifier) => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    /// <summary>Autorización en el navegador del sistema con PKCE y retorno por loopback (RFC 8252).</summary>
    public static async Task<(OAuthTokens Tokens, string? Email)> SignInAsync(OAuthProvider provider, OAuthClient client, string email, Func<Uri, Task> openUrl, CancellationToken ct = default)
    {
        if (client.ClientId.Length == 0) throw new MailException(MailErrorKind.OAuthNotConfigured, provider.Name);
        string verifier = RandomToken(), state = RandomToken();
        using var listener = new LoopbackListener(provider.RedirectHost == "localhost");
        var redirect = $"http://{provider.RedirectHost}:{listener.Port}";
        var q = new Dictionary<string, string>
        {
            ["client_id"] = client.ClientId, ["redirect_uri"] = redirect, ["response_type"] = "code", ["scope"] = provider.Scope, ["state"] = state,
            ["code_challenge"] = Challenge(verifier), ["code_challenge_method"] = "S256", ["login_hint"] = email,
        };
        foreach (var (k, v) in provider.Extra) q[k] = v;
        await openUrl(new Uri(provider.Authorize + "?" + string.Join('&', q.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"))));
        var r = await listener.WaitAsync(TimeSpan.FromMinutes(5), ct);
        if (r.GetValueOrDefault("state") != state) throw new MailException(MailErrorKind.OAuth, "la respuesta no corresponde a esta solicitud");
        if (r.TryGetValue("error", out var err)) throw new MailException(MailErrorKind.OAuth, r.GetValueOrDefault("error_description") ?? err);
        if (!r.TryGetValue("code", out var code)) throw new MailException(MailErrorKind.OAuth, "no se recibió el código de autorización");
        var t = await RequestAsync(provider, client, new() { ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirect, ["code_verifier"] = verifier }, ct);
        if (t.RefreshToken is null) throw new MailException(MailErrorKind.OAuth, "el proveedor no concedió acceso permanente");
        return (new(t.AccessToken, t.RefreshToken, DateTimeOffset.UtcNow.AddSeconds(t.ExpiresIn)), t.IdToken is { } id ? EmailClaim(id) : null);
    }

    public static async Task<OAuthTokens> RefreshAsync(OAuthProvider provider, OAuthClient client, OAuthTokens tokens)
    {
        if (client.ClientId.Length == 0) throw new MailException(MailErrorKind.OAuthNotConfigured, provider.Name);
        var t = await RequestAsync(provider, client, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = tokens.RefreshToken }, default);
        return new(t.AccessToken, t.RefreshToken ?? tokens.RefreshToken, DateTimeOffset.UtcNow.AddSeconds(t.ExpiresIn));
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken, [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] double ExpiresIn, [property: JsonPropertyName("id_token")] string? IdToken);
    private sealed record ErrorResponse([property: JsonPropertyName("error")] string? Error, [property: JsonPropertyName("error_description")] string? Description);

    private static async Task<TokenResponse> RequestAsync(OAuthProvider provider, OAuthClient client, Dictionary<string, string> p, CancellationToken ct)
    {
        p["client_id"] = client.ClientId;
        if (client.ClientSecret.Length > 0) p["client_secret"] = client.ClientSecret;
        string body;
        bool ok;
        try
        {
            using var r = await Http.PostAsync(provider.Token, new FormUrlEncodedContent(p), ct);
            body = await r.Content.ReadAsStringAsync(ct);
            ok = r.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested)) { throw new MailException(MailErrorKind.Connection, e.Message, e); }
        try
        {
            if (ok && JsonSerializer.Deserialize<TokenResponse>(body) is { AccessToken.Length: > 0 } t) return t;
            var e = JsonSerializer.Deserialize<ErrorResponse>(body);
            if (e?.Error == "invalid_grant") throw new MailException(MailErrorKind.Authentication, "la sesión ha caducado; vuelve a iniciar sesión");
            throw new MailException(MailErrorKind.OAuth, e?.Description ?? e?.Error ?? "respuesta no válida");
        }
        catch (JsonException) { throw new MailException(MailErrorKind.OAuth, "respuesta no válida"); }
    }

    /// <summary>Solo informativo (comprobar qué cuenta se eligió); llega por TLS directamente del emisor.</summary>
    internal static string? EmailClaim(string jwt)
    {
        try
        {
            if (jwt.Split('.') is not [_, var payload, _]) return null;
            using var d = JsonDocument.Parse(Base64Url.DecodeFromChars(payload));
            foreach (var k in new[] { "email", "preferred_username" }) if (d.RootElement.TryGetProperty(k, out var v)) return v.GetString();
        }
        catch (Exception e) when (e is FormatException or JsonException) { }
        return null;
    }
}

/// <summary>Servidor HTTP mínimo, solo en loopback, que recibe una única redirección. Se evita HttpListener porque puede requerir permisos de administrador.</summary>
internal sealed class LoopbackListener : IDisposable
{
    private readonly List<TcpListener> _listeners = [];
    private readonly TaskCompletionSource<Dictionary<string, string>> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    public int Port { get; }

    public LoopbackListener(bool alsoIPv6)
    {
        var v4 = new TcpListener(IPAddress.Loopback, 0);
        v4.Start();
        Port = ((IPEndPoint)v4.LocalEndpoint).Port;
        _listeners.Add(v4);
        // «localhost» puede resolverse primero a ::1.
        if (alsoIPv6) try { var v6 = new TcpListener(IPAddress.IPv6Loopback, Port); v6.Start(); _listeners.Add(v6); } catch (SocketException) { }
        foreach (var l in _listeners) _ = AcceptAsync(l);
    }

    public async Task<Dictionary<string, string>> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        try { return await _result.Task.WaitAsync(timeout, ct); }
        catch (TimeoutException) { throw new MailException(MailErrorKind.OAuth, "se agotó el tiempo de espera"); }
    }

    private async Task AcceptAsync(TcpListener l)
    {
        try { while (true) _ = HandleAsync(await l.AcceptTcpClientAsync(_stop.Token)); }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task HandleAsync(TcpClient c)
    {
        using (c)
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                var s = c.GetStream();
                var buf = new byte[16384];
                var n = 0;
                while (n < buf.Length && buf.AsSpan(0, n).IndexOf("\r\n"u8) < 0)
                {
                    var k = await s.ReadAsync(buf.AsMemory(n), limit.Token);
                    if (k == 0) break;
                    n += k;
                }
                var target = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n")[0].Split(' ') is [_, var t, ..] ? t : "/";
                var q = target.IndexOf('?');
                var p = new Dictionary<string, string>();
                if (q >= 0) foreach (var pair in target[(q + 1)..].Split('&')) if (pair.IndexOf('=') is > 0 and var e) p[pair[..e]] = WebUtility.UrlDecode(pair[(e + 1)..]);
                var valid = p.ContainsKey("code") || p.ContainsKey("error");
                var body = Encoding.UTF8.GetBytes(valid ? "<!DOCTYPE html><meta charset=utf-8><title>Mailto</title><body style='font:17px Segoe UI,sans-serif;display:grid;place-items:center;height:90vh'><div><h2>Listo</h2><p>Ya puedes cerrar esta pestaña y volver a Mailto.</p></div>" : "");
                var head = $"HTTP/1.1 {(valid ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                await s.WriteAsync(Encoding.ASCII.GetBytes(head), limit.Token);
                await s.WriteAsync(body, limit.Token);
                if (valid) _result.TrySetResult(p);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
    }

    public void Dispose() { _stop.Cancel(); foreach (var l in _listeners) l.Stop(); }
}

public sealed record Credential(string Secret, bool IsAccessToken);

/// <summary>Entrega credenciales vigentes y renueva los tokens una sola vez aunque haya varias conexiones pidiéndolos.</summary>
public sealed class CredentialProvider(ISecretStore secrets)
{
    private readonly Dictionary<AuthMethod, OAuthClient> _clients = [];
    private readonly Dictionary<string, Task<OAuthTokens>> _refreshing = [];
    private readonly Lock _gate = new();

    public void SetClient(AuthMethod a, OAuthClient c) { lock (_gate) _clients[a] = c; }
    public OAuthClient Client(AuthMethod a) { lock (_gate) return _clients.GetValueOrDefault(a) ?? new(); }

    public void SetPassword(string account, string password, bool smtp = false) => secrets.Set(account + (smtp ? ".smtp" : ".password"), password.Length == 0 ? null : password);
    public void SetTokens(string account, OAuthTokens t) => secrets.Set(account + ".oauth", Json.Write(t));
    public void Forget(string account) { foreach (var s in new[] { ".password", ".smtp", ".oauth" }) secrets.Set(account + s, null); }

    public async Task<Credential> GetAsync(Account a, bool smtp = false)
    {
        if (OAuthProvider.For(a.Auth) is not { } provider)
        {
            if (smtp && secrets.Get(a.Id + ".smtp") is { Length: > 0 } own) return new(own, false);
            return new(secrets.Get(a.Id + ".password") ?? throw new MailException(MailErrorKind.Authentication, "falta la contraseña"), false);
        }
        Task<OAuthTokens> task;
        lock (_gate)
            if (!_refreshing.TryGetValue(a.Id, out task!))
            {
                if (secrets.Get(a.Id + ".oauth") is not { } raw || Json.Read<OAuthTokens>(raw) is not { } tokens) throw new MailException(MailErrorKind.Authentication, "inicia sesión de nuevo");
                if (tokens.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2)) return new(tokens.AccessToken, true);
                var client = _clients.GetValueOrDefault(a.Auth) ?? new();
                _refreshing[a.Id] = task = Task.Run(async () =>
                {
                    try { var t = await OAuthFlow.RefreshAsync(provider, client, tokens); SetTokens(a.Id, t); return t; }
                    finally { lock (_gate) _refreshing.Remove(a.Id); }
                });
            }
        return new((await task).AccessToken, true);
    }
}
