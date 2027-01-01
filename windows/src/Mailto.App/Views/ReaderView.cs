using System.Diagnostics;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Mailto.App.Views;

/// <summary>Muestra una conversación. Sirve al panel principal y a las ventanas de mensaje suelto.</summary>
internal sealed partial class ReaderView : Grid
{
    private readonly AppModel _m;
    private readonly Window _window;
    private readonly WebHost _web = new();
    private Func<IReadOnlyList<ReaderItem>> _items = () => [];
    private Action<Action<ReaderItem>, long?> _change = (_, _) => { };
    private string _shown = "";
    private readonly HashSet<(long, bool)> _seen = [];
    /// <summary>Tecla, Ctrl, Mayús y si se repite por mantenerla pulsada.</summary>
    public event Action<string, bool, bool, bool>? Key;

    public ReaderView(AppModel m, Window window)
    {
        (_m, _window) = (m, window);
        Children.Add(_web);
        _web.Message += OnMessage;
        ActualThemeChanged += (_, _) => Again();
    }

    private Action _again = () => { };
    private void Again() => _again();

    public void Show(string id, string subject, Func<IReadOnlyList<ReaderItem>> items, Action<Action<ReaderItem>, long?> change)
    {
        (_items, _change) = (items, change);
        _again = () => Paint(id, subject);
        Paint(id, subject);
    }
    private void Paint(string id, string subject)
    {
        var same = _shown == id;
        _shown = id;
        if (!same) _seen.Clear();
        // Solo se anima lo que aparece: volver a pintar por otro motivo (destacar, cambiar de tema) no mueve nada.
        var items = _items();
        static (long, bool) Key(ReaderItem i) => (i.Message.Id, i.Parsed is not null || i.Error is not null);
        var html = ReaderHtml.Page(subject, items, _m.IsRemoteAllowed, _m.Prefs, Theming.Page(this), entrance: !same, isNew: i => same && !_seen.Contains(Key(i)));
        _seen.Clear();
        foreach (var i in items.Where(i => i.IsExpanded)) _seen.Add(Key(i));
        _ = _web.ShowAsync(html, keepScroll: same);
    }
    public void ShowText(string text)
    {
        _items = () => []; _shown = "";
        _again = () => _ = _web.ShowAsync(ReaderHtml.Empty(text, Theming.Page(this)));
        Again();
    }
    public Task PrintAsync() => _web.PrintAsync();
    public void Close() => _web.Close();

    private async void OnMessage(string json)
    {
        try
        {
            if (ReaderHtml.ParseMessage(json) is not { } e) return;
            var item = _items().FirstOrDefault(i => i.Message.Id == e.Id);
            var at = new Windows.Foundation.Point(e.X, e.Y);
            switch (e.Do)
            {
                case "open" when e.Url is { } url: await OpenLinkAsync(url); break;
                case "key" when e.Key is { } k: Key?.Invoke(k, e.Ctrl, e.Shift, e.Repeat); break;
                case "expandAll": _change(i => i.IsExpanded = true, null); break;
                case "toggle": _change(i => i.IsExpanded = !i.IsExpanded, e.Id); break;
                case "images": _change(i => i.AllowRemote = true, e.Id); break;
                case "trust" when item is not null: _m.TrustSender(item.Message.From.Email); Again(); break;
                case "retry": _change(i => i.Error = null, e.Id); break;
                case "reply" when item is not null: _m.Respond(DraftKind.Reply, item.Message); break;
                case "forward" when item is not null: _m.Respond(DraftKind.Forward, item.Message); break;
                case "more" when item is not null: More(item).ShowAt(_web, at); break;
                case "unsubscribe" when item is not null: await UnsubscribeAsync(item.Message); break;
                case "file" when item?.Parsed is { } p && e.N < p.Attachments.Count: await OpenFileAsync(p.Attachments[e.N]); break;
                case "fileMenu" when item?.Parsed is { } p && e.N < p.Attachments.Count:
                    var f = p.Attachments[e.N];
                    var menu = new MenuFlyout();
                    menu.AddRange([Ui.Item("Abrir", null, () => Try(() => OpenFileAsync(f))), Ui.Item("Guardar como…", Glyph.Save, () => Try(() => SaveAsync(f.Filename, f.Data)))]);
                    menu.ShowAt(_web, at);
                    break;
                case "saveAll" when item?.Parsed is { } p: await SaveAllAsync([.. p.VisibleAttachments]); break;
            }
        }
        catch (Exception x) { App.Log(x); App.Main.ShowError(x.Message); }
    }

