using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Mailto.App.Settings;

/// <summary>Alta en dos pasos, dirección y acceso. No tiene botones: los pone quien la muestra (el cuadro de diálogo o el asistente).</summary>
internal sealed partial class AccountForm : Grid
{
    private readonly AccountSetup _s;
    private readonly StackPanel _body = new() { Spacing = 12 };
    private readonly ScrollViewer _scroll;
    private readonly InfoBar _error = new() { Severity = InfoBarSeverity.Error, IsClosable = false };
    private readonly TextBlock _busyText = Ui.Text("", dim: true);
    private readonly StackPanel _busy = new() { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
    private CancellationTokenSource? _work;
    private bool _showServers;

    public bool IsSecond { get; private set; }
    public bool CanContinue => _busy.Visibility == Visibility.Collapsed && (IsSecond ? _s.CanConnect : _s.CanDiscover);
    public string NextText => !IsSecond ? "Continuar" : _s.Auth == AuthMethod.Password ? "Conectar" : "Iniciar sesión";
    /// <summary>Cambia lo que deben mostrar los botones.</summary>
    public event Action? Changed;
    /// <summary>La cuenta funciona y está guardada.</summary>
    public event Action<string>? Done;

    public AccountForm(AppModel model)
    {
        _s = new(model) { Name = Environment.UserName };
        _busy.Children.Add(new ProgressRing { Width = 18, Height = 18, IsActive = true });
        _busy.Children.Add(_busyText);
        _scroll = new() { Content = _body, Padding = new(0, 0, 14, 0) };
        Children.Add(_scroll);
        Paint();
    }

    public void Next() { if (!CanContinue) return; if (IsSecond) Connect(); else Discover(); }
    public void Back() { Cancel(); IsSecond = false; Fail(null); Paint(); Motion.Enter(_body, dx: -32); }
    public void Cancel() => _work?.Cancel();

    private void Update() => Changed?.Invoke();
    private void Busy(string? text) { _busyText.Text = text ?? ""; _busy.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible; Update(); }
    private void Fail(string? text) { _error.Message = text ?? ""; _error.IsOpen = text is not null; if (text is not null) _error.StartBringIntoView(); }

    private void Paint()
    {
        _body.Children.Clear();
        // Arriba: con los servidores desplegados, al final quedarían fuera de la vista.
        _body.Children.Add(_error);
        _body.Children.Add(_busy);
        if (IsSecond) Credentials(); else Address();
        _scroll.ChangeView(null, 0, null, true);
        Update();
    }

    /// <summary>El cuadro elige por su cuenta el primer control, o «Cancelar», al abrirse: se corrige justo después.</summary>
    private void FocusOn(Control c) => c.Loaded += (_, _) => c.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => c.Focus(FocusState.Programmatic));

    private void Address()
    {
        var name = Ui.Input(_s.Name, "", v => _s.Name = v); name.Header = "Tu nombre";
        var email = Ui.Input(_s.Email, "nombre@empresa.com", v => { _s.Email = v; Update(); }); email.Header = "Correo electrónico";
        email.InputScope = new() { Names = { new(Microsoft.UI.Xaml.Input.InputScopeNameValue.EmailSmtpAddress) } };
        foreach (UIElement e in new UIElement[] { name, email, Ui.Text("Gmail, Outlook, Hotmail, iCloud, Yahoo y cuentas de empresa. Los servidores se detectan a partir del dominio.", 12, dim: true, wrap: true) }) _body.Children.Add(e);
        FocusOn(email);
    }

