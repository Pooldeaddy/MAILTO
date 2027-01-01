using System.Collections.Concurrent;
using Mailto.Core.Presentation;
namespace Mailto.Core.Tests;

public class PresentationTests
{
    /// <summary>Hilo de interfaz simulado: todo vuelve al mismo hilo, como en WinUI.</summary>
    private sealed class Ui : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _q = [];
        public override void Post(SendOrPostCallback d, object? s) { try { _q.Add(() => d(s)); } catch (InvalidOperationException) { } }
        public static void Run(Func<Action<Action>, Task> body)
        {
            var ui = new Ui();
            var old = Current;
            SetSynchronizationContext(ui);
            try
            {
                var t = body(a => ui.Post(_ => a(), null));
                t.ContinueWith(_ => ui._q.CompleteAdding(), TaskScheduler.Default);
                foreach (var a in ui._q.GetConsumingEnumerable()) a();
                t.GetAwaiter().GetResult();
            }
            finally { SetSynchronizationContext(old); }
        }
    }

    internal static void WithDemo(Func<AppModel, Task> body, string? prefs = null) => Ui.Run(async post =>
    {
        await using var s = new MailService(T.Dir(), new MemorySecrets(), offline: true);
        DemoData.Fill(s.Store);
        var m = new AppModel(s, true, prefs, post);
        await m.StartAsync();
        await body(m);
    });

    [Fact] public void Teclas_sueltas()
    {
        var p = new Preferences();
        Assert.Equal(KeyCommand.Compose, p.CommandFor("n"));
        Assert.Equal(Enum.GetValues<KeyCommand>().Length, Enum.GetValues<KeyCommand>().Select(c => c.Standard()).Distinct().Count());
        Assert.Equal(Enum.GetValues<KeyCommand>().Order(), Keys.Groups.SelectMany(g => g.Commands).Order());
        // Una tecla es de una sola acción.
        p.SetKey(KeyCommand.Archive, "n");
        Assert.Equal(KeyCommand.Archive, p.CommandFor("n"));
        Assert.Equal("", p.KeyFor(KeyCommand.Compose));
        Assert.Null(p.CommandFor(""));
        p.SetKey(KeyCommand.Archive, "a"); p.SetKey(KeyCommand.Compose, "n");
        Assert.Empty(p.Keys);
        Assert.Equal(("n", "?", "n"), (Keys.Plain("N", false), Keys.Plain("?", true), Keys.Plain("n", false)));
        foreach (var no in new[] { "Enter", " ", "\r", "\u000e", "ArrowDown", null }) Assert.Null(Keys.Plain(no, false));
        Assert.Null(Keys.Plain("N", true));
    }

    [Fact] public void Almacen_local() => WithDemo(async m =>
    {
        List<string> errors = [];
        m.Failed += errors.Add;
        SidebarNode Section() => Sidebar.Build(m)[^1];
        Assert.Equal([Sidebar.NewLocal, Sidebar.ImportLocal], Section().Children.Select(n => n.Command));
        // Una carpeta creada desde «Mover» se lleva los mensajes, después de explicarlo una sola vez.
        var asked = 0;
        m.StashAsked += (ids, f) => { asked++; m.ConfirmStash(ids, f); };
        var x = m.Messages.First(e => e.Subject == "Fotos de la obra");
        m.CreateLocalFolder("Obras", moving: [x.Id]);
        await T.Eventually("guardado", () => m.Toast?.Text == "Guardado en Obras" || errors.Count > 0);
        Assert.Empty(errors);
        await m.ReloadAsync();
        var obras = Assert.Single(m.LocalFolders);
        Assert.Equal(1, obras.Total);
        Assert.DoesNotContain(m.Messages, e => e.Id == x.Id);
        m.UndoLast();
        await T.Eventually("deshecho", () => m.Store.Ids(obras.Id).Count == 0 && m.Store.Message(x.Id) is not null);
        await m.ReloadAsync();
        // Admite de varias cuentas a la vez y, a la segunda, se propone sola.
        long[] two = [.. m.Messages.GroupBy(e => e.AccountId).Select(g => g.First().Id)];
        Assert.Equal(2, two.Length);
        m.Move(two, obras);
        await T.Eventually("los dos", () => m.Toast?.Text.StartsWith("Guardado en Obras (", StringComparison.Ordinal) == true);
        await m.ReloadAsync();
        Assert.Equal(1, asked);
        m.Move([m.Messages[0].Id], obras);
        await T.Eventually("otro", () => m.Prefs.Moves.Any(e => e.Times == 2));
        await m.ReloadAsync();
        Assert.Equal([obras.Id], m.SuggestedFolders([m.Messages[0].Id]).Select(f => f.Id));
        Assert.Equal(obras.Id, m.LastFolder([m.Messages[0].Id])?.Id);
        Assert.Equal([obras.Name, "Gestionar…"], Section().Children.Select(n => n.Title));

        m.Select(new SidebarItem.InFolder(obras.Id));
        await T.Eventually("la carpeta", () => m.Messages.Count > 1);
        Assert.StartsWith(AppModel.LocalName, m.Subtitle);
        Assert.False(m.CanLoadOlder);
        m.Perform(MessageAction.Archive, [m.Messages[0].Id]);
        Assert.Contains("ya no están en el buzón", Assert.Single(errors));
        // Se contesta desde la cuenta que lo recibió.
        Draft? d = null;
        m.ComposeRequested += e => d = e;
        var mine = m.Messages.First(e => e.To.Any(t => t.Email == "alex.demo@ejemplo.com"));
        m.Respond(DraftKind.Reply, mine);
        await T.Eventually("respuesta", () => d is not null);
        Assert.Equal("personal", d!.AccountId);
        Assert.False(m.IsUnsaved(d.Id));

        // Exportar e importar.
        var dir = T.Dir();
        m.ExportLocal(dir);
        await T.Eventually("exportado", () => m.Toast?.Path is not null);
        Assert.False(m.Toast!.CanUndo);
        var path = m.Toast.Path!;
        await T.Eventually("libre", () => m.StopActivityAsync().IsCompleted);
        m.ImportLocal([path]);
        await T.Eventually("importado", () => m.Toast?.Text.Contains("ya estaban", StringComparison.Ordinal) == true);
        await T.Eventually("libre", () => m.StopActivityAsync().IsCompleted);
        errors.Clear();
        m.ImportLocal([T.Dir()]);
        await T.Eventually("nada", () => errors.Count == 1);
        Assert.Contains(".pst", errors[0]);
    });

    [Fact] public void Arranque_grupos_y_barra_lateral() => WithDemo(async m =>
    {
        Assert.Equal(2, m.Accounts.Count);
        var g = m.Groups(DateTime.Now);
        Assert.Equal("Fijados", g[0].Title);
        Assert.Equal(m.Messages.Count, g.Sum(x => x.Messages.Count));
        var bar = Sidebar.Build(m);
        Assert.Equal(["Favoritos", "Inteligentes", "Trabajo", "Personal", AppModel.LocalName], bar.Select(n => n.Title));
        Assert.Equal("Bandeja de entrada", bar[2].Children[0].Title);
        Assert.Equal(["Norte", "Sur"], bar[2].Children.Single(n => n.Title == "Clientes").Children.Select(n => n.Title));
        Assert.Equal(1, bar[1].Children[0].Count);
        Assert.Contains(Sidebar.MoveTargets(m, "trabajo"), t => t.Title == "Clientes › Norte");
        await Task.CompletedTask;
    });

    [Fact] public void Bandejas_por_cuenta_y_favoritos() => WithDemo(async m =>
    {
        var top = Sidebar.Build(m)[0].Children;
        var inbox = top[0];
        Assert.Equal(["Trabajo", "Personal"], inbox.Children.Select(n => n.Title));
        Assert.Equal(inbox.Count, inbox.Children.Sum(n => n.Count));
        Assert.Equal(2, top.Single(n => n.Title == "Enviados").Children.Count);
        Assert.DoesNotContain(top, n => n.Place == Sidebar.Favorites);
        // Favoritos: al final de la primera sección, en su orden y con la cuenta a la vista.
        Folder F(string a, string p) => m.Folders.Single(f => f.AccountId == a && f.Path == p);
        m.ToggleFavorite(F("trabajo", "Clientes"));
        m.ToggleFavorite(F("personal", "Facturas"));
        List<string> Shown() => [.. Sidebar.Build(m)[0].Children.Where(n => n.Place == Sidebar.Favorites).Select(n => n.Title)];
        Assert.Equal(["Clientes · Trabajo", "Facturas · Personal"], Shown());
        m.MoveFavorite(F("personal", "Facturas"), -1);
        Assert.Equal(["Facturas · Personal", "Clientes · Trabajo"], Shown());
        // Sin buzones unificados, los favoritos siguen arriba.
        m.Prefs.ShowUnified = false;
        Assert.Equal(2, Sidebar.Build(m)[0].Children.Count);
        m.ToggleFavorite(F("trabajo", "Clientes"));
        Assert.Equal(["Facturas · Personal"], Shown());
        await Task.CompletedTask;
    });

    [Fact] public void Al_cambiar_el_nombre_de_una_carpeta_se_conserva_lo_recordado() => WithDemo(async m =>
    {
        m.Prefs.Favorites = ["trabajo|Clientes", "trabajo|Clientes/Norte", "trabajo|Clientes2", "personal|Clientes"];
        m.Prefs.Moves.Record("trabajo|Clientes/Norte", DateTimeOffset.Now);
        m.FolderRenamed(m.Folders.Single(f => f.AccountId == "trabajo" && f.Path == "Clientes"), "Obras");
        Assert.Equal(["trabajo|Obras", "trabajo|Obras/Norte", "trabajo|Clientes2", "personal|Clientes"], m.Prefs.Favorites);
        Assert.Equal("trabajo|Obras/Norte", m.Prefs.Moves[0].Folder);
        await Task.CompletedTask;
    });

    [Fact] public void Tras_mover_dos_veces_se_sugiere_la_carpeta() => WithDemo(async m =>
    {
        var sur = m.Folders.Single(f => f.AccountId == "trabajo" && f.Path == "Clientes/Sur");
        long Next() => m.Messages.First(x => x.AccountId == "trabajo").Id;
        // Otra recarga puede adelantarse a la nuestra: se espera a que el mensaje ya no esté en la lista.
        async Task Go() { var before = m.Toast; var id = Next(); m.Move([id], sur); await T.Eventually("movido", () => m.Toast is not null && !ReferenceEquals(m.Toast, before) && m.Messages.All(x => x.Id != id)); }
        await Go();
        Assert.Empty(m.SuggestedFolders([Next()]));
        await Go();
        Assert.Equal([sur.Id], m.SuggestedFolders([Next()]).Select(f => f.Id));
        // Con mensajes de otra cuenta no tiene sentido.
        Assert.Empty(m.SuggestedFolders([m.Messages.First(x => x.AccountId == "personal").Id]));
        // Deshacer también descuenta.
        m.UndoLast();
        Assert.Empty(m.SuggestedFolders([Next()]));
        // Una costumbre antigua no cuenta.
        List<MoveEntry> old = [];
        old.Record("x", DateTimeOffset.Now.AddDays(-60)); old.Record("x", DateTimeOffset.Now.AddDays(-50));
        Assert.Empty(old.Suggestions(DateTimeOffset.Now, _ => true));
        old.Record("x", DateTimeOffset.Now);
        Assert.Equal(1, old[0].Times);
    });

    [Fact] public void Los_buzones_cambian_de_orden_en_todas_partes() => WithDemo(async m =>
    {
        List<string> Sections() => [.. Sidebar.Build(m).Select(n => n.AccountId).OfType<string>().Where(id => id != LocalStore.AccountId)];
        List<string> Group(FolderRole r) => [.. Sidebar.Build(m).SelectMany(n => n.Children).Single(n => n.Group == r.ToString()).Children.Select(n => n.Folder!.AccountId)];
        Assert.Equal(["trabajo", "personal"], Sections());
        Assert.Null(m.Neighbor("trabajo", -1));
        Assert.Equal("personal", m.Neighbor("trabajo", 1));
        m.MoveAccount("personal", "trabajo");
        foreach (var order in new[] { Sections(), Group(FolderRole.Inbox), Group(FolderRole.Sent) }) Assert.Equal(["personal", "trabajo"], order);
        await T.Eventually("guardado", () => m.Store.Accounts()[0].Id == "personal");
        await m.ReloadAsync();
        Assert.Equal(["personal", "trabajo"], Sections());
        // Sobre sí mismo o sobre uno que ya no está, no pasa nada.
        m.MoveAccount("personal", "personal"); m.MoveAccount("personal", "otro");
        Assert.Equal(["personal", "trabajo"], Sections());
    });

    [Fact] public void Un_envio_programado_se_cambia_de_hora_y_se_cancela() => WithDemo(async m =>
    {
        var d = ComposeFactory.New(m.Accounts[0]) with { Subject = "Luego", To = [new("ana@ejemplo.es")] };
        var first = DateTimeOffset.Now.AddHours(3);
        m.Send(d, first);
        await T.Eventually("en cola", () => m.Outbox.Count == 1);
        m.Reschedule(d.Id, first.AddDays(1));
        await T.Eventually("nueva hora", () => m.Outbox.Count == 1 && m.Outbox[0].SendAt > first.AddHours(20));
        m.ReturnToDrafts(d.Id);
        await T.Eventually("fuera de la cola", () => m.Outbox.Count == 0);
        Assert.Contains(m.Store.LocalDrafts(), x => x.Id == d.Id);
    });

    [Fact] public void Orden_por_columna_y_por_carpeta() => WithDemo(async m =>
    {
        m.SortBy(SortKey.Sender);
        await m.ReloadAsync();
        Assert.True(m.Sort.Ascending);
        var names = m.Messages.Where(x => !x.IsPinned).Select(x => Text.Fold(x.From.Display)).ToList();
        Assert.Equal(names.Order(StringComparer.Ordinal), names);
        m.SortBy(SortKey.Sender);
        Assert.False(m.Sort.Ascending);
        // Con otro orden, los grupos por fecha no tienen sentido.
        Assert.True(m.Groups(DateTime.Now).Count <= 2);
        m.Select(new SidebarItem.Everything());
        Assert.Equal(SortKey.Date, m.Sort.Key);
        m.Select(new SidebarItem.Unified(FolderRole.Sent));
        Assert.True(m.IsOutgoing);
    });

    [Fact] public void Eliminar_pasa_al_siguiente_y_se_deshace() => WithDemo(async m =>
    {
        var order = m.Groups(DateTime.Now).SelectMany(g => g.Messages).Select(x => x.Id).ToList();
        m.SetSelection([order[1]]);
        m.Perform(MessageAction.Delete);
        await T.Eventually("aviso", () => m.Toast is not null);
        await m.ReloadAsync();
        Assert.DoesNotContain(order[1], m.Messages.Select(x => x.Id));
        Assert.Equal([order[2]], m.Selection);
        m.UndoLast();
        Assert.Null(m.Toast);
        await T.Eventually("vuelve", () => m.Store.Message(order[1]) is { } && m.Messages.Any(x => x.Id == order[1]));
    });

    [Fact] public void Conversacion_cuerpos_y_marcado() => WithDemo(async m =>
    {
        m.Prefs.MarkRead = MarkReadMode.Immediately;
        m.SetSelection([m.Messages.First(x => x.Subject.Contains("Presupuesto")).Id]);
        await T.Eventually("tres mensajes con cuerpo", () => m.Reader.Count == 3 && m.Reader[^1].Parsed is not null);
        Assert.Equal([false, false, true], m.Reader.Select(r => r.IsExpanded));
        await T.Eventually("leído", () => m.Messages.First(x => x.Subject.Contains("Presupuesto")).ThreadUnread == 0);
        m.ExpandAll();
        await T.Eventually("todos los cuerpos", () => m.Reader.All(r => r.Parsed is not null));
        Assert.Single(m.Selection);
    });

    [Fact] public void Avisos_antes_de_enviar() => WithDemo(async m =>
    {
        var d = ComposeFactory.New(m.Accounts[0]);
        Assert.NotNull(m.CheckBeforeSending(d).Error);
        d.To = [new("ana@ejemplo.es")];
        Assert.Equal("El mensaje no tiene asunto.", m.CheckBeforeSending(d).Warning);
        d = d with { Subject = "Hola", BodyHtml = "Te mando el archivo <b>adjunto</b>" };
        Assert.Contains("adjunto", m.CheckBeforeSending(d).Warning);
        d.Attachments.Add(new() { Filename = "a.pdf", Data = [1] });
        Assert.Equal((null, null), m.CheckBeforeSending(d));
        d.To.Add(new("mal"));
        Assert.Contains("mal", m.CheckBeforeSending(d).Error);
        await Task.CompletedTask;
    });

    [Fact] public void Preferencias_toleran_datos_danados()
    {
        var path = Path.Combine(T.Dir(), "p.json");
        var p = new Preferences { PreviewLines = 4, Density = Density.Compact, Filters = [QuickFilter.Today], TrustedSenders = ["a@b.c"], FolderSort = { ["f-1"] = new() { Key = SortKey.Size } } };
        p.Save(path);
        var r = Preferences.Load(path);
        Assert.Equal((4, Density.Compact, SortKey.Size), (r.PreviewLines, r.Density, r.FolderSort["f-1"].Key));
        Assert.Equal([QuickFilter.Today], r.Filters);
        File.WriteAllText(path, """{"previewLines":3,"density":"gigante","layout":7,"showSize":true,"sort":null}""");
        r = Preferences.Load(path);
        Assert.Equal((3, Density.Normal, ReadingLayout.Right, true), (r.PreviewLines, r.Density, r.Layout, r.ShowSize));
        Assert.NotNull(r.Sort);
        File.WriteAllText(path, "no es json");
        Assert.Equal(2, Preferences.Load(path).PreviewLines);
    }

    [Fact] public void Con_el_filtro_de_no_leidos_el_abierto_no_desaparece_al_leerlo() => WithDemo(async m =>
    {
        m.Toggle(QuickFilter.Unread);
        await T.Eventually("filtro", () => m.Messages.Count > 1 && m.Messages.All(x => x.ThreadUnread > 0 || x.IsUnread));
        var open = m.Messages.First(x => x.ThreadCount == 1);
        var before = m.Messages.Select(x => x.Id).ToList();
        m.SetSelection([open.Id]);
        m.SetFlag(open.Id, true, MessageFlags.Seen);
        await T.Eventually("leído", () => m.Messages.Any(x => x.Id == open.Id && !x.IsUnread));
        Assert.Equal(before, m.Messages.Select(x => x.Id));
        // Al pasar a otro, se va.
        m.SetSelection([before.First(x => x != open.Id)]);
        await m.ReloadAsync();
        Assert.DoesNotContain(open.Id, m.Messages.Select(x => x.Id));
        // Y volver a pedir el filtro no lo recupera.
        m.Select(new SidebarItem.Everything());
        Assert.True(m.IsSwitching);
        await T.Eventually("carpeta", () => !m.IsSwitching && m.Messages.Count > 0);
    });

    [Fact] public void La_pagina_solo_anima_lo_nuevo()
    {
        var item = new ReaderItem(new() { Id = 1, Subject = "Hola", From = new("Ana", "a@b.c"), Date = DateTimeOffset.Now }) { IsExpanded = true };
        string Page(bool entrance, bool isNew) => ReaderHtml.Page("Hola", [item], _ => false, new(), new(false, "#0067c0"), entrance, _ => isNew);
        Assert.Contains("<body class='entra'>", Page(true, false));
        Assert.Contains("class='open nuevo'", Page(false, true));
        var still = Page(false, false);
        Assert.Contains("<body>", still);
        Assert.DoesNotContain("class='open nuevo'", still);
    }

    [Fact] public void Html_ajeno_no_escapa_de_su_marco()
    {
        var raw = T.Raw("From: \"<img src=x onerror=alert(1)>\" <a@b.c>\nSubject: x\nMIME-Version: 1.0\nContent-Type: text/html; charset=utf-8\n\n<link rel=preconnect href=https://espia.example><p>'\"></iframe><script>alert(1)</script><img src=\"https://espia.example/p.gif\">\n");
        var item = new ReaderItem(new() { Id = 1, Subject = "</title><script>x</script>", From = new("<img src=x onerror=alert(1)>", "a@b.c"), Date = DateTimeOffset.Now }) { IsExpanded = true, Parsed = ParsedMessage.Parse(raw) };
        var html = ReaderHtml.Page("</h1><script>x</script>", [item], _ => false, new(), new(false, "#0067c0"));
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(html, "<script"));
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(html, "</iframe>"));
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("preconnect", html);
        Assert.DoesNotContain("https:", html[..html.IndexOf("<style", StringComparison.Ordinal)]);
        Assert.Contains("Se han bloqueado las imágenes externas", html);
        Assert.Contains("img-src data: https: http:", ReaderHtml.Page("", [item], _ => true, new(), new(false, "#0067c0")));
    }

    [Fact] public void Colores_de_los_correos_en_modo_oscuro()
    {
        ReaderItem Item(string body) => new(new() { Id = 1, Subject = "x", From = new("Ana", "a@b.c"), Date = DateTimeOffset.Now })
            { IsExpanded = true, Parsed = ParsedMessage.Parse(T.Raw($"From: a@b.c\nSubject: x\nMIME-Version: 1.0\nContent-Type: text/html; charset=utf-8\n\n{body}\n")) };
        string Doc(string body, bool dark) => ReaderHtml.MessageDocument(Item(body).Parsed!, false, 14, dark);
        // Solo con color de letra: se oscurece y el guion corrige los colores.
        var ink = Doc("<p style='color:#0c355e'>Hola</p>", true);
        Assert.Contains("color-scheme:dark", ink); Assert.DoesNotContain("data-fondo-propio", ink);
        // Con fondo propio: sobre blanco, sin tocar y sin activar además sus estilos para modo oscuro.
        foreach (var own in new[] { "<table bgcolor=white>", "<p style='background:#fff'>", "<div style='background-image:url(x)'>" })
        {
            var paper = Doc("<style>@media (prefers-color-scheme: dark){p{color:#fff}}</style>" + own, true);
            Assert.Contains("<html data-fondo-propio>", paper); Assert.Contains("background:#fff;color:#1b1b1b", paper); Assert.DoesNotContain("prefers-color-scheme: dark", paper);
        }
        Assert.Contains("const contraste=", ReaderHtml.Page("x", [Item("<p>a</p>")], _ => false, new(), new(true, "#4cc2ff")));
    }

    [Fact] public void Enlaces()
    {
        Assert.Equal(ReaderHtml.LinkKind.Web, ReaderHtml.Classify("https://ejemplo.es/a?b=1"));
        Assert.Equal(ReaderHtml.LinkKind.Mail, ReaderHtml.Classify("mailto:a@b.c"));
        Assert.Equal(ReaderHtml.LinkKind.Suspicious, ReaderHtml.Classify("https://аpple.com"));
        Assert.Equal(ReaderHtml.LinkKind.Suspicious, ReaderHtml.Classify("https://banco.es@malo.example/"));
        foreach (var bad in new[] { "file:///c:/windows/system32/calc.exe", "javascript:alert(1)", "ms-settings:", "\\\\servidor\\x", "" }) Assert.Equal(ReaderHtml.LinkKind.Refused, ReaderHtml.Classify(bad));
    }

    [Fact] public void Imagenes_pegadas_se_convierten_en_adjuntos_y_vuelven()
    {
        var d = new Draft { AccountId = "a", Attachments = [new() { Filename = "a.pdf", MimeType = "application/pdf", Data = [1, 2] }] };
        var png = Convert.ToBase64String([9, 8, 7]);
        var one = ComposeHtml.Collect(d, $"<div onclick=\"x()\">Hola <img src=\"data:image/png;base64,{png}\"></div><script>malo()</script>");
        Assert.Equal(2, one.Attachments.Count);
        Assert.DoesNotContain("data:", one.BodyHtml);
        Assert.DoesNotContain("onclick", one.BodyHtml);
        Assert.DoesNotContain("script", one.BodyHtml);
        Assert.True(ComposeHtml.IsInline(one, one.Attachments[1]));
        Assert.Contains("data:image/png;base64," + png, ComposeHtml.Page(one, 15, new(false, "#0067c0")));
        // Guardar otra vez no duplica; borrar la imagen del texto quita su adjunto y deja el PDF.
        var two = ComposeHtml.Collect(one, $"<img src=\"data:image/png;base64,{png}\">");
        Assert.Equal(one.Attachments.Select(a => a.Id), two.Attachments.Select(a => a.Id));
        Assert.Equal(["a.pdf"], ComposeHtml.Collect(two, "<p>nada</p>").Attachments.Select(a => a.Filename));
    }

    [Fact] public void Posponer_y_fechas()
    {
        var fri = new DateTime(2026, 12, 25, 21, 0, 0);
        Assert.DoesNotContain(SnoozeOption.Tonight, Snoozing.Available(fri));
        Assert.Equal(new DateTime(2026, 12, 26, 9, 0, 0), SnoozeOption.Weekend.Date(fri).LocalDateTime);
        Assert.Equal(new DateTime(2026, 12, 28, 8, 0, 0), SnoozeOption.NextWeek.Date(fri).LocalDateTime);
        Assert.Equal("Ayer", Formatting.DateBucket(new DateTimeOffset(fri.AddDays(-1)), fri).Title);
        Assert.Equal("week", Formatting.DateBucket(new DateTimeOffset(fri.AddDays(-4)), fri).Key);
        Assert.Equal("AR", Formatting.Initials(new("Ana Ruiz", "x@y.z")));
    }

    /// <summary>Vuelca las páginas para mirarlas en un navegador Chromium. Solo con MAILTO_PREVIEW=carpeta.</summary>
    [Fact] public void Volcar_paginas()
    {
        if (Environment.GetEnvironmentVariable("MAILTO_PREVIEW") is not { Length: > 0 } dir) return;
        WithDemo(async m =>
        {
            foreach (var (name, subject, dark) in new[] { ("hilo", "Presupuesto", false), ("oscuro", "Presupuesto", true), ("boletin", "Diez ideas", true) })
            {
                m.SetSelection([m.Messages.First(x => x.Subject.Contains(subject)).Id]);
                await T.Eventually("cuerpo", () => m.Reader.Count > 0 && m.Reader[^1].Parsed is not null && m.Reader[^1].Message.Subject.Contains(subject));
                File.WriteAllText(Path.Combine(dir, name + ".html"), ReaderHtml.Page(m, new(dark, dark ? "#4cc2ff" : "#0067c0")));
            }
            if (Environment.GetEnvironmentVariable("MAILTO_CORREO") is { Length: > 0 } eml)
                foreach (var dark in new[] { true, false })
                    File.WriteAllText(Path.Combine(dir, $"correo-{(dark ? "oscuro" : "claro")}.html"), ReaderHtml.Page("Muestrario", [new(new() { Id = 1, Subject = "Muestrario", From = new("Ana", "a@b.c"), Date = DateTimeOffset.Now }) { IsExpanded = true, Parsed = ParsedMessage.Parse(File.ReadAllBytes(eml)) }], _ => false, new(), new(dark, dark ? "#4cc2ff" : "#0067c0")));
            m.SetSelection([m.Messages.First(x => x.Subject.Contains("Presupuesto")).Id]);
            await T.Eventually("cuerpo", () => m.Reader.Count == 3 && m.Reader[^1].Parsed is not null);
            Draft? d = null;
            m.ComposeRequested += x => d = x;
            m.Respond(DraftKind.Reply);
            await T.Eventually("respuesta", () => d is not null);
            File.WriteAllText(Path.Combine(dir, "redactar.html"), ComposeHtml.Page(d!, 15, new(false, "#0067c0")));
        });
    }
}
