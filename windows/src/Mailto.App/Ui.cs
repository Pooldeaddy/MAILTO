using System.Globalization;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Mailto.App;

/// <summary>Iconos de Segoe Fluent Icons (Windows 11) y Segoe MDL2 Assets (Windows 10).</summary>
internal static class Glyph
{
    public const string Mail = "\uE715", Read = "\uE8C3", Reply = "\uE8CA", ReplyAll = "\uE8C2", Forward = "\uE89C", Delete = "\uE74D", Archive = "\uE7B8", Flag = "\uE7C1", Pin = "\uE718", Clock = "\uE823", Junk = "\uE8F8",
        Folder = "\uE8B7", Attach = "\uE723", Search = "\uE721", Settings = "\uE713", Refresh = "\uE72C", Add = "\uE710", Filter = "\uE71C", Sort = "\uE8CB", More = "\uE712", Edit = "\uE70F", Send = "\uE724", Print = "\uE749",
        Save = "\uE74E", Bold = "\uE8DD", Italic = "\uE8DB", Underline = "\uE8DC", Strike = "\uEDE0", Bullets = "\uE8FD", Link = "\uE71B", Color = "\uE790", FontSize = "\uE8E9", AlignLeft = "\uE8E4", AlignCenter = "\uE8E3", Erase = "\uE75C",
        Cancel = "\uE711", Undo = "\uE7A7", Important = "\uE8C9", Star = "\uE734", StarFill = "\uE735", People = "\uE716", News = "\uE7BC", Calendar = "\uE787", All = "\uE8F1", Move = "\uE8DE", Up = "\uE70E", Down = "\uE70D", View = "\uE890", Window = "\uE78B", Code = "\uE943", At = "\uE910", Wrench = "\uE90F", Smart = "\uE945", AlignRight = "\uE8E2", Line = "\uE738", Pen = "\uE76D", Heart = "\uEB51", Dot = "\uEA3B", Right = "\uE72A", Contacts = "\uE779", AddPerson = "\uE8FA", Transfer = "\uE8AB", Import = "\uE8B5", Export = "\uEDE1", Computer = "\uE7F8", Keyboard = "\uE765", Play = "\uE768";

    public static string For(FolderRole r) => r switch
    {
        FolderRole.Inbox => "\uE715", FolderRole.Drafts => Edit, FolderRole.Sent => Send, FolderRole.Archive => Archive, FolderRole.Junk => Junk, FolderRole.Trash => Delete, FolderRole.All => All, FolderRole.Flagged => Star, _ => Folder,
    };
    public static string For(MessageAction a) => a switch
    {
        MessageAction.Archive => Archive, MessageAction.Delete => Delete, MessageAction.ToggleRead => Read, MessageAction.Flag => Flag, MessageAction.Pin => Pin, MessageAction.Snooze => Clock, MessageAction.Junk => Junk, _ => Cancel,
    };
    public static string For(QuickFilter f) => f switch
    {
        QuickFilter.Unread => Mail, QuickFilter.Flagged => Flag, QuickFilter.Attachments => Attach, QuickFilter.People => People, QuickFilter.Newsletters => News, _ => Calendar,
    };
}

internal static class Theming
{
    public static ElementTheme Element(this AppTheme t) => t switch { AppTheme.Light => ElementTheme.Light, AppTheme.Dark => ElementTheme.Dark, _ => ElementTheme.Default };

    public static Color Parse(string hex, Color fallback = default) =>
        hex.Length == 7 && int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v) : fallback;
    public static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    /// <summary>Los tonos derivados se calculan aquí porque Windows solo los da para el acento del sistema. Se aplica al arrancar.</summary>
    public static void ApplyAccent(string hex)
    {
        if (hex.Length == 0) return;
        var c = Parse(hex, Colors.DodgerBlue);
        Color Mix(byte to, double t) => Color.FromArgb(255, (byte)(c.R + (to - c.R) * t), (byte)(c.G + (to - c.G) * t), (byte)(c.B + (to - c.B) * t));
        var r = Application.Current.Resources;
        r["SystemAccentColor"] = c;
        for (var i = 1; i <= 3; i++) { r["SystemAccentColorLight" + i] = Mix(255, 0.22 * i); r["SystemAccentColorDark" + i] = Mix(0, 0.18 * i); }
    }

    public static PageTheme Page(FrameworkElement e)
    {
        var dark = e.ActualTheme == ElementTheme.Dark;
        var key = dark ? "SystemAccentColorLight2" : "SystemAccentColorDark1";
        return new(dark, Application.Current.Resources.TryGetValue(key, out var v) && v is Color c ? Hex(c) : dark ? "#4CC2FF" : "#0067C0");
    }
    public static Color Background(FrameworkElement e) => Parse(e.ActualTheme == ElementTheme.Dark ? "#202020" : "#FAFAFA");
}

