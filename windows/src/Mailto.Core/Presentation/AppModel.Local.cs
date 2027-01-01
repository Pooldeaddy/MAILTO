namespace Mailto.Core.Presentation;

/// <summary>Tarea larga en marcha, con su avance.</summary>
public sealed record Activity(string Title, int Done = 0, int Total = 0);

/// <summary>Almacén local: mover a este equipo, devolver a una cuenta, exportar e importar.</summary>
public sealed partial class AppModel
{
    public const string LocalName = "En este equipo";
    /// <summary>Nombre visible de la cuenta, o del almacén local.</summary>
    public string OwnerName(string accountId) => accountId == LocalStore.AccountId ? LocalName : Account(accountId)?.Label ?? "";
    /// <summary>Las del usuario, sin la papelera.</summary>
    public List<Folder> LocalFolders => [.. Folders.Where(f => f.IsLocal() && f.Role != FolderRole.Trash)];

    public Activity? Activity { get; private set; }
    public event Action? ActivityChanged;
    /// <summary>La primera vez que se va a llevar correo a este equipo: hay que explicar que deja de estar en el servidor.</summary>
    public event Action<IReadOnlyList<long>, Folder>? StashAsked;

    private CancellationTokenSource? _activity;
    private Task _working = Task.CompletedTask;

