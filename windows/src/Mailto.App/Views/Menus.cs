using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mailto.App.Views;

internal static class Menus
{
    public static MenuFlyout Message(AppModel m, IReadOnlyList<long> ids, FrameworkElement owner)
    {
        var f = new MenuFlyout();
        var one = ids.Count == 1 ? m.Messages.FirstOrDefault(x => x.Id == ids[0]) : null;
        if (one is not null)
        {
            f.AddRange([Ui.Item("Abrir en otra ventana", Glyph.Window, () => m.Open(one)), new MenuFlyoutSeparator(), Ui.Item("Responder", Glyph.Reply, () => m.Respond(DraftKind.Reply, one)),
                Ui.Item("Responder a todos", Glyph.ReplyAll, () => m.Respond(DraftKind.ReplyAll, one)), Ui.Item("Reenviar", Glyph.Forward, () => m.Respond(DraftKind.Forward, one)), new MenuFlyoutSeparator()]);
        }
        foreach (var a in new[] { MessageAction.ToggleRead, MessageAction.Flag, MessageAction.Pin }) f.Items.Add(Ui.Item(a.Title(), Glyph.For(a), () => m.Perform(a, ids)));
        f.Items.Add(Ui.Sub("Posponer", Glyph.Clock, Snooze(m, ids, owner)));
        f.AddRange(Suggested(m, ids));
        f.Items.Add(Ui.Sub("Mover a", Glyph.Move, Move(m, ids)));
        f.Items.Add(new MenuFlyoutSeparator());
        foreach (var a in new[] { MessageAction.Archive, MessageAction.Junk, MessageAction.Delete }) f.Items.Add(Ui.Item(a.Title(), Glyph.For(a), () => m.Perform(a, ids)));
        if (one is not null)
        {
            f.Items.Add(new MenuFlyoutSeparator());
            f.Items.Add(Ui.Item("Buscar mensajes de " + one.From.Display, Glyph.Search, () => App.Main.SearchFor("de:" + one.From.Email)));
            if (one.From.Email.Length > 0) f.Items.Add(Ui.Item(m.CardFor(one.From.Email) is null ? "Añadir a la agenda" : "Ver en la agenda", Glyph.Contacts, () => App.Main.OpenAgenda(m.CardOrNew(one.From).Id)));
            f.Items.Add(Ui.Item("Crear regla para este remitente…", Glyph.Smart, () => App.Main.OpenSettings("Reglas", new MailRule { Name = "Correo de " + one.From.Display, IsEnabled = false, Conditions = [new() { Value = one.From.Email }] })));
        }
        return f;
    }

    public static IEnumerable<MenuFlyoutItemBase> Snooze(AppModel m, IReadOnlyList<long> ids, FrameworkElement owner)
    {
        var now = DateTime.Now;
        foreach (var o in Snoozing.Available(now)) yield return Ui.Item(o.Title(), null, () => m.Snooze(ids, o.Date(DateTime.Now)));
        yield return Ui.Item("Elegir fecha…", Glyph.Calendar, async () => { if (await DateAsync(owner, "Posponer", "El mensaje volverá a la bandeja en ese momento.", "Posponer") is { } d) m.Snooze(ids, d); });
        if (m.Messages.Any(x => ids.Contains(x.Id) && x.SnoozedUntil is not null)) { yield return new MenuFlyoutSeparator(); yield return Ui.Item("Dejar de posponer", null, () => m.Snooze(ids, null)); }
    }

    /// <summary>Destinos repetidos, directamente en el menú: aparecen solos desde el segundo movimiento a la misma carpeta.</summary>
    public static IEnumerable<MenuFlyoutItemBase> Suggested(AppModel m, IReadOnlyList<long> ids) =>
        m.SuggestedFolders(ids).Select(t => Ui.Item($"Mover a «{AppModel.DisplayName(t)}»", Glyph.Right, () => m.Move(ids, t)));

    /// <summary>Botón «Mover»: primero las que más se usan y después todas.</summary>
    public static IEnumerable<MenuFlyoutItemBase> MoveWithSuggestions(AppModel m, IReadOnlyList<long> ids)
    {
        var often = Suggested(m, ids).ToList();
        return often.Count == 0 ? Move(m, ids) : [.. often, new MenuFlyoutSeparator(), .. Move(m, ids)];
    }