    private static async void Try(Func<Task> body) { try { await body(); } catch (Exception e) { App.Log(e); App.Main.ShowError(e.Message); } }

    private MenuFlyout More(ReaderItem i)
    {
        var x = i.Message;
        var f = new MenuFlyout();
        f.AddRange([Ui.Item("Responder a todos", Glyph.ReplyAll, () => _m.Respond(DraftKind.ReplyAll, x)), Ui.Item("Abrir en otra ventana", Glyph.Window, () => _m.Open(x)), new MenuFlyoutSeparator(),
            Ui.Item(x.IsUnread ? "Marcar como leído" : "Marcar como no leído", Glyph.Read, () => _m.SetFlag(x.Id, x.IsUnread, MessageFlags.Seen)), Ui.Item(x.IsFlagged ? "Quitar destacado" : "Destacar", Glyph.Flag, () => _m.SetFlag(x.Id, !x.IsFlagged, MessageFlags.Flagged)), new MenuFlyoutSeparator(),
            Ui.Item("Imprimir…", Glyph.Print, () => Try(PrintAsync)), Ui.Item("Guardar como .eml…", Glyph.Save, () => Try(async () => await SaveAsync((x.Subject.Length == 0 ? "mensaje" : x.Subject) + ".eml", await Task.Run(() => _m.Service.BodyAsync(x))))),
            Ui.Item("Ver código fuente", Glyph.Code, () => Try(() => SourceAsync(x)))]);
        return f;
    }

    private async Task SourceAsync(MessageSummary x)
    {
        var text = System.Text.Encoding.UTF8.GetString(await Task.Run(() => _m.Service.BodyAsync(x)));
        var box = new TextBox { Text = text.Length > 200_000 ? text[..200_000] + "\n…" : text, IsReadOnly = true, AcceptsReturn = true, FontFamily = new("Consolas"), FontSize = 12, Height = 420, Width = 640, IsSpellCheckEnabled = false };
        await Dialogs.ShowAsync(this, "Código fuente", box, "", close: "Cerrar", setup: d => d.Resources["ContentDialogMaxWidth"] = 760d);
    }

    // Enlaces y adjuntos

    private async Task OpenLinkAsync(string url)
    {
        switch (ReaderHtml.Classify(url))
        {
            case ReaderHtml.LinkKind.Mail: _m.Compose(url); break;
            case ReaderHtml.LinkKind.Web: await Windows.System.Launcher.LaunchUriAsync(new(url)); break;
            case ReaderHtml.LinkKind.Suspicious:
                var host = new Uri(url).IdnHost;
                if (await Dialogs.ConfirmAsync(this, "Enlace sospechoso", $"La dirección usa caracteres o un formato habituales en las suplantaciones. El sitio real es:\n\n{host}", "Abrir de todos modos")) await Windows.System.Launcher.LaunchUriAsync(new(url));
                break;
            default: App.Main.ShowError("Mailto solo abre enlaces web y de correo."); break;
        }
    }

    private async Task UnsubscribeAsync(MessageSummary x)
    {
        if (ReaderHtml.Unsubscribe(x) is not { } url) return;
        if (url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) { _m.Compose(url); return; }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return;
        if (await Dialogs.ConfirmAsync(this, "Darse de baja", $"Se abrirá {u.IdnHost} en el navegador para confirmar la baja.", "Abrir", destructive: false)) await Windows.System.Launcher.LaunchUriAsync(u);
    }

