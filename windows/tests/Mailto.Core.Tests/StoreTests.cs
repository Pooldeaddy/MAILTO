namespace Mailto.Core.Tests;

public class StoreTests
{
    [Fact] public void Conversaciones()
    {
        var (s, inbox, _) = T.Store();
        // La respuesta llega antes que el original; un tercero une ambos hilos.
        s.Insert([T.Msg(3, "Re: Obra", id: "c", refs: ["b"])], inbox);
        s.Insert([T.Msg(1, "Obra", daysAgo: 2, id: "a1"), T.Msg(9, "Otro", id: "z")], inbox);
        s.Insert([T.Msg(2, "Re: Obra", daysAgo: 1, id: "b", refs: ["a1"])], inbox);
        var q = new MessageQuery(new Scope.InFolder(inbox.Id));
        var list = s.Messages(q);
        Assert.Equal(2, list.Count);
        var obra = list.Single(m => m.Subject.Contains("Obra"));
        Assert.Equal((3, 3u), (obra.ThreadCount, obra.Uid));
        Assert.Equal([1u, 2, 3], s.Thread(obra.Id).Select(m => m.Uid));
        Assert.Equal(3, s.ThreadRows([obra.Id]).Count);
        Assert.Equal(4, s.Messages(q with { Threaded = false }).Count);
    }

    [Fact] public void Ordenacion()
    {
        var (s, inbox, _) = T.Store();
        s.Insert([
            T.Msg(1, "Re: Zeta", "b@x.es", "Óscar", 0, flags: MessageFlags.Seen, size: 10),
            T.Msg(2, "alfa", "c@x.es", "ana", 1, flags: MessageFlags.Seen | MessageFlags.Flagged, size: 3000),
            T.Msg(3, "Fwd: Beta", "d@x.es", "Pepe", 2, size: 200, attach: true),
        ], inbox);
        var q = new MessageQuery(new Scope.Role(FolderRole.Inbox));
        uint[] Order(SortKey k, bool? asc = null, bool unread = false) => s.Messages(q with { Sort = k, Ascending = asc ?? k.DefaultAscending(), UnreadFirst = unread }).Select(m => m.Uid).ToArray();
        Assert.Equal([1, 2, 3], Order(SortKey.Date));
        Assert.Equal([3, 2, 1], Order(SortKey.Date, true));
        Assert.Equal([2, 1, 3], Order(SortKey.Sender));
        Assert.Equal([2, 3, 1], Order(SortKey.Subject));
        Assert.Equal([2, 3, 1], Order(SortKey.Size));
        Assert.Equal([3, 1, 2], Order(SortKey.Unread));
        Assert.Equal([2, 1, 3], Order(SortKey.Flagged));
        Assert.Equal([3, 1, 2], Order(SortKey.Attachments));
        Assert.Equal(3, Order(SortKey.Recipient).Length);
        Assert.Equal([3, 1, 2], Order(SortKey.Date, unread: true));
        s.SetPinned([s.Messages(q)[^1].Id], true);
        Assert.Equal(3u, Order(SortKey.Date)[0]);
    }

    [Fact] public void Busqueda()
    {
        var (s, inbox, _) = T.Store();
        var ids = s.Insert([T.Msg(1, "Facturación de marzo", attach: true), T.Msg(2, "Comida", "luis@x.es", "Luis")], inbox);
        s.SaveBody(ids[1], T.Raw("Subject: Comida\nContent-Type: text/plain; charset=utf-8\n\nQuedamos en el restaurante Botín"));
        uint[] Find(string t) => s.Messages(new MessageQuery(new Scope.Everything()) { Search = t }).Select(m => m.Uid).ToArray();
        Assert.Equal([1], Find("facturacion"));
        Assert.Equal([2], Find("botin"));
        Assert.Equal([2], Find("de:luis comida"));
        Assert.Equal([1], Find("asunto:factu"));
        Assert.Empty(Find("de:luis asunto:marzo"));
        Assert.Equal([1], Find("tiene:adjunto"));
        Assert.Empty(Find("despues:2099-01-01"));
        Assert.Empty(Find("\"; DROP TABLE messages; --"));
        Assert.Empty(Find("* ( AND"));
        Assert.Contains("Botín", s.Message(ids[1])!.Snippet);
    }

