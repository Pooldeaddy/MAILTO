using MailKit;
using MailKit.Net.Imap;

namespace Mailto.Core.Tests;

/// <summary>Contra un servidor real en local (ver docs/DESARROLLO.md). Se activan con MAILTO_TEST_SERVER=&lt;carpeta de salida SMTP&gt;.</summary>
public class IntegrationTests
{
    private sealed class LiveFact : FactAttribute { public LiveFact() { if (Out is null) Skip = "sin MAILTO_TEST_SERVER"; } }
    private static readonly string? Out = Environment.GetEnvironmentVariable("MAILTO_TEST_SERVER");

    private static Account Live(bool trust = true) => new()
    {
        Label = "Local", DisplayName = "José Prueba", Email = "demouser@localhost.test", AllowInvalidCertificate = trust,
        Imap = new() { Host = "localhost", Port = 11143, Security = ConnectionSecurity.StartTLS, Username = "demouser" },
        Smtp = new() { Host = "localhost", Port = 11587, Security = ConnectionSecurity.StartTLS, Username = "demouser" },
    };
    private static CredentialProvider Creds(Account a, string pass = "demopass") { var c = new CredentialProvider(new MemorySecrets()); c.SetPassword(a.Id, pass); return c; }

    [LiveFact] public async Task CertificadoNoFiableSeRechaza()
    {
        var a = Live(trust: false);
        var e = await Assert.ThrowsAnyAsync<Exception>(() => AccountEngine.ConnectAsync(a, Creds(a), default));
        Assert.Equal(MailErrorKind.Connection, Assert.IsType<MailException>(MailException.From(e)).Kind);
    }

    [LiveFact] public async Task ContrasenaIncorrecta()
    {
        var a = Live();
        var e = await Assert.ThrowsAnyAsync<Exception>(() => AccountEngine.ConnectAsync(a, Creds(a, "mala"), default));
        Assert.Equal(MailErrorKind.Authentication, Assert.IsType<MailException>(MailException.From(e)).Kind);
    }

