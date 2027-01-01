using Mailto.App.Settings;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Mailto.App.Welcome;

/// <summary>Asistente del primer arranque: qué hace Mailto, a tu gusto y tu primera cuenta. Se puede volver a abrir desde Configuración.</summary>
internal sealed class WelcomeDialog
{
    private enum Page { Hello, Unified, Tidy, Compose, Taste, Account, Done }

    private readonly AppModel _m;
    private readonly FrameworkElement _owner;
    private readonly Grid _root = new(), _stage = new();
    private readonly StackPanel _dots = new() { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _back, _skip, _next;
    private readonly HyperlinkButton _omit;
    private readonly Dictionary<Page, FrameworkElement> _pages = [];
    private AccountForm _form = null!;
    private ContentDialog _d = null!;
    private CancellationTokenSource? _scene;
    private Page _page;
    private string? _added;

    public WelcomeDialog(AppModel m, FrameworkElement owner)
    {
        (_m, _owner) = (m, owner);
        _back = Ui.Button("Atrás", Back);
        _skip = Ui.Button("Ahora no", () => { if (_added is not null) Go(Page.Done); else _d.Hide(); });
        _omit = Ui.Link("Omitir la presentación", () => Go(Page.Account));
        _next = Ui.Button("Empezar", Next, accent: true);
        _next.MinWidth = 120;
        foreach (var _ in Enum.GetValues<Page>()) _dots.Children.Add(new Border { Height = 7, Width = 7, CornerRadius = new(3.5) });
        var footer = new Grid { Padding = new(24, 0, 24, 24), Children = { _dots } };
        var left = Ui.Row(0, _back, _omit); left.HorizontalAlignment = HorizontalAlignment.Left;
        var right = Ui.Row(8, _skip, _next); right.HorizontalAlignment = HorizontalAlignment.Right;
        footer.Children.Add(left);
        footer.Children.Add(right);
        _root.Children.Add(Ui.Rows((Ui.Star, _stage), (Ui.Auto, footer)));

        NewForm();
        _root.KeyDown += (_, e) =>
        {
            // Los botones ya atienden Intro; desde un campo de texto equivale a continuar.
            if (e.Key == VirtualKey.Enter && e.OriginalSource is TextBox or PasswordBox && _next.IsEnabled) Next();
            else if (e.Key == VirtualKey.Right && e.OriginalSource is Button && _page < Page.Taste) Go(_page + 1);
            else if (e.Key == VirtualKey.Left && e.OriginalSource is Button && _page is > Page.Hello and < Page.Account) Go(_page - 1);
            else return;
            e.Handled = true;
        };
    }

    public async Task ShowAsync()
    {
        await Dialogs.ShowAsync(_owner, "", _root, "", close: "", setup: d =>
        {
            _d = d;
            d.Title = null;
            d.Resources["ContentDialogMaxWidth"] = 720d;
            d.Resources["ContentDialogPadding"] = new Thickness(0);
            _root.Height = Math.Clamp(_owner.XamlRoot.Size.Height - 48, 360, 580);
            _root.Width = Math.Min(720, Math.Max(480, _owner.XamlRoot.Size.Width - 48));
            AutomationProperties.SetName(d, "Bienvenida a Mailto");
            Go(Page.Hello, first: true);
        });
        _scene?.Cancel();
        _form.Cancel();
        _m.Remember(p => p.WelcomeSeen = true);
    }

    // Pasos

    private void Next()
    {
        if (_page == Page.Account) _form.Next();
        else if (_page == Page.Done) _d.Hide();
        else Go(_page + 1);
    }
    private void Back() { if (_page == Page.Account && _form.IsSecond) _form.Back(); else { if (_page == Page.Account) _form.Cancel(); Go(_page - 1); } }

    private void Go(Page to, bool first = false)
    {
        if (to == _page && !first) return;
        var way = to > _page ? 1 : -1;
        if (!first && _pages.TryGetValue(_page, out var old))
        {
            // La que sale se apaga antes de que la otra se lea, para que los textos no se pisen.
            var leaving = _page;
            old.IsHitTestVisible = false;
            Motion.Leave(old, dx: -70 * way, ms: 130, then: () => { if (_page != leaving) _stage.Children.Remove(old); });
        }
        _scene?.Cancel();
        _scene = new();
        _page = to;
        // El final depende de la cuenta recién añadida: se crea cada vez. Las demás se conservan, con lo que se haya escrito.
        if (to == Page.Done && _pages.Remove(to, out var stale)) _stage.Children.Remove(stale);
        if (!_pages.TryGetValue(to, out var page)) _pages[to] = page = Build(to);
        page.IsHitTestVisible = true;
        if (!_stage.Children.Contains(page)) _stage.Children.Add(page);
        if (!first) Motion.Enter(page, dx: 90 * way, ms: 340, delay: 100);
        if (page is IScene s) s.Play(_scene.Token);
        Buttons();
        if (to != Page.Account) _next.DispatcherQueue.TryEnqueue(() => _next.Focus(FocusState.Programmatic));
        if (!first) FrameworkElementAutomationPeer.CreatePeerForElement(_next)?.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, Title(to), "paso");
    }

