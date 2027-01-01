using Mailto.App.Compose;
using Mailto.App.Views;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Mailto.App.Settings;

internal sealed partial class SettingsWindow : Window
{
    private readonly AppModel _m;
    private readonly NavigationView _nav = new() { IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, IsSettingsVisible = false, OpenPaneLength = 190, PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsPaneToggleButtonVisible = false };
    private readonly ScrollViewer _page = new() { Padding = new(28, 16, 28, 28) };
    private string? _account, _rule, _signature;
    private SignatureEditor? _editing;
    private bool _closing;
    private string? _painted;

    public SettingsWindow(AppModel m)
    {
        _m = m;
        Title = "Configuración de Mailto";
        AppWindow.SetIcon(Native.IconPath);
        Native.Size(this, 1020, 760, 720, 480);
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
        foreach (var (t, g) in new[] { ("General", Glyph.Settings), ("Cuentas", Glyph.At), ("Firmas", Glyph.Pen), ("Bandeja", Glyph.Mail), ("Lectura", Glyph.Read), ("Redacción", Glyph.Edit), ("Teclado", Glyph.Keyboard), ("Reglas", Glyph.Smart), ("Avanzado", Glyph.Wrench) })
            _nav.MenuItems.Add(new NavigationViewItem { Content = t, Tag = t, Icon = Ui.Icon(g) });
        _nav.Content = _page;
        _nav.SelectionChanged += (_, _) => Paint();
        Content = _nav;
        void Theme() { _nav.RequestedTheme = m.Prefs.Theme.Element(); Native.TitleTheme(this, m.Prefs.Theme); }
        Theme();
        // Las cuentas pueden cambiar mientras la ventana está abierta (por ejemplo, al terminar un alta).
        var known = Ids();
        void Accounts() { if (Ids() is var now && now != known) { known = now; if (Shown == "Cuentas") Paint(); } }
        m.PrefsChanged += Theme;
        m.SidebarChanged += Accounts;
        // El editor de firmas guarda con un poco de retraso: se espera a lo último antes de cerrar.
        AppWindow.Closing += async (_, e) =>
        {
            if (_closing || _editing is not { } editor) return;
            e.Cancel = _closing = true;
            _editing = null;
            await Task.WhenAny(editor.FinishAsync(), Task.Delay(2000));
            Close();
        };
        Closed += (_, _) => { m.PrefsChanged -= Theme; m.SidebarChanged -= Accounts; };
    }

    private string Ids() => string.Join(",", _m.Accounts.Select(a => a.Id + a.Label + a.ColorHex));
    private string? Shown => (_nav.SelectedItem as NavigationViewItem)?.Tag as string;

