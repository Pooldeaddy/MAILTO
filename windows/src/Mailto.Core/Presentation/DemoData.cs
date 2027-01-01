namespace Mailto.Core.Presentation;

/// <summary>Datos de ejemplo para <c>Mailto.exe --demo</c>: base temporal, sin red.</summary>
public static class DemoData
{
    public static void Fill(MailStore store)
    {
        static Account Acc(string id, string label, string email, string color) => new()
        {
            Id = id, Label = label, DisplayName = "Alex Demo", Email = email, ColorHex = color, Signature = "<div><b>Alex Demo</b></div><div>Estudio Ejemplo</div>",
            Imap = new() { Host = "demo.invalid", Port = 993 }, Smtp = new() { Host = "demo.invalid", Port = 465 },
        };
        Account work = Acc("trabajo", "Trabajo", "alex@ejemplo.es", "#0A84FF"), home = Acc("personal", "Personal", "alex.demo@ejemplo.com", "#30A14E");
        foreach (var a in new[] { work, home })
        {
            store.Save(a);
            (string, string, FolderRole)[] list = [("INBOX", "INBOX", FolderRole.Inbox), ("Drafts", "Drafts", FolderRole.Drafts), ("Sent", "Sent", FolderRole.Sent), ("Archive", "Archive", FolderRole.Archive),
                ("Junk", "Junk", FolderRole.Junk), ("Trash", "Trash", FolderRole.Trash), ("Clientes", "Clientes", FolderRole.Other), ("Clientes/Norte", "Norte", FolderRole.Other), ("Clientes/Sur", "Sur", FolderRole.Other), ("Facturas", "Facturas", FolderRole.Other)];
            store.SyncFolderList(a.Id, [.. list.Select(f => new RemoteFolder(f.Item1, f.Item2, "/", f.Item3, true))]);
        }
        uint uid = 0;
        void Add(Account a, FolderRole role, (string, string) from, string subject, string html, double hours, MessageFlags flags = MessageFlags.Seen, string? id = null, string[]? refs = null, string unsub = "", DraftAttachment[]? files = null, string? path = null)
        {
            uid++;
            var folder = (path is null ? store.Folder(a.Id, role) : store.Folder(a.Id, path))!;
            var d = new Draft { AccountId = a.Id, FromAddress = from.Item2, To = [role == FolderRole.Sent ? new("Marta Ruiz", "marta@ejemplo.org") : new("Alex Demo", a.Email)], Subject = subject, BodyHtml = html, Attachments = [.. files ?? []] };
            var date = DateTimeOffset.Now.AddHours(-hours);
            var mime = MimeBuilder.Build(d, from.Item1);
            (mime.MessageId, mime.Date) = (id ?? $"demo{uid}@ejemplo.es", date);
            var raw = MimeBuilder.ToBytes(mime);
            var ids = store.Insert([new FetchedMessage { Uid = uid, Flags = flags, Date = date, Size = raw.Length, Subject = subject, From = new(from.Item1, from.Item2), To = d.To, MessageId = mime.MessageId, References = [.. refs ?? []], ListUnsubscribe = unsub, HasAttachments = files is not null }], folder);
            if (ids.Count > 0) store.SaveBody(ids[0], raw);
        }
        DraftAttachment File(string name, string type, int size) => new() { Filename = name, MimeType = type, Data = new byte[size] };
        (string, string) marta = ("Marta Ruiz", "marta@ejemplo.org");
        Add(work, FolderRole.Inbox, marta, "Presupuesto de la reforma", "<p>Hola, Alex:</p><p>¿Podemos cerrar el presupuesto esta semana? El cliente quiere empezar en enero.</p>", 50, id: "p1@x");
        Add(work, FolderRole.Sent, ("Alex Demo", "alex@ejemplo.es"), "Re: Presupuesto de la reforma", "<p>Hola, Marta:</p><p>Sí. Mañana te paso la versión con las mediciones corregidas.</p>", 27, id: "p2@x", refs: ["p1@x"]);
        Add(work, FolderRole.Inbox, marta, "Re: Presupuesto de la reforma", "<p>Perfecto. Te adjunto la <b>versión 3</b> con los cambios que comentamos:</p><ul><li>Partida de carpintería actualizada</li><li>Plazo de entrega: 6 semanas</li><li>IVA desglosado</li></ul><p>Si te encaja, lo envío hoy mismo.</p><p>Un saludo,<br>Marta</p>", 0.6, 0, "p3@x", ["p1@x", "p2@x"],
            files: [File("Presupuesto reforma v3.pdf", "application/pdf", 248_000), File("Mediciones.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", 61_000)]);
        Add(work, FolderRole.Inbox, ("Iván Solís", "ivan@ejemplo.net"), "Reunión de seguimiento, jueves a las 10:00", "<p>Buenos días:</p><p>Propongo revisar el estado de los tres proyectos abiertos. Orden del día:</p><ol><li>Avance de obra</li><li>Pagos pendientes</li><li>Calendario de enero</li></ol>", 2.2, MessageFlags.Flagged);
        Add(home, FolderRole.Inbox, ("Lucía Campos", "lucia@ejemplo.com"), "Cena del sábado", "<p>¡Hola! Al final somos ocho. ¿Reservo en el sitio de siempre a las 21:30?</p>", 3.4, 0);
        Add(work, FolderRole.Inbox, ("Semanario Diseño", "boletin@ejemplo.info"), "Diez ideas para espacios pequeños", "<table bgcolor=\"#f4f1ea\" width=\"100%\" cellpadding=\"24\"><tr><td><h1 style=\"font-family:Georgia\">Espacios pequeños</h1><p>Esta semana, diez soluciones para ganar luz y almacenamiento.</p><img src=\"https://ejemplo.info/cabecera.jpg\" width=\"400\"><p><a href=\"https://ejemplo.info\">Leer el número completo</a></p></td></tr></table>", 5, 0, unsub: "<https://ejemplo.info/baja>");
        Add(work, FolderRole.Inbox, ("Administración", "facturas@ejemplo.org"), "Factura 2026-1184", "<p>Adjuntamos la factura correspondiente al mes de diciembre.</p><p>Vencimiento: 15 de enero.</p>", 25, 0, files: [File("Factura 2026-1184.pdf", "application/pdf", 92_000)]);
        Add(home, FolderRole.Inbox, ("Biblioteca Municipal", "avisos@ejemplo.gal"), "Tu préstamo vence en 3 días", "<p>Puedes renovarlo desde la web o en el mostrador.</p>", 29);
        Add(work, FolderRole.Inbox, ("Óscar Vidal", "oscar@ejemplo.net"), "Fotos de la obra", "<p>Van las fotos de esta mañana. La fachada norte ya está rematada.</p>", 52, MessageFlags.Seen | MessageFlags.Answered);
        Add(home, FolderRole.Inbox, ("Taller Rueda", "citas@ejemplo.biz"), "Cita confirmada", "<p>Te esperamos el martes a las 9:15.</p>", 76);
        (string, string)[] others = [("Nadia Ferrer", "nadia@ejemplo.org"), ("Ángel Prieto", "angel@ejemplo.net"), ("Proveedor Sur", "ventas@ejemplo.biz")];
        string[] subjects = ["Acta de la última visita", "Muestras de pintura", "Cambio de horario", "Consulta sobre la garantía", "Planos revisados", "Pedido recibido", "Confirmación de asistencia", "Propuesta de colaboración"];
        for (var i = 0; i < subjects.Length; i++)
            Add(i % 3 == 1 ? home : work, FolderRole.Inbox, others[i % 3], subjects[i], "<p>Hola:</p><p>Te escribo por el asunto indicado. Quedo pendiente de tu respuesta.</p><p>Gracias.</p>", 100 + i * i * 26);
        Add(work, FolderRole.Other, ("Constructora Norte", "obra@ejemplo.org"), "Contrato firmado", "<p>Recibido y archivado.</p>", 200, path: "Clientes/Norte");
        if (store.Messages(new MessageQuery(new Scope.Role(FolderRole.Inbox))).FirstOrDefault(m => m.Subject.StartsWith("Reunión", StringComparison.Ordinal)) is { } first) store.SetPinned([first.Id], true);
        store.SaveCards([new() { Given = "Marta", Family = "Ruiz", Emails = ["marta@ejemplo.org"] }, new() { Given = "Iván", Family = "Solís", Emails = ["ivan@ejemplo.net"] },
            new() { Given = "Lucía", Family = "Campos", Emails = ["lucia@ejemplo.com"] }, new() { Given = "Óscar", Family = "Vidal", Emails = ["oscar@ejemplo.net"] }]);
        store.SetValue("smart", new List<SmartMailbox> { new() { Name = "Facturas", Conditions = [new() { Field = ConditionField.Subject, Value = "factura" }] } });
    }

    /// <summary>Preferencias de muestra; no se guardan.</summary>
    public static void Personalize(Preferences p) { p.Favorites = ["trabajo|Clientes/Norte", "personal|Facturas"]; }
}
