using System.Collections.ObjectModel;
using System.Text;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Mailto.App.Views;

internal sealed partial class AgendaWindow : Window
{
    private readonly AppModel _m;
    private readonly ObservableCollection<ContactCard> _rows = [];
    private readonly ListView _list;
    private readonly TextBox _search = new() { PlaceholderText = "Buscar", Margin = new(12, 0, 12, 8) };
    private readonly ScrollViewer _detail = new() { Padding = new(24, 4, 24, 24) };
    private readonly StackPanel _empty;
    private readonly InfoBar _info = new() { IsClosable = true, Margin = new(12, 0, 12, 8) };
    private readonly Grid _root;
    private readonly Button _write, _delete;
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private ContactCard? _editing;
    private bool _dirty, _refilling;

    public AgendaWindow(AppModel m)
    {
        _m = m;
        Title = "Agenda";
        AppWindow.SetIcon(Native.IconPath);
        Native.Size(this, 900, 640, 640, 420);
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();

        _list = new() { ItemsSource = _rows, SelectionMode = ListViewSelectionMode.Extended, ItemTemplate = Application.Current.Resources["FilaPlantilla"] as DataTemplate, ItemContainerTransitions = [], Padding = new(4, 0, 4, 8) };
        AutomationProperties.SetName(_list, "Contactos");
        AutomationProperties.SetName(_search, "Buscar en la agenda");
        _list.ContainerContentChanging += (_, e) => { if (!e.InRecycleQueue && e.Item is ContactCard c) { Paint((ListViewItem)e.ItemContainer, c); e.Handled = true; } };
        _list.SelectionChanged += (_, _) => { if (!_refilling) Selected(); };
        _list.DoubleTapped += (_, _) => Write();
        _list.KeyDown += (_, e) => { if (e.Key == VirtualKey.Delete) { e.Handled = true; Delete(); } };
        _list.ContextRequested += (_, e) =>
        {
            // El botón derecho actúa sobre la ficha que hay debajo, aunque no estuviera seleccionada.
            if ((e.OriginalSource as FrameworkElement) is { } s && Row(s) is { } c && !_list.SelectedItems.Contains(c)) _list.SelectedItem = c;
            if (_list.SelectedItems.Count == 0) return;
            var f = new MenuFlyout();
            f.AddRange([Ui.Item("Escribir", Glyph.Edit, Write, _write!.IsEnabled), new MenuFlyoutSeparator(), .. Export(Chosen), new MenuFlyoutSeparator(), Ui.Item("Eliminar…", Glyph.Delete, Delete)]);
            if (e.TryGetPosition(_list, out var at)) f.ShowAt(_list, at); else f.ShowAt(_list.ContainerFromItem(_list.SelectedItem) as FrameworkElement ?? _list);
            e.Handled = true;
        };
        _search.TextChanged += (_, _) => Refill();

        var add = Labeled(Glyph.AddPerson, "Contacto nuevo", New);
        _write = Labeled(Glyph.Edit, "Escribir", Write);
        _delete = Labeled(Glyph.Delete, "Eliminar", Delete);
        var share = new DropDownButton { Content = Ui.Row(8, Ui.Icon(Glyph.Transfer, 14), new TextBlock { Text = "Importar y exportar" }), Flyout = Menus.Lazy(() =>
        [
            Ui.Item("Importar vCard o CSV…", Glyph.Import, Import), new MenuFlyoutSeparator(),
            .. Chosen.Count > 1 ? [Ui.Sub($"Exportar los {Chosen.Count} seleccionados", null, Export(Chosen)), Ui.Sub("Exportar toda la agenda", null, Export(_m.Agenda))] : Export(_m.Agenda),
        ]) }.Tip("Importar y exportar");
        var bar = Ui.Row(8, add, _write, _delete, share);
        bar.Margin = new(12, 12, 12, 12);

        _empty = Ui.Column(12, Ui.Text("La agenda está vacía", 16, bold: true), Ui.Text("Importa tus contactos o suelta aquí un archivo vCard o CSV.", dim: true, wrap: true), Ui.Button("Importar…", Import, accent: true));
        _empty.Margin = new(20, 24, 20, 0);
        _empty.VerticalAlignment = VerticalAlignment.Top;
        var left = Ui.Rows((Ui.Auto, _search), (Ui.Star, new Grid { Children = { _list, _empty } }));
        var line = new Border { Style = Ui.Style("LineaStyle"), Width = 1 };
        _root = Ui.Rows((Ui.Auto, bar), (Ui.Auto, _info), (Ui.Star, Ui.Columns(0, (new(290), left), (Ui.Auto, line), (Ui.Star, _detail))));
        _root.AllowDrop = true;
        _root.DragOver += (_, e) => { if (e.DataView.Contains(StandardDataFormats.StorageItems)) { e.AcceptedOperation = DataPackageOperation.Copy; e.DragUIOverride.Caption = "Importar"; } };
        _root.Drop += async (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var hold = e.GetDeferral();
            try { await LoadAsync((await e.DataView.GetStorageItemsAsync()).Select(i => i.Path)); } catch (Exception x) { Say(x.Message, InfoBarSeverity.Error); } finally { hold.Complete(); }
        };
        Content = _root;
        void Shortcut(VirtualKey k, Action a) { var s = new KeyboardAccelerator { Key = k, Modifiers = VirtualKeyModifiers.Control }; s.Invoked += (_, e) => { e.Handled = true; a(); }; _root.KeyboardAccelerators.Add(s); }
        Shortcut(VirtualKey.N, New);
        Shortcut(VirtualKey.F, () => _search.Focus(FocusState.Keyboard));

        void Theme() { _root.RequestedTheme = m.Prefs.Theme.Element(); Native.TitleTheme(this, m.Prefs.Theme); }
        Theme();
        m.PrefsChanged += Theme;
        _save.Tick += (_, _) => Flush();
        Closed += (_, _) => { m.PrefsChanged -= Theme; Flush(); };
        Refill();
        Selected();
    }

