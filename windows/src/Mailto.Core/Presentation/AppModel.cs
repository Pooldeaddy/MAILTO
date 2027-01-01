using System.Text.RegularExpressions;

namespace Mailto.Core.Presentation;

public abstract record SidebarItem
{
    public sealed record Unified(FolderRole Role) : SidebarItem;
    public sealed record Flagged : SidebarItem;
    public sealed record Snoozed : SidebarItem;
    public sealed record Outbox : SidebarItem;
    public sealed record Everything : SidebarItem;
    public sealed record Smart(string Id) : SidebarItem;
    public sealed record InFolder(long Id) : SidebarItem;

    public string Key => this switch
    {
        Unified u => "u-" + u.Role, Flagged => "flagged", Snoozed => "snoozed", Outbox => "outbox", Everything => "all", Smart s => "s-" + s.Id, InFolder f => "f-" + f.Id, _ => "",
    };
}

public sealed record UndoToast(string Text, IReadOnlyList<long> Operations, string? SendId, DateTimeOffset Expires, string? MovedTo = null, string? Path = null)
{
    public bool CanUndo => SendId is not null || Operations.Count > 0;
}
public sealed record MessageGroup(string Key, string Title, List<MessageSummary> Messages);

public sealed class ReaderItem(MessageSummary message)
{
    public MessageSummary Message { get; set; } = message;
    public ParsedMessage? Parsed { get; set; }
    public string? Error { get; set; }
    public bool IsExpanded { get; set; }
    public bool AllowRemote { get; set; }
}

/// <summary>
/// Estado y acciones de la ventana principal, sin depender de ninguna biblioteca gráfica.
/// Se usa siempre desde el hilo de la interfaz; las consultas van a segundo plano y vuelven con el contexto de sincronización.
/// </summary>
public sealed partial class AppModel
{
    public MailService Service { get; }
    public MailStore Store => Service.Store;
    public bool IsDemo { get; }
    public Preferences Prefs { get; }

    private readonly string? _prefsPath;
    private readonly Action<Action> _post;

    // Avisos a la interfaz
    public event Action? SidebarChanged;
    public event Action? ListChanged;
    public event Action? SelectionChanged;
    public event Action? ReaderChanged;
    public event Action? StatusChanged;
    public event Action? ToastChanged;
    public event Action? PrefsChanged;
    public event Action<string>? Failed;
    public event Action<Draft>? ComposeRequested;
    public event Action<long>? MessageWindowRequested;
    public event Action<IReadOnlyList<MessageSummary>, bool>? Arrived;

    // Datos
    public List<Account> Accounts { get; private set; } = [];
    public List<Folder> Folders { get; private set; } = [];
    public Dictionary<string, AccountStatus> Statuses { get; } = [];
    public List<OutboxItem> Outbox { get; private set; } = [];
    public int SnoozedCount { get; private set; }
    public Dictionary<string, int> SmartCounts { get; private set; } = [];
    public List<MailRule> Rules { get; private set; } = [];
    public SignatureBook Signatures { get; private set; } = new();
    public List<SmartMailbox> SmartMailboxes { get; private set; } = [];
    public UndoToast? Toast { get; private set; }

    // Lista
    public SidebarItem Selected { get; private set; } = new SidebarItem.Unified(FolderRole.Inbox);
    public List<MessageSummary> Messages { get; private set; } = [];
    public HashSet<long> Selection { get; private set; } = [];
    public string Search { get; private set; } = "";
    public HashSet<QuickFilter> Filters { get; } = [];
    public bool ReachedEnd { get; private set; }
    public bool IsLoadingMore { get; private set; }
    /// <summary>Se ha elegido otra carpeta y sus mensajes aún no han llegado: no es una carpeta vacía.</summary>
    public bool IsSwitching { get; private set; }
    private bool _asked;
    public bool IsSearchingServer { get; private set; }
    private int _limit = PageSize;
    private const int PageSize = 300;

    // Lectura
    public List<ReaderItem> Reader { get; private set; } = [];
    public MessageSummary? ReaderRoot { get; private set; }

    private CancellationTokenSource? _reload, _markRead, _reader, _toast;
    private int _generation;

    /// <param name="prefsPath">null en demostración y pruebas: no lee ni escribe la personalización del usuario.</param>
    /// <param name="post">Lleva una acción al hilo de la interfaz.</param>
    public AppModel(MailService service, bool isDemo, string? prefsPath, Action<Action> post)
    {
        Service = service; IsDemo = isDemo; _prefsPath = prefsPath; _post = post;
        Prefs = prefsPath is null ? new() : Preferences.Load(prefsPath);
    }

    // Arranque

    public async Task StartAsync()
    {
        Store.Changed += () => _post(() => ScheduleReload());
        Service.Event += e => _post(() => Handle(e));
        Rules = Store.Value<List<MailRule>>("rules") ?? [];
        if (Store.Value<SignatureBook>("signatures") is { } book) Signatures = book;
        else { Signatures = SignatureBook.Migrate(Store.Accounts()); SaveSignatures(); }
        SmartMailboxes = Store.Value<List<SmartMailbox>>("smart") ?? [];
        Agenda = Store.Agenda();
        await ReloadAsync();
        await Service.StartAsync();
        // Borradores que quedaron abiertos en un cierre inesperado
        foreach (var d in await Task.Run(Store.LocalDrafts)) Resume(d);
    }