    /// <summary>Tipos que ejecutan código al abrirse.</summary>
    private static readonly HashSet<string> Risky = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".appx", ".bat", ".cmd", ".com", ".scr", ".pif", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".lnk", ".reg", ".jar", ".cpl", ".msc", ".iso", ".img", ".vhd", ".vhdx", ".url", ".chm", ".gadget", ".application", ".settingcontent-ms", ".library-ms", ".search-ms",
    };

    private async Task OpenFileAsync(MessageAttachment a)
    {
        var name = ParsedMessage.SafeFilename(a.Filename);
        if (Risky.Contains(Path.GetExtension(name)) && !await Dialogs.ConfirmAsync(this, "Este archivo puede dañar el equipo", $"«{name}» puede ejecutar programas al abrirse. Hazlo solo si esperabas recibirlo.", "Abrir de todos modos")) return;
        var dir = Path.Combine(Path.GetTempPath(), "Mailto", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        await WriteAsync(path, a.Data);
        // De solo lectura: lo que se edite aquí se perdería sin avisar.
        File.SetAttributes(path, FileAttributes.ReadOnly);
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>Marca el origen (Zone.Identifier) para que SmartScreen y la vista protegida de Office actúen.</summary>
    private static async Task WriteAsync(string path, byte[] data)
    {
        await File.WriteAllBytesAsync(path, data);
        try { await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); } catch (IOException) { } // discos sin NTFS
    }

    private async Task SaveAsync(string filename, byte[] data)
    {
        var name = ParsedMessage.SafeFilename(filename);
        var ext = Path.GetExtension(name);
        var pick = new FileSavePicker(_window.AppWindow.Id) { SuggestedFileName = Path.GetFileNameWithoutExtension(name), SuggestedStartLocation = PickerLocationId.Downloads };
        if (ext.Length > 1) { pick.FileTypeChoices.Add("Archivo " + ext[1..].ToUpperInvariant(), [ext]); pick.DefaultFileExtension = ext; }
        if (await pick.PickSaveFileAsync() is { } r) await WriteAsync(r.Path, data);
    }

    private async Task SaveAllAsync(List<MessageAttachment> list)
    {
        if (list.Count == 1) { await SaveAsync(list[0].Filename, list[0].Data); return; }
        if (await new FolderPicker(_window.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads }.PickSingleFolderAsync() is not { } dir) return;
        foreach (var a in list)
        {
            var name = ParsedMessage.SafeFilename(a.Filename);
            var path = Path.Combine(dir.Path, name);
            for (var n = 2; File.Exists(path); n++) path = Path.Combine(dir.Path, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
            await WriteAsync(path, a.Data);
        }
    }
}

/// <summary>Un mensaje en su propia ventana.</summary>
internal sealed partial class MessageWindow : Window
{
    public MessageWindow(AppModel m, MessageSummary x)
    {
        Title = x.Subject.Length == 0 ? "(sin asunto)" : x.Subject;
        AppWindow.SetIcon(Native.IconPath);
        Native.Size(this, 900, 760, 480, 360);
        var item = new ReaderItem(x) { IsExpanded = true };
        var view = new ReaderView(m, this);
        var bar = Ui.Row(2, Ui.IconButton(Glyph.Reply, "Responder", () => m.Respond(DraftKind.Reply, x)), Ui.IconButton(Glyph.ReplyAll, "Responder a todos", () => m.Respond(DraftKind.ReplyAll, x)), Ui.IconButton(Glyph.Forward, "Reenviar", () => m.Respond(DraftKind.Forward, x)),
            x.IsLocal() ? null : Ui.IconButton(Glyph.Archive, "Archivar", () => { m.Perform(MessageAction.Archive, [x.Id], wholeThread: false); Close(); }), Ui.IconButton(Glyph.Delete, "Eliminar", () => { m.Perform(MessageAction.Delete, [x.Id], wholeThread: false); Close(); }), Ui.IconButton(Glyph.Print, "Imprimir", () => _ = view.PrintAsync()));
        bar.Padding = new(10, 6, 10, 6);
        var root = Ui.Rows((Ui.Auto, bar), (Ui.Star, view));
        root.RequestedTheme = m.Prefs.Theme.Element();
        Native.TitleTheme(this, m.Prefs.Theme);
        Content = root;
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
        void Paint() => view.Show("v" + x.Id, x.Subject, () => [item], (change, id) => { change(item); item.IsExpanded = true; if (item.Parsed is null && item.Error is null) _ = Load(); Paint(); });
        async Task Load()
        {
            try { item.Parsed = await Task.Run(async () => ParsedMessage.Parse(await m.Service.BodyAsync(x))); if (x.IsUnread && m.Prefs.MarkRead != MarkReadMode.Manual) m.SetFlag(x.Id, true, MessageFlags.Seen); }
            catch (Exception e) { item.Error = MailException.From(e).Message; }
            Paint();
        }
        view.Loaded += (_, _) => { Paint(); _ = Load(); };
        view.Key += (k, _, _, _) => { if (k == "Escape") Close(); };
        Closed += (_, _) => view.Close();
    }
}
