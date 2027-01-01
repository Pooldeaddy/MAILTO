using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DnsClient;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Mailto.Core;

public sealed record ProviderPreset
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public List<string> Domains { get; init; } = [];
    public List<string> Mx { get; init; } = [];
    public List<AuthMethod> Auth { get; init; } = [];
    public bool AppendSent { get; init; }
    public ServerConfig Imap { get; init; } = new();
    public ServerConfig Smtp { get; init; } = new();
    public string? Help { get; init; }
    public string? HelpURL { get; init; }

    private sealed record FileModel(List<ProviderPreset> Providers);
    public static IReadOnlyList<ProviderPreset> All { get; } = Load();
    private static List<ProviderPreset> Load()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("providers.json")!;
        return JsonSerializer.Deserialize<FileModel>(s, Json.Options)!.Providers;
    }
    public static ProviderPreset Other => All[^1];
    public static ProviderPreset ById(string id) => All.FirstOrDefault(p => p.Id == id) ?? Other;
}

public static class Autoconfig
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 1 << 20 };

    public static string Domain(string email) => email.LastIndexOf('@') is >= 0 and var i ? email[(i + 1)..].Trim().ToLowerInvariant() : "";
    public static ProviderPreset? ForDomain(string domain) => ProviderPreset.All.FirstOrDefault(p => p.Domains.Contains(domain));
    internal static ProviderPreset? ForMx(IReadOnlyCollection<string> hosts) => ProviderPreset.All.FirstOrDefault(p => p.Mx.Any(s => hosts.Any(h => h == s || h.EndsWith("." + s, StringComparison.Ordinal))));

    /// <summary>
    /// Proveedor conocido → registros MX → autoconfig del dominio → base de datos de Thunderbird → nombres habituales.
    /// Solo se consulta el dominio; la dirección nunca sale del equipo.
    /// </summary>
    public static async Task<ProviderPreset?> DiscoverAsync(string email, CancellationToken ct = default)
    {
        var domain = Domain(email);
        if (!domain.Contains('.') || domain.Any(c => !char.IsLetterOrDigit(c) && c is not '.' and not '-')) return null;
        if (ForDomain(domain) is { } known) return known;
        if (ForMx(await MxHostsAsync(domain, ct)) is { } byMx) return byMx;
        foreach (var url in new[] { $"https://autoconfig.{domain}/mail/config-v1.1.xml", $"https://{domain}/.well-known/autoconfig/mail/config-v1.1.xml", $"https://autoconfig.thunderbird.net/v1.1/{domain}" })
            try { if (Parse(await Http.GetStringAsync(url, ct), email) is { } p) return p; }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or UriFormatException || (e is TaskCanceledException && !ct.IsCancellationRequested)) { }
        return await ProbeAsync(domain, ct);
    }

    internal static async Task<List<string>> MxHostsAsync(string domain, CancellationToken ct)
    {
        try
        {
            var r = await new LookupClient(new LookupClientOptions { Timeout = TimeSpan.FromSeconds(4), Retries = 1 }).QueryAsync(domain, QueryType.MX, cancellationToken: ct);
            return r.Answers.MxRecords().OrderBy(m => m.Preference).Select(m => m.Exchange.Value.TrimEnd('.').ToLowerInvariant()).ToList();
        }
        catch (Exception e) when (e is DnsResponseException or SocketException or InvalidOperationException) { return []; }
    }

    private static async Task<ProviderPreset?> ProbeAsync(string domain, CancellationToken ct)
    {
        var imap = FirstAsync(new[] { "imap", "mail" }.Select(h => new ServerConfig { Host = $"{h}.{domain}", Port = 993, Security = ConnectionSecurity.Tls }), true, ct);
        var smtp = FirstAsync(new[] { "smtp", "mail" }.SelectMany(h => new ServerConfig[] {
            new() { Host = $"{h}.{domain}", Port = 465, Security = ConnectionSecurity.Tls }, new() { Host = $"{h}.{domain}", Port = 587, Security = ConnectionSecurity.StartTLS } }), false, ct);
        if (await imap is not { } i) { _ = await smtp; return null; }
        return ProviderPreset.Other with { Imap = i, Smtp = await smtp ?? new() { Host = i.Host, Port = 587, Security = ConnectionSecurity.StartTLS } };
    }

    private static async Task<ServerConfig?> FirstAsync(IEnumerable<ServerConfig> configs, bool imap, CancellationToken ct)
    {
        var tests = configs.Select(async c =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(6));
            try { using MailKit.IMailService s = imap ? new ImapClient { CheckCertificateRevocation = false } : new SmtpClient { CheckCertificateRevocation = false }; await s.ConnectAsync(c.Host, c.Port, c.Security.Options(), limit.Token); return c; }
            catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        }).ToList();
        return (await Task.WhenAll(tests)).FirstOrDefault(c => c is not null);
    }

    internal static SecureSocketOptions Options(this ConnectionSecurity s) => s switch
    {
        ConnectionSecurity.Tls => SecureSocketOptions.SslOnConnect,
        ConnectionSecurity.StartTLS => SecureSocketOptions.StartTls,
        _ => SecureSocketOptions.None,
    };

    internal static ProviderPreset? Parse(string xml, string email)
    {
        XDocument d;
        try { d = XDocument.Parse(xml); } catch (XmlException) { return null; }
        ServerConfig? Convert(XElement e)
        {
            string V(string n) => e.Elements().FirstOrDefault(x => x.Name.LocalName == n)?.Value.Trim() ?? "";
            // Nunca se acepta en automático una configuración sin cifrar.
            ConnectionSecurity? sec = V("socketType") switch { "SSL" => ConnectionSecurity.Tls, "STARTTLS" => ConnectionSecurity.StartTLS, _ => null };
            if (sec is null || V("hostname").Length == 0 || !int.TryParse(V("port"), out var port) || port is < 1 or > 65535) return null;
            var at = email.LastIndexOf('@');
            var user = V("username").Replace("%EMAILADDRESS%", email).Replace("%EMAILLOCALPART%", email[..at]).Replace("%EMAILDOMAIN%", email[(at + 1)..]);
            return new() { Host = V("hostname"), Port = port, Security = sec.Value, Username = user == email || user.Length == 0 ? null : user };
        }
        var all = d.Descendants().ToList();
        var i = all.Where(e => e.Name.LocalName == "incomingServer" && e.Attribute("type")?.Value == "imap").Select(Convert).FirstOrDefault(c => c is not null);
        var o = all.Where(e => e.Name.LocalName == "outgoingServer").Select(Convert).FirstOrDefault(c => c is not null);
        if (i is null || o is null) return null;
        return ProviderPreset.All.FirstOrDefault(p => p.Imap.Host.Length > 0 && p.Imap.Host == i.Host) ?? ProviderPreset.Other with { Imap = i, Smtp = o };
    }
}