    [LiveFact] public async Task CicloCompleto()
    {
        var a = Live();
        await using var service = new MailService(T.Dir(), new MemorySecrets());
        var events = new System.Collections.Concurrent.ConcurrentQueue<MailEvent>();
        service.Event += events.Enqueue;
        service.Credentials.SetPassword(a.Id, "demopass");
        await service.VerifyAsync(a);
        await service.StartAsync();
        await service.SaveAsync(a);
        var store = service.Store;
        List<MessageSummary> In(long folder) => store.Messages(new MessageQuery(new Scope.InFolder(folder)));

        using var side = await AccountEngine.ConnectAsync(a, Creds(a), default);
        await T.Eventually("llegan las carpetas y el correo", () => store.Folder(a.Id, FolderRole.Inbox)?.Total > 0);
        await T.Eventually("cuenta en línea; " + string.Join(" | ", events), () => service.Status(a.Id).State == AccountState.Online);
        var inbox = store.Folder(a.Id, FolderRole.Inbox)!;

        // Aviso inmediato (IDLE) de un mensaje entregado por otro cliente
        await Task.Delay(3000);
        var subject = $"Aviso {Guid.NewGuid().ToString()[..6]} ñ";
        Draft From(string s) => new() { FromAddress = "ana@ejemplo.es", To = [new(a.Email)], Subject = s, BodyHtml = "<p>Contenido único zarzuela</p>", Attachments = [new() { Filename = "a.txt", MimeType = "text/plain", Data = "hola"u8.ToArray() }] };
        await side.Inbox.AppendAsync(new AppendRequest(MimeBuilder.Build(From(subject), "Ana"), MailKit.MessageFlags.None));
        MessageSummary? Find() => In(inbox.Id).FirstOrDefault(m => m.Subject == subject);
        await T.Eventually("IDLE trae el mensaje nuevo", () => Find() is not null, 10);
        var m = Find()!;
        Assert.True(m.IsUnread && m.From.Name == "Ana" && m.HasAttachments);
        await T.Eventually("aviso de mensaje nuevo", () => events.OfType<MailEvent.NewMessages>().Any(n => n.List.Any(x => x.Subject == subject)), 5);
        var parsed = ParsedMessage.Parse(await service.BodyAsync(m));
        Assert.Equal("hola"u8.ToArray(), parsed.VisibleAttachments.Single().Data);

        // Marcar como leído, destacar y reenviado llega al servidor
        service.SetFlags([m.Id], true, MessageFlags.Seen | MessageFlags.Flagged);
        await side.Inbox.OpenAsync(FolderAccess.ReadOnly);
        await T.Eventually("marcas en el servidor", () =>
        {
            var f = side.Inbox.Fetch([new UniqueId(m.Uid)], MessageSummaryItems.Flags).FirstOrDefault()?.Flags ?? 0;
            return f.HasFlag(MailKit.MessageFlags.Seen) && f.HasFlag(MailKit.MessageFlags.Flagged);
        }, 10);

        // Carpeta con acentos, renombrar, mover y comprobar en el servidor
        var name = $"Año {Random.Shared.Next(1000, 9999)}";
        await service.CreateFolderAsync("Tmp " + name, a.Id, null);
        await service.RenameFolderAsync(store.Folders(a.Id).Single(f => f.Name == "Tmp " + name), name);
        var target = store.Folders(a.Id).Single(f => f.Name == name);
        Assert.NotEmpty(service.Move([m.Id], target, TimeSpan.Zero));
        await T.Eventually("mensaje movido", () => In(target.Id).Any(x => x.Subject == subject), 10);
        Assert.Null(Find());
        var remote = await side.GetFolderAsync(target.Path);
        await remote.StatusAsync(StatusItems.Count);
        Assert.Equal(1, remote.Count);

        // Regla sobre correo entrante
        store.SetValue("rules", new List<MailRule> { new() { Conditions = [new() { Field = ConditionField.Subject, Value = "boletin" }], Actions = [new() { Kind = RuleActionKind.MarkRead }, new() { Kind = RuleActionKind.Move, FolderPath = target.Path }] } });
        await side.Inbox.AppendAsync(new AppendRequest(MimeBuilder.Build(From("Boletín semanal"), "Ana"), MailKit.MessageFlags.None));
        await T.Eventually("la regla mueve el boletín", () => In(target.Id).Any(x => x.Subject == "Boletín semanal" && !x.IsUnread), 12);
        Assert.DoesNotContain(events.OfType<MailEvent.NewMessages>(), n => n.List.Any(x => x.Subject == "Boletín semanal"));

        // Envío real con STARTTLS y autenticación
        var sent0 = store.Folder(a.Id, FolderRole.Sent)!.Total;
        var o = ComposeFactory.Response(DraftKind.Reply, In(target.Id).First(x => x.Subject == subject), parsed, a);
        o.BodyHtml = "<p>Respuesta\n.\ncon punto</p>"; o.Bcc = [new("oculto@ejemplo.es")];
        service.Send(o, DateTimeOffset.UtcNow);
        await T.Eventually("la bandeja de salida se vacía", () => store.Outbox().Count == 0, 12);
        var eml = Directory.GetFiles(Out!, "*.eml").MaxBy(File.GetLastWriteTimeUtc)!;
        var sent = ParsedMessage.Parse(File.ReadAllBytes(eml));
        Assert.Equal("Re: " + subject, sent.Message.Subject);
        Assert.Contains("\n.\n", sent.Html!.ReplaceLineEndings("\n"));
        Assert.Empty(sent.Message.Bcc);
        Assert.Equal(["demouser@localhost.test", "ana@ejemplo.es", "oculto@ejemplo.es"], File.ReadAllLines(Path.ChangeExtension(eml, ".rcpt")).Where(l => l.Length > 0));
        await T.Eventually("copia en Enviados", () => store.Folder(a.Id, FolderRole.Sent)!.Total > sent0, 10);
        await T.Eventually("original marcado como respondido", () => store.Message(o.OriginalMessageRow!.Value)?.Flags.HasFlag(MessageFlags.Answered) == true, 5);

        // Un destinatario rechazado deja el mensaje en la bandeja con su error
        o.Id = Guid.NewGuid().ToString(); o.To = [new("rechazado@ejemplo.es")];
        service.Send(o, DateTimeOffset.UtcNow);
        await T.Eventually("el envío rechazado queda como fallido", () => store.Outbox().FirstOrDefault()?.State == OutboxState.Failed, 12);
        Assert.Contains("rechazado@ejemplo.es", store.Outbox()[0].Error);

        // Búsqueda en el servidor, borrado de carpeta y de cuenta
        Assert.Equal(0, await service.SearchServerAsync("zarzuela", target.Id));
        await service.DeleteFolderAsync(target);
        Assert.Null(store.Folder(target.Id));
        await service.RemoveAsync(a.Id);
        Assert.Empty(store.Folders(a.Id));
    }