    private List<ContactCard> Chosen => [.. _list.SelectedItems.OfType<ContactCard>()];

    private static Button Labeled(string glyph, string text, Action click)
    {
        var b = Ui.Button(text, click);
        b.Content = Ui.Row(8, Ui.Icon(glyph, 14), new TextBlock { Text = text });
        AutomationProperties.SetName(b, text);
        return b;
    }

    private static ContactCard? Row(FrameworkElement e)
    {
        for (DependencyObject? d = e; d is not null; d = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(d)) if (d is ListViewItem i) return i.Content as ContactCard;
        return null;
    }

    private static FrameworkElement Face(ContactCard c, double size)
    {
        var a = c.Addresses.FirstOrDefault() ?? new MailAddress(c.Title, c.Title);
        return new Border { Width = size, Height = size, CornerRadius = new(size / 2), Background = Ui.Brush(Formatting.AvatarColor(a)), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = c.IsEmpty ? "" : Formatting.Initials(a), FontSize = size * .38, Foreground = Ui.Brush("#FFFFFF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
    }

    private static void Paint(ListViewItem i, ContactCard c)
    {
        var name = c.IsEmpty ? "Contacto nuevo" : c.Title;
        var detail = new[] { c.Company, c.Emails.FirstOrDefault() ?? "", c.Phones.FirstOrDefault() ?? "" }.FirstOrDefault(s => s.Length > 0 && s != c.Title);
        var text = Ui.Column(0, Ui.Text(name), detail is null ? null : Ui.Text(detail, 12, dim: true));
        text.VerticalAlignment = VerticalAlignment.Center;
        var row = Ui.Columns(10, (Ui.Auto, Face(c, 30)), (Ui.Star, text));
        row.Padding = new(0, 6, 0, 6);
        if (i.ContentTemplateRoot is ContentControl host) host.Content = row;
        AutomationProperties.SetName(i, detail is null ? name : name + ", " + detail);
    }

    /// <summary>Vuelve a llenar la lista conservando la selección.</summary>
    private void Refill(string? select = null)
    {
        var keep = select is null ? Chosen.Select(c => c.Id).ToHashSet() : [select];
        _refilling = true;
        _rows.Clear();
        foreach (var c in _m.Agenda) if (_search.Text.Trim().Length == 0 || c.Matches(_search.Text)) _rows.Add(c);
        foreach (var c in _rows.Where(c => keep.Contains(c.Id))) _list.SelectedItems.Add(c);
        _refilling = false;
        _empty.Visibility = _m.Agenda.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Title = _m.Agenda.Count == 0 ? "Agenda" : $"Agenda ({_m.Agenda.Count})";
        if (select is not null && _list.SelectedItem is { } s) _list.ScrollIntoView(s);
        Selected();
    }

    private void Selected()
    {
        var chosen = Chosen;
        _write.IsEnabled = chosen.Any(c => c.Emails.Count > 0);
        _delete.IsEnabled = chosen.Count > 0;
        var one = chosen.Count == 1 ? chosen[0] : null;
        if (one is not null && one.Id == _editing?.Id) return;
        Flush();
        _editing = one?.Cleaned();
        if (_editing is null)
        {
            var t = Ui.Text(chosen.Count > 1 ? $"{chosen.Count} contactos seleccionados" : "Ningún contacto seleccionado", 16, dim: true);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.Margin = new(0, 120, 0, 0);
            _detail.Content = t;
        }
        else _detail.Content = Editor(_editing);
        _detail.ChangeView(null, 0, null, true);
    }

    // Ficha

    private StackPanel Editor(ContactCard c)
    {
        var face = new ContentControl { Content = Face(c, 48) };
        var title = Ui.Text(c.IsEmpty ? "Contacto nuevo" : c.Title, 22, bold: true);
        void Changed()
        {
            _dirty = true;
            title.Text = c.IsEmpty ? "Contacto nuevo" : c.Title;
            face.Content = Face(c, 48);
            _write.IsEnabled = c.Emails.Any(e => e.Contains('@'));
            _save.Stop(); _save.Start();
        }
        TextBox Box(string label, string value, Action<string> set)
        {
            var b = Ui.Input(value, "", v => { if (v == value) return; value = v; set(v); Changed(); });
            b.Header = label;
            b.HorizontalAlignment = HorizontalAlignment.Stretch;
            return b;
        }
        var given = Box("Nombre", c.Given, v => c.Given = v);
        var notes = Box("Notas", c.Notes.ReplaceLineEndings("\r"), v => c.Notes = v.ReplaceLineEndings("\n"));
        (notes.AcceptsReturn, notes.TextWrapping, notes.MinHeight) = (true, TextWrapping.Wrap, 100);
        var p = Ui.Column(12, Ui.Row(14, face, title),
            Ui.Columns(12, (Ui.Star, given), (Ui.Star, Box("Apellidos", c.Family, v => c.Family = v))),
            Ui.Columns(12, (Ui.Star, Box("Empresa", c.Company, v => c.Company = v)), (Ui.Star, Box("Cargo", c.Job, v => c.Job = v))),
            Values("Correo electrónico", "nombre@ejemplo.com", "Añadir dirección", c.Emails, Changed), Values("Teléfono", "600 000 000", "Añadir teléfono", c.Phones, Changed), notes);
        p.MaxWidth = 640;
        if (c.IsEmpty) given.Loaded += (_, _) => given.Focus(FocusState.Programmatic);
        return p;
    }

    private static StackPanel Values(string title, string placeholder, string add, List<string> values, Action changed)
    {
        var rows = Ui.Column(6);
        void Fill(int focus = -1)
        {
            rows.Children.Clear();
            for (var n = 0; n < values.Count; n++)
            {
                var i = n;
                var b = Ui.Input(values[i], placeholder, v => { if (i < values.Count && values[i] != v) { values[i] = v; changed(); } });
                b.HorizontalAlignment = HorizontalAlignment.Stretch;
                AutomationProperties.SetName(b, title);
                if (i == focus) b.Loaded += (_, _) => b.Focus(FocusState.Programmatic);
                rows.Children.Add(Ui.Columns(4, (Ui.Star, b), (Ui.Auto, Ui.IconButton(Glyph.Cancel, "Quitar", () => { values.RemoveAt(i); Fill(); changed(); }, 12))));
            }
        }
        Fill();
        var link = Ui.Link(add, () => { values.Add(""); Fill(values.Count - 1); });
        link.Margin = new(-4, 0, 0, 0);
        return Ui.Column(4, Ui.Text(title), rows, link);
    }

    /// <summary>Se guarda sola, un instante después de dejar de escribir y al cambiar de ficha.</summary>
    private void Flush()
    {
        _save.Stop();
        if (!_dirty || _editing is not { } c) return;
        _dirty = false;
        _m.SaveCard(c);
        // La fila se actualiza en su sitio: si se reordenara al escribir, saltaría.
        var at = _rows.ToList().FindIndex(r => r.Id == c.Id);
        if (at < 0) return;
        var now = c.Cleaned();
        _refilling = true;
        var chosen = _list.SelectedItems.Contains(_rows[at]);
        _rows[at] = now;
        if (chosen) _list.SelectedItems.Add(now);
        _refilling = false;
        _empty.Visibility = Visibility.Collapsed;
    }

    // Acciones

    public void Show(string id) { _search.Text = ""; Flush(); Refill(id); }

    private void New()
    {
        Flush();
        _search.Text = "";
        // La ficha vacía existe solo en la ventana: si no se rellena, no queda nada guardado.
        var c = _rows.FirstOrDefault(r => r.IsEmpty) ?? new ContactCard();
        if (!_rows.Contains(c)) _rows.Insert(0, c);
        _empty.Visibility = Visibility.Collapsed;
        _list.SelectedItem = c;
        _list.ScrollIntoView(c);
    }

    private void Write()
    {
        Flush();
        var to = Chosen.Select(c => c.Addresses.FirstOrDefault()).OfType<MailAddress>().ToList();
        if (to.Count > 0) _m.Compose(to);
    }

    private async void Delete()
    {
        var chosen = Chosen;
        if (chosen.Count == 0 || !await Dialogs.ConfirmAsync(_root, chosen.Count == 1 ? $"¿Eliminar a {chosen[0].Title}?" : $"¿Eliminar {chosen.Count} contactos?", "Se borra de la agenda de Mailto. Sus mensajes no se tocan.", "Eliminar")) return;
        (_editing, _dirty) = (null, false);
        _m.DeleteCards([.. chosen.Select(c => c.Id)]);
        _list.SelectedItems.Clear();
        Refill();
    }

    private async void Import()
    {
        try { await LoadAsync((await new FileOpenPicker(AppWindow.Id) { FileTypeFilter = { ".vcf", ".csv", ".txt", ".tsv" } }.PickMultipleFilesAsync()).Select(f => f.Path)); } catch (Exception e) { Say(e.Message, InfoBarSeverity.Error); }
    }

    private async Task LoadAsync(IEnumerable<string> paths)
    {
        var files = paths.ToList();
        if (files.Count == 0) return;
        Flush();
        if (await _m.ImportCardsAsync(files) is { } done) Say(done.Text, InfoBarSeverity.Success);
        else Say("No se han encontrado contactos. Se admiten archivos vCard (.vcf) y CSV con una columna de correo o de nombre.", InfoBarSeverity.Warning);
        _editing = null;
        Refill();
    }

    private IEnumerable<MenuFlyoutItemBase> Export(IReadOnlyCollection<ContactCard> list)
    {
        yield return Ui.Item("Exportar como vCard (.vcf)…", Glyph.Save, () => SaveAs(list, "vCard", ".vcf", VCard.Write), list.Count > 0);
        yield return Ui.Item("Exportar como CSV para Excel, Outlook o Google…", Glyph.Save, () => SaveAs(list, "CSV", ".csv", ContactCsv.Write), list.Count > 0);
    }

    private async void SaveAs(IReadOnlyCollection<ContactCard> list, string kind, string ext, Func<IReadOnlyCollection<ContactCard>, string> write)
    {
        try
        {
            Flush();
            var pick = new FileSavePicker(AppWindow.Id) { SuggestedFileName = list.Count == 1 ? ParsedMessage.SafeFilename(list.First().Title) : "Contactos", DefaultFileExtension = ext };
            pick.FileTypeChoices.Add(kind, [ext]);
            if (await pick.PickSaveFileAsync() is not { } r) return;
            await File.WriteAllTextAsync(r.Path, write(list), new UTF8Encoding(false));
            Say(list.Count == 1 ? "1 contacto exportado." : $"{list.Count} contactos exportados.", InfoBarSeverity.Success);
        }
        catch (Exception e) { Say(e.Message, InfoBarSeverity.Error); }
    }

    private void Say(string text, InfoBarSeverity s) => (_info.Message, _info.Severity, _info.IsOpen) = (text, s, true);
}
