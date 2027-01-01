using System.Collections.ObjectModel;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Mailto.App.Views;

/// <summary>Fila de la lista: un mensaje o el título de un grupo.</summary>
internal sealed partial class ListRow
{
    public required string Key { get; init; }
    public string Title { get; set; } = "";
    public MessageSummary? Message { get; set; }
}

internal sealed partial class MessageListView : Grid
{
    /// <summary>Mensajes que se están arrastrando hacia la barra lateral.</summary>
    public static IReadOnlyList<long> Dragging { get; private set; } = [];

    private readonly AppModel _m;
    private readonly ObservableCollection<object> _rows = [];
    private readonly ListView _list;
    private readonly TextBlock _title = Ui.Text("", 18, bold: true), _subtitle = Ui.Text("", 12, dim: true);
    private readonly StackPanel _filters = new() { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new(12, 0, 12, 8) };
    private readonly ScrollViewer _filterScroll;
    private readonly Grid _searchBar, _columns = new() { ColumnSpacing = 8, Padding = new(16, 0, 16, 4) };
    private readonly TextBlock _found = Ui.Text("", 12, dim: true);
    private readonly HyperlinkButton _server;
    private readonly ProgressRing _serverBusy = new() { Width = 16, Height = 16, IsActive = false };
    private readonly ContentControl _empty = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new(20), IsTabStop = false };
    private readonly HyperlinkButton _older;
    private readonly ProgressRing _olderBusy = new() { Width = 18, Height = 18, IsActive = false };
    private readonly Button _compose = Ui.IconButton(Glyph.Edit, "Nuevo mensaje (Ctrl+N)", () => App.Main.NewMessage());
    private readonly ReceiveButton _receive;
    private bool _syncing;
    private int _lastIndex = -1;
    private bool _switched, _moving;
    private string? _emptyKind;

    public MessageListView(AppModel m)
    {
        _m = m;
        var view = new DropDownButton { Content = Ui.Row(6, Ui.Icon(Glyph.Sort, 14), Ui.Text("Vista")), Flyout = Menus.Lazy(() => Menus.View(m)) }.Tip("Orden, grupos y aspecto de la lista");
        _receive = new(m, wide: false);
        var head = Ui.Columns(8, (Ui.Star, Ui.Column(0, _title, _subtitle)), (Ui.Auto, _receive), (Ui.Auto, _compose), (Ui.Auto, view));
        head.Padding = new(16, 10, 12, 8);

        _filterScroll = new() { HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _filters };
        _server = Ui.Link("Buscar también en el servidor", m.SearchOnServer);
        _searchBar = Ui.Columns(8, (Ui.Star, _found), (Ui.Auto, _serverBusy), (Ui.Auto, _server));
        _searchBar.Padding = new(16, 0, 12, 6);

        _older = Ui.Link("Cargar mensajes anteriores", m.LoadOlder);
        var footer = new Grid { HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 8, 0, 16), Children = { _older, _olderBusy } };

        _list = new ListView
        {
            ItemsSource = _rows, SelectionMode = ListViewSelectionMode.Extended, CanDragItems = true, Footer = footer, ItemTemplate = Application.Current.Resources["FilaPlantilla"] as DataTemplate,
            ItemContainerTransitions = [], Padding = new(4, 0, 4, 0),
        };
        AutomationProperties.SetName(_list, "Mensajes");
        _list.ContainerContentChanging += Fill;
        _list.SelectionChanged += OnSelection;
        _list.DoubleTapped += (_, e) => { if (RowAt(e.OriginalSource) is { Message: { } x }) m.Open(x); };
        _list.ContextRequested += OnContext;
        _list.PreviewKeyDown += OnKey; // ListView se queda con Intro y no avisa en KeyDown
        _list.DragItemsStarting += (_, e) =>
        {
            Dragging = e.Items.OfType<ListRow>().Select(r => r.Message?.Id).OfType<long>().ToList();
            e.Cancel = Dragging.Count == 0;
            e.Data.SetData("mailto/mensajes", "1");
            e.Data.RequestedOperation = DataPackageOperation.Move;
        };
        _list.DragItemsCompleted += (_, _) => Dragging = [];

        Children.Add(Ui.Rows((Ui.Auto, head), (Ui.Auto, _filterScroll), (Ui.Auto, _searchBar), (Ui.Auto, _columns), (Ui.Star, _list)));
        Children.Add(_empty);
        ShowCompose(false);
        ApplyPreferences();
    }

    public void ShowCompose(bool on) => _receive.Visibility = _compose.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

    public void ApplyPreferences()
    {
        var p = _m.Prefs;
        _filterScroll.Visibility = p.ShowFilterBar && p.Filters.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var table = p.ListStyle == ListStyleKind.Table;
        _columns.Visibility = table ? Visibility.Visible : Visibility.Collapsed;
        if (table) BuildColumns();
        // La forma de cada fila depende de las preferencias: se vuelven a crear todas.
        var item = new Style(typeof(ListViewItem)) { BasedOn = Ui.Style("DefaultListViewItemStyle") };
        item.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        item.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 0, 12, 0)));
        item.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 24d));
        _list.ItemContainerStyle = item;
        _rows.Clear();
        Refresh();
    }

    private void BuildColumns()
    {
        _columns.Children.Clear();
        _columns.ColumnDefinitions.Clear();
        var s = _m.Sort;
        foreach (var c in _m.Prefs.Columns)
        {
            _columns.ColumnDefinitions.Add(new() { Width = TableRow.WidthOf(c) });
            var key = c == ListColumn.Sender && _m.IsOutgoing ? SortKey.Recipient : c.Key();
            UIElement label = c is ListColumn.Flag or ListColumn.Attachment ? Ui.Icon(c == ListColumn.Flag ? Glyph.Flag : Glyph.Attach, 12) : Ui.Text(key == SortKey.Recipient ? key.Title() : c.Title(), 12, dim: true);
            var b = new Button { Content = Ui.Row(4, label, s.Key == key ? Ui.Icon(s.Ascending ? Glyph.Up : Glyph.Down, 9) : null), Style = Ui.Style("SubtleButtonStyle"), Padding = new(2), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left }.Tip("Ordenar por " + key.Title().ToLowerInvariant());
            b.Click += (_, _) => { _m.SortBy(key); BuildColumns(); };
            _columns.Children.Add(b.At(0, _columns.ColumnDefinitions.Count - 1));
        }
    }

    // Datos

    public void Refresh()
    {
        _title.Text = _m.Search.Length > 0 ? "Buscar en " + _m.Title : _m.Title;
        _subtitle.Text = _m.Subtitle;
        BuildFilters();
        _searchBar.Visibility = _m.Search.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _found.Text = _m.Messages.Count == 1 ? "1 resultado en este equipo" : $"{_m.Messages.Count} resultados en este equipo";
        _server.Visibility = _m.IsLocalSelected ? Visibility.Collapsed : Visibility.Visible;
        _server.IsEnabled = !_m.IsSearchingServer && !_m.IsDemo;
        _serverBusy.IsActive = _m.IsSearchingServer;
        _older.Visibility = _m.CanLoadOlder && _m.Filters.Count == 0 && _m.Messages.Count > 0 && !_m.IsLoadingMore ? Visibility.Visible : Visibility.Collapsed;
        _olderBusy.IsActive = _m.IsLoadingMore;
        ShowEmpty();
        // Los mensajes de la otra carpeta llegan enseguida: hasta entonces se deja lo que había, sin enseñar una lista vacía.
        if (_m.IsSwitching) { _switched = true; return; }

        var next = new List<ListRow>();
        foreach (var g in _m.Groups(DateTime.Now))
        {
            if (g.Title.Length > 0) next.Add(new() { Key = "g:" + g.Key, Title = g.Title });
            next.AddRange(g.Messages.Select(x => new ListRow { Key = "m:" + x.Id, Message = x }));
        }
        _syncing = true;
        Animate(next);
        Sync(next);
        SyncSelection();
        _syncing = false;
        if (_switched) { _switched = false; Motion.Enter(_list, dy: 8, ms: 200); }
    }

    /// <summary>Las filas se mueven solo en cambios pequeños, como archivar o recibir un mensaje. En los grandes sería ruido.</summary>
    private void Animate(List<ListRow> next)
    {
        var wanted = next.Select(r => r.Key).ToHashSet();
        var same = _rows.Count(r => wanted.Contains(((ListRow)r).Key));
        var move = !_switched && !Motion.Reduced && _rows.Count > 0 && next.Count > 0 && (_rows.Count - same) + (next.Count - same) <= 40;
        if (move == _moving) return;
        _moving = move;
        _list.ItemContainerTransitions = move ? Motion.Rows : [];
    }

    private void ShowEmpty()
    {
        if (_m.Messages.Count > 0 || _m.IsSwitching) { _empty.Content = null; _emptyKind = null; return; }
        var loading = _m.IsLoadingMore || (_m.SyncText is { } t && t.EndsWith('…'));
        var kind = _m.Accounts.Count == 0 ? "cuenta" : loading ? "carga" : _m.Search.Length > 0 ? "búsqueda" : _m.Filters.Count > 0 ? "filtro" : _m.IsLocalSelected ? "local" : "vacía";
        if (kind == _emptyKind) return;
        _emptyKind = kind;
        var content = Empty(loading);
        _empty.Content = content;
        Motion.Enter(content, dy: 8);
    }

    /// <summary>Aplica solo las diferencias, para no perder la posición ni la selección al llegar correo.</summary>
    private void Sync(List<ListRow> next)
    {
        var wanted = next.Select(r => r.Key).ToHashSet();
        for (var i = _rows.Count - 1; i >= 0; i--) if (!wanted.Contains(((ListRow)_rows[i]).Key)) _rows.RemoveAt(i);
        var have = _rows.Select(r => ((ListRow)r).Key).ToHashSet();
        for (var i = 0; i < next.Count; i++)
        {
            var n = next[i];
            if (i < _rows.Count && ((ListRow)_rows[i]).Key == n.Key)
            {
                var old = (ListRow)_rows[i];
                if (old.Title == n.Title && Same(old.Message, n.Message)) continue;
                old.Title = n.Title; old.Message = n.Message;
                if (_list.ContainerFromIndex(i) is ListViewItem c) Paint(c, old);
                continue;
            }
            if (have.Contains(n.Key))
                for (var j = i + 1; j < _rows.Count; j++) if (((ListRow)_rows[j]).Key == n.Key) { _rows.RemoveAt(j); break; }
            _rows.Insert(i, n);
        }
    }

    /// <summary>Los <c>record</c> comparan las listas por referencia; aquí basta con lo que se ve.</summary>
    private static bool Same(MessageSummary? a, MessageSummary? b) => ReferenceEquals(a, b) || (a is not null && b is not null && a.Flags == b.Flags && a.Snippet == b.Snippet && a.IsPinned == b.IsPinned
        && a.ThreadCount == b.ThreadCount && a.ThreadUnread == b.ThreadUnread && a.HasAttachments == b.HasAttachments && a.SnoozedUntil == b.SnoozedUntil && a.Subject == b.Subject && a.Date == b.Date);

    private void SyncSelection()
    {
        var now = _list.SelectedItems.OfType<ListRow>().Select(r => r.Message?.Id).OfType<long>().ToHashSet();
        if (now.SetEquals(_m.Selection)) return;
        _list.SelectedItems.Clear();
        foreach (var r in _rows.OfType<ListRow>()) if (r.Message is { } x && _m.Selection.Contains(x.Id)) { _list.SelectedItems.Add(r); if (_m.Selection.Count == 1) _list.ScrollIntoView(r); }
    }

    /// <summary>El modelo cambió la selección (por ejemplo, al archivar y pasar al siguiente).</summary>
    public void SelectionChangedInModel()
    {
        _subtitle.Text = _m.Subtitle;
        if (_syncing) return;
        _syncing = true;
        SyncSelection();
        _syncing = false;
    }

    /// <summary>Tras cambiar de mensaje con una tecla suelta, las flechas siguen desde él.</summary>
    public void FocusSelected() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (_list.SelectedItem is { } i) (_list.ContainerFromItem(i) as ListViewItem)?.Focus(FocusState.Programmatic); });

    private FrameworkElement Empty(bool loading)
    {
        if (_m.Accounts.Count == 0)
        {
            var add = Ui.Button("Añadir cuenta…", () => App.Main.AddAccount(), accent: true);
            add.HorizontalAlignment = HorizontalAlignment.Center;
            var welcome = Ui.Text("Gmail, Outlook, iCloud, Yahoo o el correo de tu empresa.", dim: true, wrap: true);
            welcome.TextAlignment = TextAlignment.Center;
            return Ui.Column(12, Centered(Ui.Text("Añade tu primera cuenta", 20, bold: true)), welcome, add);
        }
        if (loading) return Ui.Column(10, new ProgressRing { IsActive = true }, Ui.Text("Descargando correo…", dim: true));
        var (glyph, text) = _m.Search.Length > 0 ? (Glyph.Search, "Sin resultados") : _m.Filters.Count > 0 ? (Glyph.Filter, "Nada con este filtro") : _m.IsLocalSelected ? (Glyph.Computer, "Arrastra aquí los mensajes que quieras guardar en este equipo") : (Glyph.Mail, "No hay mensajes aquí");
        return Ui.Column(10, Ui.Icon(glyph, 32), Centered(Ui.Text(text, dim: true)));
    }
    private static TextBlock Centered(TextBlock t) { t.HorizontalAlignment = HorizontalAlignment.Center; return t; }

    private string _filterShape = "";
    private void BuildFilters()
    {
        var shape = string.Join(",", _m.Prefs.Filters);
        if (shape != _filterShape)
        {
            _filterShape = shape;
            _filters.Children.Clear();
            foreach (var f in _m.Prefs.Filters)
            {
                var b = new ToggleButton { Content = Ui.Row(6, Ui.Icon(Glyph.For(f), 12), new TextBlock { Text = f.Title(), FontSize = 12 }), Padding = new(10, 3, 10, 4), CornerRadius = new(12), Tag = f };
                AutomationProperties.SetName(b, f.Title());
                b.Click += (_, _) => _m.Toggle(f);
                _filters.Children.Add(b);
            }
        }
        foreach (var b in _filters.Children.OfType<ToggleButton>()) b.IsChecked = _m.Filters.Contains((QuickFilter)b.Tag);
    }

    // Filas

    private void Fill(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (e.InRecycleQueue || e.Item is not ListRow r) return;
        Paint((ListViewItem)e.ItemContainer, r);
        e.Handled = true;
        if (e.ItemIndex >= _rows.Count - 4) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, _m.ReachedBottom);
    }

    private void Paint(ListViewItem c, ListRow r)
    {
        if (c.ContentTemplateRoot is not ContentControl host) return;
        c.IsHitTestVisible = r.Message is not null;
        c.CanDrag = r.Message is not null;
        if (r.Message is not { } m)
        {
            var t = Ui.Text(r.Title, 12, dim: true, bold: true);
            t.Margin = new(0, 12, 0, 4);
            AutomationProperties.SetHeadingLevel(t, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
            host.Content = t;
            AutomationProperties.SetName(c, r.Title);
            return;
        }
        AutomationProperties.SetName(c, $"{(m.IsUnread || m.ThreadUnread > 0 ? "No leído. " : "")}{m.From.Display}. {m.Subject}. {Formatting.ListDate(m.Date, DateTime.Now, false)}{(m.HasAttachments ? ". Con adjuntos" : "")}{(m.IsFlagged ? ". Destacado" : "")}");
        // Los contenedores se reciclan: si ya tiene una fila del mismo tipo, basta con cambiar los textos.
        if (_m.Prefs.ListStyle == ListStyleKind.Table) { if (host.Content is not TableRow t) host.Content = t = new TableRow(_m); t.Update(m); }
        else { if (host.Content is not CardRow t) host.Content = t = new CardRow(_m); t.Update(m); }
    }

    private ListRow? RowAt(object source)
    {
        for (var e = source as DependencyObject; e is not null; e = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(e))
            if (e is ListViewItem c) return _list.ItemFromContainer(c) as ListRow;
        return null;
    }

    // Entrada

    private void OnSelection(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (_list.SelectedItems.Count == 1 && _list.SelectedItem is ListRow { Message: null })
        {
            // Las flechas pasan por encima de los títulos de grupo, en el sentido en que se iba.
            var i = _list.SelectedIndex;
            var to = i < _lastIndex && i > 0 ? i - 1 : i + 1;
            if (to < _rows.Count) DispatcherQueue.TryEnqueue(() => { _list.SelectedIndex = to; (_list.ContainerFromIndex(to) as ListViewItem)?.Focus(FocusState.Keyboard); });
            return;
        }
        _lastIndex = _list.SelectedIndex;
        _syncing = true;
        _m.SetSelection(_list.SelectedItems.OfType<ListRow>().Select(r => r.Message?.Id).OfType<long>());
        _syncing = false;
    }

    private void OnContext(UIElement sender, ContextRequestedEventArgs e)
    {
        if (RowAt(e.OriginalSource) is not { Message: { } m } row) return;
        if (!_m.Selection.Contains(m.Id)) _list.SelectedItem = row;
        var menu = Menus.Message(_m, _m.Selection.Contains(m.Id) ? [.. _m.Selection] : [m.Id], this);
        if (e.TryGetPosition(_list, out var p)) menu.ShowAt(_list, p); else menu.ShowAt(_list.ContainerFromItem(row) as FrameworkElement ?? _list);
        e.Handled = true;
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            // Mantenerla pulsada no va vaciando la bandeja.
            case VirtualKey.Delete: if (!e.KeyStatus.WasKeyDown) _m.Perform(MessageAction.Delete); break;
            case VirtualKey.Enter when !e.KeyStatus.WasKeyDown && _m.SelectedMessages.FirstOrDefault() is { } x: _m.Open(x); break;
            case VirtualKey.Insert: _m.Perform(MessageAction.Flag); break;
            default: return;
        }
        e.Handled = true;
    }
}