    [LiveFact] public async Task AlmacenLocal()
    {
        var a = Live();
        await using var service = new MailService(T.Dir(), new MemorySecrets());
        var store = service.Store;
        service.Credentials.SetPassword(a.Id, "demopass");
        await service.SaveAsync(a);
        using var side = await AccountEngine.ConnectAsync(a, Creds(a), default);
        var id = Guid.NewGuid() + "@x"; var raw = LocalStoreTests.Raw("Para guardar", id);
        await side.Inbox.AppendAsync(new AppendRequest(MimeKit.MimeMessage.Load(new MemoryStream(raw)), MailKit.MessageFlags.Flagged, new DateTimeOffset(2026, 3, 2, 10, 0, 0, TimeSpan.Zero)));
        await side.Inbox.OpenAsync(FolderAccess.ReadOnly);
        int InServer() { side.NoOp(); return side.Inbox.Search(MailKit.Search.SearchQuery.HeaderContains("Message-ID", id)).Count; }
        MessageSummary? Find() => store.Messages(new MessageQuery(new Scope.Everything())).FirstOrDefault(m => m.MessageId == id);
        await T.Eventually("llega", () => Find() is not null, 20);
        var f = store.CreateLocalFolder("Guardado");
        Assert.Equal(1, InServer());

        var r = await service.StashAsync([Find()!.Id], f, TimeSpan.Zero);
        Assert.True(r is { Saved: 1, Failure: null });
        await T.Eventually("sale del servidor", () => InServer() == 0, 10);
        var kept = Find()!;
        Assert.True(kept.IsLocal() && kept.IsFlagged);
        Assert.Equal(raw, store.Body(kept.Id));

        // Y de vuelta a la cuenta, entero, con su fecha y sus marcas.
        Assert.Equal(1, await service.UploadAsync([kept.Id], store.Folder(a.Id, FolderRole.Inbox)!));
        await T.Eventually("vuelve", () => Find() is { } m && !m.IsLocal(), 10);
        Assert.Equal(1, InServer());
        Assert.True(Find()!.IsFlagged);
        Assert.Equal(raw, await service.BodyAsync(Find()!));
        Assert.Empty(store.Ids(f.Id));

        // Sin carpeta de borradores en el servidor, se crea.
        if (store.Folder(a.Id, FolderRole.Drafts) is { } old) await service.DeleteFolderAsync(old);
        Assert.Null(store.Folder(a.Id, FolderRole.Drafts));
        await service.SaveDraftAsync(ComposeFactory.New(a) with { Subject = "A medias" });
        Assert.Equal(["A medias"], store.Messages(new MessageQuery(new Scope.Role(FolderRole.Drafts))).Select(m => m.Subject));
        Assert.Empty(store.LocalDrafts());
    }

    [PublicTheory]
    [MemberData(nameof(PresetIds))]
    public async Task ServidoresPublicos(string id)
    {
        var p = ProviderPreset.ById(id);
        using var i = new ImapClient { CheckCertificateRevocation = false };
        await i.ConnectAsync(p.Imap.Host, p.Imap.Port, p.Imap.Security.Options());
        Assert.True(i.IsSecure);
        using var s = new MailKit.Net.Smtp.SmtpClient { CheckCertificateRevocation = false };
        await s.ConnectAsync(p.Smtp.Host, p.Smtp.Port, p.Smtp.Security.Options());
        Assert.True(s.IsSecure);
        if (p.Auth.Any(x => x != AuthMethod.Password)) Assert.Contains("XOAUTH2", i.AuthenticationMechanisms);
    }
    private sealed class PublicTheory : TheoryAttribute { public PublicTheory() { if (Environment.GetEnvironmentVariable("MAILTO_TEST_PUBLIC") is null) Skip = "sin MAILTO_TEST_PUBLIC"; } }
    public static TheoryData<string> PresetIds => [.. ProviderPreset.All.Where(p => p.Imap.Host.Length > 0).Select(p => p.Id)];
}
