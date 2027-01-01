using System.Net.NetworkInformation;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Mailto.Core;

/// <summary>Fachada para la interfaz: cuentas, acciones, envío y aplazados.</summary>
public sealed partial class MailService : IAsyncDisposable
{
    public MailStore Store { get; }
    public CredentialProvider Credentials { get; }
    /// <summary>Se emite en hilos de fondo.</summary>
    public event Action<MailEvent>? Event;

    private readonly Dictionary<string, AccountEngine> _engines = [];
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _kick = new(0);
    private Task? _outbox;
    /// <summary>Modo demostración y pruebas: nunca abre conexiones.</summary>
    private readonly bool _offline;

    public MailService(string directory, ISecretStore secrets, bool offline = false)
    {
        Store = new MailStore(directory);
        Credentials = new CredentialProvider(secrets);
        _offline = offline;
    }

    private void Emit(MailEvent e) => Event?.Invoke(e);
    private List<AccountEngine> Engines { get { lock (_gate) return [.. _engines.Values]; } }

    public async Task StartAsync()
    {
        Store.FlushLocal(ignoreDelay: true); // lo que quedó por confirmar al cerrar
        if (_offline) return;
        foreach (var a in Store.Accounts().Where(a => a.IsEnabled)) await LaunchAsync(a);
        _outbox = Task.Run(OutboxLoopAsync);
        NetworkChange.NetworkAvailabilityChanged += OnNetwork;
    }

    private void OnNetwork(object? s, NetworkAvailabilityEventArgs e) { if (e.IsAvailable) _ = ReconnectAsync(); }

    /// <summary>Tras recuperar la red o despertar el equipo, las conexiones viejas no sirven.</summary>
    public async Task ReconnectAsync()
    {
        await Task.WhenAll(Engines.Select(e => e.RestartAsync()));
        Kick();
    }

    private async Task LaunchAsync(Account a)
    {
        await RemoveEngineAsync(a.Id);
        var e = new AccountEngine(a, Store, Credentials, () => Store.Value<List<MailRule>>("rules") ?? [], Emit);
        lock (_gate) _engines[a.Id] = e;
        e.Start();
    }

