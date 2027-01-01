namespace Mailto.Core.Presentation;

/// <summary>Alta de una cuenta: detectar el servicio, autorizar, comprobar entrada y salida, y guardar solo si todo funciona.</summary>
public sealed class AccountSetup(AppModel model)
{
    private static readonly string[] Colors = ["#0A84FF", "#30A14E", "#E8710A", "#A142F4", "#D93025", "#00897B", "#B8860B"];

    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public ProviderPreset Preset { get; private set; } = ProviderPreset.Other;
    public AuthMethod Auth { get; set; }
    public string Password { get; set; } = "";
    public ServerConfig Imap { get; private set; } = new();
    public ServerConfig Smtp { get; private set; } = new();
    public bool AllowInvalidCertificate { get; set; }
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";

    public bool NeedsClient => Auth != AuthMethod.Password && model.Service.Credentials.Client(Auth).ClientId.Length == 0;
    public string ProviderName => OAuthProvider.For(Auth)?.Name ?? "";
    public bool CanDiscover => ComposeFactory.IsValidAddress(Email.Trim()) && Email.Contains('.', StringComparison.Ordinal);
    public bool CanConnect => Auth == AuthMethod.Password ? Password.Length > 0 && Imap.Host.Trim().Length > 0 && Smtp.Host.Trim().Length > 0 : !NeedsClient || ClientId.Trim().Length > 0;

    /// <summary>Devuelve un aviso si no se reconoce el servicio; entonces hay que escribir los servidores.</summary>
    public async Task<string?> DiscoverAsync(CancellationToken ct = default)
    {
        Email = Email.Trim();
        if (model.Accounts.Any(a => a.Email.Equals(Email, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("Esa cuenta ya está añadida.");
        var found = await Autoconfig.DiscoverAsync(Email, ct);
        Use(found ?? ProviderPreset.Other);
        return found is null ? $"No se encontró la configuración de {Autoconfig.Domain(Email)}. Escribe los servidores que te haya dado tu empresa." : null;
    }

    internal void Use(ProviderPreset p) { Preset = p; Imap = p.Imap with { }; Smtp = p.Smtp with { }; Auth = p.Auth.FirstOrDefault(); }

    public async Task ConnectAsync(Func<Uri, Task> openBrowser, Action<string> progress, CancellationToken ct = default)
    {
        var a = new Account
        {
            Label = Preset.Id == "other" ? Autoconfig.Domain(Email) : Email, DisplayName = Name.Trim(), Email = Email, ProviderId = Preset.Id, Auth = Auth, Imap = Clean(Imap), Smtp = Clean(Smtp),
            AppendSent = Preset.AppendSent, AllowInvalidCertificate = AllowInvalidCertificate, ColorHex = Colors[model.Accounts.Count % Colors.Length],
        };
        var creds = model.Service.Credentials;
        try
        {
            if (Auth == AuthMethod.Password) creds.SetPassword(a.Id, Password);
            else
            {
                if (NeedsClient) OAuthClients.Save(model.Service, Auth, new(ClientId.Trim(), ClientSecret.Trim()));
                progress("Continúa en el navegador…");
                await SignInAsync(model.Service, a, openBrowser, ct);
            }
            progress("Comprobando la conexión…");
            await model.Service.VerifyAsync(a, ct);
            await model.Service.SaveAsync(a);
        }
        catch { creds.Forget(a.Id); throw; }
    }

    private static ServerConfig Clean(ServerConfig c) => c with { Host = c.Host.Trim(), Username = string.IsNullOrWhiteSpace(c.Username) ? null : c.Username.Trim() };

    public static async Task SignInAsync(MailService service, Account a, Func<Uri, Task> openBrowser, CancellationToken ct = default)
    {
        var (tokens, who) = await OAuthFlow.SignInAsync(OAuthProvider.For(a.Auth)!, service.Credentials.Client(a.Auth), a.Email, openBrowser, ct);
        if (who is not null && !who.Equals(a.Email, StringComparison.OrdinalIgnoreCase)) throw new MailException(MailErrorKind.OAuth, $"has iniciado sesión con {who}, no con {a.Email}");
        service.Credentials.SetTokens(a.Id, tokens);
    }
}

/// <summary>Identificadores OAuth propios de cada instalación (docs/OAUTH.md).</summary>
public static class OAuthClients
{
    private static string Key(AuthMethod a) => "oauth-client-" + a;

    /// <param name="fallback">Identificadores incluidos al compilar, si los hay.</param>
    public static void Load(MailService s, IReadOnlyDictionary<AuthMethod, OAuthClient> fallback)
    {
        foreach (var a in new[] { AuthMethod.OauthGoogle, AuthMethod.OauthMicrosoft })
            if (s.Store.Value<OAuthClient>(Key(a)) is { ClientId.Length: > 0 } saved) s.Credentials.SetClient(a, saved);
            else if (fallback.TryGetValue(a, out var c) && c.ClientId.Length > 0) s.Credentials.SetClient(a, c);
    }

    // El «secreto» de una app de escritorio no es confidencial según Google; lo sensible son los tokens, que van cifrados.
    public static void Save(MailService s, AuthMethod a, OAuthClient c) { s.Store.SetValue(Key(a), c); s.Credentials.SetClient(a, c); }
}