/// <summary>Botones que aparecen al pasar el ratón por una fila.</summary>
internal sealed partial class HoverActions : Grid
{
    public HoverActions(AppModel m, Func<long> id)
    {
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Center;
        Visibility = Visibility.Collapsed;
        var row = Ui.Row(0);
        foreach (var a in m.Prefs.HoverActions.Where(a => a != MessageAction.None))
        {
            var b = Ui.IconButton(Glyph.For(a), a.Title(), () => m.Perform(a, [id()]), 13);
            b.IsTabStop = false;
            row.Children.Add(b);
        }
        Children.Add(new Border { Style = Ui.Style("FlotanteStyle"), Child = row });
    }
}

internal sealed partial class CardRow : Grid
{
    private readonly AppModel _m;
    private MessageSummary _x = new();
    private readonly TextBlock _first, _second, _snippet, _date, _count, _initials = new() { FontSize = 12, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _unread, _avatar, _account, _countBox;
    private readonly FontIcon _pin, _clip, _flag, _answered, _clock;

    public CardRow(AppModel m)
    {
        _m = m;
        var p = m.Prefs;
        var size = p.ListFontSize;
        double v = p.Density switch { Density.Compact => 4, Density.Normal => 8, _ => 13 };
        Padding = new(0, v, 0, v);
        ColumnSpacing = 10;
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _unread = new() { Width = 8, Height = 8, CornerRadius = new(4), VerticalAlignment = VerticalAlignment.Top, Margin = new(0, size * 0.4, 0, 0), Background = Application.Current.Resources["AccentFillColorDefaultBrush"] as Microsoft.UI.Xaml.Media.Brush };
        _avatar = new() { Width = 34, Height = 34, CornerRadius = new(17), VerticalAlignment = VerticalAlignment.Top, Child = _initials, Visibility = p.ShowAvatars && p.Density != Density.Compact ? Visibility.Visible : Visibility.Collapsed };
        _first = Ui.Text("", size); _second = Ui.Text("", size); _date = Ui.Text("", size - 2, dim: true);
        _snippet = Ui.Text("", size - 1, dim: true, wrap: true);
        _snippet.MaxLines = Math.Max(1, p.PreviewLines);
        _snippet.TextTrimming = TextTrimming.CharacterEllipsis;
        _snippet.Visibility = p.PreviewLines > 0 ? Visibility.Visible : Visibility.Collapsed;
        _count = Ui.Text("", size - 3);
        _countBox = new() { Child = _count, Style = Ui.Style("TarjetaStyle"), Padding = new(5, 0, 5, 1), CornerRadius = new(7) };
        (_pin, _clip, _flag, _answered, _clock) = (Ui.Icon(Glyph.Pin, 11), Ui.Icon(Glyph.Attach, 11), Ui.Icon("\uEB4B", 11), Ui.Icon(Glyph.Reply, 11), Ui.Icon(Glyph.Clock, 11));
        _flag.Foreground = Ui.Brush("#D8701A");
        _account = new() { Width = 3, CornerRadius = new(1.5), Visibility = p.ShowAccountColor && m.Accounts.Count > 1 ? Visibility.Visible : Visibility.Collapsed };
        var line1 = Ui.Columns(6, (Ui.Star, _first), (Ui.Auto, _countBox), (Ui.Auto, _answered), (Ui.Auto, _clock), (Ui.Auto, _pin), (Ui.Auto, _clip), (Ui.Auto, _flag), (Ui.Auto, _date));
        var text = Ui.Column(p.Density == Density.Compact ? 0 : 2, line1, _second, _snippet);
        var hover = new HoverActions(m, () => _x.Id);
        var all = Ui.Columns(10, (Ui.Auto, _unread), (Ui.Auto, _account), (Ui.Auto, _avatar), (Ui.Star, text));
        Children.Add(m.Prefs.SwipeLeft == MessageAction.None && m.Prefs.SwipeRight == MessageAction.None ? all : Swipe(all));
        Children.Add(hover);
        PointerEntered += (_, e) => { if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse && m.Prefs.HoverActions.Count > 0) { hover.Visibility = Visibility.Visible; Motion.Enter(hover, dx: 8, ms: 130); } };
        PointerExited += (_, _) => hover.Visibility = Visibility.Collapsed;
    }

