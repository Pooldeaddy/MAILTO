using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Mailto.App;

/// <summary>
/// Movimiento de toda la app: corto, sin rebotes y siempre con un motivo. Si en Windows están desactivados los «Efectos de animación»,
/// desaparecen los desplazamientos y solo quedan fundidos.
/// </summary>
internal static class Motion
{
    private static readonly Windows.UI.ViewManagement.UISettings System = new();
    public static bool Reduced => !System.AnimationsEnabled;

    // Lo que se está moviendo en cada elemento, para que un movimiento nuevo sustituya al anterior.
    private static readonly ConditionalWeakTable<UIElement, Storyboard> Running = [];

    /// <summary>Entra desplazándose un poco. Un elemento aún sin montar no se toca hasta que lo está: nunca puede quedarse invisible.</summary>
    public static void Enter(FrameworkElement e, double dx = 0, double dy = 0, int ms = 240, int delay = 0)
    {
        if (e.IsLoaded) { Play(e, new(dx, dy), new(0, 0), 0, 1, ms, delay, null); return; }
        void Ready(object s, RoutedEventArgs a) { e.Loaded -= Ready; Play(e, new(dx, dy), new(0, 0), 0, 1, ms, delay, null); }
        e.Loaded += Ready;
    }

    /// <summary>Sale y después avisa. <paramref name="then"/> no se llama si otra animación lo interrumpe.</summary>
    public static void Leave(FrameworkElement e, double dx = 0, double dy = 0, int ms = 140, Action? then = null)
    {
        if (!e.IsLoaded) { then?.Invoke(); return; }
        Play(e, new(0, 0), new(dx, dy), e.Opacity, 0, ms, 0, then);
    }

    private static void Play(FrameworkElement e, Windows.Foundation.Point from, Windows.Foundation.Point to, double fade, double end, int ms, int delay, Action? then)
    {
        if (Running.TryGetValue(e, out var old)) { old.Stop(); Running.Remove(e); }
        if (Reduced) from = to = new(0, 0);
        if (e.RenderTransform is not TranslateTransform move) e.RenderTransform = move = new();
        // El valor de partida se fija también fuera de la animación: así el retraso no deja ver el estado final.
        (move.X, move.Y, e.Opacity) = (from.X, from.Y, fade);
        var ease = new CubicEase { EasingMode = end > 0 ? EasingMode.EaseOut : EasingMode.EaseIn };
        var s = new Storyboard { BeginTime = TimeSpan.FromMilliseconds(delay) };
        void Add(DependencyObject target, string property, double a, double b)
        {
            var d = new DoubleAnimation { From = a, To = b, Duration = TimeSpan.FromMilliseconds(ms), EasingFunction = ease };
            Storyboard.SetTarget(d, target);
            Storyboard.SetTargetProperty(d, property);
            s.Children.Add(d);
        }
        Add(e, "Opacity", fade, end);
        Add(move, "X", from.X, to.X);
        Add(move, "Y", from.Y, to.Y);
        void Finish()
        {
            if (!Running.TryGetValue(e, out var now) || !ReferenceEquals(now, s)) return;
            Running.Remove(e);
            (move.X, move.Y, e.Opacity) = (to.X, to.Y, end);
            s.Stop();
            then?.Invoke();
        }
        s.Completed += (_, _) => Finish();
        Running.AddOrUpdate(e, s);
        s.Begin();
        // Con la ventana minimizada las animaciones se detienen: nada debe quedarse a medias por eso.
        var limit = e.DispatcherQueue.CreateTimer();
        (limit.Interval, limit.IsRepeating) = (TimeSpan.FromMilliseconds(delay + ms + 500), false);
        limit.Tick += (_, _) => Finish();
        limit.Start();
    }

    /// <summary>A partir de aquí, los cambios de <c>Opacity</c>, <c>Translation</c> y <c>Scale</c> del elemento se suavizan solos.</summary>
    public static T Smooth<T>(this T e, int ms = 380) where T : UIElement
    {
        if (Reduced) return e;
        var t = TimeSpan.FromMilliseconds(ms);
        (e.OpacityTransition, e.TranslationTransition, e.ScaleTransition) = (new() { Duration = t }, new() { Duration = t }, new() { Duration = t });
        return e;
    }
    /// <summary>El próximo cambio será inmediato.</summary>
    public static T Still<T>(this T e) where T : UIElement { e.OpacityTransition = null; e.TranslationTransition = null; e.ScaleTransition = null; return e; }

    /// <summary>Marca un estado que acaba de activarse (destacado, fijado).</summary>
    public static void Pop(FrameworkElement e)
    {
        if (Reduced || !e.IsLoaded) return;
        var v = ElementCompositionPreview.GetElementVisual(e);
        v.CenterPoint = new((float)e.ActualWidth / 2, (float)e.ActualHeight / 2, 0);
        var a = v.Compositor.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(0, new(0.4f, 0.4f, 1));
        a.InsertKeyFrame(1, Vector3.One);
        a.Duration = TimeSpan.FromMilliseconds(220);
        v.StartAnimation("Scale", a);
    }

    /// <summary>Filas que entran, salen y se recolocan.</summary>
    public static TransitionCollection Rows => [new AddDeleteThemeTransition(), new RepositionThemeTransition()];
}

/// <summary>Anillo que se vacía mientras queda tiempo para deshacer.</summary>
internal sealed partial class CountdownRing : Grid
{
    public CountdownRing() { Width = Height = 16; VerticalAlignment = VerticalAlignment.Center; }

