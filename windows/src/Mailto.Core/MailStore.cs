using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Mailto.Core;

/// <remarks>
/// <c>Stash</c>: ya tienen copia en el almacén local (<c>Copies</c>) y se borran del servidor de forma definitiva.
/// <c>Relocate</c>: movidos entre carpetas locales; ya está hecho, solo se recuerda para poder deshacerlo.
/// </remarks>
public enum PendingKind { Flags, Move, Expunge, Stash, Relocate }
public sealed record PendingOp(PendingKind Kind, bool Add = false, MessageFlags Flags = MessageFlags.None, string Path = "", List<long>? Copies = null, long From = 0)
{
    internal bool RemovesRows => Kind is not PendingKind.Flags and not PendingKind.Relocate;
}
public sealed record PendingItem(long Id, string FolderPath, List<long> Rows, List<uint> Uids, PendingOp Op, int Attempts);

/// <summary>
/// Caché local. Todo lo que ve la interfaz sale de aquí, así que la app funciona igual sin conexión.
/// Los métodos son síncronos y seguros entre hilos; la interfaz los llama desde <c>Task.Run</c>.
/// </summary>
public sealed partial class MailStore : IDisposable
{
    private readonly Db _db;
    private readonly string _bodies;
    /// <summary>Correo que solo existe aquí: aparte de la caché, para que nadie lo confunda con ella.</summary>
    private readonly string _localBodies;
    private readonly Lock _gate = new();

    /// <summary>Algo cambió. Se emite en el hilo que hizo el cambio.</summary>
    public event Action? Changed;

    public MailStore(string directory)
    {
        _bodies = Path.Combine(directory, "Mensajes");
        _localBodies = Path.Combine(directory, "Almacén local");
        Directory.CreateDirectory(_bodies);
        _db = new Db(Path.Combine(directory, "correo.sqlite"));
        _db.Run(Schema);
        _db.Run(LocalRow);
        // Un envío a medias al cerrarse la app pudo salir o no: decide el usuario, no se reintenta a ciegas.
        _db.Run("UPDATE outbox SET state='failed', error='La app se cerró durante el envío. Comprueba en Enviados si salió antes de reintentar.' WHERE state='sending'");
    }

    private const string Schema = """
    CREATE TABLE IF NOT EXISTS kv(key TEXT PRIMARY KEY, value TEXT NOT NULL);
    CREATE TABLE IF NOT EXISTS accounts(id TEXT PRIMARY KEY, position INTEGER NOT NULL, json TEXT NOT NULL);
    CREATE TABLE IF NOT EXISTS folders(
      id INTEGER PRIMARY KEY, account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
      path TEXT NOT NULL, name TEXT NOT NULL, delimiter TEXT NOT NULL, role TEXT NOT NULL, selectable INTEGER NOT NULL,
      uid_validity INTEGER NOT NULL DEFAULT 0, modseq INTEGER NOT NULL DEFAULT 0, server_count INTEGER NOT NULL DEFAULT 0,
      UNIQUE(account_id, path));
    CREATE TABLE IF NOT EXISTS messages(
      id INTEGER PRIMARY KEY, folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE, account_id TEXT NOT NULL,
      uid INTEGER NOT NULL, message_id TEXT NOT NULL, thread_id INTEGER NOT NULL DEFAULT 0,
      subject TEXT NOT NULL, subject_sort TEXT NOT NULL, from_name TEXT NOT NULL, from_email TEXT NOT NULL, sender_sort TEXT NOT NULL,
      to_json TEXT NOT NULL, cc_json TEXT NOT NULL, to_text TEXT NOT NULL,
      date REAL NOT NULL, size INTEGER NOT NULL, flags INTEGER NOT NULL, has_attachments INTEGER NOT NULL,
      snippet TEXT NOT NULL DEFAULT '', has_body INTEGER NOT NULL DEFAULT 0, pinned INTEGER NOT NULL DEFAULT 0,
      snooze_until REAL, list_unsub TEXT NOT NULL DEFAULT '', hidden INTEGER NOT NULL DEFAULT 0,
      UNIQUE(folder_id, uid));
    CREATE INDEX IF NOT EXISTS idx_messages_folder_date ON messages(folder_id, date DESC);
    CREATE INDEX IF NOT EXISTS idx_messages_thread ON messages(account_id, thread_id);
    CREATE INDEX IF NOT EXISTS idx_messages_mid ON messages(account_id, message_id);
    CREATE TABLE IF NOT EXISTS thread_refs(account_id TEXT NOT NULL, message_id TEXT NOT NULL, thread_id INTEGER NOT NULL,
      PRIMARY KEY(account_id, message_id)) WITHOUT ROWID;
    CREATE INDEX IF NOT EXISTS idx_thread_refs ON thread_refs(account_id, thread_id);
    CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(subject, sender, recipients, body, tokenize='unicode61 remove_diacritics 2');
    CREATE TRIGGER IF NOT EXISTS messages_ad AFTER DELETE ON messages BEGIN DELETE FROM messages_fts WHERE rowid = old.id; END;
    CREATE TABLE IF NOT EXISTS pending(id INTEGER PRIMARY KEY, account_id TEXT NOT NULL, folder_path TEXT NOT NULL, rows TEXT NOT NULL,
      uids TEXT NOT NULL, op TEXT NOT NULL, not_before REAL NOT NULL, attempts INTEGER NOT NULL DEFAULT 0);
    CREATE TABLE IF NOT EXISTS outbox(id TEXT PRIMARY KEY, account_id TEXT NOT NULL, draft TEXT NOT NULL, send_at REAL NOT NULL,
      state TEXT NOT NULL, error TEXT);
    CREATE TABLE IF NOT EXISTS drafts(id TEXT PRIMARY KEY, draft TEXT NOT NULL, updated REAL NOT NULL);
    CREATE TABLE IF NOT EXISTS agenda(id TEXT PRIMARY KEY, card TEXT NOT NULL);
    CREATE TABLE IF NOT EXISTS contacts(email TEXT PRIMARY KEY, name TEXT NOT NULL, uses INTEGER NOT NULL, last REAL NOT NULL);
    """;