    [Fact] public void FiltrosRapidosYBuzonesInteligentes()
    {
        var (s, inbox, trash) = T.Store();
        s.Insert([T.Msg(1, "a", unsub: "<https://x>"), T.Msg(2, "b", "noreply@x.es"), T.Msg(3, "c", flags: MessageFlags.Seen)], inbox);
        s.Insert([T.Msg(4, "c en papelera")], trash);
        uint[] With(params QuickFilter[] f) => s.Messages(new MessageQuery(new Scope.InFolder(inbox.Id)) { Filters = f.ToHashSet() }).Select(m => m.Uid).Order().ToArray();
        Assert.Equal([3], With(QuickFilter.People));
        Assert.Equal([1], With(QuickFilter.Newsletters));
        Assert.Equal([1, 2], With(QuickFilter.Unread));
        Assert.Empty(With(QuickFilter.People, QuickFilter.Unread));
        var box = new SmartMailbox { Conditions = [new() { Field = ConditionField.Subject, Value = "c" }] };
        Assert.Equal([3u], s.Messages(new MessageQuery(new Scope.Smart(box))).Select(m => m.Uid));
        Assert.Equal(2, s.Count(new MessageQuery(new Scope.InFolder(inbox.Id)), unreadOnly: true));
    }

    [Fact] public void DeshacerYCola()
    {
        var (s, inbox, trash) = T.Store();
        var ids = s.Insert([T.Msg(1, "a"), T.Msg(2, "b")], inbox);
        int Visible() => s.Messages(new MessageQuery(new Scope.InFolder(inbox.Id))).Count;
        var ops = s.Move([ids[0]], trash.Path, TimeSpan.FromSeconds(100));
        Assert.Equal(1, Visible());
        Assert.Empty(s.Pending("a")); // aún en plazo
        s.Undo(ops);
        Assert.Equal(2, Visible());
        var again = s.Move([ids[0]], trash.Path, TimeSpan.Zero);
        var item = Assert.Single(s.Pending("a"));
        Assert.Equal((PendingKind.Move, trash.Path), (item.Op.Kind, item.Op.Path));
        Assert.True(s.Begin(item));
        s.Undo(again); // ya en curso: no puede deshacerse
        Assert.Equal(1, Visible());
        s.Reject(item);
        Assert.Equal(2, Visible());
    }

    [Fact] public void ConciliacionRespetaCambiosLocales()
    {
        var (s, inbox, _) = T.Store();
        var ids = s.Insert([T.Msg(1, "a"), T.Msg(2, "b"), T.Msg(3, "c"), T.Msg(4, "d")], inbox);
        s.SetFlags([ids[0]], true, MessageFlags.Seen);
        s.Reconcile(inbox.Id, [1, 2, 3], new Dictionary<uint, MessageFlags> { [1] = 0, [2] = MessageFlags.Flagged });
        Assert.Equal(MessageFlags.Seen, s.Message(ids[0])!.Flags);
        Assert.Equal(MessageFlags.Flagged, s.Message(ids[1])!.Flags);
        Assert.Null(s.Message(ids[2]));
        Assert.NotNull(s.Message(ids[3])); // no se preguntó por él: no se toca
    }

    [Fact] public void Condiciones()
    {
        var (s, inbox, _) = T.Store();
        var ids = s.Insert([T.Msg(1, "Oferta 50%", unsub: "<https://x>"), T.Msg(2, "Acta", size: 5_000_000), T.Msg(3, "Vieja", daysAgo: 40)], inbox);
        long[] Hits(bool all, params Condition[] c) => s.Matching(new MailRule { Conditions = [.. c], MatchAll = all }, ids).Order().ToArray();
        Assert.Equal([ids[0]], Hits(true, new Condition { Field = ConditionField.Subject, Value = "50%" }));
        Assert.Equal([ids[0]], Hits(true, new Condition { Field = ConditionField.Subject, Value = "%" }));
        Assert.Equal([ids[1], ids[2]], Hits(true, new Condition { Field = ConditionField.Newsletter, IsTrue = false }));
        Assert.Equal([ids[1]], Hits(true, new Condition { Field = ConditionField.LargerThanMB, Value = "2" }));
        Assert.Equal([ids[1], ids[2]], Hits(false, new Condition { Field = ConditionField.OlderThanDays, Value = "30" }, new Condition { Field = ConditionField.Subject, Op = ConditionOp.Equals, Value = "acta" }));
        Assert.Empty(Hits(true, new Condition { Field = ConditionField.Subject })); // una regla vacía no puede afectar a todo
        Assert.Empty(Hits(true, new Condition { Op = ConditionOp.NotContains, Value = "ana" }));
    }