    private async Task RemoveEngineAsync(string id)
    {
        AccountEngine? old;
        lock (_gate) _engines.Remove(id, out old);
        if (old is not null) await old.StopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetwork;
        _stop.Cancel();
        Kick();
        await Task.WhenAll(Engines.Select(e => e.StopAsync()));
        if (_outbox is not null) try { await _outbox.WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
        Store.Dispose();
    }

    // Cuentas

    /// <summary>Comprueba entrada y salida antes de guardar nada.</summary>
    public async Task VerifyAsync(Account a, CancellationToken ct = default)
    {
        try { using var c = await AccountEngine.ConnectAsync(a, Credentials, ct); await c.DisconnectAsync(true, ct); }
        catch (Exception e) { throw Tag(e, "Entrada (IMAP)"); }
        try { using var c = await ConnectSmtpAsync(a, ct); await c.DisconnectAsync(true, ct); }
        catch (Exception e) { throw Tag(e, "Salida (SMTP)"); }
    }

    private static Exception Tag(Exception raw, string part) => MailException.From(raw) is MailException { Kind: MailErrorKind.Connection or MailErrorKind.Authentication or MailErrorKind.Server } m
        ? new MailException(m.Kind, $"{part}: {m.Detail}", raw) : MailException.From(raw);

    private async Task<SmtpClient> ConnectSmtpAsync(Account a, CancellationToken ct)
    {
        var c = new SmtpClient { Timeout = 60_000, CheckCertificateRevocation = false };
        if (a.AllowInvalidCertificate) c.ServerCertificateValidationCallback = (_, _, _, _) => true;
        try
        {
            var cred = await Credentials.GetAsync(a, smtp: true);
            await c.ConnectAsync(a.Smtp.Host, a.Smtp.Port, a.Smtp.Security.Options(), ct);
            if (cred.IsAccessToken) await c.AuthenticateAsync(new SaslMechanismOAuth2(a.SmtpUser, cred.Secret), ct);
            else if (c.Capabilities.Contains(SmtpCapability.Authentication)) await c.AuthenticateAsync(a.SmtpUser, cred.Secret, ct);
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    public async Task SaveAsync(Account a)
    {
        Store.Save(a);
        if (_offline) return;
        if (a.IsEnabled) await LaunchAsync(a); else await RemoveEngineAsync(a.Id);
    }

    public async Task RemoveAsync(string accountId)
    {
        await RemoveEngineAsync(accountId);
        Store.DeleteAccount(accountId);
        Credentials.Forget(accountId);
    }

    private AccountEngine? Find(string id) { lock (_gate) return _engines.GetValueOrDefault(id); }
    private AccountEngine Engine(string id) => Find(id) ?? throw new MailException(MailErrorKind.Connection, _offline ? "modo de demostración" : "la cuenta está desactivada");
    public AccountStatus Status(string id) => Find(id)?.Status ?? new(AccountState.Idle);

    // Lectura

    public Task RefreshAsync() => Task.WhenAll(Engines.Select(async e =>
    {
        if (e.Status.State is AccountState.Offline or AccountState.NeedsLogin or AccountState.Idle) { await e.RestartAsync(); return; }
        try { await e.SyncAllAsync(); } catch (MailException) { } // el bucle de la cuenta informa y reintenta
    }));

    public async Task OpenAsync(long folderId)
    {
        if (Store.Folder(folderId) is { } f && Find(f.AccountId) is { } e) try { await e.SyncAsync(folderId); } catch (MailException) { }
    }

    public async Task<byte[]> BodyAsync(MessageSummary m) => Store.Body(m.Id) ?? await Engine(m.AccountId).BodyAsync(m.Id);
    public async Task<int> LoadOlderAsync(long folderId) => Store.Folder(folderId) is { } f && !f.IsLocal() ? await Engine(f.AccountId).LoadOlderAsync(folderId) : 0;

    /// <summary>Busca en el servidor lo que no está descargado. Sin carpeta concreta, mira en las principales de cada cuenta.</summary>
    public async Task<int> SearchServerAsync(string text, long? folderId)
    {
        var e = new SearchExpression(text);
        if (folderId is { } id && Store.Folder(id) is { } one) return one.IsLocal() ? 0 : await Engine(one.AccountId).SearchServerAsync(e, id);
        var total = 0;
        foreach (var eng in Engines)
        {
            var folders = Store.Folders(eng.Account.Id);
            var targets = folders.Where(f => f.Role == FolderRole.All).Take(1).ToList();
            if (targets.Count == 0) targets = folders.Where(f => f.Role is FolderRole.Inbox or FolderRole.Sent or FolderRole.Archive).ToList();
            foreach (var f in targets) total += await eng.SearchServerAsync(e, f.Id);
        }
        return total;
    }

    // Acciones

    /// <summary>Tiempo para deshacer archivar, mover y eliminar.</summary>
    public static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(6);

    public void SetFlags(IEnumerable<long> ids, bool add, MessageFlags flags)
    {
        Store.SetFlags(ids, add, flags);
        foreach (var e in Engines) e.ScheduleFlush(TimeSpan.Zero);
    }

    /// <summary>Devuelve los identificadores con los que deshacer.</summary>
    public List<long> Move(IEnumerable<long> ids, Folder folder, TimeSpan? undo = null)
    {
        var w = undo ?? UndoWindow;
        var ops = Store.Move(Store.Messages(ids).Where(m => m.AccountId == folder.AccountId && m.FolderId != folder.Id).Select(m => m.Id).ToList(), folder.Path, w);
        Find(folder.AccountId)?.ScheduleFlush(w);
        return ops;
    }

    public async Task<List<long>> MoveAsync(IEnumerable<long> ids, FolderRole role, TimeSpan? undo = null)
    {
        List<long> ops = [];
        foreach (var g in Store.Messages(ids).GroupBy(m => m.AccountId))
        {
            if (g.Key == LocalStore.AccountId) throw new MailException(MailErrorKind.Storage, "los mensajes de las carpetas locales ya están fuera del buzón; muévelos a otra carpeta local o devuélvelos a una cuenta");
            var target = Store.Folder(g.Key, role);
            if (target is null && role == FolderRole.Archive) target = Store.Folder(g.Key, FolderRole.All) ?? Store.Folder(g.Key, await Engine(g.Key).ArchivePathAsync());
            if (target is null) throw new MailException(MailErrorKind.NotFound, "la carpeta de destino en esta cuenta");
            ops.AddRange(Move(g.Select(m => m.Id), target, undo));
        }
        return ops;
    }

    /// <summary>A la papelera; si ya estaba en ella, borrado definitivo.</summary>
    public List<long> Delete(IEnumerable<long> ids, bool permanently = false, TimeSpan? undo = null)
    {
        var w = undo ?? UndoWindow;
        List<long> ops = [];
        foreach (var g in Store.Messages(ids).GroupBy(m => m.AccountId))
        {
            var trash = Store.Folder(g.Key, FolderRole.Trash);
            var direct = g.ToLookup(m => permanently || trash is null || m.FolderId == trash.Id, m => m.Id);
            if (direct[true].Any()) ops.AddRange(Store.Expunge(direct[true].ToList(), w));
            if (trash is not null && direct[false].Any()) ops.AddRange(trash.IsLocal() ? Store.Relocate(direct[false], trash, w) : Store.Move(direct[false].ToList(), trash.Path, w));
            FlushSoon([g.Key], w);
        }
        return ops;
    }

    public void Undo(IEnumerable<long> ops) => Store.Undo(ops);
    public void Snooze(IEnumerable<long> ids, DateTimeOffset? until) { Store.Snooze(ids, until); Kick(); }
    public async Task RunRulesAsync() { foreach (var e in Engines) await e.RunRulesOnInboxAsync(); }

    public Task CreateFolderAsync(string name, string accountId, Folder? parent) =>
        accountId == LocalStore.AccountId ? Task.Run(() => Store.CreateLocalFolder(name, parent)) : Engine(accountId).CreateFolderAsync(name, parent);
    public Task RenameFolderAsync(Folder f, string name) => f.IsLocal() ? Task.Run(() => Store.RenameLocalFolder(f, name)) : Engine(f.AccountId).RenameFolderAsync(f, name);
    public Task DeleteFolderAsync(Folder f) => f.IsLocal() ? Task.Run(() => Store.DeleteLocalFolder(f)) : Engine(f.AccountId).DeleteFolderAsync(f);

    // Borradores

    /// <summary>Guarda el borrador en el servidor y retira la versión anterior.</summary>
    public async Task SaveDraftAsync(Draft d)
    {
        if (Store.Account(d.AccountId) is not { } a) return;
        Store.SaveDraft(d);
        await Engine(a.Id).AppendAsync(MimeBuilder.Build(d, a.DisplayName, includeBcc: true), FolderRole.Drafts, MessageFlags.Draft | MessageFlags.Seen);
        Store.DeleteDraft(d.Id);
        if (d.ServerDraftRow is { } old) Delete([old], permanently: true, undo: TimeSpan.Zero);
    }

    public void DiscardDraft(Draft d)
    {
        Store.DeleteDraft(d.Id);
        if (d.ServerDraftRow is { } old) Delete([old], undo: TimeSpan.Zero);
    }

    // Envío

    public void Send(Draft d, DateTimeOffset at)
    {
        if (!d.AllRecipients.Any()) throw new MailException(MailErrorKind.InvalidRecipient, "añade al menos un destinatario");
        Store.Queue(d, at);
        Kick();
    }

    public Draft? CancelSend(string id) => Store.CancelSend(id);

    /// <summary>Despierta el planificador, que duerme hasta el próximo envío o aplazado.</summary>
    private void Kick() => _kick.Release();

    private async Task OutboxLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var wait = TimeSpan.FromSeconds(60);
            try
            {
                while (!_stop.IsCancellationRequested && Store.ClaimDue() is { } item) await DeliverAsync(item);
                var woke = Store.WakeSnoozed();
                if (woke.Count > 0)
                {
                    Emit(new MailEvent.SnoozeEnded(woke));
                    foreach (var e in Engines) e.ScheduleFlush(TimeSpan.Zero);
                }
                // Tope de 60 s: tras suspender el equipo, los relojes de espera pueden retrasarse.
                foreach (var next in new[] { Store.NextSend(), Store.NextSnooze() })
                    if (next is { } n && n - DateTimeOffset.UtcNow < wait) wait = n - DateTimeOffset.UtcNow;
            }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException) { Emit(new MailEvent.Error("Error de almacenamiento: " + e.Message)); }
            if (wait < TimeSpan.FromMilliseconds(200)) wait = TimeSpan.FromMilliseconds(200);
            try { await _kick.WaitAsync(wait, _stop.Token); while (_kick.CurrentCount > 0) _kick.Wait(0); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Indica si el contenido del mensaje llegó a transmitirse.</summary>
    private sealed class Progress : ITransferProgress
    {
        public bool Started { get; private set; }
        public void Report(long bytesTransferred, long totalSize) => Started = true;
        public void Report(long bytesTransferred) => Started = true;
    }

    private async Task DeliverAsync(OutboxItem item)
    {
        var d = item.Draft;
        var progress = new Progress();
        try
        {
            var a = Store.Account(d.AccountId) ?? throw new MailException(MailErrorKind.NotFound, "la cuenta de envío");
            var message = MimeBuilder.Build(d, a.DisplayName);
            using var smtp = await ConnectSmtpAsync(a, default);
            var recipients = d.AllRecipients.DistinctBy(r => r.Email.ToLowerInvariant()).Select(r => new MimeKit.MailboxAddress("", r.Email)).ToList();
            await smtp.SendAsync(message, new MimeKit.MailboxAddress("", d.FromAddress), recipients, default, progress);
            // Desde aquí el mensaje ha salido: ningún fallo posterior puede provocar un segundo envío.
            Store.SendSucceeded(item.Id);
            Emit(new MailEvent.Sent(d));
            try { await smtp.DisconnectAsync(true); } catch (Exception) { }
            await AfterSendAsync(d, message, a);
        }
        catch (Exception raw)
        {
            var e = MailException.From(raw);
            DateTimeOffset? retry = null;
            var text = e.Message;
            if (progress.Started && raw is not SmtpCommandException) text = "Se cortó la conexión al terminar. Comprueba en Enviados si salió antes de reintentar.";
            else if (raw is SmtpCommandException { ErrorCode: SmtpErrorCode.RecipientNotAccepted, Mailbox: { } box }) text = new MailException(MailErrorKind.InvalidRecipient, $"{box.Address} ({raw.Message})").Message;
            else if (e is MailException { Kind: MailErrorKind.Connection }) retry = DateTimeOffset.UtcNow.AddMinutes(1);
            Store.SendFailed(item.Id, text, retry);
            if (retry is null) Emit(new MailEvent.Error($"No se envió «{d.Subject}»: {text}"));
        }
    }

    private async Task AfterSendAsync(Draft d, MimeKit.MimeMessage message, Account a)
    {
        try
        {
            Store.Learn(d.AllRecipients);
            if (d.OriginalMessageRow is { } row && d.Kind is DraftKind.Reply or DraftKind.ReplyAll or DraftKind.Forward)
                SetFlags([d.OriginalMessageRow!.Value], true, d.Kind == DraftKind.Forward ? MessageFlags.Forwarded : MessageFlags.Answered);
            if (d.ServerDraftRow is { } old) Delete([old], permanently: true, undo: TimeSpan.Zero);
            if (a.AppendSent) await Engine(a.Id).AppendAsync(message, FolderRole.Sent, MessageFlags.Seen);
            else if (Store.Folder(a.Id, FolderRole.Sent) is { } sent) await OpenAsync(sent.Id);
        }
        catch (Exception e) { Emit(new MailEvent.Error("El mensaje se envió, pero no se pudo guardar la copia en Enviados: " + MailException.From(e).Message)); }
    }
}
