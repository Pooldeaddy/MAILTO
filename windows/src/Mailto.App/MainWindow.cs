using Mailto.App.Compose;
using Mailto.App.Settings;
using Mailto.App.Views;
using Mailto.App.Welcome;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.Windows.Storage.Pickers;
using Windows.System;

namespace Mailto.App;

public sealed partial class MainWindow : Window
{
    private readonly AppModel _m;
    private readonly Grid _root = new();
    private readonly TitleBar _bar = new() { Title = "Mailto", IsPaneToggleButtonVisible = true };
    private readonly AutoSuggestBox _search = new() { PlaceholderText = "Buscar (de:, asunto:, tiene:adjunto…)", QueryIcon = new SymbolIcon(Symbol.Find), MinWidth = 260, MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly NavigationView _nav = new() { IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, IsPaneToggleButtonVisible = false, OpenPaneLength = 280, IsSettingsVisible = true };
    private readonly Grid _split = new();
    private readonly MessageListView _list;
    private readonly ReaderView _reader;
    private readonly Grid _readerPane;
    private readonly OutboxView _outbox;
    private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Warning, IsClosable = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new(20, 12, 20, 0), MaxWidth = 720 };
    private readonly TextBlock _toastText = Ui.Text(""), _status = Ui.Text("", 12, dim: true);
    private readonly Border _toast;
    private readonly CountdownRing _ring = new();
    private readonly FontIcon _done = Ui.Icon("\uE73E", 14);
    private readonly TextBlock _workText = Ui.Text("");
    private readonly ProgressBar _work = new() { Width = 130, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _working;
    private readonly List<ComposeWindow> _composes = [];
    private readonly List<Window> _others = [];
    private SettingsWindow? _settings;
    private bool _closing;

    public MainWindow(AppModel model)
    {
        _m = model;
        Title = "Mailto";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(_bar);
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Native.IconPath);
        Native.Size(this, 1360, 860, 520, 420);

        _bar.IconSource = new ImageIconSource { ImageSource = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new(Native.IconPath)) };
        _bar.Content = _search;
        _bar.PaneToggleRequested += (_, _) => _nav.IsPaneOpen = !_nav.IsPaneOpen;
        AutomationProperties.SetName(_search, "Buscar correo");
        _search.TextChanged += (_, e) => { if (e.Reason != AutoSuggestionBoxTextChangeReason.ProgrammaticChange) _m.SetSearch(_search.Text); };
        _search.QuerySubmitted += (_, _) => _m.SetSearch(_search.Text);

        _list = new(model);
        _reader = new(model, this);
        _outbox = new(model) { Visibility = Visibility.Collapsed };
        _readerPane = Ui.Rows((Ui.Auto, ReaderBar()), (Ui.Star, _reader));

        var compose = Ui.Button("Nuevo mensaje", () => NewMessage(), accent: true);
        compose.Content = Ui.Row(8, Ui.Icon(Glyph.Edit, 14), new TextBlock { Text = "Nuevo mensaje" });
        compose.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(compose, "Nuevo mensaje");
        var top = Ui.Columns(8, (Ui.Star, compose), (Ui.Auto, new ReceiveButton(model, wide: true)));
        top.Margin = new(12, 4, 12, 8);
        _nav.PaneCustomContent = top;
        _nav.PaneFooter = _status;
        _status.Margin = new(16, 0, 8, 6);
        _nav.Content = new Grid { Children = { _split, _outbox } };
        _nav.SelectionChanged += OnNavigate;
        _nav.Loaded += (_, _) => { if (_nav.SettingsItem is NavigationViewItem s) s.SelectsOnInvoked = false; };
        // Con la barra plegada el botón ancho no cabe: lo sustituye uno pequeño sobre la lista.
        void Pane(bool open) { top.Visibility = _status.Visibility = open ? Visibility.Visible : Visibility.Collapsed; _list.ShowCompose(!open); }
        _nav.PaneOpening += (_, _) => Pane(true);
        _nav.PaneClosing += (_, _) => Pane(false);
        _nav.Expanding += (_, e) => Group(e.ExpandingItemContainer, true);
        _nav.Collapsed += (_, e) => Group(e.CollapsedItemContainer, false);
        void Group(NavigationViewItemBase? i, bool open) { if (!_building && i?.Tag is SidebarNode { Group: { } g }) _m.Remember(p => { if (open) p.ExpandedGroups.Add(g); else p.ExpandedGroups.Remove(g); }); }
        var agenda = new NavigationViewItem { Content = "Agenda", Icon = Ui.Icon(Glyph.Contacts), SelectsOnInvoked = false };
        _nav.FooterMenuItems.Add(agenda);
        _nav.ItemInvoked += (_, e) => { if (e.IsSettingsInvoked) OpenSettings(); else if (ReferenceEquals(e.InvokedItemContainer, agenda)) OpenAgenda(); else if (e.InvokedItemContainer?.Tag is SidebarNode { Command: { } c }) Command(c, e.InvokedItemContainer); };

