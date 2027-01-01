namespace Mailto.Core.Tests;

public class OAuthTests
{
    [Fact] public void Pkce() => Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", OAuthFlow.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk")); // RFC 7636, apéndice B

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task RetornoPorLoopback(bool v6)
    {
        using var l = new LoopbackListener(v6);
        using var http = new HttpClient();
        var wait = l.WaitAsync(TimeSpan.FromSeconds(10), default);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{l.Port}/favicon.ico")).StatusCode);
        Assert.Contains("Listo", await http.GetStringAsync($"http://{(v6 ? "localhost" : "127.0.0.1")}:{l.Port}/?state=a%2Bb&code=4%2F0x+y"));
        var r = await wait;
        Assert.Equal(("a+b", "4/0x y"), (r["state"], r["code"]));
    }

    [Fact] public async Task EstadoAjenoSeRechaza()
    {
        using var http = new HttpClient();
        var e = await Assert.ThrowsAsync<MailException>(() => OAuthFlow.SignInAsync(OAuthProvider.Google, new("id"), "yo@gmail.com", async u =>
        {
            Assert.Contains("code_challenge_method=S256", u.Query);
            var redirect = Uri.UnescapeDataString(u.Query.Split("redirect_uri=")[1].Split('&')[0]);
            await http.GetAsync(redirect + "/?state=otro&code=robado");
        }));
        Assert.Equal(MailErrorKind.OAuth, e.Kind);
    }

    [Fact] public async Task CredencialesVigentesYFaltantes()
    {
        var c = new CredentialProvider(new MemorySecrets());
        var a = T.Account() with { Auth = AuthMethod.OauthMicrosoft };
        await Assert.ThrowsAsync<MailException>(() => c.GetAsync(a));
        c.SetTokens("a", new("token", "r", DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal(new Credential("token", true), await c.GetAsync(a));
        c.SetTokens("a", new("token", "r", DateTimeOffset.UtcNow));
        Assert.Equal(MailErrorKind.OAuthNotConfigured, (await Assert.ThrowsAsync<MailException>(() => c.GetAsync(a))).Kind);
        c.Forget("a");
        Assert.Equal(MailErrorKind.Authentication, (await Assert.ThrowsAsync<MailException>(() => c.GetAsync(a))).Kind);
    }

    [Fact] public void Proveedores()
    {
        Assert.Equal("other", ProviderPreset.Other.Id);
        Assert.Equal("google", Autoconfig.ForDomain("gmail.com")!.Id);
        Assert.Equal(AuthMethod.OauthMicrosoft, Autoconfig.ForDomain("hotmail.com")!.Auth[0]);
        Assert.Equal("microsoft365", Autoconfig.ForMx(["empresa-es.mail.protection.outlook.com"])!.Id);
        Assert.Null(Autoconfig.ForMx(["malgoogle.com"]));
        const string xml = """
        <clientConfig><emailProvider id="x"><incomingServer type="pop3"><hostname>p</hostname><port>995</port><socketType>SSL</socketType></incomingServer>
        <incomingServer type="imap"><hostname>plano</hostname><port>143</port><socketType>plain</socketType></incomingServer>
        <incomingServer type="imap"><hostname>i.x.es</hostname><port>993</port><socketType>SSL</socketType><username>%EMAILLOCALPART%</username></incomingServer>
        <outgoingServer type="smtp"><hostname>s.x.es</hostname><port>587</port><socketType>STARTTLS</socketType><username>%EMAILADDRESS%</username></outgoingServer></emailProvider></clientConfig>
        """;
        var p = Autoconfig.Parse(xml, "ana@x.es")!;
        Assert.Equal(("i.x.es", "ana", ConnectionSecurity.Tls), (p.Imap.Host, p.Imap.Username, p.Imap.Security));
        Assert.Equal(("s.x.es", 587, ConnectionSecurity.StartTLS), (p.Smtp.Host, p.Smtp.Port, p.Smtp.Security));
        Assert.Null(p.Smtp.Username);
        Assert.Null(Autoconfig.Parse("<html>no</html>", "ana@x.es"));
    }
}