    private void Handle(MailEvent e)
    {
        switch (e)
        {
            case MailEvent.StatusChanged s: Statuses[s.AccountId] = s.Status; StatusChanged?.Invoke(); break;
            case MailEvent.NewMessages n when Prefs.Notifications: Arrived?.Invoke(n.List, false); break;
            case MailEvent.SnoozeEnded n when Prefs.Notifications: Arrived?.Invoke(n.List, true); break;
            case MailEvent.Sent s when Toast?.SendId == s.Draft.Id: SetToast(null); break;
            case MailEvent.Error m: Failed?.Invoke(m.Message); break;
        }
    }

    public void ChangePrefs(Action<Preferences> change)
    {
        change(Prefs);
        SavePrefs();
        PrefsChanged?.Invoke();
        ScheduleReload(now: true);
    }

    /// <summary>Guarda un detalle de la ventana (como un ancho) sin volver a pintar nada.</summary>
    public void Remember(Action<Preferences> change) { change(Prefs); SavePrefs(); }
    private void SavePrefs()
    {
        if (_prefsPath is null) return;
        try { Prefs.Save(_prefsPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Failed?.Invoke("No se pudieron guardar las preferencias: " + e.Message); }
    }

    public void ResetPrefs() => ChangePrefs(p => { var d = new Preferences(); foreach (var x in typeof(Preferences).GetProperties().Where(x => x.CanWrite)) x.SetValue(p, x.GetValue(d)); });

    public void SaveRules(List<MailRule> rules) { Rules = rules; Store.SetValue("rules", rules); }
    /// <summary>Guarda <see cref="Signatures"/> después de modificarlo.</summary>
    public void SaveSignatures() => Store.SetValue("signatures", Signatures);
    public void SaveSmartMailboxes(List<SmartMailbox> list) { SmartMailboxes = list; Store.SetValue("smart", list); ScheduleReload(now: true); }

    // Recarga

    public void ScheduleReload(bool now = false)
    {
        _reload?.Cancel();
        var ct = (_reload = new()).Token;
        _ = Go();
        async Task Go()
        {
            try { if (!now) await Task.Delay(180, ct); if (!ct.IsCancellationRequested) await ReloadAsync(); }
            catch (OperationCanceledException) { }
        }
    }

    public async Task ReloadAsync()
    {
        var mine = ++_generation;
        var q = Query();
        var boxes = SmartMailboxes;
        // Con «No leídos», el mensaje que se está leyendo no desaparece al marcarse como leído: se va al abrir otro.
        var open = Filters.Contains(QuickFilter.Unread) && !_asked ? Messages.Select((m, i) => (Old: m, At: i)).Where(x => Selection.Contains(x.Old.Id)).ToList() : [];
        try
        {
            var r = await Task.Run(() => (Accounts: Store.Accounts(), Folders: Store.Folders(), Outbox: Store.Outbox(), Snoozed: Store.Count(new(new Scope.Snoozed()), false),
                Smart: boxes.ToDictionary(b => b.Id, b => Store.Count(new(new Scope.Smart(b)), true)), List: q is null ? [] : Store.Messages(q)));
            foreach (var (old, at) in open.Where(x => !r.List.Any(m => m.Id == x.Old.Id || (Sort.Threaded && m.AccountId == x.Old.AccountId && m.ThreadId == x.Old.ThreadId))))
                if ((await Task.Run(() => Store.Messages([old.Id]))).FirstOrDefault() is { } now && now.FolderId == old.FolderId && !now.IsUnread) r.List.Insert(Math.Min(at, r.List.Count), now with { ThreadCount = old.ThreadCount });
            if (mine != _generation) return;
            _asked = false;
            (Accounts, Folders, Outbox, SnoozedCount, SmartCounts, Messages) = r;
            SidebarChanged?.Invoke();
            // La selección sigue a la conversación aunque cambie su mensaje más reciente.
            var kept = Selection.Where(id => Messages.Any(m => m.Id == id)).ToHashSet();
            if (kept.Count != Selection.Count)
            {
                var follow = Selection.Count == 1 && ReaderRoot is { } root && Sort.Threaded ? Messages.FirstOrDefault(m => m.AccountId == root.AccountId && m.ThreadId == root.ThreadId) : null;
                Selection = follow is null ? kept : [follow.Id];
                if (Selection.Count != 1) ClearReader(); else if (follow is not null) ReaderRoot = follow;
            }
            IsSwitching = false;
            ListChanged?.Invoke();
            if (ReaderRoot is not null) await LoadThreadAsync(initial: false);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException) { Failed?.Invoke("Error de almacenamiento: " + e.Message); }
    }

    internal MessageQuery? Query()
    {
        Scope? scope = Selected switch
        {
            SidebarItem.Unified u => new Scope.Role(u.Role), SidebarItem.Flagged => new Scope.Flagged(), SidebarItem.Snoozed => new Scope.Snoozed(), SidebarItem.Everything => new Scope.Everything(),
            SidebarItem.InFolder f => new Scope.InFolder(f.Id), SidebarItem.Smart s when SmartMailboxes.FirstOrDefault(b => b.Id == s.Id) is { } b => new Scope.Smart(b), _ => null,
        };
        if (scope is null) return null;
        var o = Sort;
        return new(scope) { Search = Search, Filters = Filters.ToHashSet(), Sort = o.Key, Ascending = o.Ascending, UnreadFirst = o.UnreadFirst, Threaded = o.Threaded && string.IsNullOrWhiteSpace(Search), Limit = _limit };
    }

    // Orden

    public SortSettings Sort
    {
        get
        {
            if (Prefs.RememberPerFolder && Prefs.FolderSort.TryGetValue(Selected.Key, out var own)) return own;
            return IsOutgoing && Prefs.Sort.Key == SortKey.Sender ? Prefs.Sort with { Key = SortKey.Recipient } : Prefs.Sort;
        }
    }

    public void ChangeSort(Func<SortSettings, SortSettings> change)
    {
        var s = change(Sort with { });
        ChangePrefs(p => { if (p.RememberPerFolder) p.FolderSort[Selected.Key] = s; else p.Sort = s; });
    }

    /// <summary>Primer clic: orden natural de la columna. Segundo: lo invierte.</summary>
    public void SortBy(SortKey key) => ChangeSort(s => s.Key == key ? s with { Ascending = !s.Ascending } : s with { Key = key, Ascending = key.DefaultAscending() });

    /// <summary>Enviados y borradores muestran el destinatario en lugar del remitente.</summary>
    public bool IsOutgoing => Selected switch
    {
        SidebarItem.Unified u => u.Role is FolderRole.Sent or FolderRole.Drafts, SidebarItem.InFolder f => Folder(f.Id)?.Role is FolderRole.Sent or FolderRole.Drafts, _ => false,
    };

    public List<MessageGroup> Groups(DateTime now)
    {
        var o = new List<MessageGroup>();
        var pinned = Messages.Where(m => m.IsPinned).ToList();
        var rest = Messages.Where(m => !m.IsPinned).ToList();
        if (pinned.Count > 0) o.Add(new("pinned", "Fijados", pinned));
        var s = Sort;
        // Agrupar por fecha solo tiene sentido si la fecha manda en el orden.
        if (s.Group == GroupBy.None || (s.Group == GroupBy.Date && (s.Key != SortKey.Date || s.UnreadFirst)))
        {
            if (rest.Count > 0) o.Add(new("all", pinned.Count == 0 ? "" : "Resto", rest));
            return o;
        }
        foreach (var g in rest.GroupBy(m => s.Group switch
        {
            GroupBy.Date => Formatting.DateBucket(m.Date, now), GroupBy.Sender => (m.From.Email.ToLowerInvariant(), ""), _ => (m.AccountId, ""),
        }))
            o.Add(new(g.Key.Item1, s.Group switch { GroupBy.Date => g.Key.Item2, GroupBy.Sender => g.First().From.Display, _ => OwnerName(g.Key.Item1) }, [.. g]));
        return o;
    }

    // Consultas de interfaz

    public Account? Account(string id) => Accounts.FirstOrDefault(a => a.Id == id);
    public Folder? Folder(long id) => Folders.FirstOrDefault(f => f.Id == id);
    public static string DisplayName(Folder f) => f.Role == FolderRole.Other ? f.Name : f.Role.Title();
    public IEnumerable<MessageSummary> SelectedMessages => Messages.Where(m => Selection.Contains(m.Id));

    public Account? DefaultAccount =>
        (SelectedMessages.FirstOrDefault() is { } m ? Account(m.AccountId) : null)
        ?? (Selected is SidebarItem.InFolder f && Folder(f.Id) is { } folder ? Account(folder.AccountId) : null)
        ?? Account(Prefs.DefaultAccountId) ?? Accounts.FirstOrDefault();

    public string Title => Selected switch
    {
        SidebarItem.Unified u => u.Role.Title(), SidebarItem.Flagged => "Destacados", SidebarItem.Snoozed => "Pospuestos", SidebarItem.Outbox => "Bandeja de salida", SidebarItem.Everything => "Todo el correo",
        SidebarItem.Smart s => SmartMailboxes.FirstOrDefault(b => b.Id == s.Id)?.Name ?? "", SidebarItem.InFolder f => Folder(f.Id) is { } x ? DisplayName(x) : "", _ => "Mailto",
    };

    public string Subtitle
    {
        get
        {
            if (Selected is SidebarItem.Outbox) return $"{Outbox.Count} por enviar";
            if (Selection.Count > 1) return $"{Selection.Count} seleccionados";
            var unread = Messages.Sum(m => m.ThreadUnread);
            // Con varias cuentas, «Bandeja de entrada» a secas no dice cuál es.
            var owner = Selected is SidebarItem.InFolder i && Folder(i.Id) is { } f && (Accounts.Count > 1 || f.IsLocal()) ? OwnerName(f.AccountId) + " · " : "";
            return owner + (unread > 0 ? $"{unread} sin leer" : $"{Messages.Count}{(Messages.Count >= _limit ? "+" : "")} {(Messages.Count == 1 ? "elemento" : "elementos")}");
        }
    }

    public string? SyncText
    {
        get
        {
            foreach (var a in Accounts)
                if (Statuses.GetValueOrDefault(a.Id) is { } s)
                    switch (s.State)
                    {
                        case AccountState.NeedsLogin: return a.Label + ": hay que iniciar sesión";
                        case AccountState.Offline: return a.Label + ": sin conexión";
                        case AccountState.Connecting: return "Conectando…";
                        case AccountState.Syncing: return $"Actualizando {a.Label}…";
                    }
            return null;
        }
    }
    public int BadgeCount => Prefs.Badge == BadgeMode.Inbox ? Folders.Where(f => f.Role == FolderRole.Inbox).Sum(f => f.Unread) : 0;

    // Navegación, filtros y búsqueda

    public void Select(SidebarItem item)
    {
        if (item == Selected) return;
        Selected = item;
        _limit = PageSize; ReachedEnd = false; Filters.Clear(); Messages = [];
        IsSwitching = _asked = true;
        SetSelection([]);
        ListChanged?.Invoke();
        ScheduleReload(now: true);
        if (item is SidebarItem.InFolder f) _ = Task.Run(() => Service.OpenAsync(f.Id));
    }

    public void SetSearch(string text) { if (text == Search) return; Search = text; ReachedEnd = false; _asked = true; ScheduleReload(); }
    public void Toggle(QuickFilter f) { if (!Filters.Remove(f)) Filters.Add(f); _asked = true; ScheduleReload(now: true); }

    /// <summary>Al llegar al final de la lista: primero más de lo guardado y después, del servidor.</summary>
    public void ReachedBottom()
    {
        if (IsLoadingMore || ReachedEnd) return;
        if (Messages.Count >= _limit) { _limit += PageSize; ScheduleReload(now: true); return; }
        if (Selected is SidebarItem.InFolder && !IsLocalSelected && Search.Length == 0 && Filters.Count == 0 && !IsDemo) LoadOlder();
    }

    public bool IsLocalSelected => Selected is SidebarItem.InFolder f && Folder(f.Id)?.IsLocal() == true;
    public bool CanLoadOlder => !IsDemo && !IsLocalSelected && !ReachedEnd && Search.Length == 0 && Selected is SidebarItem.InFolder or SidebarItem.Unified;

    public void LoadOlder()
    {
        long[] ids = Selected switch { SidebarItem.InFolder f => [f.Id], SidebarItem.Unified u => Folders.Where(f => f.Role == u.Role).Select(f => f.Id).ToArray(), _ => [] };
        IsLoadingMore = true;
        ListChanged?.Invoke();
        Run(async () =>
        {
            var n = 0;
            try { foreach (var id in ids) n += await Task.Run(() => Service.LoadOlderAsync(id)); }
            finally { IsLoadingMore = false; }
            if (n == 0) ReachedEnd = true; else _limit += n;
            await ReloadAsync();
        });
    }

    public void SearchOnServer()
    {
        IsSearchingServer = true;
        ListChanged?.Invoke();
        var (text, id) = (Search, (Selected as SidebarItem.InFolder)?.Id);
        Run(async () =>
        {
            try { await Task.Run(() => Service.SearchServerAsync(text, id)); } finally { IsSearchingServer = false; }
            await ReloadAsync();
        });
    }

    // Selección y lectura

    public void SetSelection(IEnumerable<long> ids)
    {
        var set = ids.ToHashSet();
        if (set.SetEquals(Selection)) return;
        Selection = set;
        _markRead?.Cancel();
        SelectionChanged?.Invoke();
        if (set.Count != 1 || Messages.FirstOrDefault(m => m.Id == set.First()) is not { } m) { ClearReader(); return; }
        Show(m);
        if (Prefs.Layout == ReadingLayout.Hidden || Prefs.MarkRead == MarkReadMode.Manual || (m.ThreadUnread == 0 && !m.IsUnread)) return;
        var ct = (_markRead = new()).Token;
        var delay = TimeSpan.FromSeconds(Prefs.MarkRead == MarkReadMode.Immediately ? 0 : Prefs.MarkReadDelay);
        Run(async () =>
        {
            await Task.Delay(delay, ct);
            var unread = Reader.Select(r => r.Message).Where(x => x.IsUnread).Select(x => x.Id).ToList();
            await Task.Run(() => Service.SetFlags(unread.Count == 0 ? [m.Id] : unread, true, MessageFlags.Seen));
        });
    }

    private void ClearReader() { _reader?.Cancel(); Reader = []; ReaderRoot = null; ReaderChanged?.Invoke(); }

    private void Show(MessageSummary m)
    {
        var same = ReaderRoot is { } r && r.AccountId == m.AccountId && r.ThreadId == m.ThreadId && Sort.Threaded;
        ReaderRoot = m;
        if (!same) Reader = [new(m) { IsExpanded = true }];
        Run(() => LoadThreadAsync(initial: !same));
    }

    private async Task LoadThreadAsync(bool initial)
    {
        if (ReaderRoot is not { } root) return;
        _reader?.Cancel();
        var ct = (_reader = new()).Token;
        var threaded = Sort.Threaded;
        var list = await Task.Run(() => threaded ? Store.Thread(root.Id) : Store.Messages([root.Id]));
        if (ct.IsCancellationRequested || ReaderRoot?.Id != root.Id) return;
        if (list.Count == 0) list = [root];
        var old = Reader.ToDictionary(i => i.Message.Id);
        var changed = initial || list.Count != Reader.Count;
        var next = new List<ReaderItem>();
        foreach (var m in list)
        {
            var last = ReferenceEquals(m, list[^1]);
            if (!old.TryGetValue(m.Id, out var item)) { item = new(m) { IsExpanded = m.IsUnread || last }; changed = true; }
            else if (initial) item.IsExpanded = m.IsUnread || last;
            // Leer o no leer no obliga a volver a pintar el mensaje.
            changed |= (item.Message.Flags & ~MessageFlags.Seen) != (m.Flags & ~MessageFlags.Seen);
            item.Message = m;
            next.Add(item);
        }
        Reader = next;
        if (changed) ReaderChanged?.Invoke();
        await LoadBodiesAsync(ct);
    }

    private async Task LoadBodiesAsync(CancellationToken ct)
    {
        var any = false;
        foreach (var item in Reader.Where(i => i.IsExpanded && i.Parsed is null && i.Error is null).ToList())
        {
            var m = item.Message;
            try { item.Parsed = await Task.Run(async () => ParsedMessage.Parse(await Service.BodyAsync(m))); }
            catch (Exception e) when (e is not OperationCanceledException) { item.Error = MailException.From(e).Message; }
            if (ct.IsCancellationRequested) return;
            any = true;
        }
        if (any) ReaderChanged?.Invoke();
    }

    public void ChangeReader(Action<ReaderItem> change, long? id = null)
    {
        foreach (var i in Reader.Where(i => id is null || i.Message.Id == id)) change(i);
        ReaderChanged?.Invoke();
        Run(() => LoadBodiesAsync(_reader?.Token ?? default));
    }
    public void ToggleExpanded(long id) { if (Reader.Count > 1) ChangeReader(i => i.IsExpanded = !i.IsExpanded, id); }
    public void ExpandAll() => ChangeReader(i => i.IsExpanded = true);
    public void AllowRemote(long id) => ChangeReader(i => i.AllowRemote = true, id);
    public void RetryBody(long id) => ChangeReader(i => i.Error = null, id);
    public void TrustSender(string email) { ChangePrefs(p => p.TrustedSenders.Add(email.ToLowerInvariant())); ReaderChanged?.Invoke(); }
    public bool IsRemoteAllowed(ReaderItem i) => i.AllowRemote || Prefs.RemoteImages == RemoteImages.Always || Prefs.TrustedSenders.Contains(i.Message.From.Email.ToLowerInvariant());

    public void Open(MessageSummary m)
    {
        if (Folder(m.FolderId)?.Role == FolderRole.Drafts) EditDraft(m); else MessageWindowRequested?.Invoke(m.Id);
    }

    // Acciones

    public void Run(Func<Task> body) => _ = RunAsync(body);
    private async Task RunAsync(Func<Task> body)
    {
        try { await body(); }
        catch (OperationCanceledException) { }
        catch (Exception e) { Failed?.Invoke(MailException.From(e).Message); }
    }

    /// <summary>Con conversaciones agrupadas, la acción alcanza a todo el hilo dentro de su carpeta.</summary>
    private Task<List<long>> ExpandAsync(IReadOnlyList<long> ids, bool whole = true)
    {
        var threaded = whole && Sort.Threaded && string.IsNullOrWhiteSpace(Search);
        return Task.Run(() => threaded ? Store.ThreadRows(ids) : [.. ids]);
    }

    private void Leave(IReadOnlyCollection<long> ids)
    {
        if (!Selection.Overlaps(ids)) return;
        var order = Groups(DateTime.Now).SelectMany(g => g.Messages).Select(m => m.Id).ToList();
        var last = order.FindLastIndex(ids.Contains);
        long[] next = [];
        if (Prefs.SelectNextAfterAction && last >= 0)
        {
            var candidates = order.Skip(last + 1).Concat(Enumerable.Reverse(order.Take(last))).Where(id => !ids.Contains(id)).Take(1);
            next = candidates.ToArray();
        }
        SetSelection(next);
    }

    private void Undoable(string text, IReadOnlyList<long> ids, Func<List<long>, Task<List<long>>> op, bool whole = true, string? movedTo = null)
    {
        if (ids.Count == 0) return;
        Run(async () =>
        {
            var all = await ExpandAsync(ids, whole);
            Leave(ids);
            var ops = await Task.Run(() => op(all));
            SetToast(new(all.Count == 1 ? text : $"{text} ({all.Count})", ops, null, DateTimeOffset.Now + MailService.UndoWindow, movedTo));
            if (movedTo is not null && ops.Count > 0) Remember(p => p.Moves.Record(movedTo, DateTimeOffset.Now));
        });
    }

    /// <param name="wholeThread">Falso al actuar sobre un mensaje abierto aparte: el resto de la conversación no se toca.</param>
    public void Perform(MessageAction a, IReadOnlyList<long>? on = null, bool wholeThread = true)
    {
        var ids = on ?? [.. Selection];
        if (ids.Count == 0) return;
        var list = Messages.Where(m => ids.Contains(m.Id)).ToList();
        if (a is MessageAction.Archive or MessageAction.Junk && Known(ids).Any(m => m.IsLocal()))
        {
            Failed?.Invoke("Los mensajes de las carpetas locales ya no están en el buzón. Puedes moverlos a otra carpeta local, devolverlos a una cuenta o eliminarlos.");
            return;
        }
        void Flags(bool all, bool add, MessageFlags f) => Run(async () => { var rows = all ? await ExpandAsync(ids) : [.. ids]; await Task.Run(() => Service.SetFlags(rows, add, f)); });
        switch (a)
        {
            case MessageAction.Archive: Undoable("Archivado", ids, x => Service.MoveAsync(x, FolderRole.Archive), wholeThread); break;
            case MessageAction.Junk: Undoable("Movido a no deseado", ids, x => Service.MoveAsync(x, FolderRole.Junk), wholeThread); break;
            case MessageAction.Delete: Undoable("Eliminado", ids, x => Task.FromResult(Service.Delete(x)), wholeThread); break;
            case MessageAction.ToggleRead:
                var unread = list.Any(m => m.IsUnread || m.ThreadUnread > 0);
                _markRead?.Cancel();
                Flags(unread, unread, MessageFlags.Seen);
                break;
            case MessageAction.Flag:
                var on1 = !list.All(m => m.IsFlagged);
                Flags(!on1, on1, MessageFlags.Flagged);
                break;
            case MessageAction.Pin:
                var pin = !list.All(m => m.IsPinned);
                Run(() => Task.Run(() => Store.SetPinned(ids, pin)));
                break;
            case MessageAction.Snooze: Snooze(ids, SnoozeOption.Tomorrow.Date(DateTime.Now)); break;
        }
    }

    public void SetFlag(long id, bool add, MessageFlags f) => Run(() => Task.Run(() => Service.SetFlags([id], add, f)));

    /// <summary>Carpetas a las que se está llevando correo una y otra vez, para no buscarlas en la lista.</summary>
    public List<Folder> SuggestedFolders(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return [];
        var options = Destinations(ids);
        // Archivo, papelera y no deseado ya tienen su propia orden.
        return [.. Prefs.Moves.Suggestions(DateTimeOffset.Now, k => options.TryGetValue(k, out var f) && f.Role is not (FolderRole.Archive or FolderRole.Trash or FolderRole.Junk)).Select(k => options[k])];
    }

    // Favoritos

    public List<Folder> FavoriteFolders => [.. Prefs.Favorites.Select(k => Folders.FirstOrDefault(f => f.Selectable && FolderKey.Of(f) == k)).OfType<Folder>()];
    public bool IsFavorite(Folder f) => Prefs.Favorites.Contains(FolderKey.Of(f));
    public void ToggleFavorite(Folder f) => ChangePrefs(p => { if (!p.Favorites.Remove(FolderKey.Of(f))) p.Favorites.Add(FolderKey.Of(f)); });

    // El orden de los buzones es uno solo: vale para sus secciones, «Todas las bandejas», «Enviados» y los ajustes.
    public void MoveAccount(string id, string target)
    {
        int from = Accounts.FindIndex(a => a.Id == id), to = Accounts.FindIndex(a => a.Id == target);
        if (from < 0 || to < 0 || from == to) return;
        // Ocupa el sitio del otro y los de en medio se corren.
        var list = Accounts.ToList();
        list.RemoveAt(from);
        list.Insert(to, Accounts[from]);
        Accounts = list;
        SidebarChanged?.Invoke();
        var ids = list.Select(a => a.Id).ToList();
        Run(() => Task.Run(() => Store.Reorder(ids)));
    }
    /// <summary>El buzón de encima (-1) o de debajo (1), si lo hay.</summary>
    public string? Neighbor(string id, int step) => Accounts.FindIndex(a => a.Id == id) is >= 0 and var i ? Accounts.ElementAtOrDefault(i + step)?.Id : null;

    public void MoveFavorite(Folder f, int step)
    {
        // Las que no se ven (de una cuenta desconectada, por ejemplo) se conservan al final.
        var seen = FavoriteFolders.Select(FolderKey.Of).ToList();
        int from = seen.IndexOf(FolderKey.Of(f)), to = from + step;
        if (from < 0 || to < 0 || to >= seen.Count) return;
        (seen[from], seen[to]) = (seen[to], seen[from]);
        ChangePrefs(p => p.Favorites = [.. seen, .. p.Favorites.Where(k => !seen.Contains(k))]);
    }

    public void Snooze(IReadOnlyList<long> ids, DateTimeOffset? until) => Run(async () =>
    {
        var all = await ExpandAsync(ids);
        Leave(ids);
        await Task.Run(() => Service.Snooze(all, until));
    });

    public void MarkAllRead(SidebarItem item)
    {
        var ids = item switch { SidebarItem.InFolder f => [f.Id], SidebarItem.Unified u => Folders.Where(f => f.Role == u.Role).Select(f => f.Id).ToArray(), _ => Array.Empty<long>() };
        Run(() => Task.Run(() => { foreach (var id in ids) Service.SetFlags(Store.Ids(id), true, MessageFlags.Seen); }));
    }

    public void EmptyFolder(Folder f) => Run(() => Task.Run(() => Service.Delete(Store.Ids(f.Id), permanently: true, undo: TimeSpan.Zero)));

    private void SetToast(UndoToast? t)
    {
        _toast?.Cancel();
        Toast = t;
        ToastChanged?.Invoke();
        if (t is null) return;
        var ct = (_toast = new()).Token;
        Run(async () => { var wait = t.Expires - DateTimeOffset.Now; if (wait > TimeSpan.Zero) await Task.Delay(wait, ct); ct.ThrowIfCancellationRequested(); SetToast(null); });
    }

    public void UndoLast()
    {
        if (Toast is not { CanUndo: true } t) return;
        SetToast(null);
        if (t.MovedTo is { } moved) Remember(p => p.Moves.TakeBack(moved));
        Run(async () =>
        {
            if (t.SendId is not { } id) { await Task.Run(() => Service.Undo(t.Operations)); return; }
            if (await Task.Run(() => Service.CancelSend(id)) is { } d) Resume(d); else Failed?.Invoke("El mensaje ya se había enviado.");
        });
    }

    /// <summary>Saca un envío pendiente de la cola para seguir editándolo.</summary>
    public void Reopen(string id) => Run(async () => { if (await Task.Run(() => Service.CancelSend(id)) is { } d) Resume(d); else Failed?.Invoke("El mensaje ya se había enviado."); });

    /// <summary>Cambia la hora de un envío pendiente. Se retira antes de volver a ponerlo en cola: si ya estaba saliendo, no puede salir dos veces.</summary>
    public void Reschedule(string id, DateTimeOffset at) => Run(async () => { if (await Task.Run(() => Service.CancelSend(id)) is { } d) await Task.Run(() => Service.Send(d, at)); else Failed?.Invoke("El mensaje ya se había enviado."); });
    /// <summary>Cancela el envío y conserva el mensaje en Borradores.</summary>
    public void ReturnToDrafts(string id) => Run(async () => { if (await Task.Run(() => Service.CancelSend(id)) is { } d) await CloseComposeAsync(d, changed: true); else Failed?.Invoke("El mensaje ya se había enviado."); });

    private bool IsSyncing => Accounts.Any(a => Statuses.GetValueOrDefault(a.Id)?.State is AccountState.Connecting or AccountState.Syncing);
    /// <summary>Se está buscando correo, porque lo ha pedido el usuario o porque tocaba.</summary>
    public bool IsReceiving => _receiving || IsSyncing;
    /// <summary>Acaba de terminar bien lo que pidió el usuario.</summary>
    public bool IsUpToDate { get; private set; }
    private bool _receiving;

    /// <summary>Lo pide el usuario: se ve trabajar aunque el servidor conteste al instante, y confirma al terminar.</summary>
    public void Refresh()
    {
        if (_receiving || Accounts.Count == 0) return;
        _receiving = true; IsUpToDate = false;
        StatusChanged?.Invoke();
        Run(async () =>
        {
            try
            {
                await Task.WhenAll(Task.Run(Service.RefreshAsync), Task.Delay(900));
                for (var i = 0; i < 400 && IsSyncing; i++) await Task.Delay(150);
            }
            finally { _receiving = false; StatusChanged?.Invoke(); }
            // Si algo falla, lo explica la barra lateral.
            if (IsSyncing || Accounts.Any(a => Statuses.GetValueOrDefault(a.Id)?.State is AccountState.Offline or AccountState.NeedsLogin)) return;
            IsUpToDate = true;
            StatusChanged?.Invoke();
            await Task.Delay(2000);
            if (_receiving) return;
            IsUpToDate = false;
            StatusChanged?.Invoke();
        });
    }

    // Agenda

    public List<ContactCard> Agenda { get; private set; } = [];

    /// <summary>Para completar direcciones: primero la agenda y después lo aprendido del correo.</summary>
    public List<Contact> FindContacts(string text, int limit = 8)
    {
        var t = Text.Fold(text.Trim());
        if (t.Length == 0) return [];
        var mine = Agenda.SelectMany(c => c.Addresses).Where(a => a.Email.StartsWith(t, StringComparison.OrdinalIgnoreCase) || (" " + Text.Fold(a.Name)).Contains(" " + t, StringComparison.Ordinal)).Select(a => new Contact(a.Email, a.Name, 0)).Take(limit).ToList();
        var known = Agenda.SelectMany(c => c.Emails).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. mine.Concat(Store.Contacts(text, limit + 8).Where(c => !known.Contains(c.Email))).Take(limit)];
    }