    private void Buttons()
    {
        _back.Visibility = _page is Page.Hello or Page.Done ? Visibility.Collapsed : Visibility.Visible;
        _omit.Visibility = _page == Page.Hello ? Visibility.Visible : Visibility.Collapsed;
        _skip.Visibility = _page == Page.Account ? Visibility.Visible : Visibility.Collapsed;
        _next.Content = _page switch { Page.Hello => "Empezar", Page.Account => _form.NextText, Page.Done => "Abrir la bandeja", _ => "Continuar" };
        _next.IsEnabled = _page != Page.Account || _form.CanContinue;
        for (var i = 0; i < _dots.Children.Count; i++)
        {
            var dot = (Border)_dots.Children[i];
            var on = i == (int)_page;
            dot.Width = on ? 20 : 7;
            dot.Background = on ? Pieces.Accent : Ui.Brush("#808080");
            dot.Opacity = on ? 1 : 0.4;
        }
        AutomationProperties.SetName(_dots, $"Paso {(int)_page + 1} de {_dots.Children.Count}");
    }

    private string Title(Page p) => p switch
    {
        Page.Hello => "Te damos la bienvenida a Mailto", Page.Unified => "Todas tus cuentas, una sola bandeja", Page.Tidy => "Una bandeja despejada en dos clics", Page.Compose => "Escribe con red de seguridad",
        Page.Taste => "Déjalo a tu gusto", Page.Account => _m.Accounts.Count == 0 ? "Tu primera cuenta" : "Añade otra cuenta", _ => "Todo listo",
    };

    private FrameworkElement Build(Page p) => p switch
    {
        Page.Hello => Hello(),
        Page.Unified => new FeaturePage(new UnifiedScene(), Title(p), "Gmail, Outlook, iCloud, Yahoo o el correo de tu empresa. Cada una con su color, y juntas o por separado cuando quieras."),
        Page.Tidy => new FeaturePage(new TidyScene(), Title(p), "Archiva con un clic, pospón lo que no toca hoy, fija lo importante y deja que las reglas ordenen el resto. Y si te equivocas, lo deshaces."),
        Page.Compose => new FeaturePage(new ComposeScene(), Title(p), "Unos segundos para arrepentirte de cada envío, mensajes programados, plantillas y firmas con tu logotipo."),
        Page.Taste => Taste(),
        Page.Account => Account(),
        _ => Done(),
    };

    // Páginas