    public void Run(TimeSpan time)
    {
        ElementCompositionPreview.SetElementChildVisual(this, null);
        if (Motion.Reduced || time <= TimeSpan.Zero) { Visibility = Visibility.Collapsed; return; }
        Visibility = Visibility.Visible;
        var c = ElementCompositionPreview.GetElementVisual(this).Compositor;
        var circle = c.CreateEllipseGeometry();
        (circle.Center, circle.Radius) = (new(8), new(6.5f));
        var line = c.CreateSpriteShape(circle);
        line.StrokeBrush = c.CreateColorBrush(Theming.Parse(Theming.Page(this).Accent));
        line.StrokeThickness = 2;
        var v = c.CreateShapeVisual();
        v.Size = new(16);
        v.CenterPoint = new(8, 8, 0);
        v.RotationAngleInDegrees = -90; // empieza arriba, como un reloj
        v.Shapes.Add(line);
        ElementCompositionPreview.SetElementChildVisual(this, v);
        var a = c.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(0, 1);
        a.InsertKeyFrame(1, 0, c.CreateLinearEasingFunction());
        a.Duration = time;
        circle.StartAnimation("TrimEnd", a);
    }
}

/// <summary>El mensaje nuevo entra desde debajo de la pantalla y, al enviarlo, despega hacia arriba.</summary>
internal static class Flight
{
    /// <param name="ready">Se cumple cuando el contenido ya está cargado: hacerlo durante el vuelo lo entrecortaría.</param>
    public static void In(Window w, Task ready)
    {
        if (Motion.Reduced) { w.Activate(); return; }
        var home = w.AppWindow.Position;
        var from = Screen(w).Y + Screen(w).Height;
        Native.SystemTransitions(w, false); // la de Windows, al abrir, taparía esta
        w.AppWindow.Move(new(home.X, from));
        w.Activate();
        Run(w, 500, t => w.AppWindow.Move(new(home.X, (int)Math.Round(home.Y + (from - home.Y) * Math.Pow(1 - t, 3.5)))), () => Native.SystemTransitions(w, true), ready);
    }

    /// <summary>Arranca despacio, acelera y se pierde por arriba. <paramref name="then"/> se llama siempre.</summary>
    public static void Out(Window w, FrameworkElement content, Action then)
    {
        if (Motion.Reduced || w.AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Restored }) { Motion.Leave(content, dy: -48, ms: 170, then: then); return; }
        var home = w.AppWindow.Position;
        var distance = home.Y - Screen(w).Y + w.AppWindow.Size.Height + 40;
        Native.SystemTransitions(w, false);
        Run(w, 600, t => w.AppWindow.Move(new(home.X, (int)Math.Round(home.Y - distance * Math.Pow(t, 3)))), then);
    }

    private static Windows.Graphics.RectInt32 Screen(Window w) => Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(w.AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).OuterBounds;

    private static void Run(Window w, int ms, Action<double> step, Action then, Task? ready = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double last = -1, elapsed = 0;
        var calm = 0;
        var over = false;
        var limit = w.DispatcherQueue.CreateTimer();
        void Finish()
        {
            if (over) return;
            over = true;
            CompositionTarget.Rendering -= Frame;
            limit.Stop();
            then();
        }
        void Frame(object? s, object e)
        {
            var now = clock.Elapsed.TotalMilliseconds;
            var gap = last < 0 ? 1000 : now - last;
            last = now;
            // Cargar la ventana atasca unos fotogramas: se espera a que vayan seguidos, y un atasco a mitad pausa el movimiento en vez de saltárselo.
            if (now < 450 && ready is { IsCompleted: false }) return;
            if (calm < 2) { calm = gap < 40 ? calm + 1 : 0; if (now < 1200) return; calm = 2; }
            elapsed += Math.Min(gap, 34);
            var t = Math.Min(1, elapsed / ms);
            step(t);
            if (t >= 1) Finish();
        }
        (limit.Interval, limit.IsRepeating) = (TimeSpan.FromMilliseconds(ms + 3000), false);
        limit.Tick += (_, _) => { if (!over) step(1); Finish(); };
        w.Closed += (_, _) => { over = true; CompositionTarget.Rendering -= Frame; limit.Stop(); };
        CompositionTarget.Rendering += Frame;
        limit.Start();
    }
}

/// <summary>Icono que da vueltas mientras hay trabajo y acaba la vuelta que ha empezado.</summary>
internal sealed partial class SpinIcon : Grid
{
    private readonly FontIcon _icon;
    private readonly RotateTransform _turn = new();
    private Storyboard? _story;
    private bool _on, _moving;

    public SpinIcon(string glyph, double size)
    {
        _icon = Ui.Icon(glyph, size);
        _icon.RenderTransformOrigin = new(0.5, 0.5);
        _icon.RenderTransform = _turn;
        Children.Add(_icon);
    }

    public void Show(string glyph, bool spin)
    {
        // Con otro dibujo no se acaba la vuelta: saldría torcido.
        if (glyph != _icon.Glyph) { _story?.Stop(); _moving = false; }
        _icon.Glyph = glyph;
        _on = spin && !Motion.Reduced;
        if (_on) Turn();
    }

    private void Turn()
    {
        if (_moving || !IsLoaded) return;
        _moving = true;
        var a = new DoubleAnimation { From = 0, To = 360, Duration = TimeSpan.FromMilliseconds(800) };
        Storyboard.SetTarget(a, _turn);
        Storyboard.SetTargetProperty(a, "Angle");
        var s = _story = new Storyboard { Children = { a } };
        s.Completed += (_, _) => { if (_story != s) return; s.Stop(); _moving = false; if (_on) Turn(); };
        s.Begin();
    }
}