    public ContactCard? CardFor(string email) => Agenda.FirstOrDefault(c => c.Emails.Contains(email, StringComparer.OrdinalIgnoreCase));

    /// <summary>Ficha de una dirección, creándola si hace falta.</summary>
    public ContactCard CardOrNew(MailAddress a)
    {
        if (CardFor(a.Email) is { } known) return known;
        // Lo habitual es «Nombre Apellidos»; con una coma, al revés.
        var parts = a.Name.Split(a.Name.Contains(',') ? ',' : ' ', 2);
        var second = parts.Length > 1 ? parts[1] : "";
        var c = (a.Name.Contains(',') ? new ContactCard { Family = parts[0], Given = second } : new ContactCard { Given = parts[0], Family = second });
        c.Emails = [a.Email];
        c = c.Cleaned();
        SaveCard(c);
        return c;
    }

    /// <summary>Guarda una copia limpia; una ficha que se ha quedado vacía se borra.</summary>
    public void SaveCard(ContactCard card)
    {
        var c = card.Cleaned();
        if (c.IsEmpty) { DeleteCards([c.Id]); return; }
        Agenda = [.. Agenda.Where(x => x.Id != c.Id).Append(c).OrderBy(x => x.SortKey, StringComparer.Ordinal)];
        Store.SaveCards([c]);
    }
    public void DeleteCards(IReadOnlyCollection<string> ids) { Agenda = [.. Agenda.Where(c => !ids.Contains(c.Id))]; Store.DeleteCards(ids); }