        var undo = Ui.Link("Deshacer", () => { if (model.Toast?.Path is { } p) _ = Launcher.LaunchFolderPathAsync(p); else model.UndoLast(); });
        _toast = new() { Style = Ui.Style("FlotanteStyle"), Padding = new(16, 8, 10, 8), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new(0, 0, 0, 24), Child = Ui.Row(10, _done, _ring, _toastText, undo, Ui.IconButton(Glyph.Cancel, "Cerrar aviso", () => ShowToast(false), 10)) };
        AutomationProperties.SetLiveSetting(_toastText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        _working = new() { Style = Ui.Style("FlotanteStyle"), Padding = new(16, 8, 10, 8), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Child = Ui.Row(12, _workText, _work, Ui.Link("Parar", () => _ = model.StopActivityAsync())) };
        AutomationProperties.SetName(_work, "Avance");

        _root.RowDefinitions.Add(new() { Height = Ui.Auto });
        _root.RowDefinitions.Add(new() { Height = Ui.Star });
        foreach (var (e, row) in new (UIElement, int)[] { (_bar, 0), (_nav, 1), (_error, 1) }) _root.Children.Add(e.At(row, 0));
        Content = _root;

        Shortcuts();
        ApplyPreferences();

        model.SidebarChanged += RebuildSidebar;
        // El texto del panel vacío depende de si ya hay cuentas.
        var had = false;
        model.SidebarChanged += () => { var has = _m.Accounts.Count > 0; if (has != had && _m.ReaderRoot is null) PaintReader(); had = has; };
        model.ListChanged += () => { _list.Refresh(); _outbox.Refresh(); };
        model.SelectionChanged += _list.SelectionChangedInModel;
        model.ReaderChanged += PaintReader;
        model.StatusChanged += () => { _status.Text = model.SyncText ?? ""; ToolTipService.SetToolTip(_status, _status.Text); _list.Refresh(); };
        model.ToastChanged += () =>
        {
            // Al retirarse conserva lo que decía hasta desaparecer.
            if (model.Toast is { } t)
            {
                _toastText.Text = t.Text;
                undo.Content = t.Path is null ? "Deshacer" : "Mostrar";
                undo.Tip(t.Path is null ? "Deshacer (Ctrl+Z)" : "Mostrar en el Explorador");
                undo.Visibility = t.CanUndo || t.Path is not null ? Visibility.Visible : Visibility.Collapsed;
                _done.Visibility = t.CanUndo ? Visibility.Collapsed : Visibility.Visible;
            }
            ShowToast(model.Toast is not null);
        };
        model.ActivityChanged += PaintActivity;
        model.StashAsked += ExplainLocal;
        model.PrefsChanged += ApplyPreferences;
        model.Failed += ShowError;
        model.ComposeRequested += OpenCompose;
        model.MessageWindowRequested += id => { if (model.Store.Message(id) is { } x) Keep(new MessageWindow(model, x)); };
        _reader.Key += OnPageKey;
        _reader.Loaded += (_, _) => PaintReader();
        AppWindow.Closing += OnClosing;
    }