/// <summary>Atajos para construir controles nativos en C#.</summary>
internal static class Ui
{
    /// <summary>Un estilo ausente se nota en el aspecto y en el registro, pero no impide abrir la ventana.</summary>
    public static Style? Style(string key)
    {
        if (Application.Current.Resources.TryGetValue(key, out var s) && s is Style style) return style;
        App.Log(new KeyNotFoundException("Falta el estilo " + key));
        return null;
    }
    public static SolidColorBrush Brush(string hex) => new(Theming.Parse(hex, Colors.Gray));

    public static TextBlock Text(string s, double size = 14, bool dim = false, bool bold = false, bool wrap = false)
    {
        var t = new TextBlock { Text = s, FontSize = size, TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        if (dim) t.Style = Style("SecundarioStyle");
        if (bold) t.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        return t;
    }

    public static FontIcon Icon(string glyph, double size = 16) => new() { Glyph = glyph, FontSize = size };

    public static T Tip<T>(this T c, string text) where T : FrameworkElement
    {
        ToolTipService.SetToolTip(c, text);
        AutomationProperties.SetName(c, text);
        return c;
    }

    public static Button IconButton(string glyph, string tip, Action click, double size = 16)
    {
        var b = new Button { Content = Icon(glyph, size), Style = Style("SubtleButtonStyle"), Padding = new(8, 6, 8, 6) }.Tip(tip);
        b.Click += (_, _) => click();
        return b;
    }

    public static Button Button(string text, Action click, bool accent = false)
    {
        var b = new Button { Content = text };
        if (accent) b.Style = Style("AccentButtonStyle");
        b.Click += (_, _) => click();
        return b;
    }

    public static HyperlinkButton Link(string text, Action click)
    {
        var b = new HyperlinkButton { Content = text, Padding = new(4, 2, 4, 2) };
        b.Click += (_, _) => click();
        return b;
    }

    public static StackPanel Row(double gap, params UIElement?[] items) => Stack(Orientation.Horizontal, gap, items);
    public static StackPanel Column(double gap, params UIElement?[] items) => Stack(Orientation.Vertical, gap, items);
    private static StackPanel Stack(Orientation o, double gap, UIElement?[] items)
    {
        var p = new StackPanel { Orientation = o, Spacing = gap };
        foreach (var i in items) if (i is not null) p.Children.Add(i);
        return p;
    }

    public static readonly GridLength Auto = GridLength.Auto, Star = new(1, GridUnitType.Star);
    public static Grid Columns(double gap, params (GridLength Width, UIElement Content)[] items)
    {
        var g = new Grid { ColumnSpacing = gap };
        for (var i = 0; i < items.Length; i++) { g.ColumnDefinitions.Add(new() { Width = items[i].Width }); g.Children.Add(items[i].Content.At(0, i)); }
        return g;
    }
    public static Grid Rows(params (GridLength Height, UIElement Content)[] items)
    {
        var g = new Grid();
        for (var i = 0; i < items.Length; i++) { g.RowDefinitions.Add(new() { Height = items[i].Height }); g.Children.Add(items[i].Content.At(i, 0)); }
        return g;
    }
    public static UIElement At(this UIElement e, int row, int column) { Grid.SetRow((FrameworkElement)e, row); Grid.SetColumn((FrameworkElement)e, column); return e; }

    // Menús

    public static MenuFlyoutItem Item(string text, string? glyph, Action click, bool enabled = true)
    {
        var i = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        if (glyph is not null) i.Icon = Icon(glyph);
        i.Click += (_, _) => click();
        return i;
    }
    public static ToggleMenuFlyoutItem Toggle(string text, bool on, Action<bool> set)
    {
        var i = new ToggleMenuFlyoutItem { Text = text, IsChecked = on };
        i.Click += (_, _) => set(i.IsChecked);
        return i;
    }
    public static MenuFlyoutSubItem Sub(string text, string? glyph, IEnumerable<MenuFlyoutItemBase> items)
    {
        var s = new MenuFlyoutSubItem { Text = text };
        if (glyph is not null) s.Icon = Icon(glyph);
        foreach (var i in items) s.Items.Add(i);
        s.IsEnabled = s.Items.Count > 0;
        return s;
    }
    public static IEnumerable<MenuFlyoutItemBase> Options<T>(string group, IEnumerable<T> all, T current, Func<T, string> title, Action<T> set) => all.Select(v =>
    {
        var i = new RadioMenuFlyoutItem { Text = title(v), GroupName = group, IsChecked = EqualityComparer<T>.Default.Equals(v, current) };
        i.Click += (_, _) => set(v);
        return (MenuFlyoutItemBase)i;
    });
    /// <summary>Menú que cae desde su botón. Por defecto WinUI lo abre hacia arriba si cabe, y se salía de la ventana.</summary>
    public static MenuFlyout Drop() => new() { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
    public static void AddRange(this MenuFlyout m, IEnumerable<MenuFlyoutItemBase> items) { foreach (var i in items) m.Items.Add(i); }

    // Formularios

    public static ComboBox Combo<T>(IEnumerable<T> all, T current, Func<T, string> title, Action<T> set)
    {
        var list = all.ToList();
        var c = new ComboBox { MinWidth = 180 };
        foreach (var v in list) c.Items.Add(title(v));
        c.SelectedIndex = list.IndexOf(current);
        c.SelectionChanged += (_, _) => { if (c.SelectedIndex >= 0) set(list[c.SelectedIndex]); };
        return c;
    }
    public static ToggleSwitch Switch(bool on, Action<bool> set)
    {
        var t = new ToggleSwitch { IsOn = on, OnContent = "", OffContent = "", MinWidth = 0 };
        t.Toggled += (_, _) => set(t.IsOn);
        return t;
    }
    public static CheckBox Check(string text, bool on, Action<bool> set)
    {
        var c = new CheckBox { Content = text, IsChecked = on };
        c.Click += (_, _) => set(c.IsChecked == true);
        return c;
    }
    public static TextBox Input(string value, string placeholder, Action<string> set)
    {
        var t = new TextBox { Text = value, PlaceholderText = placeholder, MinWidth = 220 };
        t.TextChanged += (_, _) => set(t.Text);
        return t;
    }
    public static Slider Range(double value, double min, double max, Action<double> set)
    {
        var s = new Slider { Minimum = min, Maximum = max, StepFrequency = 1, Value = value, Width = 200 };
        s.ValueChanged += (_, e) => set(e.NewValue);
        return s;
    }

    /// <summary>Tarjeta de ajuste al estilo de Configuración de Windows 11.</summary>
    public static Border Card(string title, string? detail, UIElement control)
    {
        if (control is FrameworkElement f) { f.VerticalAlignment = VerticalAlignment.Center; f.HorizontalAlignment = HorizontalAlignment.Right; if (AutomationProperties.GetName(f).Length == 0) AutomationProperties.SetName(f, title); }
        var text = Column(2, Text(title, wrap: true), detail is null ? null : Text(detail, 12, dim: true, wrap: true));
        text.VerticalAlignment = VerticalAlignment.Center;
        return new Border { Style = Style("TarjetaStyle"), MinHeight = 60, Child = Columns(16, (Star, text), (Auto, control)) };
    }
    public static Border Card(UIElement content) => new() { Style = Style("TarjetaStyle"), Child = content };
    public static TextBlock Heading(string s) { var t = Text(s, bold: true); t.Margin = new(2, 18, 0, 6); return t; }

    public static Border Dot(string hex, double size = 9) => new() { Width = size, Height = size, CornerRadius = new(size / 2), Background = Brush(hex), VerticalAlignment = VerticalAlignment.Center };
}

/// <summary>Cuadros de diálogo, de uno en uno: WinUI lanza una excepción si se abren dos a la vez.</summary>
internal static class Dialogs
{
    private static readonly SemaphoreSlim One = new(1, 1);

    public static async Task<ContentDialogResult> ShowAsync(FrameworkElement owner, string title, object content, string primary, string? secondary = null, string close = "Cancelar", bool destructive = false, Action<ContentDialog>? setup = null)
    {
        await One.WaitAsync();
        try
        {
            // Al arrancar, la ventana puede no estar montada todavía.
            if (!owner.IsLoaded)
            {
                var ready = new TaskCompletionSource();
                owner.Loaded += (_, _) => ready.TrySetResult();
                if (!owner.IsLoaded) await ready.Task;
            }
            var d = new ContentDialog { XamlRoot = owner.XamlRoot, RequestedTheme = owner.ActualTheme, Title = title, Content = content, PrimaryButtonText = primary, SecondaryButtonText = secondary ?? "", CloseButtonText = close, DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary };
            setup?.Invoke(d);
            return await d.ShowAsync();
        }
        finally { One.Release(); }
    }

    public static async Task<bool> ConfirmAsync(FrameworkElement owner, string title, string text, string action, bool destructive = true) =>
        await ShowAsync(owner, title, Ui.Text(text, wrap: true), action, destructive: destructive) == ContentDialogResult.Primary;

    public static async Task<string?> AskAsync(FrameworkElement owner, string title, string value, string placeholder, string action)
    {
        var box = new TextBox { Text = value, PlaceholderText = placeholder };
        box.SelectAll();
        var r = await ShowAsync(owner, title, box, action, setup: d =>
        {
            void Update() => d.IsPrimaryButtonEnabled = box.Text.Trim().Length > 0;
            box.TextChanged += (_, _) => Update();
            Update();
        });
        return r == ContentDialogResult.Primary ? box.Text.Trim() : null;
    }
}

/// <summary>Coloca los elementos en línea y salta de renglón al llegar al borde.</summary>
internal sealed partial class WrapPanel : Panel
{
    public double Gap { get; set; } = 4;
    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size available) => Flow(available.Width, measure: true);
    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size final) { Flow(final.Width, measure: false); return final; }