    /// <summary>Nulo si en los archivos no hay ningún contacto.</summary>
    public async Task<ImportSummary?> ImportCardsAsync(IReadOnlyList<string> paths)
    {
        var found = await Task.Run(() => paths.SelectMany(p => Core.Agenda.Parse(File.ReadAllBytes(p))).ToList());
        if (found.Count == 0) return null;
        var (changed, summary) = Core.Agenda.Merge(found, Agenda);
        await Task.Run(() => Store.SaveCards(changed));
        Agenda = await Task.Run(Store.Agenda);
        return summary;
    }

    // Redacción

    private readonly HashSet<string> _unsaved = [];
    /// <summary>Lo que se retoma (un envío deshecho o programado, un cierre inesperado) solo está en la ventana: cerrarla sin tocar nada también lo perdería.</summary>
    private void Resume(Draft d) { _unsaved.Add(d.Id); ComposeRequested?.Invoke(d); }
    public bool IsUnsaved(string draftId) => _unsaved.Contains(draftId);

    public void Compose(IEnumerable<MailAddress> to)
    {
        if (DefaultAccount is { } a) ComposeRequested?.Invoke(ComposeFactory.New(a, Signatures.For(a.Id, isReply: false)) with { To = [.. to] });
    }
    /// <summary>Falso si aún no hay ninguna cuenta.</summary>
    public bool Compose(string? mailto = null)
    {
        if (DefaultAccount is not { } a) return false;
        var s = Signatures.For(a.Id, isReply: false);
        ComposeRequested?.Invoke((mailto is null ? null : ComposeFactory.Mailto(mailto, a, s)) ?? ComposeFactory.New(a, s));
        return true;
    }