    private FrameworkElement Hello()
    {
        var icon = new Image { Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new(Path.ChangeExtension(Native.IconPath, ".png"))), Width = 128, Height = 128 };
        var text = Heading(Title(Page.Hello), "Tu correo, rápido y a tu manera. En un minuto lo tienes en marcha.", 30);
        var c = Ui.Column(26, icon, text);
        c.VerticalAlignment = VerticalAlignment.Center;
        Motion.Enter(icon, dy: 22, ms: 520);
        Motion.Enter(text, dy: 14, ms: 420, delay: 180);
        return c;
    }

    private static StackPanel Heading(string title, string text, double size = 26)
    {
        TextBlock h = Ui.Text(title, size, bold: true, wrap: true), t = Ui.Text(text, 15, dim: true, wrap: true);
        h.TextAlignment = t.TextAlignment = TextAlignment.Center;
        t.MaxWidth = 540;
        AutomationProperties.SetHeadingLevel(h, AutomationHeadingLevel.Level1);
        return Ui.Column(8, h, t);
    }

    /// <summary>Una escena animada y lo que explica.</summary>
    private sealed partial class FeaturePage : StackPanel, IScene
    {
        private readonly Scene _scene;
        public FeaturePage(Scene scene, string title, string text)
        {
            _scene = scene;
            (Spacing, Padding, VerticalAlignment) = (26, new(24, 24, 24, 0), VerticalAlignment.Center);
            scene.HorizontalAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetAccessibilityView(scene, AccessibilityView.Raw);
            Children.Add(scene);
            Children.Add(Heading(title, text));
        }
        public void Play(CancellationToken ct) => _scene.Play(ct);
    }

    private FrameworkElement Taste()
    {
        var c = Ui.Column(24, Heading(Title(Page.Taste), "Se aplica al momento, y siempre puedes cambiarlo en Configuración."));
        (c.Padding, c.VerticalAlignment) = (new(24, 24, 24, 0), VerticalAlignment.Center);
        c.Children.Add(Choices(Enum.GetValues<AppTheme>(), () => _m.Prefs.Theme, t => t.Title(), Pieces.Theme, t =>
        {
            _m.ChangePrefs(p => p.Theme = t);
            _d.RequestedTheme = _owner.ActualTheme; // el cuadro no hereda el tema de la ventana
        }));
        c.Children.Add(Choices(Enum.GetValues<ReadingLayout>(), () => _m.Prefs.Layout, l => l == ReadingLayout.Hidden ? "Solo la lista" : "Lectura " + l.Title().ToLowerInvariant(), Pieces.Layout, l => _m.ChangePrefs(p => p.Layout = l)));
        return c;
    }

    private static StackPanel Choices<T>(IEnumerable<T> all, Func<T> now, Func<T, string> title, Func<T, FrameworkElement> picture, Action<T> set) where T : struct, Enum
    {
        var row = Ui.Row(16);
        row.HorizontalAlignment = HorizontalAlignment.Center;
        var marks = new List<(T Value, Border Ring, TextBlock Text, Button Button)>();
        void Mark()
        {
            foreach (var (v, ring, text, b) in marks)
            {
                var on = v.Equals(now());
                ring.BorderBrush = on ? Pieces.Accent : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                text.FontWeight = on ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
                AutomationProperties.SetName(b, title(v) + (on ? ", elegido" : ""));
            }
        }
        foreach (var v in all)
        {
            var ring = new Border { Child = picture(v), BorderThickness = new(2), Padding = new(3), CornerRadius = new(9) };
            var text = Ui.Text(title(v), 13);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            var b = new Button { Content = Ui.Column(6, ring, text), Style = Ui.Style("SubtleButtonStyle"), Padding = new(6) };
            b.Click += (_, _) => { set(v); Mark(); };
            marks.Add((v, ring, text, b));
            row.Children.Add(b);
        }
        Mark();
        return row;
    }

    private FrameworkElement Account()
    {
        var head = Heading(Title(Page.Account), "Escribe tu dirección y Mailto se encarga del resto.");
        head.Margin = new(24, 34, 24, 22);
        return Ui.Rows((Ui.Auto, head), (Ui.Star, _form));
    }

    private FrameworkElement Done()
    {
        var check = new CheckMark();
        var bell = Ui.Switch(_m.Prefs.Notifications, v => _m.ChangePrefs(p => p.Notifications = v));
        var app = Native.IsDefaultMailApp ? (FrameworkElement)Ui.Icon("\uE73E") : Ui.Button("Elegir…", () => { Native.RegisterAsMailApp(); _ = Launcher.LaunchUriAsync(new("ms-settings:defaultapps?registeredAppUser=Mailto")); });
        var more = Ui.Button("Añadir otra", () => { NewForm(); Go(Page.Account); });
        var c = Ui.Column(18, check, Heading(Title(Page.Done), _added is null ? "Ya puedes empezar a usar Mailto." : _added + " ya está descargando tu correo. Los mensajes irán apareciendo solos."),
            Ui.Column(4, Ui.Card("Avisarme de los mensajes nuevos", null, bell), Ui.Card("Usar Mailto para los enlaces de correo", Native.IsDefaultMailApp ? null : "Windows te pedirá que elijas Mailto en la lista.", app), Ui.Card("¿Tienes más cuentas?", "Se reúnen todas en la misma bandeja.", more)));
        c.Padding = new(80, 30, 80, 0);
        check.Draw();
        return c;
    }

    /// <summary>Cada cuenta empieza con el formulario en blanco.</summary>
    private void NewForm()
    {
        if (_pages.Remove(Page.Account, out var old)) _stage.Children.Remove(old);
        _form = new(_m) { Width = 460, HorizontalAlignment = HorizontalAlignment.Center };
        _form.Changed += Buttons;
        _form.Done += email => { _added = email; Go(Page.Done); };
    }
}