    /// <summary>Gestos para pantallas táctiles.</summary>
    private SwipeControl Swipe(UIElement content)
    {
        SwipeItems? Side(MessageAction a)
        {
            if (a == MessageAction.None) return null;
            var i = new SwipeItem { Text = a.Title(), IconSource = new FontIconSource { Glyph = Glyph.For(a) }, BehaviorOnInvoked = SwipeBehaviorOnInvoked.Close };
            i.Invoked += (_, _) => _m.Perform(a, [_x.Id]);
            var items = new SwipeItems { Mode = SwipeMode.Execute };
            items.Add(i);
            return items;
        }
        var s = new SwipeControl { Content = content, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        if (Side(_m.Prefs.SwipeRight) is { } r) s.LeftItems = r;
        if (Side(_m.Prefs.SwipeLeft) is { } l) s.RightItems = l;
        return s;
    }

    public void Update(MessageSummary x)
    {
        // Las filas se reciclan: solo es un cambio de estado si sigue siendo el mismo mensaje.
        var same = _x.Id == x.Id && x.Id != 0;
        var (starred, pinned) = (same && x.IsFlagged && !_x.IsFlagged, same && x.IsPinned && !_x.IsPinned);
        _unread.OpacityTransition = same && !Motion.Reduced ? new() { Duration = TimeSpan.FromMilliseconds(180) } : null;
        _x = x;
        var p = _m.Prefs;
        var unread = x.IsUnread || x.ThreadUnread > 0;
        var who = _m.IsOutgoing && x.To.Count > 0 ? "Para " + string.Join(", ", x.To.Select(a => a.Display)) : x.From.Display;
        var subject = x.Subject.Length == 0 ? "(sin asunto)" : x.Subject;
        (_first.Text, _second.Text) = p.SubjectFirst ? (subject, who) : (who, subject);
        _first.FontWeight = _second.FontWeight = unread ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        _snippet.Text = x.Snippet;
        _date.Text = Formatting.ListDate(x.Date, DateTime.Now, p.FullDates) + (p.ShowSize ? " · " + Formatting.Size(x.Size) : "");
        _count.Text = x.ThreadCount.ToString();
        static Visibility V(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        _countBox.Visibility = V(x.ThreadCount > 1);
        // Opacidad y no visibilidad: así los textos quedan alineados en todas las filas.
        _unread.Opacity = unread ? 1 : 0;
        _pin.Visibility = V(x.IsPinned); _clip.Visibility = V(x.HasAttachments); _flag.Visibility = V(x.IsFlagged); _clock.Visibility = V(x.SnoozedUntil is not null);
        if (starred) Motion.Pop(_flag);
        if (pinned) Motion.Pop(_pin);
        _answered.Visibility = V(x.Flags.HasFlag(MessageFlags.Answered) || x.Flags.HasFlag(MessageFlags.Forwarded));
        _answered.Glyph = x.Flags.HasFlag(MessageFlags.Answered) ? Glyph.Reply : Glyph.Forward;
        var face = _m.IsOutgoing && x.To.Count > 0 ? x.To[0] : x.From;
        _initials.Text = Formatting.Initials(face);
        _avatar.Background = Ui.Brush(Formatting.AvatarColor(face));
        _account.Background = Ui.Brush(_m.Account(x.AccountId)?.ColorHex ?? "#8A8A8A");
    }
}

internal sealed partial class TableRow : Grid
{
    private readonly AppModel _m;
    private readonly Dictionary<ListColumn, FrameworkElement> _cells = [];

    public static GridLength WidthOf(ListColumn c) => c switch
    {
        ListColumn.Flag or ListColumn.Attachment => new(26), ListColumn.Sender => new(1, GridUnitType.Star), ListColumn.Subject => new(2.2, GridUnitType.Star), ListColumn.Date => new(104), ListColumn.Size => new(66), _ => new(110),
    };

    public TableRow(AppModel m)
    {
        _m = m;
        double v = m.Prefs.Density switch { Density.Compact => 2, Density.Normal => 5, _ => 9 };
        Padding = new(0, v, 0, v);
        ColumnSpacing = 8;
        foreach (var c in m.Prefs.Columns)
        {
            ColumnDefinitions.Add(new() { Width = WidthOf(c) });
            FrameworkElement cell = c switch { ListColumn.Flag => Ui.Icon("\uEB4B", 12), ListColumn.Attachment => Ui.Icon(Glyph.Attach, 12), _ => Ui.Text("", m.Prefs.ListFontSize - 1, dim: c is not (ListColumn.Sender or ListColumn.Subject)) };
            if (c == ListColumn.Flag) ((FontIcon)cell).Foreground = Ui.Brush("#D8701A");
            _cells[c] = cell;
            Children.Add(cell.At(0, ColumnDefinitions.Count - 1));
        }
    }

    public void Update(MessageSummary x)
    {
        var unread = x.IsUnread || x.ThreadUnread > 0;
        foreach (var (c, cell) in _cells)
        {
            if (cell is not TextBlock t) { cell.Opacity = (c == ListColumn.Flag ? x.IsFlagged : x.HasAttachments) ? 1 : 0; continue; }
            t.Text = c switch
            {
                ListColumn.Sender => _m.IsOutgoing && x.To.Count > 0 ? string.Join(", ", x.To.Select(a => a.Display)) : x.From.Display,
                ListColumn.Subject => (x.Subject.Length == 0 ? "(sin asunto)" : x.Subject) + (x.ThreadCount > 1 ? $"  ({x.ThreadCount})" : ""),
                ListColumn.Date => Formatting.ListDate(x.Date, DateTime.Now, _m.Prefs.FullDates), ListColumn.Size => Formatting.Size(x.Size), _ => _m.OwnerName(x.AccountId),
            };
            t.FontWeight = unread ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }
    }
}