    private void Credentials()
    {
        _body.Children.Add(Ui.Column(2, Ui.Text(_s.Email, bold: true), Ui.Text(_s.Preset.Name, dim: true)));
        if (_s.Preset.Auth.Count > 1) _body.Children.Add(Ui.Combo(_s.Preset.Auth, _s.Auth, a => a == AuthMethod.Password ? "Contraseña de aplicación" : "Iniciar sesión en el navegador", a => { _s.Auth = a; Fail(null); Paint(); }));
        if (_s.Auth == AuthMethod.Password)
        {
            var p = new PasswordBox { Password = _s.Password, Header = "Contraseña" };
            p.PasswordChanged += (_, _) => { _s.Password = p.Password; Update(); };
            _body.Children.Add(p);
            FocusOn(p);
        }
        if (_s.Preset.Help is { } h) _body.Children.Add(Ui.Text(h, 12, dim: true, wrap: true));
        if (_s.Preset.HelpURL is { } u) _body.Children.Add(Ui.Link("Abrir la página de configuración", () => _ = Launcher.LaunchUriAsync(new(u))));
        if (_s.NeedsClient)
        {
            var id = Ui.Input(_s.ClientId, "", v => { _s.ClientId = v; Update(); }); id.Header = "Identificador de cliente";
            _body.Children.Add(Ui.Text($"{_s.ProviderName} exige que Mailto esté registrado con un identificador propio. Se hace una sola vez; los pasos están en docs/OAUTH.md.", 12, wrap: true));
            _body.Children.Add(id);
            if (_s.Auth == AuthMethod.OauthGoogle)
            {
                var secret = new PasswordBox { Password = _s.ClientSecret, Header = "Secreto de cliente" };
                secret.PasswordChanged += (_, _) => _s.ClientSecret = secret.Password;
                _body.Children.Add(secret);
            }
        }
        var warn = Ui.Text("Cualquiera en la red podría suplantar al servidor. Úsalo solo con un servidor propio.", 12, wrap: true);
        warn.Visibility = _s.AllowInvalidCertificate ? Visibility.Visible : Visibility.Collapsed;
        var servers = Ui.Column(12, new ServerFields("Entrada (IMAP)", _s.Imap, Update), new ServerFields("Salida (SMTP)", _s.Smtp, Update),
            Ui.Check("Aceptar certificados no válidos", _s.AllowInvalidCertificate, v => { _s.AllowInvalidCertificate = v; warn.Visibility = v ? Visibility.Visible : Visibility.Collapsed; }), warn);
        _body.Children.Add(new Expander { Header = "Servidores", Content = servers, IsExpanded = _showServers, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
    }

    private async void Discover()
    {
        Fail(null);
        var ct = (_work = new()).Token;
        Busy("Buscando la configuración…");
        try
        {
            var warning = await _s.DiscoverAsync(ct);
            if (ct.IsCancellationRequested) return;
            _showServers = warning is not null;
            IsSecond = true;
            Fail(warning);
            Paint();
            Motion.Enter(_body, dx: 32);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (!ct.IsCancellationRequested) Fail(e.Message); }
        finally { if (_work?.Token == ct) Busy(null); }
    }

    private async void Connect()
    {
        Fail(null);
        var ct = (_work = new()).Token;
        Busy("Conectando…");
        try
        {
            await _s.ConnectAsync(async u => await Launcher.LaunchUriAsync(u), t => DispatcherQueue.TryEnqueue(() => { if (!ct.IsCancellationRequested) Busy(t); }), ct);
            Native.BringToFront(App.Main);
            Done?.Invoke(_s.Email);
        }
        catch (OperationCanceledException) { }
        catch (Exception raw)
        {
            var e = MailException.From(raw);
            if (ct.IsCancellationRequested) return;
            if (e is MailException { Kind: MailErrorKind.Connection } && !_showServers) { _showServers = true; Paint(); }
            Fail(e.Message);
        }
        finally { if (_work?.Token == ct) Busy(null); }
    }
}

/// <summary>El alta en un cuadro de diálogo, para añadir más cuentas.</summary>
internal sealed class AddAccountDialog(AppModel model)
{
    public async Task ShowAsync(FrameworkElement owner)
    {
        var form = new AccountForm(model) { Width = 460, MaxHeight = 480 };
        var done = false;
        await Dialogs.ShowAsync(owner, "Añadir cuenta", form, "Continuar", setup: d =>
        {
            d.Resources["ContentDialogMaxWidth"] = 560d;
            void Buttons() { d.PrimaryButtonText = form.NextText; d.SecondaryButtonText = form.IsSecond ? "Atrás" : ""; d.IsPrimaryButtonEnabled = form.CanContinue; }
            form.Changed += Buttons;
            form.Done += _ => { done = true; d.Hide(); };
            // Los botones hacen trabajo asíncrono: el cuadro solo se cierra cuando la cuenta funciona.
            d.PrimaryButtonClick += (_, e) => { e.Cancel = true; form.Next(); };
            d.SecondaryButtonClick += (_, e) => { e.Cancel = true; form.Back(); };
            d.Closing += (_, e) => { if (!done && e.Result == ContentDialogResult.Primary) e.Cancel = true; };
            d.Closed += (_, _) => form.Cancel();
            Buttons();
        });
    }
}