    private Windows.Foundation.Size Flow(double width, bool measure)
    {
        double x = 0, y = 0, line = 0, widest = 0;
        foreach (var c in Children)
        {
            if (measure) c.Measure(new(width, double.PositiveInfinity));
            var s = c.DesiredSize;
            if (x > 0 && x + s.Width > width) { x = 0; y += line + Gap; line = 0; }
            // El último (el campo de texto) aprovecha lo que queda del renglón.
            if (!measure) c.Arrange(new(x, y, ReferenceEquals(c, Children[^1]) ? Math.Max(s.Width, width - x) : s.Width, s.Height));
            x += s.Width + Gap; line = Math.Max(line, s.Height); widest = Math.Max(widest, x);
        }
        return new(double.IsInfinity(width) ? widest : width, y + line);
    }
}

/// <summary>Divisor que se arrastra para repartir el espacio entre dos paneles.</summary>
internal sealed partial class Splitter : Grid
{
    private readonly bool _vertical;
    private double? _from;
    public event Action<double>? Dragged;
    public event Action? Finished;

    public Splitter(bool vertical)
    {
        _vertical = vertical;
        Background = new SolidColorBrush(Colors.Transparent);
        if (vertical) Width = 8; else Height = 8;
        var line = new Border { Style = Ui.Style("LineaStyle") };
        if (vertical) line.Width = 1; else line.Height = 1;
        Children.Add(line);
        ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(vertical ? Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast : Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth);
        PointerPressed += (_, e) => { if (CapturePointer(e.Pointer)) _from = At(e); };
        PointerMoved += (_, e) => { if (_from is { } f) { var now = At(e); _from = now; Dragged?.Invoke(now - f); } };
        PointerReleased += (_, e) => ReleasePointerCapture(e.Pointer);
        PointerCaptureLost += (_, _) => { if (_from is null) return; _from = null; Finished?.Invoke(); };
    }
    private double At(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) { var p = e.GetCurrentPoint(null).Position; return _vertical ? p.X : p.Y; }
}
