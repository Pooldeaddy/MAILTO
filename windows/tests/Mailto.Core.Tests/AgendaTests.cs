using System.Text;
using Mailto.Core;
using Mailto.Core.Presentation;
using Xunit;

namespace Mailto.Core.Tests;

public class AgendaTests
{
    [Fact] public void VCard_de_varias_versiones()
    {
        var text = "BEGIN:VCARD\r\nVERSION:3.0\r\nN:García López;José Manuel;;;\r\nFN:José Manuel García López\r\nORG:Obras\\, S.L.;Taller\r\nitem1.EMAIL;type=INTERNET;type=pref:jm@ejemplo.es\r\nitem1.X-ABLabel:Trabajo\r\nTEL;type=CELL:+34 600 11 22 33\r\nNOTE:Línea uno\\nlínea\r\n  dos\r\nBDAY:1980-05-01\r\nEND:VCARD\r\n"
            + "BEGIN:VCARD\nVERSION:2.1\nN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:Mu=C3=B1oz;Bego=C3=\n=B1a;;;\nEMAIL;INTERNET:bego@ejemplo.org\nEND:VCARD\n"
            + "BEGIN:VCARD\nVERSION:4.0\nFN:Taller Rueda\nEMAIL:citas@ejemplo.biz\nTEL;VALUE=uri:tel:+34-981-000-111\nPHOTO:data:image/png;base64,AAAA\nEND:VCARD\n";
        var c = Agenda.Parse(Encoding.UTF8.GetBytes(text));
        Assert.Equal(3, c.Count);
        Assert.Equal(("José Manuel", "García López", "Obras, S.L., Taller"), (c[0].Given, c[0].Family, c[0].Company));
        Assert.Equal(["jm@ejemplo.es"], c[0].Emails);
        Assert.Equal("Línea uno\nlínea dos", c[0].Notes);
        Assert.Equal(["BDAY:1980-05-01"], c[0].Extra);
        Assert.Equal("Begoña Muñoz", c[1].FullName);
        Assert.Equal("Taller Rueda", c[2].Given);
        Assert.Equal(["+34-981-000-111"], c[2].Phones);
        Assert.Empty(c[2].Extra);
        // Ida y vuelta, con líneas largas y acentos.
        c[0].Notes = string.Concat(Enumerable.Repeat("ñandú; coma, ", 30)).Trim();
        var written = VCard.Write([c[0], c[1]]);
        Assert.All(written.Split("\r\n"), l => Assert.True(Encoding.UTF8.GetByteCount(l) <= 75));
        var back = VCard.Parse(written);
        Assert.Equal((c[0].Notes, c[0].Company, "Begoña Muñoz"), (back[0].Notes, back[0].Company, back[1].FullName));
        Assert.Equal(c[0].Extra, back[0].Extra);
    }

    [Fact] public void Csv_de_Google_Outlook_y_Excel()
    {
        var g = Assert.Single(ContactCsv.Parse("First Name,Last Name,Organization Name,E-mail 1 - Label,E-mail 1 - Value,Phone 1 - Label,Phone 1 - Value\nAna,Ruiz,\"Estudio \"\"A\"\"\",* ,ana@ejemplo.es ::: ana2@ejemplo.es,Mobile,600111222\n"));
        Assert.Equal(["ana@ejemplo.es", "ana2@ejemplo.es"], g.Emails);
        Assert.Equal(("Estudio \"A\"", "600111222"), (g.Company, g.Phones[0]));
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var e = Assert.Single(Agenda.Parse(Encoding.GetEncoding(1252).GetBytes("Nombre;Correo electrónico;Teléfono\r\nÓscar Vidal;oscar@ejemplo.net;981 1\r\n;;\r\n")));
        Assert.Equal(("Óscar Vidal", "oscar@ejemplo.net"), (e.Given, e.Emails[0]));
        Assert.Equal(["Marta", "Lucía"], ContactCsv.Parse("Marta,marta@ejemplo.org\nLucía,lucia@ejemplo.com\n").Select(c => c.Given));
        Assert.Empty(ContactCsv.Parse("a,b\n1,2"));
        Assert.Empty(ContactCsv.Parse(""));
        ContactCard x = new() { Given = "Ana", Family = "Ruiz, hija", Emails = ["1@x.es", "2@x.es", "3@x.es", "4@x.es"], Notes = "dos\nlíneas" };
        var back = Assert.Single(ContactCsv.Parse(ContactCsv.Write([x])));
        Assert.Equal((x.Family, x.Notes), (back.Family, back.Notes));
        Assert.Equal(x.Emails, back.Emails);
    }