    public void Respond(DraftKind kind, MessageSummary? to = null)
    {
        if ((to ?? Reader.LastOrDefault()?.Message ?? SelectedMessages.FirstOrDefault()) is not { } m || ReplyAccount(m) is not { } a) return;
        var s = Signatures.For(a.Id, isReply: true);
        Run(async () => ComposeRequested?.Invoke(await Task.Run(async () => ComposeFactory.Response(kind, m, ParsedMessage.Parse(await Service.BodyAsync(m)), a, s))));
    }

    public void EditDraft(MessageSummary m)
    {
        if (Account(m.AccountId) is not { } a) return;
        Run(async () => ComposeRequested?.Invoke(await Task.Run(async () => ComposeFactory.Edit(m, ParsedMessage.Parse(await Service.BodyAsync(m)), a))));
    }

    private static readonly Regex AttachmentWords = new(@"\b(adjunto|adjunta|adjuntos|adjuntas|te adjunt|attached|attachment)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Error que impide enviar, o advertencia que el usuario puede ignorar.</summary>
    public (string? Error, string? Warning) CheckBeforeSending(Draft d)
    {
        if (!d.AllRecipients.Any()) return ("Añade al menos un destinatario.", null);
        if (d.AllRecipients.FirstOrDefault(r => !ComposeFactory.IsValidAddress(r.Email)) is { } bad) return ($"«{bad.Email}» no es una dirección válida.", null);
        if (string.IsNullOrWhiteSpace(d.Subject)) return (null, "El mensaje no tiene asunto.");
        var files = d.Attachments.Any(x => !ComposeHtml.IsInline(d, x));
        if (Prefs.WarnMissingAttachment && !files && AttachmentWords.IsMatch(d.Subject + " " + HtmlText.PlainText(SignatureHtml.Without(d.BodyHtml)))) return (null, "Mencionas un adjunto, pero no hay ninguno.");
        return (null, null);
    }

    public void Send(Draft d, DateTimeOffset? at = null) => Run(async () =>
    {
        _unsaved.Remove(d.Id);
        var when = at ?? DateTimeOffset.Now.AddSeconds(Prefs.UndoSendSeconds);
        await Task.Run(() => Service.Send(d, when));
        if (at is { } date) SetToast(new($"Se enviará el {Formatting.LongDate(date)}", [], d.Id, DateTimeOffset.Now.AddSeconds(6)));
        else if (Prefs.UndoSendSeconds > 0) SetToast(new("Enviando…", [], d.Id, when));
    });

    /// <summary>Al cerrar la ventana sin enviar, se guarda en Borradores.</summary>
    public async Task CloseComposeAsync(Draft d, bool changed)
    {
        _unsaved.Remove(d.Id);
        if (!changed) { await Task.Run(() => Store.DeleteDraft(d.Id)); return; }
        try { await Task.Run(() => Service.SaveDraftAsync(d)); }
        // Sin conexión queda en local y se recupera al volver a abrir la app.
        catch (Exception e) { Failed?.Invoke("El borrador está a salvo en este equipo, pero no se pudo subir a la cuenta. Se abrirá la próxima vez que inicies Mailto. " + MailException.From(e).Message); }
    }
    public void Discard(Draft d) => Run(() => Task.Run(() => Service.DiscardDraft(d)));

    // Cuentas y carpetas

    public void SaveAccount(Account a) => Run(() => Task.Run(() => Service.SaveAsync(a)));
    public void RemoveAccount(string id) => Run(async () => { await Task.Run(() => Service.RemoveAsync(id)); Statuses.Remove(id); Select(new SidebarItem.Unified(FolderRole.Inbox)); });
    public void CreateFolder(string name, string accountId, Folder? parent) => Run(() => Task.Run(() => Service.CreateFolderAsync(name, accountId, parent)));
    public void RenameFolder(Folder f, string name) => Run(async () =>
    {
        await Task.Run(() => Service.RenameFolderAsync(f, name));
        FolderRenamed(f, name);
    });
    /// <summary>Lo que se recuerda de la carpeta va con su nombre nuevo.</summary>
    internal void FolderRenamed(Folder f, string name)
    {
        string old = FolderKey.Of(f), next = f.AccountId + "|" + (f.ParentPath is { } p ? p + f.Delimiter : "") + name;
        string Now(string k) => FolderKey.Renamed(k, old, next, f.Delimiter);
        ChangePrefs(p =>
        {
            p.Favorites = [.. p.Favorites.Select(Now)];
            p.HiddenFolders = [.. p.HiddenFolders.Select(Now)];
            foreach (var e in p.Moves) e.Folder = Now(e.Folder);
        });
    }
    public void DeleteFolder(Folder f) => Run(async () => { await Task.Run(() => Service.DeleteFolderAsync(f)); Remember(p => { p.Favorites.Remove(FolderKey.Of(f)); p.Moves.RemoveAll(e => e.Folder == FolderKey.Of(f)); }); Select(new SidebarItem.Unified(FolderRole.Inbox)); });
    public void RunRules() => Run(() => Task.Run(Service.RunRulesAsync));
}