    private T Read<T>(Func<T> f) { lock (_gate) return f(); }
    /// <summary>Modifica en una transacción y avisa después, ya fuera del cerrojo.</summary>
    private void Write(Action f, bool notify = true)
    {
        lock (_gate) _db.Tx(f);
        if (notify) Changed?.Invoke();
    }

    public void Dispose() { lock (_gate) _db.Dispose(); }

    // Preferencias

    public T? Value<T>(string key) => Read(() => _db.Query("SELECT value FROM kv WHERE key=?", r => r.GetString(0), key).FirstOrDefault()) is { } s ? Json.Read<T>(s) : default;
    public void SetValue<T>(string key, T v) =>
        Write(() => _db.Run("INSERT INTO kv VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, Json.Write(v)), notify: false);

    // Cuentas

    public List<Account> Accounts() => Read(() => _db.Query("SELECT json FROM accounts WHERE id<>'local' ORDER BY position", r => Json.Read<Account>(r.GetString(0)))).OfType<Account>().ToList();
    public Account? Account(string id) => Accounts().FirstOrDefault(a => a.Id == id);
    public void Save(Account a) => Write(() => _db.Run("""
        INSERT INTO accounts VALUES(?, (SELECT ifnull(max(position),0)+1 FROM accounts), ?)
        ON CONFLICT(id) DO UPDATE SET json=excluded.json
        """, a.Id, Json.Write(a)));
    public void Reorder(IReadOnlyList<string> ids) => Write(() => { for (var i = 0; i < ids.Count; i++) _db.Run("UPDATE accounts SET position=? WHERE id=?", i, ids[i]); });
    public void DeleteAccount(string id)
    {
        if (id == LocalStore.AccountId) return;
        List<long> rows = [];
        Write(() =>
        {
            rows = _db.Query("SELECT id FROM messages WHERE account_id=? AND has_body=1", r => r.GetInt64(0), id);
            foreach (var t in new[] { "pending", "outbox", "thread_refs" }) _db.Run($"DELETE FROM {t} WHERE account_id=?", id);
            _db.Run("DELETE FROM accounts WHERE id=?", id);
        });
        rows.ForEach(RemoveBody);
    }

    // Carpetas

    private const string FolderSelect = """
    SELECT f.id, f.account_id, f.path, f.name, f.delimiter, f.role, f.selectable, f.uid_validity, f.modseq, f.server_count,
      (SELECT count(*) FROM messages m WHERE m.folder_id=f.id AND m.hidden=0 AND m.flags&1=0 AND (m.snooze_until IS NULL OR m.snooze_until<=unixepoch())),
      (SELECT count(*) FROM messages m WHERE m.folder_id=f.id AND m.hidden=0)
    FROM folders f
    """;
    private static Folder MapFolder(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        Enum.TryParse<FolderRole>(r.GetString(5), out var role) ? role : FolderRole.Other, r.GetInt64(6) == 1, (uint)r.GetInt64(7), (ulong)r.GetInt64(8),
        r.GetInt32(9), r.GetInt32(10), r.GetInt32(11));

    public List<Folder> Folders(string? accountId = null) =>
        Read(() => accountId is null ? _db.Query(FolderSelect, MapFolder) : _db.Query(FolderSelect + " WHERE f.account_id=?", MapFolder, accountId))
            .OrderBy(f => f.Role).ThenBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase).ToList();
    public Folder? Folder(long id) => Read(() => _db.Query(FolderSelect + " WHERE f.id=?", MapFolder, id).FirstOrDefault());
    public Folder? Folder(string accountId, FolderRole role) =>
        Read(() => _db.Query(FolderSelect + " WHERE f.account_id=? AND f.role=? AND f.selectable=1", MapFolder, accountId, role.ToString()).FirstOrDefault());
    public Folder? Folder(string accountId, string path) => Read(() => _db.Query(FolderSelect + " WHERE f.account_id=? AND f.path=?", MapFolder, accountId, path).FirstOrDefault());

    public void SyncFolderList(string accountId, IReadOnlyCollection<RemoteFolder> remote)
    {
        if (remote.Count == 0) return;
        List<long> orphans = [];
        Write(() =>
        {
            foreach (var f in remote)
                _db.Run("""
                INSERT INTO folders(account_id,path,name,delimiter,role,selectable) VALUES(?,?,?,?,?,?)
                ON CONFLICT(account_id,path) DO UPDATE SET name=excluded.name, delimiter=excluded.delimiter, role=excluded.role, selectable=excluded.selectable
                """, accountId, f.Path, f.Name, f.Delimiter, f.Role.ToString(), f.Selectable);
            var keep = remote.Select(f => f.Path).ToHashSet();
            foreach (var (id, path) in _db.Query("SELECT id, path FROM folders WHERE account_id=?", r => (r.GetInt64(0), r.GetString(1)), accountId))
                if (!keep.Contains(path))
                {
                    // Los identificadores se reutilizan: un archivo olvidado acabaría siendo el contenido de otro mensaje.
                    orphans.AddRange(_db.Query("SELECT id FROM messages WHERE folder_id=? AND has_body=1", r => r.GetInt64(0), id));
                    _db.Run("DELETE FROM folders WHERE id=?", id);
                }
        });
        orphans.ForEach(RemoveBody);
    }

    public void UpdateSyncState(long folderId, uint uidValidity, ulong modSeq, int count) =>
        Write(() => _db.Run("UPDATE folders SET uid_validity=?, modseq=?, server_count=? WHERE id=?", uidValidity, modSeq, count, folderId), notify: false);

    public void Clear(long folderId)
    {
        List<long> ids = [];
        Write(() =>
        {
            ids = _db.Query("SELECT id FROM messages WHERE folder_id=? AND has_body=1", r => r.GetInt64(0), folderId);
            // El servidor ha renumerado la carpeta: lo que estaba en cola apuntaría ahora a otros mensajes.
            _db.Run("DELETE FROM pending WHERE EXISTS (SELECT 1 FROM folders f WHERE f.id=? AND f.account_id=pending.account_id AND f.path=pending.folder_path)", folderId);
            _db.Run("DELETE FROM messages WHERE folder_id=?", folderId);
        });
        ids.ForEach(RemoveBody);
    }

    // Mensajes: sincronización

    public uint? MaxUid(long folderId) => Read(() => _db.Scalar("SELECT max(uid) FROM messages WHERE folder_id=?", folderId)) is { } v ? (uint)v : null;
    public HashSet<uint> KnownUids(long folderId) => Read(() => _db.Query("SELECT uid FROM messages WHERE folder_id=?", r => (uint)r.GetInt64(0), folderId)).ToHashSet();

    [GeneratedRegex(@"^(?:(?:re|rv|fw|fwd|aw|tr|res|enc)(?:\[\d+\])?\s*:\s*)+")] private static partial Regex ReplyPrefix();
    internal static string NormalizedSubject(string s) => ReplyPrefix().Replace(Text.Fold(s).Trim(), "");

    /// <summary>Une por Message-ID/References todos los hilos que el mensaje conecta.</summary>
    private long AssignThread(string accountId, string messageId, IEnumerable<string> references)
    {
        var ids = references.Prepend(messageId).Where(x => x.Length > 0).Distinct().Take(60).ToList();
        if (ids.Count == 0) return NextThread();
        var found = _db.Query($"SELECT DISTINCT thread_id FROM thread_refs WHERE account_id=? AND message_id IN ({string.Join(',', ids.Select(_ => '?'))})",
            r => r.GetInt64(0), [accountId, .. ids]);
        found.Sort();
        var thread = found.Count > 0 ? found[0] : NextThread();
        foreach (var other in found.Skip(1))
        {
            _db.Run("UPDATE thread_refs SET thread_id=? WHERE account_id=? AND thread_id=?", thread, accountId, other);
            _db.Run("UPDATE messages SET thread_id=? WHERE account_id=? AND thread_id=?", thread, accountId, other);
        }
        foreach (var id in ids) _db.Run("INSERT OR IGNORE INTO thread_refs VALUES(?,?,?)", accountId, id, thread);
        return thread;
    }
    private long NextThread()
    {
        _db.Run("INSERT INTO kv VALUES('_thread', 1) ON CONFLICT(key) DO UPDATE SET value=value+1");
        return _db.Scalar("SELECT value FROM kv WHERE key='_thread'") ?? 1;
    }

    public List<long> Insert(IReadOnlyCollection<FetchedMessage> list, Folder folder)
    {
        List<long> ids = [];
        if (list.Count == 0) return ids;
        Write(() =>
        {
            foreach (var m in list)
            {
                if (InsertRow(m, folder) is not { } id) continue;
                ids.Add(id);
                if (folder.Role == FolderRole.Sent) foreach (var a in m.To.Concat(m.Cc)) LearnContact(a, m.Date);
            }
        });
        return ids;
    }

    /// <summary>Nada si ya estaba.</summary>
    private long? InsertRow(FetchedMessage m, Folder folder)
    {
        var thread = AssignThread(folder.AccountId, m.MessageId, m.References);
        var recipients = m.To.Concat(m.Cc).Select(a => a.Full).ToList();
        var n = _db.Run("""
        INSERT OR IGNORE INTO messages(folder_id,account_id,uid,message_id,thread_id,subject,subject_sort,from_name,from_email,sender_sort,
          to_json,cc_json,to_text,date,size,flags,has_attachments,list_unsub) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
        """, folder.Id, folder.AccountId, m.Uid, m.MessageId, thread, m.Subject, NormalizedSubject(m.Subject), m.From.Name, m.From.Email,
            Text.Fold(m.From.Display), Json.Write(m.To), Json.Write(m.Cc), string.Join(", ", recipients), m.Date, m.Size, m.Flags, m.HasAttachments, m.ListUnsubscribe);
        if (n == 0) return null;
        var id = _db.LastId;
        _db.Run("INSERT INTO messages_fts(rowid,subject,sender,recipients,body) VALUES(?,?,?,?,'')", id, m.Subject, m.From.Full, string.Join(' ', recipients));
        return id;
    }

    /// <summary>Aplica el estado del servidor a los mensajes consultados, respetando los cambios locales que aún no se han enviado.</summary>
    public void Reconcile(long folderId, IReadOnlyCollection<uint> asked, IReadOnlyDictionary<uint, MessageFlags> server)
    {
        if (Folder(folderId) is not { } f) return;
        var scope = asked.ToHashSet();
        List<long> removed = [];
        var dirty = false;
        lock (_gate) _db.Tx(() =>
        {
            var busy = PendingCore(f.AccountId, ignoreDelay: true).Where(p => p.FolderPath == f.Path).SelectMany(p => p.Uids).ToHashSet();
            foreach (var (id, uid, flags) in _db.Query("SELECT id, uid, flags FROM messages WHERE folder_id=?", r => (r.GetInt64(0), (uint)r.GetInt64(1), (MessageFlags)r.GetInt32(2)), folderId))
            {
                if (busy.Contains(uid) || !scope.Contains(uid)) continue;
                if (!server.TryGetValue(uid, out var s)) { _db.Run("DELETE FROM messages WHERE id=?", id); removed.Add(id); dirty = true; }
                else if (s != flags) { _db.Run("UPDATE messages SET flags=? WHERE id=?", s, id); dirty = true; }
            }
        });
        removed.ForEach(RemoveBody);
        if (dirty) Changed?.Invoke();
    }

    // Cuerpos

    private string BodyPath(long id) => Path.Combine(_bodies, (id % 100).ToString(), id + ".eml");
    private string LocalFile(long id) => Path.Combine(_localBodies, (id % 100).ToString(), id + ".eml");
    /// <summary>Un número de fila es de un solo mensaje: nunca hay a la vez un archivo en la caché y otro en el almacén.</summary>
    private void RemoveBody(long id)
    {
        foreach (var p in new[] { BodyPath(id), LocalFile(id) }) try { File.Delete(p); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public byte[]? Body(long id)
    {
        if (Read(() => _db.Query("SELECT account_id FROM messages WHERE id=? AND has_body=1", r => r.GetString(0), id)) is not [var owner]) return null;
        try { return File.ReadAllBytes(owner == LocalStore.AccountId ? LocalFile(id) : BodyPath(id)); } catch (IOException) { return null; }
    }

    public void SaveBody(long id, byte[] raw)
    {
        if (Read(() => _db.Scalar("SELECT 1 FROM messages WHERE id=?", id)) is null) return;
        var path = BodyPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllBytes(tmp, raw);
        File.Move(tmp, path, overwrite: true);
        var p = ParsedMessage.Parse(raw);
        Write(() => IndexBody(id, p));
    }
    private void IndexBody(long id, ParsedMessage p)
    {
        var text = p.PlainText;
        _db.Run("UPDATE messages SET has_body=1, snippet=?, has_attachments=? WHERE id=?", HtmlText.Snippet(text), p.VisibleAttachments.Any(), id);
        _db.Run("UPDATE messages_fts SET body=? WHERE rowid=?", text.Length > 200_000 ? text[..200_000] : text, id);
    }

    public List<(long Id, uint Uid)> MissingBodies(long folderId, int limit, int maxSize) => Read(() =>
        _db.Query("SELECT id, uid FROM messages WHERE folder_id=? AND has_body=0 AND hidden=0 AND size<? ORDER BY date DESC LIMIT ?", r => (r.GetInt64(0), (uint)r.GetInt64(1)), folderId, maxSize, limit));

    // Mensajes: lectura

    private const string Columns = "id, folder_id, account_id, uid, message_id, thread_id, subject, from_name, from_email, to_json, cc_json, date, size, flags, has_attachments, snippet, pinned, snooze_until, list_unsub, has_body";
    private static readonly string PrefixedColumns = string.Join(", ", Columns.Split(", ").Select(c => "m." + c));

    private static MessageSummary Map(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), FolderId = r.GetInt64(1), AccountId = r.GetString(2), Uid = (uint)r.GetInt64(3), MessageId = r.GetString(4), ThreadId = r.GetInt64(5),
        Subject = r.GetString(6), From = new MailAddress(r.GetString(7), r.GetString(8)), To = Json.Read<List<MailAddress>>(r.GetString(9)) ?? [],
        Cc = Json.Read<List<MailAddress>>(r.GetString(10)) ?? [], Date = r.Date(11).ToLocalTime(), Size = r.GetInt64(12), Flags = (MessageFlags)r.GetInt32(13),
        HasAttachments = r.GetInt64(14) == 1, Snippet = r.GetString(15), IsPinned = r.GetInt64(16) == 1, SnoozedUntil = r.DateOrNull(17)?.ToLocalTime(),
        ListUnsubscribe = r.GetString(18), HasBody = r.GetInt64(19) == 1,
    };

    private static List<string> Conditions(MessageQuery q, List<object?> args)
    {
        const string notJunk = "f.role NOT IN ('Trash','Junk')";
        List<string> c = ["m.hidden = 0"];
        args.Add(DateTimeOffset.UtcNow);
        c.Add(q.Scope is Scope.Snoozed ? "m.snooze_until > ?" : "(m.snooze_until IS NULL OR m.snooze_until <= ?)");
        switch (q.Scope)
        {
            case Scope.InFolder f: args.Add(f.Id); c.Add("m.folder_id = ?"); break;
            case Scope.Role r: args.Add(r.Value.ToString()); c.Add("f.role = ?"); break;
            case Scope.Flagged: c.Add(notJunk); c.Add("m.flags & 4 != 0"); break;
            case Scope.Everything: c.Add(notJunk); break;
            case Scope.Smart s: c.Add(notJunk); c.Add(Condition.Combine(s.Box.Conditions, s.Box.MatchAll, args) ?? "0"); break;
        }
        foreach (var f in q.Filters.Order()) c.Add(f.Sql(args));
        if (!string.IsNullOrWhiteSpace(q.Search)) c.AddRange(new SearchExpression(q.Search).Sql(args));
        return c;
    }

    public List<MessageSummary> Messages(MessageQuery q)
    {
        List<object?> args = [];
        var cond = string.Join(" AND ", Conditions(q, args));
        // Con etiquetas de Gmail un mismo mensaje está en varias carpetas: fuera de una carpeta concreta se muestra una vez.
        var part = q.Threaded ? "account_id, thread_id" : q.Scope is Scope.InFolder ? "id" : "account_id || '/' || CASE WHEN message_id='' THEN id ELSE message_id END";
        var order = "pinned DESC" + (q.UnreadFirst ? ", (tu > 0) DESC" : "") + $", {q.Sort.Column()} {(q.Ascending ? "ASC" : "DESC")}" + (q.Sort != SortKey.Date ? ", date DESC" : "");
        args.Add(q.Limit);
        var sql = $"""
        SELECT {Columns}, tc, tu FROM (
          SELECT m.*, row_number() OVER w AS rn, count(*) OVER (PARTITION BY {part}) AS tc,
                 sum(m.flags & 1 = 0) OVER (PARTITION BY {part}) AS tu
          FROM (SELECT m.* FROM messages m JOIN folders f ON f.id = m.folder_id WHERE {cond}) m
          WINDOW w AS (PARTITION BY {part} ORDER BY date DESC, id DESC))
        WHERE rn = 1 ORDER BY {order}, id DESC LIMIT ?
        """;
        return Read(() => _db.Query(sql, r => Map(r) with { ThreadCount = q.Threaded ? r.GetInt32(20) : 1, ThreadUnread = r.GetInt32(21) }, [.. args]));
    }

    public int Count(MessageQuery q, bool unreadOnly)
    {
        List<object?> args = [];
        var c = Conditions(q, args);
        if (unreadOnly) c.Add("m.flags & 1 = 0");
        return (int)(Read(() => _db.Scalar($"SELECT count(*) FROM messages m JOIN folders f ON f.id=m.folder_id WHERE {string.Join(" AND ", c)}", [.. args])) ?? 0);
    }

    private MessageSummary? MessageCore(long id) => _db.Query($"SELECT {Columns} FROM messages WHERE id=?", Map, id).FirstOrDefault();
    public MessageSummary? Message(long id) => Read(() => MessageCore(id));
    public List<MessageSummary> Messages(IEnumerable<long> ids) => Read(() => ids.Select(MessageCore).OfType<MessageSummary>().ToList());

    /// <summary>Conversación completa, incluidos los enviados, sin duplicados entre carpetas.</summary>
    public List<MessageSummary> Thread(long id) => Read<List<MessageSummary>>(() =>
    {
        if (MessageCore(id) is not { } m) return [];
        var all = _db.Query($"""
        SELECT {PrefixedColumns} FROM messages m JOIN folders f ON f.id=m.folder_id
        WHERE m.account_id=? AND m.thread_id=? AND m.hidden=0 AND (f.role NOT IN ('Trash','Junk','Drafts') OR m.folder_id=?)
        ORDER BY (m.folder_id=?) DESC, m.date
        """, Map, m.AccountId, m.ThreadId, m.FolderId, m.FolderId);
        HashSet<string> seen = [];
        return all.Where(x => x.MessageId.Length == 0 || seen.Add(x.MessageId)).OrderBy(x => x.Date).ToList();
    });

    /// <summary>Filas de la conversación dentro de la misma carpeta: sobre ellas actúan archivar, mover y eliminar.</summary>
    public List<long> ThreadRows(IEnumerable<long> ids) => Read(() => ids.Select(MessageCore).OfType<MessageSummary>()
        .SelectMany(m => _db.Query("SELECT id FROM messages WHERE folder_id=? AND account_id=? AND thread_id=? AND hidden=0", r => r.GetInt64(0), m.FolderId, m.AccountId, m.ThreadId))
        .Distinct().ToList());

    // Cambios locales con cola

    private List<long> Enqueue(IEnumerable<MessageSummary> list, PendingOp op, TimeSpan delay)
    {
        List<long> ids = [];
        foreach (var g in list.GroupBy(m => m.FolderId))
        {
            if (_db.Query("SELECT account_id, path FROM folders WHERE id=?", r => (r.GetString(0), r.GetString(1)), g.Key) is not [var (account, path)]) continue;
            _db.Run("INSERT INTO pending(account_id,folder_path,rows,uids,op,not_before) VALUES(?,?,?,?,?,?)", account, path,
                Json.Write(g.Select(m => m.Id)), Json.Write(g.Select(m => m.Uid)), Json.Write(op), DateTimeOffset.UtcNow + delay);
            ids.Add(_db.LastId);
        }
        return ids;
    }

    public void SetFlags(IEnumerable<long> ids, bool add, MessageFlags flags) => Write(() =>
    {
        var list = ids.Select(MessageCore).OfType<MessageSummary>().Where(m => add ? (m.Flags & flags) != flags : (m.Flags & flags) != 0).ToList();
        foreach (var m in list) _db.Run("UPDATE messages SET flags=? WHERE id=?", add ? m.Flags | flags : m.Flags & ~flags, m.Id);
        Enqueue(list.Where(m => !m.IsLocal()), new PendingOp(PendingKind.Flags, add, flags), TimeSpan.Zero);
    });

    /// <summary>Oculta al instante y deja la operación en espera para poder deshacerla.</summary>
    public List<long> Move(IEnumerable<long> ids, string path, TimeSpan undoWindow) => HideAndEnqueue(ids, new PendingOp(PendingKind.Move, Path: path), undoWindow);
    public List<long> Expunge(IEnumerable<long> ids, TimeSpan undoWindow) => HideAndEnqueue(ids, new PendingOp(PendingKind.Expunge), undoWindow);

    private List<long> HideAndEnqueue(IEnumerable<long> ids, PendingOp op, TimeSpan delay)
    {
        List<long> ops = [];
        Write(() =>
        {
            var list = ids.Select(MessageCore).OfType<MessageSummary>().ToList();
            foreach (var m in list) _db.Run("UPDATE messages SET hidden=1 WHERE id=?", m.Id);
            ops = Enqueue(list, op, delay);
        });
        return ops;
    }

    public void Undo(IEnumerable<long> ops)
    {
        List<long> copies = [];
        Write(() =>
        {
            foreach (var id in ops)
            {
                if (_db.Query("SELECT rows, op FROM pending WHERE id=? AND attempts=0", r => (Json.Read<List<long>>(r.GetString(0)) ?? [], Json.Read<PendingOp>(r.GetString(1))), id) is not [var (rows, op)] || op is null) continue;
                foreach (var r in rows)
                    if (op.Kind == PendingKind.Relocate) _db.Run("UPDATE messages SET folder_id=? WHERE id=?", op.From, r);
                    else _db.Run("UPDATE messages SET hidden=0 WHERE id=?", r);
                if (op.Copies is { } c)
                {
                    // La copia local sobra solo si el original sigue estando.
                    if (_db.Scalar($"SELECT count(*) FROM messages WHERE id IN ({string.Join(',', rows)})") != rows.Count) continue;
                    foreach (var r in c) _db.Run("DELETE FROM messages WHERE id=? AND account_id='local'", r);
                    copies.AddRange(c);
                }
                _db.Run("DELETE FROM pending WHERE id=?", id);
            }
        });
        copies.ForEach(RemoveBody);
    }

    /// <summary>Fija cuándo puede ejecutarse lo que estaba retenido.</summary>
    internal void Release(IEnumerable<long> ops, TimeSpan delay) =>
        Write(() => { foreach (var id in ops) _db.Run("UPDATE pending SET not_before=? WHERE id=? AND attempts=0", DateTimeOffset.UtcNow + delay, id); }, notify: false);

    private List<PendingItem> PendingCore(string accountId, bool ignoreDelay) => _db.Query(
        "SELECT id, folder_path, rows, uids, op, attempts FROM pending WHERE account_id=? AND not_before<=? ORDER BY id",
        r => new PendingItem(r.GetInt64(0), r.GetString(1), Json.Read<List<long>>(r.GetString(2)) ?? [], Json.Read<List<uint>>(r.GetString(3)) ?? [],
            Json.Read<PendingOp>(r.GetString(4)) ?? new PendingOp(PendingKind.Flags), r.GetInt32(5)),
        accountId, ignoreDelay ? 1e15 : DateTimeOffset.UtcNow);
    public List<PendingItem> Pending(string accountId) => Read(() => PendingCore(accountId, ignoreDelay: false));

    /// <summary>Marca que se va a intentar, para que ya no pueda deshacerse. Falso si el usuario la deshizo antes.</summary>
    public bool Begin(PendingItem item) => Read(() => _db.Run("UPDATE pending SET attempts=attempts+1 WHERE id=?", item.Id) > 0);

    public void Finish(PendingItem item)
    {
        var gone = item.Op.RemovesRows;
        Write(() =>
        {
            _db.Run("DELETE FROM pending WHERE id=?", item.Id);
            if (gone) foreach (var r in item.Rows) _db.Run("DELETE FROM messages WHERE id=?", r);
        });
        if (gone) item.Rows.ForEach(RemoveBody);
    }

    /// <summary>El servidor la rechazó: se revierte lo visible.</summary>
    public void Reject(PendingItem item) => Write(() =>
    {
        _db.Run("DELETE FROM pending WHERE id=?", item.Id);
        foreach (var r in item.Rows) _db.Run("UPDATE messages SET hidden=0 WHERE id=?", r);
    });

    // Estado solo local

    public void SetPinned(IEnumerable<long> ids, bool on) => Write(() => { foreach (var id in ids) _db.Run("UPDATE messages SET pinned=? WHERE id=?", on, id); });
    public void Snooze(IEnumerable<long> ids, DateTimeOffset? until) => Write(() => { foreach (var id in ids) _db.Run("UPDATE messages SET snooze_until=? WHERE id=?", until, id); });
    public DateTimeOffset? NextSnooze() => Read(() => _db.Query("SELECT min(snooze_until) FROM messages WHERE snooze_until IS NOT NULL", r => r.DateOrNull(0)).FirstOrDefault());
    /// <summary>Mensajes cuyo aplazamiento acaba de vencer.</summary>
    public List<MessageSummary> WakeSnoozed()
    {
        var list = Read(() => _db.Query($"SELECT {Columns} FROM messages WHERE snooze_until<=?", Map, DateTimeOffset.UtcNow));
        if (list.Count == 0) return list;
        var ids = list.Select(m => m.Id).ToList();
        Snooze(ids, null);
        SetFlags(ids, add: false, MessageFlags.Seen);
        return list;
    }

    // Reglas

    public List<long> Matching(MailRule rule, IReadOnlyCollection<long> among)
    {
        List<object?> args = [];
        if (among.Count == 0 || Condition.Combine(rule.Conditions, rule.MatchAll, args) is not { } c) return [];
        return Read(() => _db.Query($"SELECT m.id FROM messages m WHERE {c} AND m.id IN ({string.Join(',', among)})", r => r.GetInt64(0), [.. args]));
    }
    public List<long> Ids(long folderId) => Read(() => _db.Query("SELECT id FROM messages WHERE folder_id=? AND hidden=0", r => r.GetInt64(0), folderId));

    // Contactos

    /// <summary>La agenda la lleva el usuario; «contacts» se aprende sola de los envíos.</summary>
    public List<ContactCard> Agenda() => [.. Read(() => _db.Query("SELECT card FROM agenda", r => Json.Read<ContactCard>(r.GetString(0)))).OfType<ContactCard>().OrderBy(c => c.SortKey, StringComparer.Ordinal)];
    public void SaveCards(IEnumerable<ContactCard> list) => Write(() => { foreach (var c in list) _db.Run("INSERT OR REPLACE INTO agenda VALUES(?,?)", c.Id, Json.Write(c)); }, notify: false);
    public void DeleteCards(IEnumerable<string> ids) => Write(() => { foreach (var i in ids) _db.Run("DELETE FROM agenda WHERE id=?", i); }, notify: false);

    private void LearnContact(MailAddress a, DateTimeOffset date)
    {
        if (!a.Email.Contains('@')) return;
        _db.Run("""
        INSERT INTO contacts VALUES(?,?,1,?) ON CONFLICT(email) DO UPDATE SET uses=uses+1, last=max(last,excluded.last),
        name=CASE WHEN excluded.name!='' THEN excluded.name ELSE name END
        """, a.Email.ToLowerInvariant(), a.Name, date);
    }
    public void Learn(IEnumerable<MailAddress> list) => Write(() => { foreach (var a in list) LearnContact(a, DateTimeOffset.UtcNow); }, notify: false);

    /// <summary>Primero a quienes se ha escrito; después, remitentes recibidos.</summary>
    public List<Contact> Contacts(string text, int limit = 8)
    {
        var f = Text.Fold(text.Trim()).Replace("%", "").Replace("\\", "").Replace("_", "\\_");
        if (f.Length == 0) return [];
        return Read(() => _db.Query("""
        SELECT email, name, uses FROM (
          SELECT email, name, uses, last FROM contacts
          UNION ALL
          SELECT lower(from_email), max(from_name), 0, max(date) FROM messages
          WHERE list_unsub='' AND from_email!='' AND lower(from_email) NOT IN (SELECT email FROM contacts) GROUP BY lower(from_email))
        WHERE email LIKE ? ESCAPE '\' OR fold(name) LIKE ? ESCAPE '\' OR fold(name) LIKE ? ESCAPE '\'
        ORDER BY uses DESC, last DESC LIMIT ?
        """, r => new Contact(r.GetString(0), r.GetString(1), r.GetInt32(2)), f + "%", f + "%", "% " + f + "%", limit));
    }

    // Borradores y bandeja de salida

    private void SaveDraftCore(Draft d) => _db.Run("INSERT INTO drafts VALUES(?,?,?) ON CONFLICT(id) DO UPDATE SET draft=excluded.draft, updated=excluded.updated", d.Id, Json.Write(d), DateTimeOffset.UtcNow);
    public void SaveDraft(Draft d) => Write(() => SaveDraftCore(d), notify: false);
    public void DeleteDraft(string id) => Write(() => _db.Run("DELETE FROM drafts WHERE id=?", id), notify: false);
    public List<Draft> LocalDrafts() => Read(() => _db.Query("SELECT draft FROM drafts ORDER BY updated DESC", r => Json.Read<Draft>(r.GetString(0)))).OfType<Draft>().ToList();

    public void Queue(Draft d, DateTimeOffset at) => Write(() =>
    {
        _db.Run("INSERT OR REPLACE INTO outbox VALUES(?,?,?,?,'queued',NULL)", d.Id, d.AccountId, Json.Write(d), at);
        _db.Run("DELETE FROM drafts WHERE id=?", d.Id);
    });
    private List<OutboxItem> OutboxCore() => _db.Query("SELECT id, draft, send_at, state, error FROM outbox ORDER BY send_at", r => new OutboxItem(
        r.GetString(0), Json.Read<Draft>(r.GetString(1)) ?? new Draft(), r.Date(2).ToLocalTime(),
        Enum.TryParse<OutboxState>(r.GetString(3), ignoreCase: true, out var s) ? s : OutboxState.Failed, r.IsDBNull(4) ? null : r.GetString(4)));
    public List<OutboxItem> Outbox() => Read(OutboxCore);

    /// <summary>Reserva el siguiente envío vencido. El cambio de estado es atómico: no puede salir dos veces ni tras cancelarse.</summary>
    public OutboxItem? ClaimDue()
    {
        OutboxItem? item = null;
        lock (_gate)
        {
            item = OutboxCore().FirstOrDefault(i => i.State == OutboxState.Queued && i.SendAt <= DateTimeOffset.UtcNow);
            if (item is null || _db.Run("UPDATE outbox SET state='sending' WHERE id=? AND state='queued'", item.Id) == 0) return null;
        }
        Changed?.Invoke();
        return item;
    }
    public DateTimeOffset? NextSend() => Read(OutboxCore).Where(i => i.State == OutboxState.Queued).Select(i => (DateTimeOffset?)i.SendAt).Min();

    /// <summary>Retira un envío que aún no ha empezado y lo devuelve para seguir editándolo.</summary>
    public Draft? CancelSend(string id)
    {
        Draft? draft = null;
        Write(() =>
        {
            if (OutboxCore().FirstOrDefault(i => i.Id == id && i.State != OutboxState.Sending) is not { } item) return;
            _db.Run("DELETE FROM outbox WHERE id=?", id);
            SaveDraftCore(item.Draft);
            draft = item.Draft;
        });
        return draft;
    }
    public void SendSucceeded(string id) => Write(() => _db.Run("DELETE FROM outbox WHERE id=?", id));
    public void SendFailed(string id, string error, DateTimeOffset? retryAt) => Write(() =>
    {
        if (retryAt is { } at) _db.Run("UPDATE outbox SET state='queued', error=?, send_at=? WHERE id=?", error, at, id);
        else _db.Run("UPDATE outbox SET state='failed', error=? WHERE id=?", error, id);
    });
}
