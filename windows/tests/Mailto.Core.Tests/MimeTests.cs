using System.Text;
using MailKit;

namespace Mailto.Core.Tests;

public class MimeTests
{
    [Fact] public void ConstruirYLeer()
    {
        var data = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
        var d = new Draft
        {
            FromAddress = "yo@ejemplo.es", To = [new("Ñandú", "n@ejemplo.es")], Bcc = [new("oculto@ejemplo.es")], Subject = "Presupuesto año 2027\r\nX-Mal: 1",
            BodyHtml = "<p>Hola <b>señor</b></p><img src=\"cid:logo1\">\n.\n..punto",
            Attachments = [new() { Id = "logo1", Filename = "logo.png", MimeType = "image/png", Data = [1, 2, 3] }, new() { Filename = "Año fiscal.pdf", MimeType = "application/pdf", Data = data }],
        };
        var raw = MimeBuilder.ToBytes(MimeBuilder.Build(d, "José"));
        var p = ParsedMessage.Parse(raw);
        Assert.Equal("Presupuesto año 2027 X-Mal: 1", p.Message.Subject);
        Assert.Null(p.Message.Headers["X-Mal"]);
        Assert.Equal("José", p.Message.From.Mailboxes.Single().Name);
        Assert.Empty(p.Message.Bcc);
        Assert.Contains("Hola <b>señor</b>", p.Html);
        Assert.Contains("Hola señor", p.PlainText);
        var a = Assert.Single(p.VisibleAttachments);
        Assert.Equal("Año fiscal.pdf", a.Filename);
        Assert.Equal(data, a.Data);
        Assert.Equal("logo1", p.Attachments.Single(x => x.IsInline).ContentId);
        Assert.All(raw, b => Assert.True(b < 128));
        Assert.All(Encoding.ASCII.GetString(raw).Split("\r\n"), l => Assert.True(l.Length <= 998));
        Assert.Single(MimeBuilder.Build(d, "", includeBcc: true).Bcc);
    }

    [Theory]
    [InlineData("")] [InlineData("\n\n")] [InlineData("Subject: x")] [InlineData("Content-Type: multipart/mixed; boundary=\"b\"\n\n--b\n\nsin cierre")]
    [InlineData("Content-Type: multipart/mixed\n\nsin delimitador")] [InlineData("Content-Transfer-Encoding: base64\n\n!!!=")] [InlineData("Content-Type: text/plain; charset=inventado\n\nhola")]
    public void MensajesDefectuosos(string s) => Assert.NotNull(ParsedMessage.Parse(T.Raw(s)).PlainText);

    [Fact] public void NombresDeAdjuntoPeligrosos()
    {
        Assert.Equal("_.._.ssh_authorized_keys", ParsedMessage.SafeFilename("../../.ssh/authorized_keys"));
        Assert.Equal("facturafdp.exe", ParsedMessage.SafeFilename("factura\u202Efdp.exe"));
        Assert.Equal("adjunto", ParsedMessage.SafeFilename("..."));
        Assert.Equal("_CON.txt", ParsedMessage.SafeFilename("CON.txt"));
        Assert.Equal("a_b_.pdf", ParsedMessage.SafeFilename("a:b?.pdf"));
    }

    [Fact] public void HtmlATexto()
    {
        Assert.Equal("Hola & adiós\nDos\ntres", HtmlText.PlainText("<style>p{}</style><p>Hola&nbsp;&amp; adi&oacute;s</p><!-- x --><p>Dos<br>tres</p>"));
        Assert.Equal("a b\n• uno\n• dos", HtmlText.PlainText("<table><tr><td>a</td><td>b</td></tr></table><ul><li>uno</li><li>dos</li></ul><script>x</script>"));
        Assert.Equal("<p>Hola</p>", HtmlText.BodyFragment("<html><head><title>x</title></head><body class='a'><p>Hola</p><script>alert(1)</script></body></html>"));
        var h = HtmlText.FromPlain("Ver https://ejemplo.es/a?b=1&c=2 <ya>\n> cita\n>> doble\nfin");
        Assert.Contains("<a href=\"https://ejemplo.es/a?b=1&amp;c=2\">", h);
        Assert.Contains("&lt;ya&gt;", h);
        Assert.Contains("</blockquote></blockquote>fin", h);
    }

    [Fact] public void PapelesDeCarpeta()
    {
        var r = AccountEngine.Roles([
            ("INBOX", "INBOX", "/", FolderAttributes.None), ("Enviados", "Enviados", "/", FolderAttributes.None), ("Sent", "Sent", "/", FolderAttributes.Sent),
            ("Papelera", "Papelera", "/", FolderAttributes.None), ("[Gmail]", "[Gmail]", "/", FolderAttributes.NoSelect), ("INBOX", "INBOX", "/", FolderAttributes.Inbox),
        ]).ToDictionary(f => f.Path);
        Assert.Equal(5, r.Count);
        Assert.Equal(FolderRole.Inbox, r["INBOX"].Role);
        Assert.Equal(FolderRole.Sent, r["Sent"].Role);
        Assert.Equal(FolderRole.Other, r["Enviados"].Role); // manda lo que declara el servidor
        Assert.Equal(FolderRole.Trash, r["Papelera"].Role);
        Assert.False(r["[Gmail]"].Selectable);
    }
}
