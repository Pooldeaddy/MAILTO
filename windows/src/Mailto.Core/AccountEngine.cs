using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;

namespace Mailto.Core;

public enum AccountState { Idle, Connecting, Syncing, Online, Offline, NeedsLogin }
public sealed record AccountStatus(AccountState State, string Detail = "");

public abstract record MailEvent
{
    public sealed record StatusChanged(string AccountId, AccountStatus Status) : MailEvent;
    public sealed record NewMessages(IReadOnlyList<MessageSummary> List) : MailEvent;
    public sealed record SnoozeEnded(IReadOnlyList<MessageSummary> List) : MailEvent;
    public sealed record Sent(Draft Draft) : MailEvent;
    public sealed record Error(string Message) : MailEvent;
}

/// <summary>Sincroniza una cuenta. Usa una conexión para trabajar y otra que solo escucha avisos (IDLE) de la bandeja de entrada.</summary>
public sealed class AccountEngine(Account account, MailStore store, CredentialProvider credentials, Func<IReadOnlyList<MailRule>> rules, Action<MailEvent> emit)
{
    public Account Account { get; } = account;
    public AccountStatus Status { get; private set; } = new(AccountState.Idle);

    private readonly SemaphoreSlim _mutex = new(1, 1);
    private ImapClient? _client;
    private CancellationTokenSource? _stop;
    private Task _loop = Task.CompletedTask;

    public void Start()
    {
        if (_stop is not null) return;
        _stop = new CancellationTokenSource();
        var ct = _stop.Token;
        _loop = Task.Run(() => RunAsync(ct));
    }