    private void ShowToast(bool on)
    {
        var area = (Grid)_nav.Content;
        if (!on) { if (area.Children.Contains(_toast)) Motion.Leave(_toast, dy: 16, then: () => area.Children.Remove(_toast)); return; }
        // Un aviso que sustituye a otro no vuelve a entrar: solo cambia el texto y empieza a contar de nuevo.
        var fresh = !area.Children.Contains(_toast) || _toast.Opacity < 1;
        if (!area.Children.Contains(_toast)) area.Children.Add(_toast);
        if (fresh) Motion.Enter(_toast, dy: 24);
        if (_m.Toast is { } t) _ring.Run(t.CanUndo ? t.Expires - DateTimeOffset.Now : TimeSpan.Zero);
        var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(_toastText);
        peer?.RaiseNotificationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationKind.ActionCompleted, Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationProcessing.MostRecent, _toastText.Text, "aviso");
    }

    private void PaintActivity()
    {
        var area = (Grid)_nav.Content;
        if (_m.Activity is not { } a) { if (area.Children.Contains(_working)) Motion.Leave(_working, dy: 16, then: () => { if (_m.Activity is null) area.Children.Remove(_working); }); return; }
        _workText.Text = a.Title;
        _work.IsIndeterminate = a.Total == 0;
        (_work.Maximum, _work.Value) = (Math.Max(a.Total, 1), a.Done);
        if (area.Children.Contains(_working)) return;
        // Si hay un aviso con «Deshacer», se coloca encima.
        _working.Margin = new(0, 0, 0, area.Children.Contains(_toast) ? 78 : 24);
        area.Children.Add(_working);
        Motion.Enter(_working, dy: 24);
    }

    // Almacén local

    private void Command(string c, FrameworkElement at)
    {
        if (c == Sidebar.NewLocal) { NewFolder(LocalStore.AccountId, null); return; }
        var f = new MenuFlyout();
        f.AddRange(c == Sidebar.ImportLocal ? Menus.Local(_m).TakeLast(2) : Menus.Local(_m));
        f.ShowAt(at);
    }

    private async void ExplainLocal(IReadOnlyList<long> ids, Folder f)
    {
        var text = "El mensaje entero, con sus adjuntos, se guarda en este equipo y después se borra del servidor para liberar espacio. Dejarás de verlo en el móvil, en la web y en otros equipos.\n\nPuedes hacer una copia de seguridad desde «Gestionar…», al final de «En este equipo».";
        if (await Dialogs.ConfirmAsync(_root, "¿Mover a una carpeta local?", text, "Mover", destructive: false)) _m.ConfirmStash(ids, f);
    }

    internal async void ExportLocal(Folder? branch = null)
    {
        try { if (await new FolderPicker(AppWindow.Id) { CommitButtonText = "Exportar aquí" }.PickSingleFolderAsync() is { } dir) _m.ExportLocal(dir.Path, branch); }
        catch (Exception e) { App.Log(e); ShowError(e.Message); }
    }

    internal async void ImportLocal(bool folder)
    {
        try
        {
            List<string> paths = folder ? (await new FolderPicker(AppWindow.Id) { CommitButtonText = "Importar" }.PickSingleFolderAsync() is { } dir ? [dir.Path] : [])
                // Los buzones de Thunderbird no llevan extensión.
                : [.. (await new FileOpenPicker(AppWindow.Id) { FileTypeFilter = { "*" }, CommitButtonText = "Importar" }.PickMultipleFilesAsync()).Select(f => f.Path)];
            if (paths.Count > 0) _m.ImportLocal(paths);
        }
        catch (Exception e) { App.Log(e); ShowError(e.Message); }
    }

    // Barra lateral

    private string _shape = "";
    private bool _building;
    /// <summary>Sitio de la barra donde se pulsó la carpeta actual, que puede salir en varios.</summary>
    private string _place = "";

    private void RebuildSidebar()
    {
        var tree = Sidebar.Build(_m);
        static string Shape(SidebarNode n) => $"{n.Item?.Key}|{n.Title}|{n.AccountId}|{n.Place}|{n.ColorHex}({string.Join(";", n.Children.Select(Shape))})";
        var shape = string.Join("\n", tree.Select(Shape));
        _building = true;
        if (shape != _shape)
        {
            _shape = shape;
            var closed = All(_nav.MenuItems).Where(i => i.MenuItems.Count > 0 && !i.IsExpanded).Select(i => (i.Tag as SidebarNode)?.Folder?.Id).ToHashSet();
            _nav.MenuItems.Clear();
            foreach (var section in tree)
            {
                _nav.MenuItems.Add(Header(section));
                foreach (var n in section.Children) _nav.MenuItems.Add(Item(n, closed));
            }
        }
        // Los contadores cambian a menudo: se actualizan sin reconstruir el árbol.
        var counts = new Dictionary<string, int>();
        void Collect(SidebarNode n) { if (n.Item is { } i) counts[i.Key] = n.Count; n.Children.ForEach(Collect); }
        tree.ForEach(Collect);
        NavigationViewItem? selected = null;
        static int Rank(string place, string wanted) => place == wanted ? 2 : place.Length == 0 ? 1 : 0;
        foreach (var i in All(_nav.MenuItems))
        {
            if ((i.Tag as SidebarNode)?.Item is not { } item) continue;
            var n = counts.GetValueOrDefault(item.Key);
            i.InfoBadge = n > 0 ? new InfoBadge { Value = n } : null;
            if (item == _m.Selected && (selected?.Tag is not SidebarNode now || Rank(((SidebarNode)i.Tag).Place, _place) > Rank(now.Place, _place))) selected = i;
        }
        if (!ReferenceEquals(_nav.SelectedItem, selected)) _nav.SelectedItem = selected;
        _building = false;
        _status.Text = _m.SyncText ?? "";
        var badge = _m.BadgeCount;
        Title = badge > 0 ? $"({badge}) Mailto" : "Mailto";
        if (badge != _badge) Native.SetBadge(this, _badge = badge);
    }
    private int _badge;

    private static IEnumerable<NavigationViewItem> All(IEnumerable<object> items) => items.OfType<NavigationViewItem>().SelectMany(i => All(i.MenuItems).Prepend(i));

    private NavigationViewItemBase Header(SidebarNode n)
    {
        // De serie están desactivados y sin fondo: no reciben el ratón, ni siquiera para abrir su menú.
        static NavigationViewItemHeader Live(string title)
        {
            var h = new NavigationViewItemHeader { Content = title, IsEnabled = true };
            h.Loaded += (_, _) => { if (VisualTreeHelper.GetChildrenCount(h) > 0 && VisualTreeHelper.GetChild(h, 0) is Panel p) p.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); };
            return h;
        }
        if (n.AccountId == LocalStore.AccountId) { var local = Live(n.Title); local.ContextFlyout = Menus.Lazy(() => Menus.Local(_m)); return local; }
        if (n.AccountId is not { } id || _m.Account(id) is not { } a) return new NavigationViewItemHeader { Content = n.Title };
        var h = Live(n.Title); // su plantilla solo pinta texto
        AutomationProperties.SetName(h, n.Title);
        var f = new MenuFlyout();
        f.AddRange([.. OrderItems(id), Ui.Item("Carpeta nueva…", Glyph.Add, () => NewFolder(id, null)), Ui.Item("Mostrar carpetas ocultas", Glyph.View, () => _m.ChangePrefs(p => p.HiddenFolders.RemoveWhere(x => x.StartsWith(id + "|", StringComparison.Ordinal)))), Ui.Item("Ajustes de la cuenta…", Glyph.Settings, () => OpenSettings("Cuentas"))]);
        h.ContextFlyout = f;
        DragAccount(h, id);
        h.AllowDrop = true;
        h.DragOver += (_, e) => { OverAccount(e, id); e.Handled = true; };
        h.Drop += (_, e) => { DropAccount(id); e.Handled = true; };
        return h;
    }

    // Orden de los buzones

    /// <summary>Buzón que se está arrastrando por la barra.</summary>
    private string? _dragged;
    private void DragAccount(UIElement e, string id)
    {
        if (_m.Accounts.Count < 2) return;
        // Con CanDrag no basta: las filas de NavigationView capturan la pulsación y el arrastre nunca empieza.
        Windows.Foundation.Point? pressed = null;
        e.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, a) => { var p = a.GetCurrentPoint(e); pressed = p.Properties.IsLeftButtonPressed ? p.Position : null; }), true);
        e.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => pressed = null), true);
        e.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(async (_, a) =>
        {
            var p = a.GetCurrentPoint(e);
            if (pressed is not { } from || !p.Properties.IsLeftButtonPressed || Math.Abs(p.Position.X - from.X) + Math.Abs(p.Position.Y - from.Y) < 6) return;
            pressed = null;
            e.ReleasePointerCaptures();
            _dragged = id;
            try { await e.StartDragAsync(p); } catch (Exception x) { App.Log(x); } finally { _dragged = null; }
        }), true);
        e.DragStarting += (_, a) => { a.Data.SetData("mailto/buzon", id); a.Data.RequestedOperation = DataPackageOperation.Move; };
    }
    private void OverAccount(DragEventArgs e, string onto)
    {
        var ok = _dragged is { } id && id != onto;
        e.AcceptedOperation = ok ? DataPackageOperation.Move : DataPackageOperation.None;
        if (ok) e.DragUIOverride.Caption = $"Poner en el lugar de {_m.OwnerName(onto)}";
    }
    // Al soltar se rehace la barra: se deja para después, con el arrastre ya terminado.
    private void DropAccount(string onto) { if (_dragged is { } id) DispatcherQueue.TryEnqueue(() => Reorder(id, onto)); }
    private void Reorder(string id, string onto)
    {
        _m.MoveAccount(id, onto);
        // Al rehacer la barra, el foco salta a «Agenda», lo primero que no se quita: se devuelve a la carpeta abierta.
        DispatcherQueue.TryEnqueue(() => (_nav.SelectedItem as NavigationViewItem)?.Focus(FocusState.Pointer));
    }

    private IEnumerable<MenuFlyoutItemBase> OrderItems(string id)
    {
        if (_m.Accounts.Count < 2) yield break;
        string? up = _m.Neighbor(id, -1), down = _m.Neighbor(id, 1);
        yield return Ui.Item("Subir buzón", Glyph.Up, () => Reorder(id, up!), up is not null);
        yield return Ui.Item("Bajar buzón", Glyph.Down, () => Reorder(id, down!), down is not null);
        yield return new MenuFlyoutSeparator();
    }

    private NavigationViewItem Item(SidebarNode n, HashSet<long?> closed)
    {
        var glyph = n.Command switch { Sidebar.NewLocal => Glyph.Add, Sidebar.ImportLocal => Glyph.Import, not null => Glyph.More, _ => n.Item switch { SidebarItem.Snoozed => Glyph.Clock, SidebarItem.Outbox => Glyph.Calendar, SidebarItem.Smart => Glyph.Smart, _ => n.Place == Sidebar.Favorites ? Glyph.Heart : n.Place.Length > 0 ? Glyph.Dot : Glyph.For(n.Role) } };
        var i = new NavigationViewItem { Content = n.Title, Icon = Ui.Icon(glyph), Tag = n, SelectsOnInvoked = n.Item is not null, IsExpanded = n.Group is { } g ? _m.Prefs.ExpandedGroups.Contains(g) : !closed.Contains(n.Folder?.Id) };
        if (n.ColorHex is { Length: > 0 } c1) i.Icon = new FontIcon { Glyph = glyph, FontSize = n.Place == Sidebar.Favorites ? 16 : 11, Foreground = Ui.Brush(c1) };
        foreach (var c in n.Children) i.MenuItems.Add(Item(c, closed));
        if (n.Command is not null) return i;
        i.ContextFlyout = Menus.Lazy(() => FolderMenu(n));
        if (n.Folder is { Selectable: true } f)
        {
            if (InGroup(n)) DragAccount(i, f.AccountId);
            i.AllowDrop = true;
            i.DragOver += (_, e) =>
            {
                // Un buzón se suelta en cualquier fila de otro: su encabezado es un blanco muy pequeño.
                if (_dragged is not null) { if (n.Place != Sidebar.Favorites && !f.IsLocal()) OverAccount(e, f.AccountId); e.Handled = true; return; }
                var ok = CanDrop(f);
                e.AcceptedOperation = ok ? DataPackageOperation.Move : DataPackageOperation.None;
                if (ok) e.DragUIOverride.Caption = "Mover a " + n.Title;
                e.Handled = true;
            };
            i.Drop += (_, e) => { if (_dragged is not null) { if (n.Place != Sidebar.Favorites && !f.IsLocal()) DropAccount(f.AccountId); } else if (CanDrop(f)) _m.Move(MessageListView.Dragging, f); e.Handled = true; };
        }
        return i;
    }
    /// <summary>Fila de un buzón dentro de «Todas las bandejas» o «Enviados».</summary>
    private static bool InGroup(SidebarNode n) => n.Place.Length > 0 && n.Place != Sidebar.Favorites;
    private bool CanDrop(Folder f) => MessageListView.Dragging.Count > 0 && _m.Messages.Where(x => MessageListView.Dragging.Contains(x.Id)).All(x => (x.AccountId == f.AccountId || x.IsLocal() || f.IsLocal()) && x.FolderId != f.Id);

    private IEnumerable<MenuFlyoutItemBase> FolderMenu(SidebarNode n)
    {
        if (n.Smart is { } s)
        {
            yield return Ui.Item("Editar…", Glyph.Edit, () => EditSmart(s));
            yield return Ui.Item("Eliminar", Glyph.Delete, () => _m.SaveSmartMailboxes([.. _m.SmartMailboxes.Where(b => b.Id != s.Id)]));
            yield break;
        }
        if (InGroup(n) && n.Folder is { } g) foreach (var i in OrderItems(g.AccountId)) yield return i;
        if (n.Item is SidebarItem.InFolder or SidebarItem.Unified) yield return Ui.Item("Marcar todo como leído", Glyph.Read, () => _m.MarkAllRead(n.Item));
        if (n.Folder is { } f)
        {
            if (f.Selectable) yield return Ui.Item(_m.IsFavorite(f) ? "Quitar de favoritos" : "Añadir a favoritos", Glyph.Heart, () => _m.ToggleFavorite(f));
            if (n.Place == Sidebar.Favorites && _m.FavoriteFolders is { Count: > 1 } all)
            {
                yield return Ui.Item("Subir", Glyph.Up, () => _m.MoveFavorite(f, -1), all[0].Id != f.Id);
                yield return Ui.Item("Bajar", Glyph.Down, () => _m.MoveFavorite(f, 1), all[^1].Id != f.Id);
            }
            var local = f.IsLocal();
            if (!(local && f.Role == FolderRole.Trash)) yield return Ui.Item("Subcarpeta nueva…", Glyph.Add, () => NewFolder(f.AccountId, f), f.Delimiter.Length > 0);
            if (f.Role == FolderRole.Other)
            {
                yield return Ui.Item("Cambiar nombre…", Glyph.Edit, async () => { if (await Dialogs.AskAsync(_root, "Cambiar nombre", f.Name, "Nombre", "Cambiar") is { } name && name != f.Name) _m.RenameFolder(f, name); });
                yield return Ui.Item("Eliminar carpeta…", Glyph.Delete, async () => { if (await Dialogs.ConfirmAsync(_root, $"¿Eliminar «{f.Name}»?", local ? "Sus mensajes, y los de sus subcarpetas, pasarán a la papelera local." : "Se borra también del servidor, con todos sus mensajes. No se puede deshacer.", "Eliminar")) _m.DeleteFolder(f); });
            }
            if (f.Role is FolderRole.Trash or FolderRole.Junk) yield return Ui.Item("Vaciar…", Glyph.Delete, async () => { if (await Dialogs.ConfirmAsync(_root, $"¿Vaciar {n.Title.ToLowerInvariant()}?", local ? "Estos mensajes solo están en este equipo: no quedará ninguna copia. No se puede deshacer." : "Los mensajes descargados de esta carpeta se borran para siempre, también en el servidor.", "Vaciar")) _m.EmptyFolder(f); });
            if (local) { yield return Ui.Item("Exportar…", Glyph.Export, () => ExportLocal(f), f.Total > 0 || _m.Folders.Any(x => x.IsLocal() && x.ParentPath == f.Path)); yield break; }
            if (f.Role != FolderRole.Inbox) yield return Ui.Item("Ocultar de la barra", Glyph.View, () => _m.ChangePrefs(p => p.HiddenFolders.Add(Sidebar.HiddenKey(f))));
        }
        yield return Ui.Item("Buzón inteligente nuevo…", Glyph.Smart, () => EditSmart(new()));
    }

    /// <param name="moving">Mensajes que se llevan a la carpeta recién creada; solo en las locales.</param>
    private bool _naming;
    internal async void NewFolder(string account, Folder? parent, IReadOnlyList<long>? moving = null)
    {
        // Un doble clic en «Crear una carpeta…» pondría en cola un segundo cuadro.
        if (_naming) return;
        var local = account == LocalStore.AccountId;
        string? name;
        _naming = true;
        try { name = await Dialogs.AskAsync(_root, parent is not null ? "Subcarpeta de " + parent.Name : local ? "Carpeta local nueva" : "Carpeta nueva", "", "Nombre", "Crear"); }
        finally { _naming = false; }
        if (name is null) return;
        if (local) _m.CreateLocalFolder(name, parent, moving); else _m.CreateFolder(name, account, parent);
    }

    internal async void EditSmart(SmartMailbox box)
    {
        var edit = Json.Clone(box);
        var body = Ui.Column(12, Ui.Input(edit.Name, "Nombre", v => edit.Name = v), new ConditionsEditor(edit.Conditions, edit.MatchAll, v => edit.MatchAll = v));
        if (await Dialogs.ShowAsync(_root, "Buzón inteligente", new ScrollViewer { Content = body, MaxHeight = 420 }, "Guardar", setup: d => d.Resources["ContentDialogMaxWidth"] = 720d) != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(edit.Name)) edit.Name = "Buzón inteligente";
        var list = _m.SmartMailboxes.ToList();
        var i = list.FindIndex(b => b.Id == edit.Id);
        if (i >= 0) list[i] = edit; else list.Add(edit);
        _m.SaveSmartMailboxes(list);
    }

    private void OnNavigate(NavigationView sender, NavigationViewSelectionChangedEventArgs e)
    {
        if (_building) return;
        // Configuración abre su ventana; la carpeta sigue seleccionada.
        if (e.IsSettingsSelected) { DispatcherQueue.TryEnqueue(RebuildSidebar); return; }
        if ((e.SelectedItem as NavigationViewItem)?.Tag is SidebarNode { Item: { } item } n) { _place = n.Place; GoTo(item); }
    }

    private void GoTo(SidebarItem item)
    {
        _m.Select(item);
        var outbox = item is SidebarItem.Outbox;
        _outbox.Visibility = outbox ? Visibility.Visible : Visibility.Collapsed;
        if (outbox != (_split.Visibility == Visibility.Collapsed)) Motion.Enter(outbox ? _outbox : _split, ms: 180);
        _split.Visibility = outbox ? Visibility.Collapsed : Visibility.Visible;
        RebuildSidebar();
    }

    // Lectura

    private FrameworkElement ReaderBar()
    {
        IReadOnlyList<long> Ids() => [.. _m.Selection];
        Button Menu(string glyph, string tip, Func<IEnumerable<MenuFlyoutItemBase>> items) { var b = Ui.IconButton(glyph, tip, () => { }); b.Flyout = Menus.Lazy(items); return b; }
        Button Act(MessageAction a, string keys) => Ui.IconButton(Glyph.For(a), $"{a.Title()} ({keys})", () => _m.Perform(a));
        var bar = Ui.Row(2,
            Ui.IconButton(Glyph.Reply, "Responder (Ctrl+R)", () => _m.Respond(DraftKind.Reply)), Ui.IconButton(Glyph.ReplyAll, "Responder a todos (Ctrl+Mayús+R)", () => _m.Respond(DraftKind.ReplyAll)), Ui.IconButton(Glyph.Forward, "Reenviar (Ctrl+Mayús+F)", () => _m.Respond(DraftKind.Forward)),
            Separator(), Act(MessageAction.Archive, "Ctrl+E"), Act(MessageAction.Delete, "Supr"), Act(MessageAction.Junk, "Ctrl+Mayús+J"),
            Separator(), Menu(Glyph.Move, "Mover a", () => Menus.MoveWithSuggestions(_m, Ids())), Menu(Glyph.Clock, "Posponer", () => _m.Selection.Count == 0 ? [] : Menus.Snooze(_m, Ids(), _root)), Act(MessageAction.Flag, "Ctrl+D"), Act(MessageAction.ToggleRead, "Ctrl+U"), Act(MessageAction.Pin, "Ctrl+Mayús+P"),
            Separator(), Ui.IconButton(Glyph.Print, "Imprimir (Ctrl+P)", () => _ = _reader.PrintAsync()));
        bar.Padding = new(10, 6, 10, 6);
        return bar;
        static Border Separator() => new() { Width = 1, Height = 18, Margin = new(6, 0, 6, 0), Style = Ui.Style("LineaStyle") };
    }

    private void PaintReader()
    {
        if (_m.Prefs.Layout == ReadingLayout.Hidden) return;
        if (_m.Selection.Count > 1) _reader.ShowText($"{_m.Selection.Count} mensajes seleccionados");
        else if (_m.ReaderRoot is { } r) _reader.Show($"{r.AccountId}/{r.ThreadId}", r.Subject, () => _m.Reader, ChangeReader);
        else _reader.ShowText(_m.Accounts.Count == 0 ? "" : "Selecciona un mensaje para leerlo");
    }

    private void ChangeReader(Action<ReaderItem> change, long? id) => _m.ChangeReader(change, id);

    private void ApplyPreferences()
    {
        var p = _m.Prefs;
        _root.RequestedTheme = p.Theme.Element();
        Native.TitleTheme(this, p.Theme);
        Arrange(p);
        _list.ApplyPreferences();
        PaintReader();
    }

    private ReadingLayout? _arranged;
    private void Arrange(Preferences p)
    {
        if (_arranged == p.Layout) return;
        if (_arranged is not null) Motion.Enter(_split, ms: 200);
        _arranged = p.Layout;
        _split.Children.Clear();
        _split.ColumnDefinitions.Clear();
        _split.RowDefinitions.Clear();
        if (p.Layout == ReadingLayout.Hidden) { _split.Children.Add(_list.At(0, 0)); return; }
        var side = p.Layout == ReadingLayout.Right;
        var bar = new Splitter(side);
        if (side)
        {
            var list = new ColumnDefinition { Width = new(p.ListWidth), MinWidth = 260 };
            _split.ColumnDefinitions.Add(list);
            _split.ColumnDefinitions.Add(new() { Width = Ui.Auto });
            _split.ColumnDefinitions.Add(new() { Width = Ui.Star, MinWidth = 320 });
            bar.Dragged += d => list.Width = new(Math.Clamp(list.ActualWidth + d, 260, Math.Max(260, _split.ActualWidth - 330)));
            bar.Finished += () => _m.Remember(x => x.ListWidth = list.ActualWidth);
        }
        else
        {
            var list = new RowDefinition { Height = new(p.ListHeight), MinHeight = 160 };
            _split.RowDefinitions.Add(list);
            _split.RowDefinitions.Add(new() { Height = Ui.Auto });
            _split.RowDefinitions.Add(new() { Height = Ui.Star, MinHeight = 180 });
            bar.Dragged += d => list.Height = new(Math.Clamp(list.ActualHeight + d, 160, Math.Max(160, _split.ActualHeight - 190)));
            bar.Finished += () => _m.Remember(x => x.ListHeight = list.ActualHeight);
        }
        _split.Children.Add(_list.At(0, 0));
        _split.Children.Add(bar.At(side ? 0 : 1, side ? 1 : 0));
        _split.Children.Add(_readerPane.At(side ? 0 : 2, side ? 2 : 0));
    }

    // Teclado

    private void Shortcuts()
    {
        _root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        void Key(VirtualKey k, VirtualKeyModifiers mod, Action a)
        {
            var x = new KeyboardAccelerator { Key = k, Modifiers = mod };
            x.Invoked += (_, e) =>
            {
                // En la búsqueda, Ctrl+Z deshace lo escrito.
                if (k == VirtualKey.Z && FocusManager.GetFocusedElement(_root.XamlRoot) is TextBox) return;
                e.Handled = true; a();
            };
            _root.KeyboardAccelerators.Add(x);
        }
        const VirtualKeyModifiers C = VirtualKeyModifiers.Control, CS = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;
        Key(VirtualKey.F5, VirtualKeyModifiers.None, _m.Refresh);
        _root.CharacterReceived += (_, e) => e.Handled = !e.Handled && !IsTyping && Press(Core.Presentation.Keys.Plain(e.Character.ToString(), Down(VirtualKey.Shift)), e.KeyStatus.WasKeyDown);
        // Supr también vale con el foco fuera de la lista.
        _root.KeyDown += (_, e) => { if (e.Key == VirtualKey.Delete && !IsTyping && _m.Prefs.SingleKeys && !e.KeyStatus.WasKeyDown) { e.Handled = true; _m.Perform(MessageAction.Delete); } };
        foreach (var ((k, shift), action) in Commands) Key(k == "," ? (VirtualKey)188 : Enum.Parse<VirtualKey>(k), shift ? CS : C, action);
    }

    private static bool Down(VirtualKey k) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
    /// <summary>Escribiendo en un campo, son letras.</summary>
    private bool IsTyping => FocusManager.GetFocusedElement(_root.XamlRoot) is TextBox or PasswordBox or RichEditBox or AutoSuggestBox;

    /// <summary>Tecla suelta. Falso si no es de ninguna acción.</summary>
    private bool Press(string? key, bool repeated, bool inPage = false)
    {
        if (key is null || !_m.Prefs.SingleKeys || _m.Prefs.CommandFor(key) is not { } c) return false;
        if (repeated && !c.Repeats()) return true;
        var one = _m.Selection.Count == 1;
        void Do(bool ok, Action a) { if (ok) a(); else Native.Beep(); }
        void Act(MessageAction a) => Do(_m.Selection.Count > 0, () => _m.Perform(a));
        switch (c)
        {
            case KeyCommand.Compose: NewMessage(); break;
            case KeyCommand.Reply: Do(one, () => _m.Respond(DraftKind.Reply)); break;
            case KeyCommand.ReplyAll: Do(one, () => _m.Respond(DraftKind.ReplyAll)); break;
            case KeyCommand.Forward: Do(one, () => _m.Respond(DraftKind.Forward)); break;
            case KeyCommand.Archive: Act(MessageAction.Archive); break;
            case KeyCommand.Junk: Act(MessageAction.Junk); break;
            case KeyCommand.ToggleRead: Act(MessageAction.ToggleRead); break;
            case KeyCommand.Flag: Act(MessageAction.Flag); break;
            case KeyCommand.Pin: Act(MessageAction.Pin); break;
            case KeyCommand.Snooze: Act(MessageAction.Snooze); break;
            case KeyCommand.MoveAgain: { long[] ids = [.. _m.Selection]; var f = _m.LastFolder(ids); Do(f is not null, () => _m.Move(ids, f!)); break; }
            case KeyCommand.Undo: Do(_m.Toast?.CanUndo == true, _m.UndoLast); break;
            case KeyCommand.Next or KeyCommand.Previous: _m.SelectNext(c == KeyCommand.Next ? 1 : -1); if (!inPage) _list.FocusSelected(); break;
            // Después de esta pulsación, para que la letra no acabe en el campo.
            case KeyCommand.Search: DispatcherQueue.TryEnqueue(() => _search.Focus(FocusState.Keyboard)); break;
            case KeyCommand.Refresh: _m.Refresh(); break;
            case KeyCommand.Help: OpenSettings("Teclado"); break;
        }
        return true;
    }

    private Dictionary<(string, bool), Action>? _commands;
    /// <summary>Atajos con Ctrl. También llegan desde la página de lectura, que retiene el teclado cuando tiene el foco.</summary>
    private Dictionary<(string Key, bool Shift), Action> Commands => _commands ??= new()
    {
        [("N", false)] = NewMessage, [("R", false)] = () => _m.Respond(DraftKind.Reply), [("R", true)] = () => _m.Respond(DraftKind.ReplyAll), [("F", true)] = () => _m.Respond(DraftKind.Forward),
        [("E", false)] = () => _m.Perform(MessageAction.Archive), [("D", false)] = () => _m.Perform(MessageAction.Flag), [("U", false)] = () => _m.Perform(MessageAction.ToggleRead), [("P", true)] = () => _m.Perform(MessageAction.Pin), [("J", true)] = () => _m.Perform(MessageAction.Junk),
        [("P", false)] = () => _ = _reader.PrintAsync(), [("F", false)] = () => _search.Focus(FocusState.Keyboard), [("Z", false)] = _m.UndoLast, [(",", false)] = () => OpenSettings(), [("B", true)] = () => OpenAgenda(),
    };

    private void OnPageKey(string key, bool ctrl, bool shift, bool repeated)
    {
        if (key == "F5") _m.Refresh();
        else if (key == "Delete" && !ctrl) { if (!repeated) _m.Perform(MessageAction.Delete); }
        else if (ctrl) { if (Commands.TryGetValue((key.ToUpperInvariant(), shift), out var a)) a(); }
        else Press(Core.Presentation.Keys.Plain(key, shift), repeated, inPage: true);
    }

    // Órdenes públicas

    /// <summary>Con el modelo listo: abre el enlace con el que se inició la app o, sin cuentas, el alta.</summary>
    public void Started(string? url)
    {
        RebuildSidebar();
        if (_m.Accounts.Count == 0) { if (_m.Prefs.WelcomeSeen) AddAccount(); else ShowWelcome(); } else if (url is not null) _m.Compose(url);
    }

    public void ShowError(string text) => DispatcherQueue.TryEnqueue(() => { _error.IsOpen = false; _error.Message = text; _error.IsOpen = true; });
    public void OpenUrl(string url) { Native.BringToFront(this); if (url.Length > 0) _m.Compose(url); }
    public void Reveal(long id) { Native.BringToFront(this); if (_m.Store.Message(id) is { } x) _m.Open(x); }
    public void SearchFor(string text) { GoTo(new SidebarItem.Everything()); _search.Text = text; _m.SetSearch(text); }
    public void NewMessage() { if (!_m.Compose()) AddAccount(); }

    private bool _welcoming;
    /// <summary>Presentación y primera cuenta. Sale sola la primera vez que se arranca sin cuentas.</summary>
    public async void ShowWelcome()
    {
        if (_welcoming) return;
        _welcoming = true;
        Native.BringToFront(this);
        try { await new WelcomeDialog(_m, _root).ShowAsync(); } catch (Exception e) { App.Log(e); ShowError(e.Message); } finally { _welcoming = false; }
    }

    public async void AddAccount()
    {
        if (_welcoming) return; // el asistente ya incluye el alta
        try { await new AddAccountDialog(_m).ShowAsync(_root); } catch (Exception e) { App.Log(e); ShowError(e.Message); }
    }

    private Views.AgendaWindow? _agenda;
    internal void OpenAgenda(string? id = null)
    {
        if (_agenda is null)
        {
            _agenda = new(_m);
            _agenda.Closed += (_, _) => _agenda = null;
        }
        if (id is not null) _agenda.Show(id);
        _agenda.Activate();
        Native.BringToFront(_agenda);
    }

    internal void OpenSettings(string? page = null, MailRule? newRule = null)
    {
        if (newRule is not null) _m.SaveRules([.. _m.Rules, newRule]);
        if (_settings is null)
        {
            _settings = new(_m);
            _settings.Closed += (_, _) => _settings = null;
        }
        _settings.Go(page ?? "General", newRule?.Id);
        Native.BringToFront(_settings);
    }

    private void OpenCompose(Draft d)
    {
        if (_composes.FirstOrDefault(c => c.DraftId == d.Id) is { } open) { Native.BringToFront(open); return; }
        var w = new ComposeWindow(_m, d);
        _composes.Add(w);
        w.Closed += (_, _) => _composes.Remove(w);
        Flight.In(w, w.Ready);
    }

    private void Keep(Window w) { _others.Add(w); w.Closed += (_, _) => _others.Remove(w); w.Activate(); }

    private bool _asking;
    /// <summary>Un envío programado no sale con la app cerrada: se recuerda antes de salir.</summary>
    private async Task<bool> LeaveScheduledAsync()
    {
        var waiting = _m.Outbox.Where(i => i.State == OutboxState.Queued && i.SendAt > DateTimeOffset.Now.AddSeconds(35)).ToList();
        if (waiting.Count == 0 || _m.Prefs.QuietExit) return true;
        if (_asking) return false;
        _asking = true;
        try
        {
            var quiet = Ui.Check("No volver a avisar", false, _ => { });
            var text = Ui.Text($"El próximo es el {Formatting.LongDate(waiting.Min(i => i.SendAt))}. Con Mailto cerrado no saldrá a su hora, sino al volver a abrirlo.", wrap: true);
            var r = await Dialogs.ShowAsync(_root, waiting.Count == 1 ? "Hay un envío programado" : $"Hay {waiting.Count} envíos programados", Ui.Column(12, text, quiet), "Dejar minimizado", "Salir");
            if (r != ContentDialogResult.None && quiet.IsChecked == true) _m.Remember(p => p.QuietExit = true);
            if (r == ContentDialogResult.Primary && AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p) p.Minimize();
            return r == ContentDialogResult.Secondary;
        }
        finally { _asking = false; }
    }

    private async void OnClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs e)
    {
        e.Cancel = true;
        if (_closing || !await LeaveScheduledAsync() || _closing) return;
        _closing = true;
        try
        {
            var saves = new List<Task> { _m.StopActivityAsync() };
            foreach (var c in _composes.ToList()) saves.Add(await c.SaveAndCloseAsync());
            foreach (var w in _others.ToList()) w.Close();
            _settings?.Close();
            // Se oculta ya; los envíos a punto de salir terminan en segundo plano.
            AppWindow.Hide();
            await App.ShutdownAsync(saves);
        }
        catch (Exception x) { App.Log(x); Application.Current.Exit(); }
    }
}
