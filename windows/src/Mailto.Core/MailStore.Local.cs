namespace Mailto.Core;

/// <summary>
/// Almacén local: carpetas que solo existen en este equipo, para vaciar los buzones sin perder el correo.
/// Por dentro es una cuenta más, sin servidor, así que lectura, búsqueda, hilos y orden funcionan igual.
/// </summary>
public static class LocalStore
{
    public const string AccountId = "local";
    internal const string TrashPath = "#papelera";
    public static bool IsLocal(this Folder f) => f.AccountId == AccountId;
    public static bool IsLocal(this MessageSummary m) => m.AccountId == AccountId;
}

/// <summary>Un mensaje completo que se va a guardar en el almacén. Sin fecha, se toma la del propio mensaje.</summary>
public sealed record LocalMail(byte[] Raw, MessageFlags Flags, DateTimeOffset? Date = null, MessageSummary? Original = null);

public sealed partial class MailStore
{
    /// <summary>La fila de cuenta que exigen las carpetas. <see cref="Accounts"/> no la devuelve.</summary>
    private const string LocalRow = """
    INSERT OR IGNORE INTO accounts VALUES('local', -1, '{}');
    INSERT OR IGNORE INTO folders(account_id,path,name,delimiter,role,selectable) VALUES('local','#papelera','Papelera','/','Trash',1);
    """;

    private static MailException Storage(string text) => new(MailErrorKind.Storage, text);

    // Carpetas