    public async Task StopAsync()
    {
        if (_stop is not { } s) return;
        _stop = null;
        s.Cancel();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception e) when (e is OperationCanceledException or TimeoutException) { }
        // Si queda una operación en curso, ella misma verá caer la conexión.
        if (await _mutex.WaitAsync(TimeSpan.FromSeconds(2))) try { Drop(); } finally { _mutex.Release(); } else Drop();
        Set(new(AccountState.Idle));
    }

    public async Task RestartAsync() { await StopAsync(); Start(); }

    private void Set(AccountStatus s)
    {
        if (Status == s) return;
        Status = s;
        emit(new MailEvent.StatusChanged(Account.Id, s));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = 5.0;
        while (!ct.IsCancellationRequested)
        {
            double pause;
            try
            {
                await SyncAllAsync(ct);
                backoff = 5;
                await WaitForChangesAsync(ct);
                continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception raw)
            {
                if (ct.IsCancellationRequested) return;
                var e = MailException.From(raw);
                if (e is MailException { Kind: MailErrorKind.Authentication or MailErrorKind.OAuthNotConfigured }) { Set(new(AccountState.NeedsLogin, e.Message)); pause = 900; }
                else { Set(new(AccountState.Offline, e.Message)); pause = backoff; backoff = Math.Min(backoff * 2, 300); }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(pause), ct); } catch (OperationCanceledException) { return; }
        }
    }

    // Conexión

    internal static async Task<ImapClient> ConnectAsync(Account a, CredentialProvider credentials, CancellationToken ct)
    {
        // La cadena y el nombre del certificado se validan siempre; la consulta de revocación en línea falla en muchas redes y, como en los navegadores, no bloquea.
        var c = new ImapClient { Timeout = 60_000, CheckCertificateRevocation = false };
        if (a.AllowInvalidCertificate) c.ServerCertificateValidationCallback = (_, _, _, _) => true;
        try
        {
            var cred = await credentials.GetAsync(a);
            await c.ConnectAsync(a.Imap.Host, a.Imap.Port, a.Imap.Security.Options(), ct);
            if (cred.IsAccessToken) await c.AuthenticateAsync(new SaslMechanismOAuth2(a.ImapUser, cred.Secret), ct);
            else await c.AuthenticateAsync(a.ImapUser, cred.Secret, ct);
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    private void Drop() { try { _client?.Dispose(); } catch (Exception) { } _client = null; }

    /// <summary>Ejecuta en exclusiva sobre la conexión de trabajo; reintenta una vez si se había caído.</summary>
    private async Task<T> PerformAsync<T>(Func<ImapClient, Task<T>> body, CancellationToken ct)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            for (var retried = false; ; retried = true)
            {
                var had = _client is { IsConnected: true, IsAuthenticated: true };
                if (!had)
                {
                    Drop();
                    Set(new(AccountState.Connecting));
                    try { _client = await ConnectAsync(Account, credentials, ct); } catch (Exception e) when (e is not OperationCanceledException) { throw MailException.From(e); }
                }
                try { return await body(_client!); }
                catch (Exception raw)
                {
                    if (raw is OperationCanceledException) { Drop(); throw; } // una orden a medias deja la conexión inservible
                    var e = MailException.From(raw);
                    if (e is MailException { Kind: MailErrorKind.Connection })
                    {
                        Drop();
                        if (had && !retried && !ct.IsCancellationRequested) continue;
                    }
                    if (ReferenceEquals(e, raw)) throw;
                    throw e;
                }
            }
        }
        finally { _mutex.Release(); }
    }

    private Task<T> InFolderAsync<T>(string path, Func<IMailFolder, Task<T>> body, CancellationToken ct) => PerformAsync(async c =>
    {
        var f = await c.GetFolderAsync(path, ct);
        if (!f.IsOpen) await f.OpenAsync(FolderAccess.ReadWrite, ct);
        return await body(f);
    }, ct);

    private async Task WaitForChangesAsync(CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, Account.CheckIntervalMinutes));
        TimeSpan Left() => deadline - DateTimeOffset.UtcNow;
        if (_client?.Capabilities.Contains(ImapCapability.Idle) != true || store.Folder(Account.Id, FolderRole.Inbox) is not { } inbox)
        {
            await Task.Delay(Left(), ct);
            return;
        }
        using var c = await ConnectAsync(Account, credentials, ct);
        var f = await c.GetFolderAsync(inbox.Path, ct);
        CancellationTokenSource? done = null;
        var changed = false;
        void Wake(object? s, EventArgs e) { changed = true; try { done?.Cancel(); } catch (ObjectDisposedException) { } }
        await f.OpenAsync(FolderAccess.ReadOnly, ct);
        f.CountChanged += Wake; f.MessageExpunged += Wake; f.MessageFlagsChanged += Wake;
        // Algo pudo llegar entre la sincronización y la escucha.
        await SyncAsync(inbox.Id, ct);
        while (Left() > TimeSpan.Zero)
        {
            using (done = new CancellationTokenSource(Left() < TimeSpan.FromMinutes(9) ? Left() : TimeSpan.FromMinutes(9)))
                if (!changed) await c.IdleAsync(done.Token, ct);
            done = null;
            if (!changed) continue;
            changed = false;
            await SyncAsync(inbox.Id, ct);
            await PrefetchAsync(inbox.Id, 20, ct);
        }
    }

    // Sincronización

    private static readonly (FolderAttributes, FolderRole)[] Attributes =
    [
        (FolderAttributes.Inbox, FolderRole.Inbox), (FolderAttributes.Drafts, FolderRole.Drafts), (FolderAttributes.Sent, FolderRole.Sent), (FolderAttributes.Archive, FolderRole.Archive),
        (FolderAttributes.Junk, FolderRole.Junk), (FolderAttributes.Trash, FolderRole.Trash), (FolderAttributes.All, FolderRole.All), (FolderAttributes.Flagged, FolderRole.Flagged),
    ];
    private static readonly Dictionary<string, FolderRole> Names = new()
    {
        ["drafts"] = FolderRole.Drafts, ["borradores"] = FolderRole.Drafts, ["draft"] = FolderRole.Drafts,
        ["sent"] = FolderRole.Sent, ["sent items"] = FolderRole.Sent, ["sent messages"] = FolderRole.Sent, ["sent mail"] = FolderRole.Sent, ["enviados"] = FolderRole.Sent, ["elementos enviados"] = FolderRole.Sent,
        ["archive"] = FolderRole.Archive, ["archives"] = FolderRole.Archive, ["archivo"] = FolderRole.Archive, ["archivados"] = FolderRole.Archive,
        ["junk"] = FolderRole.Junk, ["spam"] = FolderRole.Junk, ["junk e-mail"] = FolderRole.Junk, ["junk email"] = FolderRole.Junk, ["correo no deseado"] = FolderRole.Junk, ["bulk mail"] = FolderRole.Junk,
        ["trash"] = FolderRole.Trash, ["papelera"] = FolderRole.Trash, ["deleted items"] = FolderRole.Trash, ["deleted messages"] = FolderRole.Trash, ["elementos eliminados"] = FolderRole.Trash,
    };

    /// <summary>Lo que declara el servidor manda; el nombre solo decide si ninguna carpeta tiene ya ese papel.</summary>
    internal static List<RemoteFolder> Roles(IEnumerable<(string Path, string Name, string Delimiter, FolderAttributes Attributes)> list)
    {
        var all = list.DistinctBy(f => f.Path).ToList();
        var role = new Dictionary<string, FolderRole>();
        var used = new HashSet<FolderRole>();
        foreach (var f in all)
        {
            var r = f.Path.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? FolderRole.Inbox : Attributes.Where(a => f.Attributes.HasFlag(a.Item1)).Select(a => a.Item2).FirstOrDefault(FolderRole.Other);
            if (r != FolderRole.Other && used.Add(r)) role[f.Path] = r;
        }
        foreach (var f in all.OrderBy(f => f.Path.Length))
            if (!role.ContainsKey(f.Path) && Names.TryGetValue(Text.Fold(f.Name), out var r) && used.Add(r)) role[f.Path] = r;
        return all.Select(f => new RemoteFolder(f.Path, f.Name, f.Delimiter, role.GetValueOrDefault(f.Path, FolderRole.Other), (f.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0)).ToList();
    }

    private Task<List<RemoteFolder>> ListAsync(CancellationToken ct) => PerformAsync(async c =>
    {
        List<IMailFolder> all = [c.Inbox];
        foreach (var ns in c.PersonalNamespaces.Concat(c.SharedNamespaces).Concat(c.OtherNamespaces))
            try { all.AddRange(await c.GetFoldersAsync(ns, false, ct)); }
            catch (ImapCommandException) when (!c.PersonalNamespaces.Contains(ns)) { } // un espacio compartido ilegible no impide ver el propio
        return Roles(all.Where(f => f.FullName.Length > 0).Select(f => (f.FullName, f.Name, f.DirectorySeparator == '\0' ? "" : f.DirectorySeparator.ToString(), f.Attributes)));
    }, ct);

    public async Task SyncAllAsync(CancellationToken ct = default)
    {
        var remote = await ListAsync(ct);
        Set(new(AccountState.Syncing));
        store.SyncFolderList(Account.Id, remote);
        var folders = store.Folders(Account.Id).Where(f => f.Selectable).ToList();
        // «Todos» y «Destacados» de Gmail duplican el resto: solo se sincronizan al abrirlos.
        foreach (var f in folders.Where(f => f.Role is not FolderRole.All and not FolderRole.Flagged))
            try { await SyncAsync(f.Id, ct); }
            catch (MailException e) when (e.Kind is MailErrorKind.Server or MailErrorKind.NotFound && f.Role != FolderRole.Inbox) { } // una carpeta ilegible no detiene al resto
        Set(new(AccountState.Online));
        foreach (var f in folders.Where(f => f.Role is FolderRole.Inbox or FolderRole.Sent or FolderRole.Drafts || f.Total < 50))
            await PrefetchAsync(f.Id, f.Role == FolderRole.Inbox ? 150 : 25, ct);
    }

    public async Task SyncAsync(long folderId, CancellationToken ct = default)
    {
        await FlushAsync(ct);
        await PullAsync(folderId, ct);
    }

    // Sin BODYSTRUCTURE: una sola respuesta mal formada haría fallar la carpeta entera. El Content-Type basta como indicio y el cuerpo lo confirma.
    private static readonly FetchRequest HeaderRequest = new(
        MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate | MessageSummaryItems.Size | MessageSummaryItems.References,
        ["List-Unsubscribe", "Content-Type"]);

    private static MailAddress Address(InternetAddressList? l) => l?.Mailboxes.FirstOrDefault() is { } m ? new(m.Name ?? "", m.Address) : new("");
    private static List<MailAddress> AddressList(InternetAddressList? l) => l?.Mailboxes.Select(m => new MailAddress(m.Name ?? "", m.Address)).ToList() ?? [];

    private static MessageFlags Convert(IMessageSummary m)
    {
        var s = m.Flags ?? MailKit.MessageFlags.None;
        var f = MessageFlags.None;
        if (s.HasFlag(MailKit.MessageFlags.Seen)) f |= MessageFlags.Seen;
        if (s.HasFlag(MailKit.MessageFlags.Answered)) f |= MessageFlags.Answered;
        if (s.HasFlag(MailKit.MessageFlags.Flagged)) f |= MessageFlags.Flagged;
        if (s.HasFlag(MailKit.MessageFlags.Draft)) f |= MessageFlags.Draft;
        if (m.Keywords?.Any(k => k.Equals("$Forwarded", StringComparison.OrdinalIgnoreCase)) == true) f |= MessageFlags.Forwarded;
        return f;
    }

    private static MailKit.MessageFlags Convert(MessageFlags f)
    {
        var s = MailKit.MessageFlags.None;
        if (f.HasFlag(MessageFlags.Seen)) s |= MailKit.MessageFlags.Seen;
        if (f.HasFlag(MessageFlags.Answered)) s |= MailKit.MessageFlags.Answered;
        if (f.HasFlag(MessageFlags.Flagged)) s |= MailKit.MessageFlags.Flagged;
        if (f.HasFlag(MessageFlags.Draft)) s |= MailKit.MessageFlags.Draft;
        return s;
    }

    private static FetchedMessage Convert2(IMessageSummary m)
    {
        var e = m.Envelope;
        var date = e?.Date ?? m.InternalDate ?? DateTimeOffset.UtcNow;
        // Una fecha absurda (o futura) en la cabecera dejaría el mensaje fijo arriba.
        if (m.InternalDate is { } arrived && (date.Year < 1971 || date > arrived.AddDays(1))) date = arrived;
        return new()
        {
            Uid = m.UniqueId.Id, Flags = Convert(m), Date = date, Size = m.Size ?? 0, Subject = e?.Subject ?? "", From = Address(e?.From), To = AddressList(e?.To), Cc = AddressList(e?.Cc),
            MessageId = e?.MessageId ?? "", References = [.. m.References ?? Enumerable.Empty<string>(), .. string.IsNullOrEmpty(e?.InReplyTo) ? Array.Empty<string>() : [e.InReplyTo.Trim('<', '>', ' ')]],
            ListUnsubscribe = m.Headers?["List-Unsubscribe"] ?? "", HasAttachments = m.Headers?["Content-Type"]?.Contains("multipart/mixed", StringComparison.OrdinalIgnoreCase) == true,
        };
    }

    private static async Task<List<FetchedMessage>> HeadersAsync(IMailFolder f, IList<UniqueId> uids, CancellationToken ct) => (await f.FetchAsync(uids, HeaderRequest, ct)).Select(Convert2).ToList();

    private async Task PullAsync(long folderId, CancellationToken ct)
    {
        if (store.Folder(folderId) is not { Selectable: true } folder) return;
        var wanted = Math.Max(1, folder.Role == FolderRole.Inbox ? Account.InitialSyncCount : Math.Min(Account.InitialSyncCount, 250));
        var (fresh, initial) = await PerformAsync(async c =>
        {
            var f = await c.GetFolderAsync(folder.Path, ct);
            // Una carpeta ya abierta no actualiza todos sus contadores: entonces se consulta sin atajos.
            var reused = f.IsOpen;
            if (reused) await c.NoOpAsync(ct); else await f.OpenAsync(FolderAccess.ReadWrite, ct);
            if (folder.UidValidity != 0 && f.UidValidity != folder.UidValidity) store.Clear(folder.Id);
            List<long> ids = [];
            var max = store.MaxUid(folder.Id);
            if (max is { } top)
            {
                if (reused || f.UidNext is not { } next || next.Id > top + 1)
                    // «n:*» devuelve siempre el último mensaje, aunque sea anterior a n.
                    ids = store.Insert((await HeadersAsync(f, new UniqueIdRange(new UniqueId(top + 1), UniqueId.MaxValue), ct)).Where(m => m.Uid > top).ToList(), folder);
                if (reused || f.HighestModSeq == 0 || f.HighestModSeq != folder.HighestModSeq || f.Count != folder.ServerCount)
                    foreach (var part in store.KnownUids(folder.Id).Order().Chunk(800))
                    {
                        var got = await f.FetchAsync(part.Select(u => new UniqueId(u)).ToList(), new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags), ct);
                        store.Reconcile(folder.Id, part, got.DistinctBy(m => m.UniqueId.Id).ToDictionary(m => m.UniqueId.Id, Convert));
                    }
            }
            else
                for (int end = f.Count - 1, floor = Math.Max(0, f.Count - wanted); end >= floor;) // lo más reciente primero
                {
                    var start = Math.Max(floor, end - 199);
                    ids.AddRange(store.Insert((await f.FetchAsync(start, end, HeaderRequest, ct)).Select(Convert2).ToList(), folder));
                    end = start - 1;
                }
            store.UpdateSyncState(folder.Id, f.UidValidity, reused ? 0 : f.HighestModSeq, f.Count);
            return (ids, max is null);
        }, ct);
        if (folder.Role == FolderRole.Inbox && !initial && fresh.Count > 0) await ArrivedAsync(fresh, ct);
    }

    private async Task ArrivedAsync(List<long> ids, CancellationToken ct)
    {
        var muted = await ApplyRulesAsync(rules(), ids, ct);
        var list = store.Messages(ids).Where(m => m.IsUnread && !muted.Contains(m.Id)).ToList();
        if (list.Count > 0 && Account.NotificationsEnabled) emit(new MailEvent.NewMessages(list));
    }

    /// <summary>Devuelve los mensajes que no deben avisar.</summary>
    private async Task<HashSet<long>> ApplyRulesAsync(IReadOnlyList<MailRule> all, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var quiet = new HashSet<long>();
        var mine = all.Where(r => r.IsEnabled && (r.AccountId is null || r.AccountId == Account.Id)).ToList();
        if (mine.Count == 0 || ids.Count == 0) return quiet;
        // Las condiciones sobre el contenido necesitan el cuerpo descargado.
        if (mine.Any(r => r.Conditions.Any(c => c.Field == ConditionField.Body)))
            foreach (var id in ids) try { await BodyAsync(id, ct); } catch (MailException) { }
        var remaining = ids.ToHashSet();
        foreach (var rule in mine)
        {
            var hits = store.Matching(rule, remaining);
            if (hits.Count == 0) continue;
            var gone = false;
            foreach (var a in rule.Actions)
                switch (a.Kind)
                {
                    case RuleActionKind.MarkRead: store.SetFlags(hits, true, MessageFlags.Seen); break;
                    case RuleActionKind.Flag: store.SetFlags(hits, true, MessageFlags.Flagged); break;
                    case RuleActionKind.Pin: store.SetPinned(hits, true); break;
                    case RuleActionKind.Mute: quiet.UnionWith(hits); break;
                    default:
                        if (gone) break;
                        var path = a.Kind switch
                        {
                            RuleActionKind.Move => store.Folder(Account.Id, a.FolderPath)?.Path,
                            RuleActionKind.Archive => await ArchivePathAsync(ct),
                            _ => store.Folder(Account.Id, FolderRole.Trash)?.Path,
                        };
                        if (path is null) break;
                        store.Move(hits, path, TimeSpan.Zero);
                        gone = true;
                        quiet.UnionWith(hits);
                        break;
                }
            if (gone || rule.StopProcessing) remaining.ExceptWith(hits);
        }
        await FlushAsync(ct);
        return quiet;
    }

    /// <summary>Aplica las reglas a lo que ya está en la bandeja, a petición del usuario.</summary>
    public async Task RunRulesOnInboxAsync() { if (store.Folder(Account.Id, FolderRole.Inbox) is { } i) await ApplyRulesAsync(rules(), store.Ids(i.Id), default); }

    private Task<byte[]> DownloadAsync(string path, uint uid, CancellationToken ct) => InFolderAsync(path, async f =>
    {
        await using var s = await f.GetStreamAsync(new UniqueId(uid), "", ct);
        using var m = new MemoryStream();
        await s.CopyToAsync(m, ct);
        return m.ToArray();
    }, ct);

    private async Task PrefetchAsync(long folderId, int limit, CancellationToken ct)
    {
        if (store.Folder(folderId) is not { } f) return;
        foreach (var (id, uid) in store.MissingBodies(folderId, limit, 1_000_000))
            try { store.SaveBody(id, await DownloadAsync(f.Path, uid, ct)); }
            catch (MailException e) when (e.Kind is MailErrorKind.NotFound or MailErrorKind.Server) { } // borrado entretanto
    }

    public async Task<byte[]> BodyAsync(long id, CancellationToken ct = default)
    {
        if (store.Body(id) is { } d) return d;
        if (store.Message(id) is not { } m || store.Folder(m.FolderId) is not { } f) throw new MailException(MailErrorKind.NotFound, "el mensaje");
        byte[] raw;
        try { raw = await DownloadAsync(f.Path, m.Uid, ct); }
        catch (MailException e) when (e.Kind == MailErrorKind.NotFound) { throw new MailException(MailErrorKind.NotFound, "el mensaje ya no está en el servidor", e); }
        store.SaveBody(id, raw);
        return raw;
    }

    /// <summary>Descarga mensajes anteriores. Devuelve cuántos había.</summary>
    public Task<int> LoadOlderAsync(long folderId, int count = 250) => FetchMissingAsync(folderId, MailKit.Search.SearchQuery.All, count);
    public Task<int> SearchServerAsync(SearchExpression e, long folderId, int limit = 200) => FetchMissingAsync(folderId, e.Imap, limit);

    private async Task<int> FetchMissingAsync(long folderId, MailKit.Search.SearchQuery q, int limit)
    {
        if (store.Folder(folderId) is not { Selectable: true } folder) return 0;
        return await InFolderAsync(folder.Path, async f =>
        {
            var known = store.KnownUids(folderId);
            var missing = (await f.SearchAsync(q)).Where(u => !known.Contains(u.Id)).OrderBy(u => u.Id).TakeLast(limit).ToList();
            foreach (var part in missing.Chunk(200)) store.Insert(await HeadersAsync(f, part, default), folder);
            return missing.Count;
        }, default);
    }

    // Cola de operaciones

    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (store.Pending(Account.Id).Count == 0) return;
        var touched = await PerformAsync(async c =>
        {
            var paths = new HashSet<string>();
            foreach (var item in store.Pending(Account.Id))
            {
                if (!store.Begin(item)) continue;
                try
                {
                    var f = await c.GetFolderAsync(item.FolderPath, ct);
                    if (!f.IsOpen) await f.OpenAsync(FolderAccess.ReadWrite, ct);
                    var uids = item.Uids.Order().Select(u => new UniqueId(u)).ToList();
                    switch (item.Op.Kind)
                    {
                        case PendingKind.Flags:
                            var r = new StoreFlagsRequest(item.Op.Add ? StoreAction.Add : StoreAction.Remove, Convert(item.Op.Flags)) { Silent = true };
                            if (item.Op.Flags.HasFlag(MessageFlags.Forwarded)) r.Keywords.Add("$Forwarded");
                            await f.StoreAsync(uids, r, ct);
                            break;
                        case PendingKind.Move:
                            await f.MoveToAsync(uids, await c.GetFolderAsync(item.Op.Path, ct), ct);
                            paths.Add(item.Op.Path);
                            break;
                        // En Gmail, borrar de una carpeta solo quita la etiqueta y el mensaje sigue ocupando en «Todos»: hay que pasarlo por la papelera.
                        case PendingKind.Stash when store.Folder(Account.Id, FolderRole.All) is not null && store.Folder(Account.Id, FolderRole.Trash) is { } bin && bin.Path != item.FolderPath:
                            var trash = await c.GetFolderAsync(bin.Path, ct);
                            var there = await f.MoveToAsync(uids, trash, ct);
                            try { await trash.OpenAsync(FolderAccess.ReadWrite, ct); await ExpungeAsync(trash, [.. there.Values], ct); }
                            catch (ImapCommandException) { } // ya está en la papelera: la vacía el servidor pasado su plazo
                            break;
                        case PendingKind.Relocate: break; // solo entre carpetas locales, que no pasan por aquí
                        default: await ExpungeAsync(f, uids, ct); break;
                    }
                    store.Finish(item);
                }
                catch (Exception e) when (MailException.From(e) is MailException { Kind: MailErrorKind.Server or MailErrorKind.NotFound } m)
                {
                    store.Reject(item);
                    if (item.Op.Kind == PendingKind.Stash) emit(new MailEvent.Error($"La copia está guardada en este equipo, pero el servidor no dejó quitar el original de «{item.FolderPath}»: {m.Detail}"));
                    else emit(new MailEvent.Error($"No se pudo completar la operación en «{item.FolderPath}»: {m.Detail}"));
                }
            }
            return paths;
        }, ct);
        foreach (var p in touched) if (store.Folder(Account.Id, p) is { } f) await PullAsync(f.Id, ct);
    }

    private static async Task ExpungeAsync(IMailFolder f, IList<UniqueId> uids, CancellationToken ct)
    {
        if (uids.Count == 0) return;
        await f.StoreAsync(uids, new StoreFlagsRequest(StoreAction.Add, MailKit.MessageFlags.Deleted) { Silent = true }, ct);
        await f.ExpungeAsync(uids, ct);
    }

    /// <summary>Envía la cola cuando venza el plazo para deshacer.</summary>
    public void ScheduleFlush(TimeSpan delay)
    {
        if (_stop is not { } s) return;
        var ct = s.Token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delay + TimeSpan.FromMilliseconds(200), ct); await FlushAsync(ct); }
            catch (Exception e) when (e is OperationCanceledException or MailException) { } // queda en cola para la próxima sincronización
        }, ct);
    }

    // Carpetas y mensajes propios

    public async Task<string> ArchivePathAsync(CancellationToken ct = default)
    {
        foreach (var r in new[] { FolderRole.Archive, FolderRole.All }) if (store.Folder(Account.Id, r) is { } f) return f.Path;
        return (await FolderOrNewAsync(FolderRole.Archive, "Archive", ct)).Path;
    }

    /// <summary>Algunos servidores no traen todas las carpetas habituales: se crea la que falte, con el nombre que reconocen los demás programas.</summary>
    private async Task<Folder> FolderOrNewAsync(FolderRole role, string name, CancellationToken ct)
    {
        if (store.Folder(Account.Id, role) is { } known) return known;
        // Puede que aún no se haya descargado la lista de carpetas.
        await RefreshFoldersAsync(ct);
        if (store.Folder(Account.Id, role) is { } found) return found;
        await CreateFolderAsync(name, null, ct);
        return store.Folder(Account.Id, role) ?? throw new MailException(MailErrorKind.NotFound, $"la carpeta «{name}»");
    }

    private async Task RefreshFoldersAsync(CancellationToken ct) => store.SyncFolderList(Account.Id, await ListAsync(ct));

    private static void CheckName(string name, string delimiter)
    {
        if (string.IsNullOrWhiteSpace(name) || (delimiter.Length > 0 && name.Contains(delimiter))) throw new MailException(MailErrorKind.Server, "nombre de carpeta no válido");
    }

    public async Task CreateFolderAsync(string name, Folder? parent, CancellationToken ct = default)
    {
        CheckName(name, parent?.Delimiter ?? store.Folders(Account.Id).FirstOrDefault(f => f.Delimiter.Length > 0)?.Delimiter ?? "/");
        await PerformAsync(async c =>
        {
            if (parent is not null) return await (await c.GetFolderAsync(parent.Path, ct)).CreateAsync(name, true, ct);
            try { return await c.GetFolder(c.PersonalNamespaces[0]).CreateAsync(name, true, ct); }
            // Algunos servidores (Courier, Dovecot con prefijo) solo admiten carpetas bajo INBOX.
            catch (ImapCommandException) { return await c.Inbox.CreateAsync(name, true, ct); }
        }, ct);
        await RefreshFoldersAsync(ct);
    }

    public async Task RenameFolderAsync(Folder folder, string name, CancellationToken ct = default)
    {
        CheckName(name, folder.Delimiter);
        await PerformAsync(async c =>
        {
            var f = await c.GetFolderAsync(folder.Path, ct);
            if (f.IsOpen) await c.Inbox.OpenAsync(FolderAccess.ReadWrite, ct); // algunos servidores cortan la sesión si desaparece la carpeta abierta
            await f.RenameAsync(f.ParentFolder ?? c.GetFolder(c.PersonalNamespaces[0]), name, ct);
            return true;
        }, ct);
        await RefreshFoldersAsync(ct);
    }

    public async Task DeleteFolderAsync(Folder folder, CancellationToken ct = default)
    {
        await PerformAsync(async c =>
        {
            var f = await c.GetFolderAsync(folder.Path, ct);
            if (f.IsOpen) await c.Inbox.OpenAsync(FolderAccess.ReadWrite, ct); // algunos servidores cortan la sesión si desaparece la carpeta abierta
            await f.DeleteAsync(ct);
            return true;
        }, ct);
        await RefreshFoldersAsync(ct);
    }

    public async Task AppendAsync(MimeMessage message, FolderRole role, MessageFlags flags, CancellationToken ct = default)
    {
        var folder = await FolderOrNewAsync(role, role == FolderRole.Sent ? "Sent" : "Drafts", ct);
        await PerformAsync(async c => await (await c.GetFolderAsync(folder.Path, ct)).AppendAsync(new AppendRequest(message, Convert(flags)), ct), ct);
        await PullAsync(folder.Id, ct);
    }
    internal async Task AppendAsync(byte[] raw, string path, MessageFlags flags, DateTimeOffset date, CancellationToken ct = default)
    {
        using var message = await MimeMessage.LoadAsync(new MemoryStream(raw), ct);
        await PerformAsync(async c =>
        {
            var r = new AppendRequest(message, Convert(flags), date);
            if (flags.HasFlag(MessageFlags.Forwarded)) r.Keywords = new HashSet<string> { "$Forwarded" };
            return await (await c.GetFolderAsync(path, ct)).AppendAsync(r, ct);
        }, ct);
    }
}
