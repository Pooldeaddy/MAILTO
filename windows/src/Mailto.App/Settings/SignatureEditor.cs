using System.Text.Json;
using Mailto.App.Views;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Windows.Storage.Pickers;

namespace Mailto.App.Settings;

/// <summary>Editor visual de una firma sobre <c>shared/editor-firma.html</c>: formato, imágenes que se redimensionan, tablas, diseños de partida y código HTML.</summary>
internal sealed partial class SignatureEditor : Grid
{
    private static readonly string[] Fonts = ["Arial", "Calibri", "Segoe UI", "Verdana", "Tahoma", "Trebuchet MS", "Georgia", "Times New Roman", "Courier New"];
    private static readonly int[] Sizes = [10, 11, 12, 13, 14, 16, 18, 20, 24, 28, 36];

    private readonly WebHost _web = new();
    private readonly TextBox _source = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new("Consolas"), IsSpellCheckEnabled = false, Visibility = Visibility.Collapsed };
    private readonly Dictionary<string, ToggleButton> _toggles = [];
    private readonly DropDownButton _font, _size, _color;
    private readonly Border _dot = Ui.Dot("#1D1D1F", 16);
    private readonly Button _image, _link;
    private readonly ToggleButton _code;
    private readonly StackPanel _text = Ui.Row(1), _insert = Ui.Row(1), _picture;
    private readonly Slider _width;
    private readonly TextBlock _widthText = Ui.Text("", 12, dim: true);
    private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Error, IsClosable = true };
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Action<string> _commit;
    private readonly string _initial;
    private string _href = "";
    private bool _painting, _started;

    /// <param name="window">Ventana sobre la que se abre el selector de imágenes.</param>
    public SignatureEditor(string html, string name, string email, WindowId window, Action<string> commit)
    {
        (_initial, _commit) = (html, commit);
        MenuFlyout List(IEnumerable<MenuFlyoutItem> items) { var f = Ui.Drop(); f.AddRange(items); return f; }

        _text.Children.Add(_font = new DropDownButton { Content = "Fuente", MinWidth = 130, Flyout = List(Fonts.Select(f => Ui.Item(f, null, () => Run("fontName", f)))) }.Tip("Fuente"));
        _text.Children.Add(_size = new DropDownButton { Content = "14 px", Margin = new(4, 0, 4, 0), Flyout = List(Sizes.Select(n => Ui.Item($"{n} px", null, () => Call($"firma.size({n})")))) }.Tip("Tamaño"));
        var picker = new ColorPicker { IsAlphaEnabled = false, IsMoreButtonVisible = true };
        var palette = new Flyout { Content = picker };
        var before = Colors.Black;
        palette.Opening += (_, _) => before = picker.Color = Theming.Parse(_hex, Colors.Black);
        // Se aplica al cerrar, no en cada movimiento.
        palette.Closed += (_, _) => { if (picker.Color != before) Run("foreColor", Theming.Hex(picker.Color)); };
        _text.Children.Add(_color = new DropDownButton { Content = _dot, Flyout = palette }.Tip("Color del texto"));
        Toggle("bold", Glyph.Bold, "Negrita (Ctrl+B)", "bold");
        Toggle("italic", Glyph.Italic, "Cursiva (Ctrl+I)", "italic");
        Toggle("underline", Glyph.Underline, "Subrayado (Ctrl+U)", "underline");
        Toggle("strike", Glyph.Strike, "Tachado", "strikeThrough");
        Toggle("left", Glyph.AlignLeft, "Alinear a la izquierda", "justifyLeft");
        Toggle("center", Glyph.AlignCenter, "Centrar", "justifyCenter");
        Toggle("right", Glyph.AlignRight, "Alinear a la derecha", "justifyRight");
        Toggle("ul", Glyph.Bullets, "Lista", "insertUnorderedList");

        _insert.Children.Add(_image = Ui.Button("Imagen…", () => _ = PickAsync(window)));
        _insert.Children.Add(_link = Ui.IconButton(Glyph.Link, "Enlace (Ctrl+K)", AskLink, 14));
        _insert.Children.Add(Ui.IconButton(Glyph.Line, "Línea de separación", () => Run("insertHorizontalRule"), 14));
        _insert.Children.Add(Ui.IconButton(Glyph.Erase, "Quitar formato", () => Run("removeFormat"), 14));
        MenuFlyoutItem Design(string title, string kind) => Ui.Item(title, null, () => Call($"firma.design({Js(kind)},{Js(name)},{Js(email)})"));
        _insert.Children.Add(new DropDownButton { Content = "Diseños", Flyout = List([Design("Sencilla", "simple"), Design("Con logotipo", "logo"), Design("Con aviso legal", "legal")]) }.Tip("Sustituye el contenido por un diseño de partida"));
        _width = Ui.Range(80, 16, 600, v => { if (!_painting) Call($"firma.width({(int)v})", focus: false); });
        _width.Width = 130;
        _width.Tip("Ancho de la imagen");
        _picture = Ui.Row(8, _width, _widthText);
        _picture.Margin = new(12, 0, 0, 0);
        _picture.Visibility = Visibility.Collapsed;
        _insert.Children.Add(_picture);

        _code = new ToggleButton { Content = Ui.Icon(Glyph.Code, 14), Padding = new(8, 6, 8, 6) }.Tip("Código HTML");
        _code.Click += async (_, _) =>
        {
            if (_code.IsChecked == true) { _source.Text = await HtmlAsync() ?? _initial; ShowSource(true); }
            else { await _web.RunAsync($"firma.set({Js(_source.Text)})"); ShowSource(false); await FlushAsync(); }
        };
        ScrollViewer Bar(UIElement c) => new() { Content = c, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var bars = Ui.Column(4, Bar(_text), Ui.Columns(8, (Ui.Star, Bar(_insert)), (Ui.Auto, _code)));
        bars.Margin = new(8, 6, 8, 6);
        var area = new Grid { Height = 300 };
        area.Children.Add(_web);
        area.Children.Add(_source);
        Children.Add(new Border { Style = Ui.Style("TarjetaStyle"), Padding = new(0), Child = Ui.Rows((Ui.Auto, bars), (Ui.Auto, _error), (Ui.Auto, area)) });

        _web.Message += OnMessage;
        _save.Tick += (_, _) => _ = FlushAsync();
        Loaded += async (_, _) => { if (_started) return; _started = true; await _web.ShowAsync(SignatureEditorPage.Html()); };
    }

    private string _hex = "#1D1D1F";

    private void Toggle(string key, string glyph, string tip, string command)
    {
        var b = new ToggleButton { Content = Ui.Icon(glyph, 14), Padding = new(8, 6, 8, 6), IsTabStop = false, BorderThickness = new(0) }.Tip(tip);
        b.Click += (_, _) => Run(command);
        _toggles[key] = b;
        _text.Children.Add(b);
    }

    private void ShowSource(bool on)
    {
        _source.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _web.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        foreach (var c in _text.Children.Concat(_insert.Children).OfType<Control>()) c.IsEnabled = !on;
    }

    private static string Js(string? s) => JsonSerializer.Serialize(s);
    private void Run(string command, string? value = null) => Call($"firma.run({Js(command)},{Js(value)})");
    private async void Call(string script, bool focus = true) { if (focus) _web.FocusPage(); await _web.RunAsync(script); }

    private async Task<string?> HtmlAsync()
    {
        try { return JsonSerializer.Deserialize<string>(await _web.RunAsync("window.firma?firma.html():null")); } catch (JsonException) { return null; }
    }
    private async Task FlushAsync()
    {
        _save.Stop();
        // null: la página aún no está lista o no responde; se conserva lo que había.
        if (await HtmlAsync() is { } h) _commit(h);
    }

    /// <summary>Guarda lo último y libera el navegador.</summary>
    public async Task FinishAsync()
    {
        try
        {
            if (_code.IsChecked == true) await _web.RunAsync($"firma.set({Js(_source.Text)})");
            await FlushAsync();
        }
        finally { _web.Close(); }
    }

    private void AskLink()
    {
        var box = new TextBox { PlaceholderText = "https://, correo o tel:", Text = _href, Width = 280 };
        var f = new Flyout();
        void Done(string url) { f.Hide(); Call($"firma.link({Js(url.Trim())})"); }
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Done(box.Text); } };
        f.Content = Ui.Row(8, box, Ui.Button("Aceptar", () => Done(box.Text), accent: true), _href.Length > 0 ? Ui.Button("Quitar", () => Done("")) : null);
        f.ShowAt(_link);
    }

    private async Task PickAsync(WindowId window)
    {
        try
        {
            var file = await new FileOpenPicker(window) { FileTypeFilter = { ".png", ".jpg", ".jpeg", ".gif", ".webp" } }.PickSingleFileAsync();
            if (file is null) return;
            var data = await File.ReadAllBytesAsync(file.Path);
            if (data.Length > 25_000_000) { Fail("La imagen es demasiado grande."); return; }
            Call($"firma.image({Js($"data:{MimeKit.MimeTypes.GetMimeType(file.Path)};base64,{Convert.ToBase64String(data)}")})");
        }
        catch (Exception e) { App.Log(e); Fail(e.Message); }
    }
    private void Fail(string text) { _error.Message = text; _error.IsOpen = true; }

    private void OnMessage(string json)
    {
        if (SignatureEditorPage.Parse(json) is not { } m) return;
        switch (m.Do)
        {
            case "ready": Call($"firma.set({Js(_initial)})", focus: false); break;
            case "changed": _save.Stop(); _save.Start(); break;
            case "link": AskLink(); break;
            case "error": Fail(m.Text); break;
            case "state":
                foreach (var (k, on) in new[] { ("bold", m.Bold), ("italic", m.Italic), ("underline", m.Underline), ("strike", m.Strike), ("ul", m.Ul), ("left", m.Align == "left"), ("center", m.Align == "center"), ("right", m.Align == "right") }) _toggles[k].IsChecked = on;
                _font.Content = Fonts.Contains(m.Font) ? m.Font : "Fuente";
                _size.Content = $"{m.Size} px";
                _href = m.Link;
                if (m.Color.Length == 7 && m.Color != _hex) { _hex = m.Color; _dot.Background = Ui.Brush(_hex); }
                _image.Content = m.Image > 0 ? "Cambiar imagen…" : "Imagen…";
                _picture.Visibility = m.Image > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (m.Image > 0) { _painting = true; _width.Value = m.Image; _painting = false; _widthText.Text = $"{m.Image} px"; }
                break;
        }
    }
}