    private static string LocalPath(string name, string? parent)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.StartsWith('#')) throw Storage("nombre de carpeta no válido; no puede llevar «/» ni empezar por «#»");
        return parent is null ? name : parent + "/" + name;
    }
    private static MailException Taken(string name) => Storage($"ya hay una carpeta «{name}» en ese sitio");

    public Folder CreateLocalFolder(string name, Folder? parent = null)
    {
        var path = LocalPath(name, parent?.Path);
        if (Folder(LocalStore.AccountId, path) is not null) throw Taken(name);
        Write(() => _db.Run("INSERT INTO folders(account_id,path,name,delimiter,role,selectable) VALUES('local',?,?,'/','Other',1)", path, name));
        return Folder(LocalStore.AccountId, path)!;
    }
    /// <summary>La carpeta con esa ruta de nombres, creando lo que falte.</summary>
    public Folder LocalFolder(IEnumerable<string> names)
    {
        Folder? f = null;
        foreach (var n in names) f = Folder(LocalStore.AccountId, LocalPath(n, f?.Path)) ?? CreateLocalFolder(n, f);
        return f ?? throw Storage("falta el nombre de la carpeta");
    }

    public void RenameLocalFolder(Folder f, string name)
    {
        var path = LocalPath(name, f.ParentPath);
        if (path == f.Path) return;
        if (Folder(LocalStore.AccountId, path) is not null) throw Taken(name);
        var branch = LocalBranch(f);
        Write(() =>
        {
            foreach (var sub in branch) _db.Run("UPDATE folders SET path=? WHERE id=?", path + sub.Path[f.Path.Length..], sub.Id);
            _db.Run("UPDATE folders SET name=? WHERE id=?", name, f.Id);
        });
    }

    /// <summary>Borra la carpeta y sus subcarpetas. Los mensajes van a la papelera local: aquí no hay otra copia.</summary>
    public void DeleteLocalFolder(Folder f)
    {
        if (!f.IsLocal() || f.Role == FolderRole.Trash || Folder(LocalStore.AccountId, FolderRole.Trash) is not { } trash) return;
        FlushLocal(ignoreDelay: true);
        var branch = LocalBranch(f);
        Write(() =>
        {
            foreach (var sub in branch)
            {
                _db.Run("UPDATE messages SET folder_id=? WHERE folder_id=?", trash.Id, sub.Id);
                _db.Run("DELETE FROM folders WHERE id=?", sub.Id);
            }
        });
    }
    /// <summary>La carpeta y todo lo que cuelga de ella, primero la de arriba.</summary>
    public List<Folder> LocalBranch(Folder f) =>
        [.. Folders(LocalStore.AccountId).Where(x => x.Path == f.Path || x.Path.StartsWith(f.Path + "/", StringComparison.Ordinal)).OrderBy(x => x.Path, StringComparer.Ordinal)];

    // Mensajes

    /// <summary>Guarda los mensajes enteros en disco. Si algo falla no queda ninguno a medias.</summary>
    public void AddLocal(IReadOnlyList<LocalMail> list, Folder folder) => SaveLocal(list, folder, _ => { });

    /// <summary>
    /// Guarda una copia local y, en la misma operación, pone en cola el borrado de los originales en el servidor.
    /// Devuelve los identificadores con los que deshacer.
    /// </summary>
    public List<long> Stash(IReadOnlyList<LocalMail> list, Folder folder, TimeSpan undoWindow)
    {
        List<long> ops = [];
        SaveLocal(list, folder, copies =>
        {
            foreach (var g in list.Zip(copies).Where(p => p.First.Original is not null).GroupBy(p => p.First.Original!.FolderId))
            {
                foreach (var (m, _) in g) _db.Run("UPDATE messages SET hidden=1 WHERE id=?", m.Original!.Id);
                var queued = Enqueue(g.Select(p => p.First.Original!), new PendingOp(PendingKind.Stash, Copies: [.. g.Select(p => p.Second)]), undoWindow);
                if (queued.Count == 0) throw new MailException(MailErrorKind.NotFound, "la carpeta de origen");
                ops.AddRange(queued);
            }
        });
        return ops;
    }

    private void SaveLocal(IReadOnlyList<LocalMail> list, Folder folder, Action<List<long>> then)
    {
        if (!folder.IsLocal()) throw Storage("la carpeta no es local");
        if (list.Count == 0) return;
        List<long> written = [];
        try
        {
            lock (_gate)
            {
                // El original se borrará después: esto tiene que estar en el disco de verdad, no en una caché del sistema.
                _db.Run("PRAGMA synchronous=FULL");
                try
                {
                    _db.Tx(() =>
                    {
                        var uid = _db.Scalar("SELECT ifnull(max(uid),0) FROM messages WHERE account_id='local'") ?? 0;
                        foreach (var m in list)
                        {
                            if (m.Raw.Length == 0) throw Storage("el mensaje está vacío");
                            var p = ParsedMessage.Parse(m.Raw);
                            var head = FetchedMessage.Of(p, (uint)++uid, m.Flags, m.Date, m.Raw.Length);
                            var id = InsertRow(head, folder) ?? throw Storage($"no se pudo guardar «{head.Subject}»");
                            written.Add(id);
                            WriteLocalFile(id, m.Raw);
                            IndexBody(id, p);
                            if (m.Original is { } o) _db.Run("UPDATE messages SET date=?, pinned=?, snooze_until=? WHERE id=?", o.Date, o.IsPinned, o.SnoozedUntil, id);
                        }
                        then(written);
                    });
                }
                finally { _db.Run("PRAGMA synchronous=NORMAL"); }
            }
        }
        catch
        {
            foreach (var id in written) try { File.Delete(LocalFile(id)); } catch (IOException) { }
            throw;
        }
        Changed?.Invoke();
    }

    private void WriteLocalFile(long id, byte[] raw)
    {
        var path = LocalFile(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var f = new FileStream(path, FileMode.Create, FileAccess.Write)) { f.Write(raw); f.Flush(flushToDisk: true); }
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(raw)) throw Storage("la copia en el disco no coincide con el original");
    }

    /// <summary>Entre carpetas locales es inmediato; se anota de dónde venían para poder deshacerlo.</summary>
    internal List<long> Relocate(IEnumerable<long> ids, Folder folder, TimeSpan undoWindow)
    {
        List<long> ops = [];
        var list = Messages(ids).Where(m => m.IsLocal() && m.FolderId != folder.Id).ToList();
        if (list.Count == 0) return ops;
        Write(() =>
        {
            foreach (var m in list) _db.Run("UPDATE messages SET folder_id=? WHERE id=?", folder.Id, m.Id);
            foreach (var g in list.GroupBy(m => m.FolderId)) ops.AddRange(Enqueue(g, new PendingOp(PendingKind.Relocate, From: g.Key), undoWindow));
        });
        return ops;
    }

    /// <summary>Da por definitivo lo que ya no se puede deshacer.</summary>
    public void FlushLocal(bool ignoreDelay = false)
    {
        foreach (var item in Read(() => PendingCore(LocalStore.AccountId, ignoreDelay))) if (Begin(item)) Finish(item);
    }

    /// <summary>Quita del almacén lo que ya se ha entregado a un servidor.</summary>
    internal void RemoveLocal(long id)
    {
        var gone = false;
        Write(() => gone = _db.Run("DELETE FROM messages WHERE id=? AND account_id='local'", id) > 0);
        if (gone) RemoveBody(id);
    }

    /// <summary>Para no importar dos veces lo mismo.</summary>
    public HashSet<string> MessageIds(long folderId) => [.. Read(() => _db.Query("SELECT message_id FROM messages WHERE folder_id=? AND message_id<>''", r => r.GetString(0), folderId))];
}