    public void Go(string page, string? rule = null)
    {
        if (rule is not null) _rule = rule;
        var item = _nav.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == page);
        if (ReferenceEquals(_nav.SelectedItem, item)) Paint(); else _nav.SelectedItem = item;
    }

    private void Paint()
    {
        if (Shown is not { } name) return;
        if (_editing is { } editor) { _editing = null; _ = editor.FinishAsync(); }
        var c = Ui.Column(4);
        c.MaxWidth = 860;
        var h = Ui.Text(name, 26, bold: true);
        h.Margin = new(0, 0, 0, 10);
        c.Children.Add(h);
        IEnumerable<UIElement> items = name switch { "Cuentas" => Accounts(), "Firmas" => SignaturePage(), "Bandeja" => Inbox(), "Lectura" => Reading(), "Redacción" => Writing(), "Teclado" => Keyboard(), "Reglas" => Rules(), "Avanzado" => Advanced(), _ => General() };
        foreach (var i in items) c.Children.Add(i);
        _page.Content = c;
        _page.ChangeView(null, 0, null, true);
        // Al volver a pintar la misma página tras un cambio, nada se mueve.
        if (_painted != name) Motion.Enter(c, dy: 18, ms: 260);
        _painted = name;
    }

    private Preferences P => _m.Prefs;
    private void Set(Action<Preferences> a) => _m.ChangePrefs(a);
    private Border Switch(string title, string? detail, bool on, Action<Preferences, bool> set) => Ui.Card(title, detail, Ui.Switch(on, v => Set(p => set(p, v))));
    private Border Pick<T>(string title, string? detail, IEnumerable<T> all, T now, Func<T, string> name, Action<Preferences, T> set) => Ui.Card(title, detail, Ui.Combo(all, now, name, v => Set(p => set(p, v))));

    private static DropDownButton ColorButton(string hex, Action<string> set)
    {
        var dot = Ui.Dot(hex.Length > 0 ? hex : "#0067C0", 18);
        var picker = new ColorPicker { Color = Theming.Parse(hex, Microsoft.UI.Colors.DodgerBlue), IsMoreButtonVisible = true, IsAlphaEnabled = false };
        var f = new Flyout { Content = picker };
        // Se aplica al cerrar, no en cada movimiento.
        f.Closed += (_, _) => { var now = Theming.Hex(picker.Color); if (now.Equals(hex, StringComparison.OrdinalIgnoreCase)) return; dot.Background = Ui.Brush(now); set(now); };
        return new DropDownButton { Content = dot, Flyout = f }.Tip("Elegir color");
    }

    private IEnumerable<UIElement> General()
    {
        yield return Pick("Tema", null, Enum.GetValues<AppTheme>(), P.Theme, t => t.Title(), (p, v) => p.Theme = v);
        yield return Ui.Card("Color de acento", "El cambio se ve al volver a abrir Mailto.", Ui.Row(8, ColorButton(P.AccentHex, v => Set(p => p.AccentHex = v)), Ui.Button("Usar el de Windows", () => { Set(p => p.AccentHex = ""); Paint(); })));
        yield return Ui.Heading("Avisos");
        yield return Switch("Notificar los mensajes nuevos", Notifier.IsAvailable || _m.IsDemo ? null : "Windows no permite ahora las notificaciones de Mailto. Suele ocurrir al ejecutarlo como administrador.", P.Notifications, (p, v) => p.Notifications = v);
        yield return Pick("Aviso en la barra de tareas", null, Enum.GetValues<BadgeMode>(), P.Badge, t => t.Title(), (p, v) => p.Badge = v);
        yield return Ui.Heading("Sonido de los avisos");
        yield return SoundCard("General", null, P.GeneralSound, null, (p, id) => p.SetGeneralSound(id!));
        if (_m.Accounts.Count > 1)
        {
            foreach (var a in _m.Accounts) yield return SoundCard(a.Label, a.ColorHex, P.AccountSounds.GetValueOrDefault(a.Id), P.GeneralSound, (p, id) => { if (id is null) p.AccountSounds.Remove(a.Id); else p.AccountSounds[a.Id] = id; });
            var tip = Ui.Text("Con un sonido distinto en cada buzón sabrás de oído a cuál ha llegado el correo.", 12, dim: true, wrap: true);
            tip.Margin = new(2, 4, 0, 0);
            yield return tip;
        }
        if (Sounds.Own() is { Count: > 0 } own)
            yield return Ui.Card("Sonidos añadidos", null, new DropDownButton { Content = "Quitar", Flyout = Menus.Lazy(() => own.Select(s => Ui.Item(Sounds.Title(s), Glyph.Delete, () => { Set(p => p.ForgetSound(s)); Sounds.Remove(s); Paint(); }))) });
        yield return Ui.Heading("Sistema");
        yield return Ui.Card("App de correo predeterminada", Native.IsDefaultMailApp ? "Mailto abre los enlaces de correo." : "Windows te pedirá que elijas Mailto en la lista.", Ui.Button(Native.IsDefaultMailApp ? "Cambiar…" : "Usar Mailto…", () =>
        {
            Native.RegisterAsMailApp();
            _ = Launcher.LaunchUriAsync(new("ms-settings:defaultapps?registeredAppUser=Mailto"));
        }));
        yield return Ui.Card("Presentación de Mailto", "Lo que puede hacer y el alta de una cuenta, paso a paso.", Ui.Button("Ver", App.Main.ShowWelcome));
    }

    /// <summary>Al elegir un sonido se oye. En los buzones, nulo es «Igual que el general».</summary>
    private Border SoundCard(string title, string? color, string? now, string? general, Action<Preferences, string?> set)
    {
        const string add = "\0añadir", same = "\0general";
        List<string> all = [.. general is null ? Array.Empty<string>() : [same], Preferences.NoSound, Preferences.SystemSound, .. Sounds.Bundled, .. Sounds.Own(), add];
        var play = Ui.IconButton(Glyph.Play, "Escuchar", () => Sounds.Play(now ?? general ?? ""), 14);
        void Update() => play.IsEnabled = Sounds.FilePath(now ?? general ?? "") is not null;
        var combo = Ui.Combo(all, now ?? same, s => s switch { add => "Añadir un archivo…", same => "Igual que el general", _ => Sounds.Title(s) }, async id =>
        {
            if (id == add) { await AddSoundAsync(set); Paint(); return; }
            now = id == same ? null : id;
            Set(p => set(p, now));
            Update();
            if (now is not null) Sounds.Play(now);
            // El general se oye también en los buzones que lo siguen: sus botones deben saberlo.
            if (general is null) Paint();
        });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(combo, "Sonido: " + title);
        Update();
        var card = Ui.Card(title, null, Ui.Row(4, combo, play));
        if (color is not null && card.Child is Grid g) { g.ColumnDefinitions.Insert(0, new() { Width = Ui.Auto }); foreach (var e in g.Children.OfType<FrameworkElement>()) Grid.SetColumn(e, Grid.GetColumn(e) + 1); g.Children.Add(Ui.Dot(color)); }
        return card;
    }

    private async Task AddSoundAsync(Action<Preferences, string?> set)
    {
        try
        {
            var pick = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id);
            foreach (var f in Sounds.Formats) pick.FileTypeFilter.Add(f);
            if (await pick.PickSingleFileAsync() is not { } file) return;
            var id = await Sounds.AddAsync(file.Path);
            Set(p => set(p, id));
            Sounds.Play(id);
        }
        catch (Exception e) { await Dialogs.ShowAsync(_nav, "No se pudo añadir el sonido", Ui.Text(e.Message, wrap: true), "Aceptar", close: ""); }
    }

    private IEnumerable<UIElement> Inbox()
    {
        yield return Ui.Heading("Disposición");
        yield return Pick("Panel de lectura", null, Enum.GetValues<ReadingLayout>(), P.Layout, t => t.Title(), (p, v) => p.Layout = v);
        yield return Pick("Estilo de lista", "Con columnas se ordena pulsando cada cabecera.", Enum.GetValues<ListStyleKind>(), P.ListStyle, t => t.Title(), (p, v) => p.ListStyle = v);
        yield return Pick("Densidad", null, Enum.GetValues<Density>(), P.Density, t => t.Title(), (p, v) => p.Density = v);
        yield return Pick("Líneas de vista previa", null, Enumerable.Range(0, 5), P.PreviewLines, n => n == 0 ? "Ninguna" : n.ToString(), (p, v) => p.PreviewLines = v);
        yield return Ui.Card("Tamaño del texto", null, Ui.Range(P.ListFontSize, 11, 20, v => Set(p => p.ListFontSize = v)));

        yield return Ui.Heading("Qué se muestra");
        yield return Switch("Asunto antes que remitente", null, P.SubjectFirst, (p, v) => p.SubjectFirst = v);
        yield return Switch("Iniciales de colores", null, P.ShowAvatars, (p, v) => p.ShowAvatars = v);
        yield return Switch("Color de la cuenta", "Con más de una cuenta.", P.ShowAccountColor, (p, v) => p.ShowAccountColor = v);
        yield return Switch("Tamaño del mensaje", null, P.ShowSize, (p, v) => p.ShowSize = v);
        yield return Switch("Fecha y hora completas", null, P.FullDates, (p, v) => p.FullDates = v);
        yield return Switch("Buzones unificados en la barra lateral", null, P.ShowUnified, (p, v) => p.ShowUnified = v);
        yield return Ui.Card(Checks("Columnas", Enum.GetValues<ListColumn>(), P.Columns, t => t.Title(), (p, v) => p.Columns = v, atLeastOne: true));

        yield return Ui.Heading("Orden predeterminado");
        var s = P.Sort;
        yield return Pick("Ordenar por", "Cada carpeta puede tener el suyo, desde el botón Vista.", Enum.GetValues<SortKey>(), s.Key, t => t.Title(), (p, v) => { p.Sort.Key = v; p.Sort.Ascending = v.DefaultAscending(); });
        yield return Pick("Sentido", null, [false, true], s.Ascending, a => a ? "Ascendente" : "Descendente", (p, v) => p.Sort.Ascending = v);
        yield return Pick("Agrupar", null, Enum.GetValues<GroupBy>(), s.Group, t => t.Title(), (p, v) => p.Sort.Group = v);
        yield return Switch("Agrupar en conversaciones", null, s.Threaded, (p, v) => p.Sort.Threaded = v);
        yield return Switch("No leídos siempre arriba", null, s.UnreadFirst, (p, v) => p.Sort.UnreadFirst = v);
        yield return Switch("Recordar el orden de cada carpeta", null, P.RememberPerFolder, (p, v) => p.RememberPerFolder = v);
        if (P.FolderSort.Count > 0) yield return Ui.Card("Órdenes guardados", $"{P.FolderSort.Count} carpetas con orden propio.", Ui.Button("Olvidarlos", () => { Set(p => p.FolderSort.Clear()); Paint(); }));

        yield return Ui.Heading("Acciones rápidas");
        yield return Ui.Card(Checks("Botones al pasar el ratón", Enum.GetValues<MessageAction>().Where(a => a != MessageAction.None), P.HoverActions, t => t.Title(), (p, v) => p.HoverActions = v));
        yield return Pick("Deslizar a la derecha", "En pantallas táctiles.", Enum.GetValues<MessageAction>(), P.SwipeRight, t => t.Title(), (p, v) => p.SwipeRight = v);
        yield return Pick("Deslizar a la izquierda", null, Enum.GetValues<MessageAction>(), P.SwipeLeft, t => t.Title(), (p, v) => p.SwipeLeft = v);
        yield return Switch("Al archivar o eliminar, abrir el siguiente", null, P.SelectNextAfterAction, (p, v) => p.SelectNextAfterAction = v);

        yield return Ui.Heading("Filtros rápidos");
        yield return Switch("Mostrar la barra de filtros", null, P.ShowFilterBar, (p, v) => p.ShowFilterBar = v);
        yield return Ui.Card(Checks("Filtros visibles", Enum.GetValues<QuickFilter>(), P.Filters, t => t.Title(), (p, v) => p.Filters = v));
    }

    /// <summary>Elección múltiple que conserva el orden natural de la lista.</summary>
    private StackPanel Checks<T>(string title, IEnumerable<T> all, List<T> now, Func<T, string> name, Action<Preferences, List<T>> set, bool atLeastOne = false) where T : struct
    {
        var list = all.ToList();
        var on = now.ToHashSet();
        var wrap = new WrapPanel { Gap = 14 };
        foreach (var v in list)
        {
            CheckBox box = null!;
            box = Ui.Check(name(v), on.Contains(v), c =>
            {
                if (c) on.Add(v); else if (atLeastOne && on.Count == 1) { box.IsChecked = true; return; } else on.Remove(v);
                Set(p => set(p, [.. list.Where(on.Contains)]));
            });
            wrap.Children.Add(box);
        }
        return Ui.Column(6, Ui.Text(title), wrap);
    }

    private IEnumerable<UIElement> Reading()
    {
        yield return Pick("Marcar como leído", null, Enum.GetValues<MarkReadMode>(), P.MarkRead, t => t.Title(), (p, v) => p.MarkRead = v);
        yield return Pick("Segundos de espera", "Si has elegido marcarlo tras unos segundos.", [1d, 2, 3, 5, 10, 15], P.MarkReadDelay, v => v.ToString(), (p, v) => p.MarkReadDelay = v);
        yield return Ui.Card("Tamaño del texto", null, Ui.Range(P.ReaderFontSize, 11, 24, v => Set(p => p.ReaderFontSize = v)));
        yield return Switch("Oscurecer los mensajes sencillos", "Con el tema oscuro. Los que traen sus propios colores se muestran tal cual.", P.DarkMessages, (p, v) => p.DarkMessages = v);
        yield return Ui.Heading("Privacidad");
        yield return Pick("Imágenes externas", "Revelan al remitente cuándo y desde dónde abres el mensaje.", Enum.GetValues<RemoteImages>(), P.RemoteImages, t => t.Title(), (p, v) => p.RemoteImages = v);
        foreach (var s in P.TrustedSenders.Order()) yield return Ui.Card(s, "Sus imágenes se cargan siempre.", Ui.Button("Quitar", () => { Set(p => p.TrustedSenders.Remove(s)); Paint(); }));
    }

    private IEnumerable<UIElement> Writing()
    {
        yield return Pick("Cuenta predeterminada", null, _m.Accounts.Select(a => a.Id).Prepend(""), P.DefaultAccountId, id => _m.Account(id)?.Label ?? "La primera", (p, v) => p.DefaultAccountId = v);
        yield return Pick("Plazo para deshacer el envío", null, [0, 5, 10, 20, 30], P.UndoSendSeconds, n => n == 0 ? "Sin plazo" : $"{n} segundos", (p, v) => p.UndoSendSeconds = v);
        yield return Ui.Card("Tamaño del texto", "Solo mientras escribes.", Ui.Range(P.ComposeFontSize, 11, 22, v => Set(p => p.ComposeFontSize = v)));
        yield return Switch("Avisar si menciono un adjunto y no lo hay", null, P.WarnMissingAttachment, (p, v) => p.WarnMissingAttachment = v);
        yield return Ui.Heading("Plantillas");
        if (P.Templates.Count == 0) yield return Ui.Card(Ui.Text("Créalas desde la ventana de redacción: Más opciones › Guardar como plantilla.", dim: true, wrap: true));
        foreach (var t in P.Templates.ToList())
            yield return Ui.Card(t.Name, t.Subject, Ui.Row(8, Ui.Button("Cambiar nombre…", async () => { if (await Dialogs.AskAsync(_nav, "Cambiar nombre", t.Name, "Nombre", "Cambiar") is { } n) { Set(_ => t.Name = n); Paint(); } }), Ui.Button("Eliminar", () => { Set(p => p.Templates.Remove(t)); Paint(); })));
    }

    private IEnumerable<UIElement> Accounts()
    {
        foreach (var a in _m.Accounts)
        {
            var status = _m.Service.Status(a.Id);
            var state = !a.IsEnabled ? "Desactivada" : status.State switch { AccountState.Online => "Conectada", AccountState.Syncing => "Actualizando…", AccountState.Connecting => "Conectando…", AccountState.NeedsLogin => "Hay que iniciar sesión", AccountState.Offline => "Sin conexión" + (status.Detail.Length > 0 ? ": " + status.Detail : ""), _ => "" };
            var e = new Expander
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, IsExpanded = a.Id == _account,
                Header = Ui.Row(12, Ui.Dot(a.ColorHex, 12), Ui.Column(0, Ui.Text(a.Label, bold: true), Ui.Text(a.Email == a.Label ? state : $"{a.Email}  {state}", 12, dim: true))), Content = Editor(a),
            };
            ((FrameworkElement)e.Header).Margin = new(0, 10, 0, 10);
            e.Expanding += (_, _) => _account = a.Id;
            yield return e;
        }
        var add = Ui.Button("Añadir cuenta…", () => { Native.BringToFront(App.Main); App.Main.AddAccount(); }, accent: true);
        add.Margin = new(0, 12, 0, 0);
        yield return add;
    }

    private StackPanel Editor(Account original)
    {
        var a = Json.Clone(original);
        var status = Ui.Text("", 12, dim: true, wrap: true);
        var busy = new ProgressRing { Width = 16, Height = 16, IsActive = false };
        var password = new PasswordBox { PlaceholderText = "sin cambios", MinWidth = 220 };
        async void Work(string text, Func<Task<string>> body)
        {
            busy.IsActive = true; status.Text = text;
            try { status.Text = await body(); } catch (Exception e) { status.Text = MailException.From(e).Message; } finally { busy.IsActive = false; }
        }
        async Task<string> Save()
        {
            if (password.Password.Length > 0) { _m.Service.Credentials.SetPassword(a.Id, password.Password); password.Password = ""; }
            _account = a.Id;
            await Task.Run(() => _m.Service.SaveAsync(Json.Clone(a)));
            return "Guardado";
        }
        Task Browser(Uri u) => Launcher.LaunchUriAsync(u).AsTask();
        static Grid Line(string t, UIElement c) => Ui.Columns(12, (new(200), Ui.Text(t)), (Ui.Star, c));

        ComboBox Signature(Dictionary<string, string> uses) => Ui.Combo(_m.Signatures.Items.Select(s => (string?)s.Id).Prepend(null), uses.GetValueOrDefault(a.Id), id => id is null ? "Ninguna" : _m.Signatures.Items.First(s => s.Id == id).Name,
            id => { if (id is null) uses.Remove(a.Id); else uses[a.Id] = id; _m.SaveSignatures(); });
        var i = _m.Accounts.FindIndex(x => x.Id == a.Id);
        void Reorder(int d) { _account = a.Id; if (_m.Neighbor(a.Id, d) is { } other) _m.MoveAccount(a.Id, other); }
        var up = Ui.IconButton(Glyph.Up, "Subir", () => Reorder(-1), 12); up.IsEnabled = i > 0;
        var down = Ui.IconButton(Glyph.Down, "Bajar", () => Reorder(1), 12); down.IsEnabled = i < _m.Accounts.Count - 1;

        return Ui.Column(10,
            Line("Nombre de la cuenta", Ui.Input(a.Label, "", v => a.Label = v)), Line("Tu nombre", Ui.Input(a.DisplayName, "", v => a.DisplayName = v)),
            Line("Otras direcciones", Ui.Input(string.Join(", ", a.Aliases), "alias separados por comas", v => a.Aliases = [.. v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)])),
            Line("Color y posición", Ui.Row(8, ColorButton(a.ColorHex, v => a.ColorHex = v), up, down)),
            Line("Firma en mensajes nuevos", Ui.Row(8, Signature(_m.Signatures.ForNew), Ui.Link("Crear o editar firmas…", () => Go("Firmas")))),
            Line("Firma en respuestas y reenvíos", Signature(_m.Signatures.ForReplies)),
            Ui.Check("Notificaciones", a.NotificationsEnabled, v => a.NotificationsEnabled = v), Ui.Check("Cuenta activa", a.IsEnabled, v => a.IsEnabled = v),
            Line("Comprobar cada", Ui.Combo([1, 5, 15, 30, 60], a.CheckIntervalMinutes, n => n == 60 ? "1 hora" : $"{n} min", v => a.CheckIntervalMinutes = v)), Line("Mensajes iniciales por carpeta", Ui.Combo([200, 500, 1000, 3000], a.InitialSyncCount, n => n.ToString(), v => a.InitialSyncCount = v)),
            Ui.Text("La bandeja de entrada se actualiza al instante si el servidor lo permite.", 12, dim: true, wrap: true),
            new ServerFields("Entrada (IMAP)", a.Imap), new ServerFields("Salida (SMTP)", a.Smtp),
            Ui.Check("Guardar copia en Enviados", a.AppendSent, v => a.AppendSent = v), Ui.Check("Aceptar certificados no válidos (solo con un servidor propio)", a.AllowInvalidCertificate, v => a.AllowInvalidCertificate = v),
            a.Auth == AuthMethod.Password ? Line("Contraseña nueva", password)
                : Ui.Button("Iniciar sesión de nuevo…", () => Work("Continúa en el navegador…", async () => { await AccountSetup.SignInAsync(_m.Service, a, Browser); await Save(); return "Sesión renovada"; })),
            Ui.Row(8, Ui.Button("Guardar cambios", () => Work("Guardando…", Save), accent: true), Ui.Button("Probar conexión", () => Work("Comprobando…", async () => { await Task.Run(() => _m.Service.VerifyAsync(Json.Clone(a))); return "Entrada y salida correctas"; })),
                Ui.Button("Quitar cuenta…", async () => { if (await Dialogs.ConfirmAsync(_nav, $"¿Quitar «{a.Label}» de Mailto?", "Se borra la copia local, incluidos los envíos pendientes. El correo del servidor no se toca.", "Quitar cuenta")) _m.RemoveAccount(a.Id); }), busy),
            status);
    }

    private IEnumerable<UIElement> SignaturePage()
    {
        var book = _m.Signatures;
        void Add(MailSignature n)
        {
            // La primera se usa en todas partes sin tener que asignarla.
            if (book.Items.Count == 0) foreach (var a in _m.Accounts) book.ForNew[a.Id] = book.ForReplies[a.Id] = n.Id;
            book.Items.Add(n); _signature = n.Id; _m.SaveSignatures(); Paint();
        }
        var create = Ui.Button("Firma nueva", () => Add(new() { Name = book.Items.Count == 0 ? "Principal" : $"Firma {book.Items.Count + 1}" }), accent: true);
        if (book.Items.Count == 0)
        {
            yield return Ui.Card("Todavía no hay ninguna firma", "Con texto, imágenes y enlaces. Puedes tener varias y elegir cuál usa cada cuenta.", create);
            yield break;
        }
        var s = book.Items.FirstOrDefault(x => x.Id == _signature) ?? book.Items[0];
        _signature = s.Id;
        yield return Ui.Card("Firma", null, Ui.Row(8, Ui.Combo(book.Items, s, x => x.Name.Length == 0 ? "Sin nombre" : x.Name, x => { _signature = x.Id; Paint(); }), create,
            Ui.Button("Duplicar", () => Add(new() { Name = s.Name + " (copia)", Html = s.Html })),
            Ui.Button("Eliminar…", async () =>
            {
                if (!await Dialogs.ConfirmAsync(_nav, $"¿Eliminar la firma «{s.Name}»?", "Las cuentas que la usan se quedarán sin firma.", "Eliminar")) return;
                book.Remove(s.Id); _signature = null; _m.SaveSignatures(); Paint();
            })));
        yield return Ui.Card("Nombre", null, Ui.Input(s.Name, "Nombre", v => { s.Name = v; _m.SaveSignatures(); }));
        var user = _m.Accounts.FirstOrDefault(a => book.ForNew.GetValueOrDefault(a.Id) == s.Id) ?? _m.Accounts.FirstOrDefault();
        yield return _editing = new SignatureEditor(s.Html, user?.DisplayName ?? "", user?.Email ?? "", AppWindow.Id, h => { if (h == s.Html) return; s.Html = h; _m.SaveSignatures(); });
        if (_m.Accounts.Count > 0) yield return Ui.Heading("Usar esta firma en");
        foreach (var a in _m.Accounts)
        {
            CheckBox Use(string title, Dictionary<string, string> uses) => Ui.Check(title, uses.GetValueOrDefault(a.Id) == s.Id, on => { if (on) uses[a.Id] = s.Id; else uses.Remove(a.Id); _m.SaveSignatures(); });
            yield return Ui.Card(a.Label, a.Email, Ui.Row(16, Use("Mensajes nuevos", book.ForNew), Use("Respuestas y reenvíos", book.ForReplies)));
        }
    }

    private IEnumerable<UIElement> Rules()
    {
        yield return Ui.Card("Ordenan solas el correo que llega", "Se aplican de arriba abajo.", Ui.Row(8, Ui.Button("Aplicar ahora a la bandeja", _m.RunRules), Ui.Button("Regla nueva", () => { var r = new MailRule(); _rule = r.Id; _m.SaveRules([.. _m.Rules, r]); Paint(); }, accent: true)));
        // Se editan los mismos objetos y se guarda tras cada cambio.
        void Save() => _m.SaveRules([.. _m.Rules]);
        for (var n = 0; n < _m.Rules.Count; n++)
        {
            var (r, i) = (_m.Rules[n], n);
            var title = Ui.Text(r.Name, bold: true);
            var up = Ui.IconButton(Glyph.Up, "Subir", () => { var l = _m.Rules.ToList(); l.RemoveAt(i); l.Insert(i - 1, r); _m.SaveRules(l); Paint(); }, 12); up.IsEnabled = i > 0;
            var account = Ui.Combo(_m.Accounts.Select(a => (string?)a.Id).Prepend(null), r.AccountId, id => id is null ? "Todas" : _m.Account(id)?.Label ?? "", v => { r.AccountId = v; Save(); });
            var body = Ui.Column(12, Ui.Row(8, Ui.Input(r.Name, "Nombre", v => { r.Name = title.Text = v; Save(); }), Ui.Text("Cuenta"), account), new ConditionsEditor(r.Conditions, r.MatchAll, v => r.MatchAll = v, Save),
                Ui.Text("Hacer", bold: true), Actions(r, Save), Ui.Check("No aplicar más reglas después", r.StopProcessing, v => { r.StopProcessing = v; Save(); }),
                Ui.Row(8, up, Ui.Button("Eliminar regla", () => { _m.SaveRules([.. _m.Rules.Where(x => x.Id != r.Id)]); Paint(); })));
            var e = new Expander { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, IsExpanded = r.Id == _rule, Content = body, Header = Ui.Columns(12, (Ui.Auto, Ui.Check("", r.IsEnabled, v => { r.IsEnabled = v; Save(); }).Tip("Activa")), (Ui.Star, title)) };
            ((CheckBox)((Grid)e.Header).Children[0]).MinWidth = 0;
            e.Expanding += (_, _) => _rule = r.Id;
            yield return e;
        }
    }

    private StackPanel Actions(MailRule r, Action save)
    {
        var rows = Ui.Column(6);
        void PaintActions()
        {
            rows.Children.Clear();
            foreach (var a in r.Actions)
            {
                var row = Ui.Row(6, Ui.Combo(Enum.GetValues<RuleActionKind>(), a.Kind, k => k.Title(), k => { a.Kind = k; PaintActions(); save(); }));
                if (a.Kind == RuleActionKind.Move)
                    row.Children.Add(Ui.Combo(_m.Folders.Where(f => f.Selectable && (r.AccountId is null || f.AccountId == r.AccountId)).Select(f => f.Path).Append(a.FolderPath).Distinct().Order(), a.FolderPath, p => p.Length == 0 ? "Elige…" : p, p => { a.FolderPath = p; save(); }));
                var remove = Ui.IconButton(Glyph.Cancel, "Quitar acción", () => { r.Actions.Remove(a); PaintActions(); save(); }, 11);
                remove.IsEnabled = r.Actions.Count > 1;
                row.Children.Add(remove);
                rows.Children.Add(row);
            }
            rows.Children.Add(Ui.Button("Añadir acción", () => { r.Actions.Add(new()); PaintActions(); save(); }));
        }
        PaintActions();
        return rows;
    }

    // Teclado

    private IEnumerable<UIElement> Keyboard()
    {
        yield return Ui.Card("Usar teclas sueltas en la ventana principal", "Sin Ctrl ni otras teclas. No actúan mientras escribes en un campo de texto. Los atajos con Ctrl siguen funcionando.", Ui.Switch(P.SingleKeys, v => { Set(p => p.SingleKeys = v); Paint(); }));
        foreach (var (title, commands) in Core.Presentation.Keys.Groups)
        {
            yield return Ui.Heading(title);
            foreach (var c in commands) yield return Ui.Card(c.Title(), null, KeyButton(c));
            if (commands.Contains(KeyCommand.Archive)) yield return Fixed("Eliminar", "Supr");
            if (commands.Contains(KeyCommand.Next)) yield return Fixed("Abrir en su ventana", "Intro");
        }
        var reset = Ui.Button("Restaurar las teclas originales", () => { Set(p => p.Keys = []); Paint(); });
        reset.IsEnabled = P.Keys.Count > 0;
        reset.Margin = new(0, 12, 0, 0);
        yield return reset;
        static Border Fixed(string title, string key) => Ui.Card(title, "No se puede cambiar.", Ui.Text(key, bold: true));
    }

    /// <summary>Al pulsar el botón, espera la tecla nueva; Supr deja la acción sin ninguna y Esc lo cancela.</summary>
    private Button KeyButton(KeyCommand c)
    {
        string Name() => P.KeyFor(c) is { Length: > 0 } k ? k.ToUpperInvariant() : "Ninguna";
        var b = new Button { Content = Name(), MinWidth = 90, IsEnabled = P.SingleKeys };
        var waiting = false;
        void Label() { b.Content = waiting ? "Pulsa una tecla…" : Name(); b.Tip(waiting ? "Supr para dejarla sin ninguna; Esc para cancelar" : $"Tecla de «{c.Title()}»: {Name()}. Pulsa para cambiarla"); }
        void Take(string key) { waiting = false; Set(p => p.SetKey(c, key)); var at = _page.VerticalOffset; Paint(); _page.UpdateLayout(); _page.ChangeView(null, at, null, true); }
        b.Click += (_, _) => { waiting = !waiting; Label(); };
        b.LostFocus += (_, _) => { if (waiting) { waiting = false; Label(); } };
        b.KeyDown += (_, e) =>
        {
            if (!waiting || e.Key is not (VirtualKey.Delete or VirtualKey.Escape)) return;
            e.Handled = true;
            if (e.Key == VirtualKey.Delete) Take(""); else { waiting = false; Label(); }
        };
        b.CharacterReceived += (_, e) =>
        {
            if (!waiting || e.Character <= ' ') return;
            e.Handled = true;
            if (Core.Presentation.Keys.Plain(e.Character.ToString(), Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) is { } k) Take(k); else Native.Beep();
        };
        Label();
        return b;
    }

    private IEnumerable<UIElement> Advanced()
    {
        yield return Ui.Heading("Inicio de sesión OAuth");
        var creds = _m.Service.Credentials;
        OAuthClient google = creds.Client(AuthMethod.OauthGoogle), ms = creds.Client(AuthMethod.OauthMicrosoft);
        var secret = new PasswordBox { Password = google.ClientSecret, MinWidth = 260 };
        secret.PasswordChanged += (_, _) => { google = google with { ClientSecret = secret.Password.Trim() }; OAuthClients.Save(_m.Service, AuthMethod.OauthGoogle, google); };
        yield return Ui.Card("Google: identificador", null, Ui.Input(google.ClientId, "", v => { google = google with { ClientId = v.Trim() }; OAuthClients.Save(_m.Service, AuthMethod.OauthGoogle, google); }));
        yield return Ui.Card("Google: secreto", null, secret);
        yield return Ui.Card("Microsoft: identificador", null, Ui.Input(ms.ClientId, "", v => { ms = ms with { ClientId = v.Trim() }; OAuthClients.Save(_m.Service, AuthMethod.OauthMicrosoft, ms); }));
        yield return Ui.Card(Ui.Text("Necesarios para entrar en Gmail desde el navegador y para Outlook, Hotmail y Microsoft 365. Cómo obtenerlos: docs/OAUTH.md.", 12, dim: true, wrap: true));
        yield return Ui.Heading("Datos");
        yield return Ui.Card("Carpetas locales", "Haz copias de seguridad o trae correo de otros programas (.mbox y .eml).", new DropDownButton { Content = "Copia e importación", Flyout = Menus.Lazy(() => Menus.Local(_m).Skip(2)) });
        yield return Ui.Card("Carpeta de datos", App.DataFolder, Ui.Button("Abrir", () => _ = Launcher.LaunchFolderPathAsync(App.DataFolder)));
        yield return Ui.Card("Restablecer la personalización", "No afecta a las cuentas ni al correo.", Ui.Button("Restablecer…", async () => { if (await Dialogs.ConfirmAsync(_nav, "¿Restablecer la personalización?", "Vuelven los valores iniciales de aspecto, orden y redacción, y se pierden las plantillas.", "Restablecer")) { _m.ResetPrefs(); Paint(); } }));
    }
}
