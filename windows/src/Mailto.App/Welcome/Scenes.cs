using System.Numerics;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mailto.App.Welcome;

/// <summary>Piezas de muestra con el aspecto de la app.</summary>
internal static class Pieces
{
    public static Brush? Accent => Application.Current.Resources["AccentFillColorDefaultBrush"] as Brush;

    /// <summary>Se distingue sobre el cuadro tanto en claro como en oscuro; el borde de los menús, no.</summary>
    public static Brush Edge => new SolidColorBrush(Windows.UI.Color.FromArgb(80, 128, 128, 128));

    /// <summary>Fondo opaco del tema, recortado para que lo que se desliza no se salga.</summary>
    public static Border Card(double width, double height, UIElement content) => new()
    {
        Style = Ui.Style("FlotanteStyle"), BorderBrush = Edge, CornerRadius = new(8), Width = width, Height = height, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Child = new Grid { Children = { content }, Clip = new RectangleGeometry { Rect = new(0, 0, width - 2, height - 2) } },
    };

    public const double RowHeight = 54;
    public static Border Row(string who, string subject, string time, string? color = null, bool unread = true, UIElement? mark = null)
    {
        var from = new MailAddress(who, who + "@ejemplo.com");
        var face = new Border { Width = 30, Height = 30, CornerRadius = new(15), Background = Ui.Brush(Formatting.AvatarColor(from)), VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Text = Formatting.Initials(from), FontSize = 11, Foreground = Ui.Brush("#FFFFFF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        var left = Ui.Row(10, color is null ? null : new Border { Width = 3, Height = 30, CornerRadius = new(1.5), Background = Ui.Brush(color), VerticalAlignment = VerticalAlignment.Center }, face);
        var text = Ui.Column(1, Ui.Text(who, 13, bold: unread), Ui.Text(subject, 12, dim: true));
        text.VerticalAlignment = VerticalAlignment.Center;
        var line = Ui.Columns(10, (Ui.Auto, left), (Ui.Star, text), (Ui.Auto, mark ?? new Grid()), (Ui.Auto, Ui.Text(time, 12, dim: true)));
        line.Padding = new(14, 0, 14, 0);
        return new Border { Style = Ui.Style("FlotanteStyle"), BorderBrush = Edge, CornerRadius = new(0), BorderThickness = new(0, 0, 0, 1), Height = RowHeight, VerticalAlignment = VerticalAlignment.Top, Child = line };
    }

    public static Border Toast(string text)
    {
        var undo = Ui.Text("Deshacer", 13, bold: true);
        undo.Style = Ui.Style("AcentoStyle");
        return new Border { Style = Ui.Style("FlotanteStyle"), BorderBrush = Edge, CornerRadius = new(6), Padding = new(16, 8, 16, 9), Child = Ui.Row(10, Ui.Text(text, 13), undo), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Opacity = 0 };
    }

    // Dibujos para elegir

    private const double W = 132, H = 82;
    private static Border Bar(double width, Brush? fill, double opacity = 1, double height = 4) => new() { Width = width, Height = height, CornerRadius = new(height / 2), Background = fill, Opacity = opacity, HorizontalAlignment = HorizontalAlignment.Left };

    public static FrameworkElement Theme(AppTheme t)
    {
        static Grid Mini(bool dark)
        {
            var ink = Ui.Brush(dark ? "#FFFFFF" : "#000000");
            var side = Ui.Column(6, [.. Enumerable.Range(0, 4).Select(i => Bar(20, i == 0 ? Accent : ink, i == 0 ? 1 : 0.22))]);
            side.Padding = new(7, 13, 7, 0);
            var list = Ui.Column(8, [.. Enumerable.Range(0, 4).Select(i => Ui.Row(5, new Border { Width = 9, Height = 9, CornerRadius = new(4.5), Background = ink, Opacity = 0.28 }, Bar(i % 2 == 0 ? 62 : 48, ink, 0.22)))]);
            list.Padding = new(10, 11, 0, 0);
            return new Grid { Width = W, Height = H, Background = Ui.Brush(dark ? "#202020" : "#FAFAFA"), Children = { Ui.Columns(0, (new(34), new Grid { Background = Ui.Brush(dark ? "#2E2E2E" : "#EDEDED"), Children = { side } }), (Ui.Star, list)) } };
        }
        if (t != AppTheme.System) return Framed(Mini(t == AppTheme.Dark));
        var half = Mini(true);
        half.Clip = new RectangleGeometry { Rect = new(W / 2, 0, W / 2, H) };
        return Framed(new Grid { Children = { Mini(false), half } });
    }

    public static FrameworkElement Layout(ReadingLayout l)
    {
        var ink = Ui.Brush("#808080");
        FrameworkElement List(int n) { var c = Ui.Column(6, [.. Enumerable.Range(0, n).Select(_ => { var b = Bar(0, ink, 0.55); b.Width = double.NaN; b.HorizontalAlignment = HorizontalAlignment.Stretch; return b; })]); c.Padding = new(9); return c; }
        var lines = Ui.Column(5, Bar(40, Accent, height: 5), Bar(56, Accent, 0.5));
        lines.Padding = new(8);
        var reader = new Grid { Children = { new Border { Background = Accent, Opacity = 0.2 }, lines } };
        var all = l switch { ReadingLayout.Right => Ui.Columns(0, (new(50), List(6)), (Ui.Star, reader)), ReadingLayout.Bottom => Ui.Rows((new(40), List(3)), (Ui.Star, reader)), _ => new Grid { Children = { List(6) } } };
        (all.Width, all.Height) = (W, H);
        return Framed(all);
    }

    private static Border Framed(Grid picture)
    {
        picture.CornerRadius = new(4);
        return new() { Style = Ui.Style("FlotanteStyle"), BorderBrush = Edge, CornerRadius = new(5), Child = picture };
    }
}

/// <summary>
/// Un guion corto que se repite mientras la página está a la vista. Sin efectos de animación en Windows, enseña solo la imagen final.
/// Cada paso fija el estado completo, y las transiciones de los elementos lo suavizan: pare donde pare, siempre queda bien.
/// </summary>
internal abstract partial class Scene : Grid, IScene
{
    protected Scene() { Width = 460; Height = 270; }
    /// <summary>Segundos antes de cada paso.</summary>
    protected abstract double[] Steps { get; }
    /// <summary>Paso que mejor lo resume, para mostrarlo quieto.</summary>
    protected abstract int Best { get; }
    protected abstract void Show(int step);
    /// <summary>Vuelve al principio con todo ya fuera de la vista.</summary>
    protected virtual void Rewind() { }

    public async void Play(CancellationToken ct)
    {
        try
        {
            Rewind();
            Show(0);
            if (Motion.Reduced) { Show(Best); return; }
            while (true)
            {
                for (var i = 0; i < Steps.Length; i++) { await Task.Delay(TimeSpan.FromSeconds(Steps[i]), ct); Show(i + 1); }
                await Task.Delay(2600, ct);
                Show(0);
                await Task.Delay(500, ct);
                Rewind();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { App.Log(e); }
    }
}

/// <summary>Los mensajes de tres cuentas llegan y se reúnen en una lista.</summary>
internal sealed partial class UnifiedScene : Scene
{
    private static readonly (string Name, string Glyph, string Color)[] Accounts = [("Trabajo", "\uE821", "#0A84FF"), ("Personal", "\uE80F", "#30A14E"), ("Tienda", "\uE719", "#E8710A")];
    private static readonly (string Who, string Subject, string Time, int Account)[] Mail = [("Lucía Ferrer", "Presupuesto aprobado", "8:30", 0), ("Mamá", "¿Venís el domingo?", "8:57", 1), ("Pedidos", "Nuevo pedido n.º 1042", "9:20", 2), ("Marcos Gil", "Acta de la reunión", "9:41", 0)];
    private readonly List<(Border Fill, Grid All)> _chips = [];
    private readonly List<Border> _rows = [];

    public UnifiedScene()
    {
        var chips = Ui.Column(14);
        chips.VerticalAlignment = VerticalAlignment.Center;
        foreach (var (name, glyph, color) in Accounts)
        {
            var label = Ui.Row(8, Ui.Icon(glyph, 14), Ui.Text(name, 13, bold: true));
            (label.HorizontalAlignment, label.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
            ((FontIcon)label.Children[0]).Foreground = ((TextBlock)label.Children[1]).Foreground = Ui.Brush(color);
            var fill = new Border { CornerRadius = new(20), Background = Ui.Brush(color) }.Smooth(250);
            var all = new Grid { Width = 108, Height = 40, CenterPoint = new(54, 20, 0), Children = { fill, label } }.Smooth(250);
            _chips.Add((fill, all));
            chips.Children.Add(all);
        }
        var list = new Grid();
        foreach (var (who, subject, time, account) in Mail) { var r = Pieces.Row(who, subject, time, Accounts[account].Color); _rows.Add(r); list.Children.Add(r); }
        Children.Add(Ui.Columns(22, (Ui.Auto, chips), (Ui.Star, Pieces.Card(320, 236, list))));
    }

    protected override double[] Steps => [0.5, 0.6, 0.6, 0.6];
    protected override int Best => 4;
    protected override void Rewind() { foreach (var r in _rows) { r.Still(); r.Opacity = 0; r.Translation = new(-120, 0, 0); r.Smooth(); } }
    protected override void Show(int step)
    {
        // El más reciente, arriba; los demás bajan un puesto.
        for (var i = 0; i < _rows.Count; i++)
        {
            _rows[i].Opacity = step > i ? 1 : 0;
            if (step > i) _rows[i].Translation = new(0, (float)Pieces.RowHeight * (step - 1 - i), 0);
        }
        for (var a = 0; a < _chips.Count; a++)
        {
            var on = step > 0 && Mail[step - 1].Account == a;
            _chips[a].Fill.Opacity = on ? 0.3 : 0.13;
            _chips[a].All.Scale = on ? new(1.06f, 1.06f, 1) : Vector3.One;
        }
    }
}

/// <summary>Una fila se archiva, sale el aviso para deshacer y otra se destaca.</summary>
internal sealed partial class TidyScene : Scene
{
    private readonly Border _first, _gone, _behind, _toast = Pieces.Toast("Archivado");
    private readonly Border[] _rest;
    private readonly FontIcon _star = Ui.Icon(Glyph.StarFill, 13);

    public TidyScene()
    {
        _star.Foreground = Ui.Brush("#E8710A");
        _first = Pieces.Row("Lucía Ferrer", "Presupuesto aprobado", "9:41", mark: _star);
        _gone = Pieces.Row("Boletín de viajes", "Escapadas para el puente", "9:12");
        _rest = [Pieces.Row("Marcos Gil", "Acta de la reunión", "8:30", unread: false), Pieces.Row("Ana Prieto", "Fotos del taller", "Ayer", unread: false)];
        var icon = Ui.Icon(Glyph.Archive, 18);
        icon.Foreground = Ui.Brush("#FFFFFF");
        _behind = new() { Background = Ui.Brush("#30A14E"), Height = Pieces.RowHeight, Width = 92, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Child = icon };
        Children.Add(Pieces.Card(400, 226, new Grid { Children = { _behind, _gone, _rest[0], _rest[1], _first } }));
        _toast.Margin = new(0, 0, 0, 6);
        Children.Add(_toast);
        foreach (var e in new UIElement[] { _behind, _gone, _rest[0], _rest[1], _star, _toast }) e.Smooth();
        _star.CenterPoint = new(7, 7, 0);
    }

    protected override double[] Steps => [0.9, 0.8, 1.0];
    protected override int Best => 3;
    protected override void Show(int step)
    {
        const float h = (float)Pieces.RowHeight;
        var archived = step >= 2;
        _gone.Translation = new(step == 0 ? 0 : archived ? -400 : -92, h, 0);
        _gone.Opacity = archived ? 0 : 1;
        _behind.Translation = new(0, h, 0);
        _behind.Opacity = step == 1 ? 1 : 0;
        for (var i = 0; i < _rest.Length; i++) _rest[i].Translation = new(0, h * (i + (archived ? 1 : 2)), 0);
        _toast.Opacity = archived ? 1 : 0;
        _toast.Translation = new(0, archived ? 0 : 20, 0);
        _star.Opacity = step >= 3 ? 1 : 0;
        _star.Scale = step >= 3 ? Vector3.One : new(0.4f, 0.4f, 1);
    }
}

/// <summary>El mensaje se escribe, sale volando y queda la opción de recuperarlo.</summary>
internal sealed partial class ComposeScene : Scene
{
    private readonly Border _card, _toast = Pieces.Toast("Enviando…");
    private readonly List<Border> _lines = [];
    private readonly StackPanel _signature;
    private readonly Grid _send;

    public ComposeScene()
    {
        var plane = Ui.Icon(Glyph.Send, 14);
        plane.Foreground = Ui.Brush("#FFFFFF");
        _send = new Grid { Width = 32, Height = 32, CenterPoint = new(16, 16, 0), Children = { new Border { CornerRadius = new(16), Background = Pieces.Accent }, plane } }.Smooth(150);
        var chip = new Grid { Children = { new Border { CornerRadius = new(11), Background = Pieces.Accent, Opacity = 0.2 }, new Border { Padding = new(10, 2, 10, 3), Child = Ui.Text("Lucía Ferrer", 13) } }, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var text = Ui.Column(12);
        foreach (var w in new[] { 300, 260, 180 })
        {
            var line = new Border { Width = w, Height = 9, CornerRadius = new(4.5), Background = Ui.Brush("#808080"), HorizontalAlignment = HorizontalAlignment.Left, Child = null };
            _lines.Add(line);
            text.Children.Add(line);
        }
        var logo = new Grid { Width = 34, Height = 34, Children = { new Border { CornerRadius = new(7), Background = Pieces.Accent }, new TextBlock { Text = "EE", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = Ui.Brush("#FFFFFF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } } };
        _signature = Ui.Row(10, logo, new Border { Width = 2, Height = 30, Background = Pieces.Accent }, Ui.Column(0, Ui.Text("Alex Demo", 13, bold: true), Ui.Text("Estudio Ejemplo", 12, dim: true))).Smooth();
        var body = Ui.Rows((Ui.Auto, Ui.Columns(10, (Ui.Auto, Ui.Text("Para", 13, dim: true)), (Ui.Star, chip), (Ui.Auto, _send))), (Ui.Auto, new Border { Height = 1, Margin = new(0, 12, 0, 14), Style = Ui.Style("LineaStyle") }), (Ui.Star, text), (Ui.Auto, _signature));
        body.Padding = new(16);
        _card = Pieces.Card(400, 226, body);
        _card.CenterPoint = new(200, 113, 0);
        Children.Add(_card);
        _toast.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(_toast.Smooth());
    }

    protected override double[] Steps => [0.5, 0.35, 0.35, 0.45, 1.5];
    protected override int Best => 4;
    protected override void Rewind()
    {
        _card.Still(); _card.Scale = Vector3.One; _card.Translation = Vector3.Zero; _card.Smooth(420); _card.Opacity = 1;
        foreach (var l in _lines) { l.Still(); l.Scale = new(0.001f, 1, 1); l.Opacity = 0; l.Smooth(); }
    }
    protected override void Show(int step)
    {
        var sent = step >= 5;
        for (var i = 0; i < _lines.Count; i++) if (step > i) { _lines[i].Opacity = 0.35; _lines[i].Scale = Vector3.One; } else _lines[i].Opacity = 0;
        _signature.Opacity = step >= 4 ? 1 : 0;
        _signature.Translation = new(0, step >= 4 ? 0 : 8, 0);
        _send.Scale = sent ? new(0.85f, 0.85f, 1) : Vector3.One;
        // Vuelve a aparecer en Rewind, ya en su sitio.
        if (sent) { _card.Opacity = 0; _card.Scale = new(0.75f, 0.75f, 1); _card.Translation = new(60, -90, 0); }
        _toast.Opacity = sent ? 1 : 0;
        _toast.Translation = new(0, sent ? 0 : 24, 0);
    }
}
