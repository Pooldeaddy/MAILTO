using Mailto.App.Views;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Mailto.App.Compose;

internal sealed partial class ComposeWindow : Window
{
    private readonly AppModel _m;
    private readonly Grid _root;
    private readonly EditorView _editor = new();
    private readonly RecipientBox _to, _cc, _bcc;
    private readonly TextBox _subject = new() { BorderThickness = new(0), PlaceholderText = "Asunto" };
    private readonly StackPanel _files = new() { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new(12, 8, 12, 8) };
    private readonly ScrollViewer _fileScroll;
    private readonly FontIcon _priority = Ui.Icon(Glyph.Important, 14);
    private readonly InfoBar _info = new() { IsClosable = true, Severity = InfoBarSeverity.Warning, Margin = new(12, 0, 12, 6) };
    private readonly DispatcherTimer _autosave = new() { Interval = TimeSpan.FromSeconds(2) };
    private Draft _d;
    private bool _changed, _finished, _loaded, _busy, _asking;
    private readonly bool _resumed;
    private Task _saving = Task.CompletedTask;
    private readonly TaskCompletionSource _ready = new();
    /// <summary>El texto ya está en el editor.</summary>
    public Task Ready => _ready.Task;

    public string DraftId => _d.Id;

    public ComposeWindow(AppModel m, Draft d)
    {
        (_m, _d) = (m, d);
        AppWindow.SetIcon(Native.IconPath);
        Native.Size(this, 860, 760, 520, 420);
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();

        List<Contact> Find(string t) => m.FindContacts(t);
        (_to, _cc, _bcc) = (new("Para", d.To, Find), new("Copia", d.Cc, Find), new("Copia oculta", d.Bcc, Find));
        foreach (var r in new[] { _to, _cc, _bcc }) r.Changed += () => { _changed = true; _info.IsOpen = false; };
        AutomationProperties.SetName(_subject, "Asunto");
        _subject.Text = d.Subject;
        // Como en Outlook: del asunto se pasa a escribir, no a los botones de formato.
        _subject.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Tab || Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
            e.Handled = true;
            _editor.FocusText();
        };
        // Lo que se retoma solo está en esta ventana; y el aviso de TextChanged llega con retraso, también por el texto inicial.
        _changed = _resumed = m.IsUnsaved(d.Id);
        var subject = d.Subject;
        _subject.TextChanged += (_, _) => { if (_subject.Text == subject) return; subject = _subject.Text; _changed = true; SetTitle(); };
        SetTitle();