    [Fact] public void EnvioUnaSolaVez()
    {
        var dir = T.Dir();
        var d = new Draft { AccountId = "a", FromAddress = "yo@ejemplo.es", To = [new("x@y.z")] };
        using (var s = new MailStore(dir))
        {
            s.Save(T.Account());
            s.Queue(d, DateTimeOffset.UtcNow.AddMinutes(1));
            Assert.Null(s.ClaimDue());
            Assert.Equal("x@y.z", s.CancelSend(d.Id)!.To[0].Email);
            s.Queue(d, DateTimeOffset.UtcNow);
            Assert.Equal(d.Id, s.ClaimDue()?.Id);
            Assert.Null(s.ClaimDue());
            Assert.Null(s.CancelSend(d.Id));
        }
        using var reopened = new MailStore(dir); // cierre a mitad del envío
        Assert.Equal(OutboxState.Failed, reopened.Outbox()[0].State);
    }

    [Fact] public void AplazadosYContactos()
    {
        var (s, inbox, _) = T.Store();
        var id = s.Insert([T.Msg(1, "a", flags: MessageFlags.Seen)], inbox)[0];
        s.Snooze([id], DateTimeOffset.UtcNow.AddHours(1));
        Assert.Empty(s.Messages(new MessageQuery(new Scope.InFolder(inbox.Id))));
        Assert.Single(s.Messages(new MessageQuery(new Scope.Snoozed())));
        Assert.Empty(s.WakeSnoozed());
        s.Snooze([id], DateTimeOffset.UtcNow.AddSeconds(-1));
        Assert.Single(s.WakeSnoozed());
        Assert.True(s.Message(id)!.IsUnread);
        Assert.Null(s.NextSnooze());
        s.Learn([new("Álvaro Núñez", "alvaro@x.es")]);
        Assert.Equal("alvaro@x.es", s.Contacts("nune")[0].Email);
        Assert.Equal("ana@ejemplo.es", s.Contacts("ana")[0].Email);
        Assert.Empty(s.Contacts("%"));
    }

    [Fact] public void Respuestas()
    {
        var (s, inbox, _) = T.Store();
        var id = s.Insert([T.Msg(1, "Obra", id: "o@x") with { Cc = [new("luis@x.es"), new("YO@ejemplo.es")] }], inbox)[0];
        var m = s.Message(id)!;
        var r = ComposeFactory.Response(DraftKind.ReplyAll, m, ParsedMessage.Parse(T.Raw("From: ana@ejemplo.es\nReply-To: soporte@ejemplo.es\nReferences: <r1@x>\n\nHola <b>")), T.Account());
        Assert.Equal(["soporte@ejemplo.es"], r.To.Select(a => a.Email));
        Assert.Equal(["luis@x.es"], r.Cc.Select(a => a.Email));
        Assert.Equal(("Re: Obra", "o@x"), (r.Subject, r.InReplyTo));
        Assert.Equal(["r1@x", "o@x"], r.References);
        Assert.Contains("Hola &lt;b&gt;", r.QuotedHtml);
        var mt = ComposeFactory.Mailto("mailto:a@b.c?cc=d@e.f&subject=Hola%20t%C3%BA&body=L%C3%ADnea&attach=/etc/passwd", T.Account())!;
        Assert.Equal(("a@b.c", "d@e.f", "Hola tú", 0), (mt.To[0].Email, mt.Cc[0].Email, mt.Subject, mt.Attachments.Count));
    }

