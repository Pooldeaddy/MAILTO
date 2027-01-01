using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace Mailto.App.Views;

/// <summary>
/// WebView2 encerrado: solo muestra las páginas que genera la app, servidas desde una dirección ficticia. No navega, no abre ventanas,
/// no descarga ni concede permisos. Lo que pide la página llega por <see cref="Message"/>.
/// </summary>
internal sealed partial class WebHost : Grid
{
    // NavigateToString no admite más de 2 MB, y un correo con fotos incrustadas los supera.
    private const string Origin = "https://mailto.invalid/";
    private static Task<CoreWebView2Environment>? _environment;

    private readonly WebView2 _web = new();
    private Task<bool>? _ready;
    private string _html = "";
    private int _number;
    private TaskCompletionSource? _loaded;
    public event Action<string>? Message;

    public WebHost()
    {
        Children.Add(_web);
        ActualThemeChanged += (_, _) => _web.DefaultBackgroundColor = Theming.Background(this);
    }

    private async Task<bool> PrepareAsync()
    {
        try
        {
            _environment ??= CoreWebView2Environment.CreateWithOptionsAsync("", Path.Combine(App.DataFolder, "WebView2"), new CoreWebView2EnvironmentOptions()).AsTask();
            var env = await _environment;
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception e)
        {
            App.Log(e);
            _environment = null;
            Children.Clear();
            var help = Ui.Column(8, Ui.Text("Falta WebView2, el componente de Windows que muestra los mensajes.", wrap: true), Ui.Link("Descargarlo de Microsoft", () => _ = Windows.System.Launcher.LaunchUriAsync(new("https://developer.microsoft.com/microsoft-edge/webview2/"))));
            help.HorizontalAlignment = HorizontalAlignment.Center; help.VerticalAlignment = VerticalAlignment.Center;
            Children.Add(help);
            return false;
        }
        var core = _web.CoreWebView2;
        var s = core.Settings;
        s.AreDevToolsEnabled = false;
        s.AreHostObjectsAllowed = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        s.AreDefaultScriptDialogsEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.IsStatusBarEnabled = true; // enseña el destino real de cada enlace
        s.IsBuiltInErrorPageEnabled = false;
        _web.DefaultBackgroundColor = Theming.Background(this);

        core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.Document);
        core.WebResourceRequested += (c, e) =>
        {
            var body = e.Request.Uri == Origin + _number ? Encoding.UTF8.GetBytes(_html) : [];
            e.Response = c.Environment.CreateWebResourceResponse(new MemoryStream(body).AsRandomAccessStream(), body.Length > 0 ? 200 : 404, body.Length > 0 ? "OK" : "Not Found", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
        };
        core.NavigationStarting += (_, e) => e.Cancel = e.Uri != Origin + _number;
        core.FrameNavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith("about:", StringComparison.Ordinal);
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.WebMessageReceived += (_, e) => { if (e.Source.StartsWith(Origin, StringComparison.Ordinal)) Message?.Invoke(e.WebMessageAsJson); };
        // Al cambiar deprisa de mensaje también avisa la carga anterior, ya cancelada: esa no cuenta.
        ulong current = 0;
        core.NavigationStarting += (_, e) => { if (!e.Cancel) current = e.NavigationId; };
        core.NavigationCompleted += (_, e) => { if (e.NavigationId == current) _loaded?.TrySetResult(); };
        core.ProcessFailed += (sender, e) => { if (e.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited) DispatcherQueue.TryEnqueue(() => _ = ShowAsync(_html)); };
        return true;
    }

    /// <param name="keepScroll">Conserva la posición al volver a pintar la misma conversación.</param>
    public async Task ShowAsync(string html, bool keepScroll = false)
    {
        var mine = ++_number;
        _html = html;
        if (!await (_ready ??= PrepareAsync()) || mine != _number) return;
        // Una página a medio cargar puede no contestar nunca: solo se pregunta a una ya cargada, y con un límite.
        var y = "0";
        if (keepScroll && _loaded is { Task.IsCompleted: true })
        {
            var ask = RunAsync("scrollY");
            if (await Task.WhenAny(ask, Task.Delay(300)) == ask) y = await ask;
            if (mine != _number) return;
        }
        var loaded = _loaded = new();
        _web.CoreWebView2.Navigate(Origin + mine);
        await Task.WhenAny(loaded.Task, Task.Delay(10_000));
        if (mine == _number && double.TryParse(y, System.Globalization.CultureInfo.InvariantCulture, out var at) && at > 0) await RunAsync($"setTimeout(()=>scrollTo(0,{y}),50)");
    }

    public async Task<string> RunAsync(string script)
    {
        if (_ready is null || !await _ready) return "null";
        try { return await _web.CoreWebView2.ExecuteScriptAsync(script); } catch (Exception e) { App.Log(e); return "null"; }
    }

    public async Task PrintAsync() { if (_ready is not null && await _ready) _web.CoreWebView2.ShowPrintUI(CoreWebView2PrintDialogKind.System); }
    public void FocusPage() => _web.Focus(FocusState.Programmatic);
    /// <summary>Libera el proceso del navegador al cerrar la ventana.</summary>
    public void Close() => _web.Close();
}