    /// <summary>Una cada vez, con su avance a la vista y la posibilidad de pararla.</summary>
    private void Long(string title, Func<MailProgress, CancellationToken, Task> body)
    {
        if (_activity is not null) { Failed?.Invoke("Espera a que termine lo que está en marcha."); return; }
        var stop = _activity = new();
        var latest = new Activity(title);
        long last = 0;
        void Show(Activity? a) { Activity = a; ActivityChanged?.Invoke(); }
        void Report(int done, int total)
        {
            // Con miles de mensajes, avisar de cada uno frenaría la ventana.
            var now = Environment.TickCount64;
            if (now - last < 60 && done < total) return;
            last = now;
            _post(() => { if (_activity != stop) return; latest = latest with { Done = done, Total = total }; if (Activity is not null) Show(latest); });
        }
        async Task Work()
        {
            var over = false;
            // Si acaba enseguida, no llega a asomar.
            Run(async () => { await Task.Delay(400); if (!over) Show(latest); });
            try { await body(Report, stop.Token); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { throw new MailException(MailErrorKind.Storage, e.Message, e); }
            finally { over = true; _activity = null; if (Activity is not null) Show(null); }
        }
        _working = RunAsync(Work);
    }
    /// <summary>Para lo que haya en marcha. Lo que ya se ha guardado se conserva.</summary>
    public Task StopActivityAsync() { _activity?.Cancel(); return _working; }

    /// <summary>Los de la lista y, si alguno no está en ella (una ventana aparte), el guardado.</summary>
    private List<MessageSummary> Known(IReadOnlyCollection<long> ids) => [.. ids.Select(i => Messages.FirstOrDefault(m => m.Id == i) ?? Store.Message(i)).OfType<MessageSummary>()];

    public void Move(IReadOnlyList<long> ids, Folder f)
    {
        var local = Known(ids).Where(m => m.IsLocal()).Select(m => m.Id).ToHashSet();
        if (f.IsLocal())
        {
            if (local.Count < ids.Count && !Prefs.LocalExplained) StashAsked?.Invoke(ids, f); else Stash(ids, f);
            return;
        }
        if (local.Count > 0) Upload([.. local], f);
        if (ids.Where(i => !local.Contains(i)).ToList() is { Count: > 0 } rest) Undoable("Movido a " + DisplayName(f), rest, x => Task.FromResult(Service.Move(x, f)), movedTo: FolderKey.Of(f));
    }
    /// <summary>Ya se ha explicado y el usuario quiere seguir.</summary>
    public void ConfirmStash(IReadOnlyList<long> ids, Folder f) { Remember(p => p.LocalExplained = true); Stash(ids, f); }

    private void Stash(IReadOnlyList<long> ids, Folder f) => Long($"Guardando en «{DisplayName(f)}»", async (report, ct) =>
    {
        var all = await ExpandAsync(ids);
        Leave(ids);
        var r = await Task.Run(() => Service.StashAsync(all, f, progress: report, ct: ct), CancellationToken.None);
        if (r.Saved > 0)
        {
            var text = $"Guardado en {DisplayName(f)}{(r.Saved == 1 ? "" : $" ({r.Saved})")}{(r.Bytes > 1_000_000 ? $", {Formatting.Size(r.Bytes)} menos en el servidor" : "")}";
            SetToast(new(text, r.Ops, null, DateTimeOffset.Now + MailService.UndoWindow, FolderKey.Of(f)));
            Remember(p => p.Moves.Record(FolderKey.Of(f), DateTimeOffset.Now));
        }
        if (r.Failure is { } e) Failed?.Invoke($"{(all.Count - r.Saved == 1 ? "Un mensaje sigue" : $"{all.Count - r.Saved} mensajes siguen")} en su sitio, sin tocar. {e}");
    });

    private void Upload(IReadOnlyList<long> ids, Folder f) => Long("Devolviendo a " + OwnerName(f.AccountId), async (report, ct) =>
    {
        var all = await ExpandAsync(ids);
        Leave(ids);
        var n = await Task.Run(() => Service.UploadAsync(all, f, report, ct), CancellationToken.None);
        Inform(n == 1 ? "Devuelto a " + DisplayName(f) : $"{n} mensajes devueltos a {DisplayName(f)}");
    });

    private void Inform(string text, string? path = null) => SetToast(new(text, [], null, DateTimeOffset.Now.AddSeconds(path is null ? 4 : 10), Path: path));

    /// <param name="moving">Mensajes que se van a llevar a la carpeta nueva.</param>
    public void CreateLocalFolder(string name, Folder? parent = null, IReadOnlyList<long>? moving = null) => Run(async () =>
    {
        var f = await Task.Run(() => Store.CreateLocalFolder(name, parent));
        await ReloadAsync();
        if (moving is { Count: > 0 }) Move(moving, f); else Select(new SidebarItem.InFolder(f.Id));
    });

    public bool HasLocalMail => Folders.Any(f => f.IsLocal() && f.Total > 0);

    /// <param name="branch">Una carpeta con sus subcarpetas; sin ella, todo el almacén.</param>
    public void ExportLocal(string directory, Folder? branch = null) => Long("Exportando", async (report, ct) =>
    {
        var day = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var (path, r) = await Task.Run(() => LocalBackup.Export(branch is null ? Store.Folders(LocalStore.AccountId).Where(f => f.Role != FolderRole.Trash || f.Total > 0) : Store.LocalBranch(branch),
            Store, directory, branch is null ? "Correo de Mailto " + day : $"{branch.Name} {day}", report, ct), CancellationToken.None);
        if (r.Failed > 0) Failed?.Invoke(r.Failed == 1 ? "Un mensaje no se ha podido leer y no está en la copia." : $"{r.Failed} mensajes no se han podido leer y no están en la copia.");
        Inform(r.Messages == 1 ? "Un mensaje exportado" : $"{r.Messages} mensajes exportados", path);
    });

    public void ImportLocal(IReadOnlyList<string> paths) => Long("Importando", async (report, ct) =>
    {
        var r = await Task.Run(() => LocalBackup.Sources(paths) is { Count: > 0 } found ? LocalBackup.Import(found, Store, report, ct) : null, CancellationToken.None);
        if (r is null) { Failed?.Invoke("No hay correo que importar en lo que has elegido. Se admiten archivos .mbox y .eml; los .pst de Outlook, no."); return; }
        Inform((r.Messages == 1 ? "Un mensaje importado" : $"{r.Messages} mensajes importados") + (r.Repeated == 0 ? "" : r.Repeated == 1 ? "; uno ya estaba" : $"; {r.Repeated} ya estaban"));
    });

    /// <summary>La última a la que se movió algo y que sirve para estos mensajes.</summary>
    public Folder? LastFolder(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return null;
        var options = Destinations(ids);
        return Prefs.Moves.Select(e => options.GetValueOrDefault(e.Folder)).FirstOrDefault(f => f is not null);
    }

    /// <summary>Carpetas que valen para todos: las de su cuenta, si es la misma, y las locales, que admiten correo de cualquiera.</summary>
    private Dictionary<string, Folder> Destinations(IReadOnlyCollection<long> ids)
    {
        var list = Known(ids);
        var owners = list.Select(x => x.AccountId).Distinct().ToList();
        var here = list.Select(x => x.FolderId).Distinct().ToList();
        return Folders.Where(f => f.Selectable && (f.IsLocal() || owners is [var one] && f.AccountId == one) && !(here is [var only] && only == f.Id)).ToDictionary(FolderKey.Of);
    }

    /// <summary>Un mensaje del almacén ya no es de ninguna cuenta: se contesta desde la que lo recibió.</summary>
    private Account? ReplyAccount(MessageSummary m)
    {
        if (Account(m.AccountId) is { } a) return a;
        var mine = m.To.Concat(m.Cc).Append(m.From).Select(x => x.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Accounts.FirstOrDefault(x => x.AllAddresses.Any(mine.Contains)) ?? Account(Prefs.DefaultAccountId) ?? Accounts.FirstOrDefault();
    }

    public void SelectNext(int step)
    {
        var order = Groups(DateTime.Now).SelectMany(g => g.Messages).ToList();
        if (order.Count == 0) return;
        var at = order.FindIndex(m => Selection.Contains(m.Id));
        var to = at < 0 ? 0 : at + step;
        if (to >= 0 && to < order.Count) SetSelection([order[to].Id]);
    }
}