    [Fact] public void BorradorConCita()
    {
        var (s, inbox, _) = T.Store();
        var m = s.Message(s.Insert([T.Msg(1, "Obra", id: "o@x")], inbox)[0])!;
        var d = ComposeFactory.Response(DraftKind.Reply, m, ParsedMessage.Parse(T.Raw("From: ana@ejemplo.es\nContent-Type: text/html\n\n<html><body><div><div>Hola</div></div></body></html>")), T.Account());
        d.BodyHtml = "<p>Mi respuesta</p>"; d.Bcc = [new("oculto@ejemplo.es")];
        for (var i = 0; i < 2; i++) // guardar y reabrir dos veces: ni la cita crece ni se mezcla con lo escrito
        {
            var again = ComposeFactory.Edit(m, ParsedMessage.Parse(MimeBuilder.ToBytes(MimeBuilder.Build(d, "Yo", includeBcc: true))), T.Account());
            Assert.Equal((d.BodyHtml, d.QuotedHtml, "oculto@ejemplo.es", "o@x"), (again.BodyHtml, again.QuotedHtml, again.Bcc.Single().Email, again.InReplyTo));
            d = again;
        }
    }

    [Fact] public void Firma_con_imagenes_ida_y_vuelta()
    {
        var logo = "data:image/png;base64," + Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
        var s = new MailSignature { Name = "Obra", Html = $"<table><tbody><tr><td><img src=\"{logo}\" width=\"80\"></td><td><div>Ana</div><img src=\"{logo}\"></td></tr></tbody></table>" };
        var (store, inbox, _) = T.Store();
        var m = store.Message(store.Insert([T.Msg(1, "Obra")], inbox)[0])!;
        var d = ComposeFactory.Response(DraftKind.Reply, m, ParsedMessage.Parse(T.Raw("From: ana@ejemplo.es\nContent-Type: text/html\n\n<div id=\"mailto-firma\">Ajena</div>")), T.Account(), s);
        // La misma imagen dos veces viaja una sola.
        Assert.Single(d.Attachments);
        Assert.Equal(s.Id, d.SignatureId);
        Assert.DoesNotContain("data:", d.BodyHtml);
        for (var n = 0; n < 2; n++)
        {
            var again = ComposeFactory.Edit(m, ParsedMessage.Parse(MimeBuilder.ToBytes(MimeBuilder.Build(d, "Yo", includeBcc: true))), T.Account());
            Assert.Equal((d.BodyHtml, d.QuotedHtml), (again.BodyHtml, again.QuotedHtml));
            Assert.Equal(d.Attachments.Select(a => a.Id), again.Attachments.Select(a => a.Id));
            d = again;
        }
        var page = Presentation.ComposeHtml.Page(d, 14, new(false, "#0067C0"));
        Assert.Contains(logo, page);
        Assert.Contains("img-src data:;", page);
        Assert.Contains("img-src data: https:;", Presentation.ComposeHtml.Page(d, 14, new(false, "#0067C0"), webImages: true));
        Assert.StartsWith("<p>Hola</p>", ComposeFactory.Mailto("mailto:a@b.c?body=x", T.Account(), s)!.BodyHtml.Replace(HtmlText.FromPlain("x"), "<p>Hola</p>"));
        // Quitarla en el editor retira también su imagen.
        Assert.Empty(Presentation.ComposeHtml.Collect(ComposeFactory.New(T.Account(), s), "<div>Hola</div>").Attachments);
    }

    [Fact] public void Firmas_por_cuenta()
    {
        Account a = T.Account() with { Signature = "<b>Ana</b>", SignatureOnReplies = false }, b = T.Account("b") with { Signature = "<b>Ana</b>" };
        var book = Json.Clone(SignatureBook.Migrate([a, b, T.Account("c")]));
        Assert.Single(book.Items);
        Assert.Equal("<b>Ana</b>", book.For("a", isReply: false)?.Html);
        Assert.Null(book.For("a", isReply: true));
        Assert.NotNull(book.For("b", isReply: true));
        Assert.Null(book.For("c", isReply: false));
        book.Remove(book.Items[0].Id);
        Assert.Empty(book.Items); Assert.Empty(book.ForNew); Assert.Empty(book.ForReplies);
        Assert.Equal("<div>Hola</div><p>P. D.</p>", SignatureHtml.Without("<div>Hola</div><div id=\"mailto-firma\"><div>sus <div>adjuntos</div></div></div><p>P. D.</p>"));
        Assert.Contains("window.firma", SignatureEditorPage.Html());
        Assert.Equal(("state", true, 80, "Arial"), SignatureEditorPage.Parse("""{"do":"state","bold":true,"ol":false,"image":80,"font":"Arial"}""") is { } x ? (x.Do, x.Bold, x.Image, x.Font) : default);
    }
}