        var fields = Ui.Column(0);
        if (m.Accounts.Sum(a => a.AllAddresses.Count()) > 1)
        {
            var all = m.Accounts.SelectMany(a => a.AllAddresses.Select(e => (a.Id, Email: e, Title: a.DisplayName.Length == 0 ? e : $"{a.DisplayName} <{e}>"))).ToList();
            var now = all.FirstOrDefault(x => x.Id == d.AccountId && x.Email.Equals(d.FromAddress, StringComparison.OrdinalIgnoreCase));
            fields.Children.Add(Field("De", Ui.Combo(all, now, x => x.Title, x => ChangeSender(x.Id, x.Email))));
        }
        FrameworkElement copy = Field("Cc", _cc), hidden = Field("Cco", _bcc);
        var showCopies = d.Cc.Count + d.Bcc.Count > 0;
        copy.Visibility = hidden.Visibility = showCopies ? Visibility.Visible : Visibility.Collapsed;
        var more = Ui.Link("Cc/Cco", () => { });
        more.Visibility = showCopies ? Visibility.Collapsed : Visibility.Visible;
        more.Click += (_, _) => { copy.Visibility = hidden.Visibility = Visibility.Visible; more.Visibility = Visibility.Collapsed; Motion.Enter(copy, dy: -8, ms: 180); Motion.Enter(hidden, dy: -8, ms: 180, delay: 40); DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, _cc.FocusBox); }; // recién mostrado aún no admite el foco
        fields.Children.Add(Field("Para", Ui.Columns(4, (Ui.Star, _to), (Ui.Auto, more))));
        fields.Children.Add(copy);
        fields.Children.Add(hidden);
        _priority.Foreground = Ui.Brush("#D13438");
        _priority.Tip("Prioridad alta");
        fields.Children.Add(Field("Asunto", Ui.Columns(4, (Ui.Star, _subject), (Ui.Auto, _priority))));

        _fileScroll = new() { Content = _files, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        UIElement quote = d.QuotedHtml.Length > 0 && d.Kind is DraftKind.Reply or DraftKind.ReplyAll ? Ui.Check("Incluir el mensaje original", d.IncludeQuote, v => { _d.IncludeQuote = v; _changed = true; }) : new Grid();
        ((FrameworkElement)quote).Margin = new(16, 0, 12, 4);

        _root = Ui.Rows((Ui.Auto, Toolbar()), (Ui.Auto, _info), (Ui.Auto, fields), (Ui.Star, _editor), (Ui.Auto, _fileScroll), (Ui.Auto, quote));
        _root.RequestedTheme = m.Prefs.Theme.Element();
        Native.TitleTheme(this, m.Prefs.Theme);
        _root.AllowDrop = true;
        _root.DragOver += (_, e) => { if (e.DataView.Contains(StandardDataFormats.StorageItems)) { e.AcceptedOperation = DataPackageOperation.Copy; e.DragUIOverride.Caption = "Adjuntar"; } };
        _root.Drop += async (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var hold = e.GetDeferral();
            try { await AttachAsync((await e.DataView.GetStorageItemsAsync()).Select(i => i.Path)); } catch (Exception x) { Warn(x.Message); } finally { hold.Complete(); }
        };
        Content = _root;
        PaintFiles();
        PaintPriority();

        var send = new KeyboardAccelerator { Key = VirtualKey.Enter, Modifiers = VirtualKeyModifiers.Control };
        send.Invoked += (_, e) => { e.Handled = true; TrySend(null); };
        _root.KeyboardAccelerators.Add(send);
        var plan = new KeyboardAccelerator { Key = VirtualKey.Enter, Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift };
        plan.Invoked += (_, e) => { e.Handled = true; Schedule(); };
        _root.KeyboardAccelerators.Add(plan);
        _root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

        _editor.Changed += () => { _changed = true; _autosave.Stop(); _autosave.Start(); };
        _editor.SendRequested += () => TrySend(null);
        _editor.ScheduleRequested += Schedule;
        // Copia local por si la app o el equipo se cierran de golpe.
        _autosave.Tick += async (_, _) => { _autosave.Stop(); if (_finished) return; var now = await CollectAsync(commit: false); if (!_finished) await (_saving = Task.Run(() => m.Store.SaveDraft(now))); };
        _root.Loaded += async (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            var reply = d.Kind is DraftKind.Reply or DraftKind.ReplyAll;
            await _editor.LoadAsync(d, m.Prefs.ComposeFontSize, reply, webImages: d.Kind != DraftKind.Edit && m.Signatures.Items.Any(s => s.Html.Contains("src=\"https:", StringComparison.OrdinalIgnoreCase)));
            if (!reply) _to.FocusBox();
            _ready.TrySetResult();
        };
        AppWindow.Closing += async (_, e) => { if (_finished) return; e.Cancel = true; await AskAndCloseAsync(); };
        Closed += (_, _) => { _autosave.Stop(); _editor.Close(); };
    }

    private void SetTitle() => Title = _subject.Text.Trim().Length == 0 ? "Mensaje nuevo" : _subject.Text;
    private void Warn(string text) { _info.Message = text; _info.IsOpen = true; }
    private void PaintPriority() => _priority.Visibility = _d.HighPriority ? Visibility.Visible : Visibility.Collapsed;

    private static FrameworkElement Field(string label, UIElement content)
    {
        var t = Ui.Text(label, dim: true);
        t.HorizontalAlignment = HorizontalAlignment.Right;
        var g = Ui.Columns(10, (new(54), t), (Ui.Star, content));
        g.Padding = new(12, 4, 12, 4);
        g.MinHeight = 40;
        return Ui.Column(0, g, new Border { Height = 1, Margin = new(76, 0, 12, 0), Style = Ui.Style("LineaStyle") });
    }

    private FrameworkElement Toolbar()
    {
        var send = Ui.Button("Enviar", () => TrySend(null), accent: true).Tip("Enviar (Ctrl+Intro)");
        send.Content = Ui.Row(8, Ui.Icon(Glyph.Send, 14), new TextBlock { Text = "Enviar" });
        var schedule = new DropDownButton { Content = Ui.Row(8, Ui.Icon(Glyph.Calendar, 14), new TextBlock { Text = "Programar" }), Flyout = Menus.Lazy(() => Menus.Schedule(_root, "Programar envío", d => TrySend(d))) }.Tip("Programar envío (Ctrl+Mayús+Intro)");
        var attach = Ui.IconButton(Glyph.Attach, "Adjuntar archivos", () => _ = PickAsync());
        var more = Ui.IconButton(Glyph.More, "Más opciones", () => { });
        more.Flyout = Menus.Lazy(Options);
        var signature = new DropDownButton { Content = "Firma", Flyout = Menus.Lazy(SignatureOptions) }.Tip("Firma de este mensaje");
        var bar = Ui.Row(6, send, schedule, attach, signature, more);
        bar.Padding = new(12, 10, 12, 8);
        return bar;
    }

    // Firma

    private void ChangeSender(string account, string address)
    {
        // Si llevaba la firma habitual de la otra cuenta, pasa a la de esta; si la eligió a mano, se respeta.
        var isReply = _d.Kind is DraftKind.Reply or DraftKind.ReplyAll or DraftKind.Forward;
        if (account != _d.AccountId && _d.Kind != DraftKind.Edit && _d.SignatureId == _m.Signatures.For(_d.AccountId, isReply)?.Id) SetSignature(_m.Signatures.For(account, isReply));
        _d = _d with { AccountId = account, FromAddress = address };
        _changed = true;
    }
    private void SetSignature(MailSignature? s) { _d.SignatureId = s?.Id; _changed = true; _editor.SetSignature(s?.Html ?? ""); }

    private IEnumerable<MenuFlyoutItemBase> SignatureOptions()
    {
        foreach (var i in Ui.Options("firma", _m.Signatures.Items.Select(s => (MailSignature?)s).Prepend(null), _m.Signatures.Items.FirstOrDefault(s => s.Id == _d.SignatureId), s => s is null ? "Ninguna" : s.Name, SetSignature)) yield return i;
        yield return new MenuFlyoutSeparator();
        yield return Ui.Item("Retocarla solo en este mensaje", Glyph.Edit, () => { _d.SignatureId = null; _editor.FreeSignature(); }, enabled: _d.SignatureId is not null);
        yield return Ui.Item("Crear o editar firmas…", Glyph.Settings, () => App.Main.OpenSettings("Firmas"));
    }

    private IEnumerable<MenuFlyoutItemBase> Options()
    {
        yield return Ui.Sub("Plantillas", null, _m.Prefs.Templates.Select(t => Ui.Item(t.Name, null, () => { if (_subject.Text.Length == 0) _subject.Text = t.Subject; _editor.Insert(t.Html); })));
        yield return Ui.Item("Guardar como plantilla", Glyph.Save, async () =>
        {
            var d = await CollectAsync();
            if (await Dialogs.AskAsync(_root, "Guardar como plantilla", d.Subject, "Nombre", "Guardar") is { } name) _m.Remember(p => p.Templates.Add(new() { Name = name, Subject = d.Subject, Html = d.BodyHtml }));
        });
        yield return new MenuFlyoutSeparator();
        yield return Ui.Toggle("Prioridad alta", _d.HighPriority, v => { _d.HighPriority = v; _changed = true; PaintPriority(); });
        yield return Ui.Toggle("Pedir confirmación de lectura", _d.RequestReceipt, v => { _d.RequestReceipt = v; _changed = true; });
        yield return new MenuFlyoutSeparator();
        yield return Ui.Item("Descartar borrador", Glyph.Delete, async () =>
        {
            if (_changed && !await Dialogs.ConfirmAsync(_root, "¿Descartar este mensaje?", "Se borra también el borrador guardado.", "Descartar")) return;
            _finished = true;
            _m.Discard(_d);
            Close();
        });
    }

    // Adjuntos

    private async Task PickAsync()
    {
        try { await AttachAsync((await new FileOpenPicker(AppWindow.Id) { FileTypeFilter = { "*" } }.PickMultipleFilesAsync()).Select(f => f.Path)); } catch (Exception e) { App.Log(e); Warn(e.Message); }
    }

    private async Task AttachAsync(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            var name = Path.GetFileName(p);
            if (Directory.Exists(p)) { Warn($"«{name}» es una carpeta. Comprímela antes de adjuntarla."); continue; }
            try { _d.Attachments.Add(new() { Filename = name, MimeType = MimeKit.MimeTypes.GetMimeType(name), Data = await File.ReadAllBytesAsync(p) }); _changed = true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { Warn($"No se pudo leer «{name}»: {e.Message}"); }
        }
        PaintFiles();
        _autosave.Stop(); _autosave.Start();
    }

    private readonly HashSet<string> _shownFiles = [];
    private void PaintFiles()
    {
        _files.Children.Clear();
        var list = _d.Attachments.Where(a => !ComposeHtml.IsInline(_d, a)).ToList();
        foreach (var a in list)
        {
            var remove = Ui.IconButton(Glyph.Cancel, "Quitar " + a.Filename, () => { _d.Attachments.Remove(a); _changed = true; PaintFiles(); }, 9);
            var name = Ui.Text(a.Filename, 13);
            name.MaxWidth = 240;
            var chip = new Border { Style = Ui.Style("TarjetaStyle"), Padding = new(10, 2, 2, 2), Child = Ui.Row(8, Ui.Icon(Glyph.Attach, 13), name, Ui.Text(Formatting.Size(a.Data.Length), 12, dim: true), remove) };
            _files.Children.Add(chip);
            if (_shownFiles.Add(a.Id)) Motion.Enter(chip, dy: 10, ms: 200);
        }
        var total = _d.Attachments.Sum(a => (long)a.Data.Length);
        if (total > 20_000_000) _files.Children.Add(Ui.Text($"⚠ {Formatting.Size(total)}: muchos servidores lo rechazarán", 13));
        _fileScroll.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Guardar y enviar

    /// <param name="commit">Da por terminado lo que se esté escribiendo en los destinatarios; el autoguardado no debe hacerlo.</param>
    private async Task<Draft> CollectAsync(bool commit = true)
    {
        if (commit) foreach (var r in new[] { _to, _cc, _bcc }) r.Commit();
        var html = _loaded ? await _editor.HtmlAsync() : null;
        _d = _d with { To = [.. _to.Items], Cc = [.. _cc.Items], Bcc = [.. _bcc.Items], Subject = _subject.Text };
        if (html is not null) _d = ComposeHtml.Collect(_d, html);
        return _d;
    }

    private bool _choosing;
    private async void Schedule()
    {
        if (_choosing) return;
        _choosing = true;
        try { if (await Menus.ScheduleDateAsync(_root, "Programar envío") is { } at) TrySend(at); } finally { _choosing = false; }
    }

    private async void TrySend(DateTimeOffset? at)
    {
        // Evita que dos pulsaciones seguidas lo envíen dos veces.
        if (_finished || _busy) return;
        _busy = true;
        try
        {
            var d = await CollectAsync();
            var (error, warning) = _m.CheckBeforeSending(d);
            if (error is not null) { Warn(error); return; }
            if (warning is not null && !await Dialogs.ConfirmAsync(_root, "¿Enviar de todos modos?", warning, "Enviar", destructive: false)) return;
            _finished = true;
            _root.IsHitTestVisible = false;
            // Primero despega y después se envía: el aviso y la bandeja de salida se dibujarían a mitad del vuelo y lo entrecortarían.
            // Guardado antes, para que no se pierda si la app se cierra justo entonces.
            await Task.Run(() => _m.Store.SaveDraft(d));
            var sent = false;
            void Send() { if (sent) return; sent = true; _m.Send(d, at); }
            Closed += (_, _) => Send();
            Flight.Out(this, _root, () => { Send(); Close(); });
        }
        catch (Exception e) { App.Log(e); Warn(e.Message); }
        finally { _busy = false; }
    }

    /// <summary>Al cerrar con algo escrito, decide el usuario: guardarlo en Borradores, descartarlo o seguir.</summary>
    private async Task AskAndCloseAsync()
    {
        if (_asking || _busy || _finished) return;
        _asking = true;
        try
        {
            var d = await CollectAsync();
            if (!HasNews(d)) { await DropAsync(); return; }
            // Un borrador que ya estaba guardado conserva su versión anterior si se descartan los cambios.
            var saved = d.ServerDraftRow is not null;
            var r = await Dialogs.ShowAsync(_root, saved ? "¿Guardar los cambios del borrador?" : "¿Guardar este mensaje como borrador?",
                Ui.Text(saved ? "Si los descartas, se conserva la versión anterior." : "Si lo descartas, se pierde lo que has escrito.", wrap: true),
                saved ? "Guardar cambios" : "Guardar borrador", saved ? "Descartar cambios" : "Descartar", "Seguir escribiendo");
            if (r == ContentDialogResult.Primary) await SaveAndCloseAsync(); else if (r == ContentDialogResult.Secondary) await DropAsync();
        }
        catch (Exception e) { App.Log(e); Warn(e.Message); }
        finally { _asking = false; }
    }

    private bool HasNews(Draft d) => _changed && (_resumed || d.Kind != DraftKind.New || d.AllRecipients.Any() || !string.IsNullOrWhiteSpace(d.Subject) || d.Attachments.Any(a => !ComposeHtml.IsInline(d, a))
        // Un mensaje nuevo en el que solo está la firma no tiene nada que guardar.
        || SignatureHtml.Without(d.BodyHtml) is var own && (own.Contains("<img", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(HtmlText.PlainText(own))));

    private async Task DropAsync()
    {
        if (_finished) return;
        _finished = true;
        _autosave.Stop();
        await _saving; // que la copia local no se escriba después de borrarla
        await _m.CloseComposeAsync(_d, changed: false);
        Close();
    }

    /// <summary>Guarda en local antes de cerrar y devuelve la tarea que lo sube al servidor.</summary>
    public async Task<Task> SaveAndCloseAsync()
    {
        if (_finished) return Task.CompletedTask;
        var d = await CollectAsync();
        if (_finished) return Task.CompletedTask;
        _finished = true;
        if (_changed) await Task.Run(() => _m.Store.SaveDraft(d));
        var upload = _m.CloseComposeAsync(d, _changed);
        Close();
        return upload;
    }
}