internal interface IScene { void Play(CancellationToken ct); }

/// <summary>El círculo aparece y la marca se dibuja.</summary>
internal sealed partial class CheckMark : Grid
{
    public CheckMark()
    {
        (Width, Height, HorizontalAlignment) = (84, 84, HorizontalAlignment.Center);
        Children.Add(new Border { CornerRadius = new(42), Background = Ui.Brush("#30A14E") });
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
    }

    public void Draw()
    {
        Motion.Enter(this, dy: 16, ms: 380, delay: 120);
        var ink = new Grid();
        Children.Add(ink);
        var c = ElementCompositionPreview.GetElementVisual(ink).Compositor;
        var v = c.CreateShapeVisual();
        v.Size = new(84);
        void Line(System.Numerics.Vector2 a, System.Numerics.Vector2 b, int delay, int ms)
        {
            var g = c.CreateLineGeometry();
            (g.Start, g.End) = (a, b);
            var s = c.CreateSpriteShape(g);
            s.StrokeBrush = c.CreateColorBrush(Microsoft.UI.Colors.White);
            s.StrokeThickness = 7;
            s.StrokeStartCap = s.StrokeEndCap = Microsoft.UI.Composition.CompositionStrokeCap.Round;
            v.Shapes.Add(s);
            if (Motion.Reduced) return;
            // Con longitud cero, los extremos redondeados dejarían un punto: hasta su turno, el trazo no existe.
            s.StrokeThickness = 0;
            var show = c.CreateScalarKeyFrameAnimation();
            show.InsertKeyFrame(0, 7); show.InsertKeyFrame(1, 7);
            var draw = c.CreateScalarKeyFrameAnimation();
            draw.InsertKeyFrame(0, 0); draw.InsertKeyFrame(1, 1, c.CreateLinearEasingFunction());
            show.Duration = draw.Duration = TimeSpan.FromMilliseconds(ms);
            show.DelayTime = draw.DelayTime = TimeSpan.FromMilliseconds(delay);
            s.StartAnimation("StrokeThickness", show);
            g.StartAnimation("TrimEnd", draw);
        }
        Line(new(25, 44), new(37, 56), 480, 110);
        Line(new(37, 56), new(60, 30), 590, 190);
        ElementCompositionPreview.SetElementChildVisual(ink, v);
    }
}