    [Fact] public void Importar_no_duplica()
    {
        ContactCard ana = new() { Given = "Ana", Family = "Ruiz", Emails = ["ana@ejemplo.es"], Notes = "mía" };
        ContactCard again = new() { Given = "Anita", Emails = ["ANA@ejemplo.es", "ana2@ejemplo.es"], Notes = "otra", Phones = ["600 111 222"] };
        var (changed, summary) = Agenda.Merge([again, new() { Given = "Pepe" }, new() { Given = "Nuevo", Emails = ["n@x.es"] }, new() { Emails = ["n@x.es"] }, new()], [ana, new() { Given = "Pepe" }]);
        Assert.Equal(new ImportSummary(1, 1, 2), summary);
        var a = changed.Single(c => c.Id == ana.Id);
        Assert.Equal(("Ana", "mía"), (a.Given, a.Notes));
        Assert.Equal(["ana@ejemplo.es", "ana2@ejemplo.es"], a.Emails);
        Assert.True(a.Matches("ruiz 600"));
        Assert.False(a.Matches("ruiz 700"));
    }

    [Fact] public void La_agenda_se_guarda_y_completa_direcciones() => PresentationTests.WithDemo(async m =>
    {
        Assert.Equal(["Campos", "Ruiz", "Solís", "Vidal"], m.Agenda.Select(c => c.Family));
        var c = m.CardOrNew(new("Pérez, Eva", "eva@ejemplo.es"));
        Assert.Equal(("Eva", "Pérez"), (c.Given, c.Family));
        Assert.Same(m.CardFor("EVA@ejemplo.es"), m.CardOrNew(new("Otra", "eva@ejemplo.es")));
        Assert.Equal("eva@ejemplo.es", m.FindContacts("perez")[0].Email);
        Assert.Single(m.FindContacts("marta"), x => x.Email == "marta@ejemplo.org");
        Assert.Contains(m.Store.Agenda(), x => x.Id == c.Id);
        // Una ficha que se vacía desaparece.
        m.SaveCard(new() { Id = c.Id, Emails = [" "] });
        Assert.DoesNotContain(m.Store.Agenda(), x => x.Id == c.Id);
        var file = Path.GetTempFileName();
        await File.WriteAllTextAsync(file, "Nombre;Correo\nMarta;marta@ejemplo.org\nPaz;paz@ejemplo.es");
        Assert.Equal(new ImportSummary(1, 0, 1), await m.ImportCardsAsync([file]));
        File.Delete(file);
        Assert.Equal(5, m.Agenda.Count);
    });

    [Fact] public void Sonidos_por_buzon()
    {
        var p = new Preferences();
        Assert.Equal(Preferences.SystemSound, p.SoundFor("a"));
        p.SetGeneralSound("Arpa"); p.AccountSounds["b"] = "Gota";
        Assert.Equal(("Arpa", "Gota"), (p.SoundFor("a"), p.SoundFor("b")));
        // Se puede silenciar todo salvo un buzón.
        p.SetGeneralSound(Preferences.NoSound);
        Assert.Equal((Preferences.NoSound, "Gota"), (p.SoundFor("a"), p.SoundFor("b")));
        p.ForgetSound("Gota");
        Assert.Equal(Preferences.NoSound, p.SoundFor("b"));
    }
}