    /// <summary>Momentos habituales para programar un envío, o una fecha a medida.</summary>
    public static IEnumerable<MenuFlyoutItemBase> Schedule(FrameworkElement owner, string title, Action<DateTimeOffset> pick, DateTimeOffset? from = null)
    {
        foreach (var o in Snoozing.Available(DateTime.Now)) yield return Ui.Item(o.Title(), null, () => pick(o.Date(DateTime.Now)));
        yield return new MenuFlyoutSeparator();
        yield return Ui.Item("Elegir fecha y hora…", Glyph.Calendar, async () => { if (await ScheduleDateAsync(owner, title, from) is { } d) pick(d); });
    }
    public static Task<DateTimeOffset?> ScheduleDateAsync(FrameworkElement owner, string title, DateTimeOffset? from = null) =>
        DateAsync(owner, title, "Mailto debe estar abierto a esa hora, aunque sea minimizado. Si no lo está, el mensaje saldrá al volver a abrirlo.", "Programar", from);

    public static IEnumerable<MenuFlyoutItemBase> Move(AppModel m, IReadOnlyList<long> ids)
    {
        IEnumerable<MenuFlyoutItemBase> To(string owner) => Sidebar.MoveTargets(m, owner).Select(t => Ui.Item(t.Title, Glyph.For(t.Folder.Role), () => m.Move(ids, t.Folder)));
        var owners = m.Messages.Where(x => ids.Contains(x.Id)).Select(x => x.AccountId).Distinct().ToList();
        if (owners.Count == 0) yield break;
        // Un mismo destino no sirve para mensajes de cuentas distintas; las carpetas locales sí.
        var local = owners is [LocalStore.AccountId];
        if (local) foreach (var a in m.Accounts) yield return Ui.Sub("Devolver a " + a.Label, Glyph.Mail, To(a.Id));
        else if (owners is [var one]) foreach (var i in To(one)) yield return i;
        if (local || owners.Count == 1) yield return new MenuFlyoutSeparator();
        MenuFlyoutItemBase[] here = [.. To(LocalStore.AccountId), Ui.Item("Carpeta local nueva…", Glyph.Add, () => App.Main.NewFolder(LocalStore.AccountId, null, ids))];
        if (local) foreach (var i in here) yield return i;
        else yield return Ui.Sub(AppModel.LocalName, Glyph.Computer, here);
    }

    /// <summary>Lo que se puede hacer con el almacén local en su conjunto.</summary>
    public static IEnumerable<MenuFlyoutItemBase> Local(AppModel m) =>
    [
        Ui.Item("Carpeta nueva…", Glyph.Add, () => App.Main.NewFolder(LocalStore.AccountId, null)), new MenuFlyoutSeparator(),
        Ui.Item("Exportar copia de seguridad…", Glyph.Export, () => App.Main.ExportLocal(), m.HasLocalMail),
        Ui.Item("Importar archivos .mbox o .eml…", Glyph.Import, () => App.Main.ImportLocal(folder: false)), Ui.Item("Importar una copia o carpeta entera…", Glyph.Folder, () => App.Main.ImportLocal(folder: true)),
    ];

    /// <summary>Menús que dependen de la selección: se rellenan justo al abrirse.</summary>
    public static MenuFlyout Lazy(Func<IEnumerable<MenuFlyoutItemBase>> items)
    {
        var f = Ui.Drop();
        // Un menú sin elementos no llega a abrirse, así que siempre hay al menos uno.
        f.Items.Add(new MenuFlyoutItem { Text = "…" });
        f.Opening += (_, _) => { f.Items.Clear(); f.AddRange(items()); if (f.Items.Count == 0) f.Items.Add(new MenuFlyoutItem { Text = "Nada disponible para esta selección", IsEnabled = false }); };
        return f;
    }

    public static async Task<DateTimeOffset?> DateAsync(FrameworkElement owner, string title, string text, string action, DateTimeOffset? from = null)
    {
        var start = from is { } f && f > DateTimeOffset.Now ? f.LocalDateTime : DateTime.Now.Date.AddDays(1).AddHours(8);
        var day = new CalendarDatePicker { Date = start.Date, MinDate = DateTimeOffset.Now.Date, HorizontalAlignment = HorizontalAlignment.Stretch, Header = "Día" };
        var time = new TimePicker { Time = start.TimeOfDay, Header = "Hora", MinuteIncrement = 5, HorizontalAlignment = HorizontalAlignment.Stretch };
        // La hora no pasa de 456 y se centra en lo que sobre: así las dos quedan alineadas.
        var both = Ui.Column(12, day, time);
        (both.Width, both.HorizontalAlignment) = (456, HorizontalAlignment.Left);
        DateTimeOffset? Value() => day.Date is { } d ? new DateTimeOffset(d.Date + time.Time) : null;
        var r = await Dialogs.ShowAsync(owner, title, Ui.Column(12, Ui.Text(text, dim: true, wrap: true), both), action, setup: d =>
        {
            void Update() => d.IsPrimaryButtonEnabled = Value() > DateTimeOffset.Now;
            day.DateChanged += (_, _) => Update();
            time.TimeChanged += (_, _) => Update();
            Update();
        });
        return r == ContentDialogResult.Primary ? Value() : null;
    }

