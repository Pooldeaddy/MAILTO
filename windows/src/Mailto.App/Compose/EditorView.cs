using System.Text.Json;
using Mailto.App.Views;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Mailto.App.Compose;

/// <summary>Editor de texto con formato y su barra. Lo usa la redacción.</summary>
internal sealed partial class EditorView : Grid
{
    private readonly WebHost _web = new();
    private readonly Dictionary<string, ToggleButton> _state = [];
    private readonly StackPanel _bar;
    private readonly Button _link;
    public event Action? Changed;
    public event Action? SendRequested, ScheduleRequested;

    public EditorView()
    {
        _bar = Ui.Row(1);
        Toggle("bold", Glyph.Bold, "Negrita (Ctrl+B)", "bold");
        Toggle("italic", Glyph.Italic, "Cursiva (Ctrl+I)", "italic");
        Toggle("underline", Glyph.Underline, "Subrayado (Ctrl+U)", "underline");
        Toggle("strike", Glyph.Strike, "Tachado", "strikeThrough");
        Menu(Glyph.FontSize, "Tamaño", [("Pequeño", "2"), ("Normal", "3"), ("Grande", "5"), ("Título", "6")], "fontSize");
        Menu(Glyph.Color, "Color", [("Negro", "#1b1b1b"), ("Rojo", "#cc1a1a"), ("Azul", "#0d59cc"), ("Verde", "#1a8033"), ("Gris", "#737373")], "foreColor");
        Toggle("ul", Glyph.Bullets, "Lista", "insertUnorderedList");
        Toggle("ol", null, "Lista numerada", "insertOrderedList");
        Command(Glyph.AlignLeft, "Alinear a la izquierda", "justifyLeft");
        Command(Glyph.AlignCenter, "Centrar", "justifyCenter");
        _bar.Children.Add(_link = Ui.IconButton(Glyph.Link, "Enlace (Ctrl+K)", AskLink, 14));
        Command(Glyph.Erase, "Quitar formato", "removeFormat");
        var scroll = new ScrollViewer { Content = _bar, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new(10, 4, 10, 4) };
        Children.Add(Ui.Rows((Ui.Auto, scroll), (Ui.Star, _web)));
        _web.Message += OnMessage;
    }

    private void Toggle(string key, string? glyph, string tip, string command)
    {
        var b = new ToggleButton { Content = glyph is null ? new TextBlock { Text = "1.", FontSize = 13 } : Ui.Icon(glyph, 14), Padding = new(8, 6, 8, 6), IsTabStop = false, BorderThickness = new(0) }.Tip(tip);
        b.Click += (_, _) => Run(command);
        _state[key] = b;
        _bar.Children.Add(b);
    }
    private void Command(string glyph, string tip, string command) => _bar.Children.Add(Ui.IconButton(glyph, tip, () => Run(command), 14));
    private void Menu(string glyph, string tip, (string Title, string Value)[] items, string command)
    {
        var b = Ui.IconButton(glyph, tip, () => { }, 14);
        var f = Ui.Drop();
        f.AddRange(items.Select(i => Ui.Item(i.Title, null, () => Run(command, i.Value))));
        b.Flyout = f;
        _bar.Children.Add(b);
    }

    private static string Js(string? s) => JsonSerializer.Serialize(s);
    private async void Run(string command, string? value = null) { _web.FocusPage(); await _web.RunAsync($"mailto.run({Js(command)},{Js(value)})"); }

    /// <summary>Un panel junto al botón, para no tapar lo que se está escribiendo.</summary>
    private void AskLink()
    {
        var box = new TextBox { PlaceholderText = "https://", Width = 300 };
        var f = new Flyout();
        void Done() { var url = box.Text.Trim(); f.Hide(); if (url.Length > 0) InsertLink(url); }
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Done(); } };
        f.Content = Ui.Row(8, box, Ui.Button("Insertar", Done, accent: true));
        f.ShowAt(_link);
    }

    private async void InsertLink(string url)
    {
        if (!url.Contains(':')) url = "https://" + url;
        if (ReaderHtml.Classify(url) == ReaderHtml.LinkKind.Refused) return;
        _web.FocusPage();
        await _web.RunAsync($"mailto.link({Js(url)})");
    }

    public async Task LoadAsync(Draft d, double fontSize, bool focus, bool webImages)
    {
        await _web.ShowAsync(ComposeHtml.Page(d, fontSize, Theming.Page(this), webImages));
        if (focus) FocusText();
    }

    private bool _placed;
    /// <summary>La primera vez coloca el cursor al principio, sobre la firma y la cita; después respeta dónde estaba.</summary>
    public async void FocusText()
    {
        _web.FocusPage();
        if (_placed) return;
        _placed = true;
        await _web.RunAsync("mailto.focusStart()");
    }

    /// <summary>null si el editor no responde: quien llama debe conservar lo último que tenía.</summary>
    public async Task<string?> HtmlAsync()
    {
        try { return JsonSerializer.Deserialize<string>(await _web.RunAsync("window.mailto?mailto.html():null")); } catch (JsonException) { return null; }
    }
    public async void Insert(string html) { _web.FocusPage(); await _web.RunAsync($"mailto.insert({Js(html)})"); }
    /// <summary>Cambia la firma del mensaje; vacía, la quita.</summary>
    public async void SetSignature(string html) => await _web.RunAsync($"mailto.signature({Js(html)})");
    public async void FreeSignature() => await _web.RunAsync("mailto.freeSignature()");
    public void Close() => _web.Close();

    private void OnMessage(string json)
    {
        if (ComposeHtml.ParseMessage(json) is not { } m) return;
        switch (m.Do)
        {
            case "changed": Changed?.Invoke(); break;
            case "send": SendRequested?.Invoke(); break;
            case "schedule": ScheduleRequested?.Invoke(); break;
            case "link": AskLink(); break;
            case "state":
                foreach (var (k, on) in new[] { ("bold", m.Bold), ("italic", m.Italic), ("underline", m.Underline), ("strike", m.Strike), ("ul", m.Ul), ("ol", m.Ol) }) if (_state.TryGetValue(k, out var b)) b.IsChecked = on;
                break;
        }
    }
}