    /// <summary>Orden, grupos y aspecto de la lista actual.</summary>
    public static IEnumerable<MenuFlyoutItemBase> View(AppModel m)
    {
        var s = m.Sort;
        var p = m.Prefs;
        yield return Ui.Sub("Ordenar por: " + s.Key.Title(), Glyph.Sort, Ui.Options("orden", Enum.GetValues<SortKey>(), s.Key, k => k.Title(), k => m.ChangeSort(x => x with { Key = k, Ascending = k.DefaultAscending() })));
        foreach (var i in Ui.Options("sentido", [false, true], s.Ascending, a => a ? "Ascendente" : "Descendente", a => m.ChangeSort(x => x with { Ascending = a }))) yield return i;
        yield return new MenuFlyoutSeparator();
        yield return Ui.Sub("Agrupar: " + s.Group.Title(), null, Ui.Options("grupo", Enum.GetValues<GroupBy>(), s.Group, g => g.Title(), g => m.ChangeSort(x => x with { Group = g })));
        yield return Ui.Toggle("Agrupar en conversaciones", s.Threaded, v => m.ChangeSort(x => x with { Threaded = v }));
        yield return Ui.Toggle("No leídos siempre arriba", s.UnreadFirst, v => m.ChangeSort(x => x with { UnreadFirst = v }));
        yield return new MenuFlyoutSeparator();
        yield return Ui.Sub("Panel de lectura", null, Ui.Options("panel", Enum.GetValues<ReadingLayout>(), p.Layout, v => v.Title(), v => m.ChangePrefs(x => x.Layout = v)));
        yield return Ui.Sub("Estilo de lista", null, Ui.Options("estilo", Enum.GetValues<ListStyleKind>(), p.ListStyle, v => v.Title(), v => m.ChangePrefs(x => x.ListStyle = v)));
        yield return Ui.Sub("Densidad", null, Ui.Options("densidad", Enum.GetValues<Density>(), p.Density, v => v.Title(), v => m.ChangePrefs(x => x.Density = v)));
        yield return Ui.Sub("Vista previa", null, Ui.Options("lineas", Enumerable.Range(0, 5), p.PreviewLines, n => n == 0 ? "Sin vista previa" : n == 1 ? "1 línea" : $"{n} líneas", n => m.ChangePrefs(x => x.PreviewLines = n)));
        yield return Ui.Toggle("Iniciales de colores", p.ShowAvatars, v => m.ChangePrefs(x => x.ShowAvatars = v));
        yield return Ui.Toggle("Barra de filtros", p.ShowFilterBar, v => m.ChangePrefs(x => x.ShowFilterBar = v));
        yield return new MenuFlyoutSeparator();
        yield return Ui.Item("Más opciones…", Glyph.Settings, () => App.Main.OpenSettings("Bandeja"));
    }
}

/// <summary>Busca correo nuevo. Gira mientras busca y confirma cuando está todo al día.</summary>
internal sealed partial class ReceiveButton : Grid
{
    public ReceiveButton(AppModel m, bool wide)
    {
        var icon = new SpinIcon(Glyph.Refresh, wide ? 14 : 16);
        var text = new TextBlock { Text = "Recibir" };
        text.SizeChanged += (_, _) => { if (text.ActualWidth > text.MinWidth) text.MinWidth = text.ActualWidth; }; // que «Al día» no encoja el botón
        var b = wide ? Ui.Button("", m.Refresh) : Ui.IconButton(Glyph.Refresh, "", m.Refresh);
        b.Content = wide ? Ui.Row(8, icon, text) : icon;
        Children.Add(b);
        void Paint()
        {
            var working = m.IsReceiving;
            icon.Show(m.IsUpToDate ? "\uE73E" : Glyph.Refresh, working);
            text.Text = m.IsUpToDate ? "Al día" : "Recibir";
            b.Tip(m.IsUpToDate ? "Todo al día" : working ? "Recibiendo…" : "Recibir correo nuevo (F5)");
            b.IsEnabled = m.Accounts.Count > 0;
        }
        m.StatusChanged += Paint;
        m.SidebarChanged += Paint;
        Paint();
    }
}
