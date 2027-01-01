using System.Text;

namespace Mailto.Core;

/// <summary>Avance de una tarea larga: mover, exportar o importar.</summary>
public delegate void MailProgress(int done, int total);

public sealed class StashResult
{
    public List<long> Ops { get; } = [];
    public int Saved { get; set; }
    public long Bytes { get; set; }
    public int Failed { get; set; }
    /// <summary>Lo que impidió terminar; lo ya guardado se conserva y lo demás sigue en su sitio.</summary>
    public string? Failure { get; set; }
}

public sealed partial class MailService
{
    /// <summary>
    /// Guarda en el equipo los mensajes, de la cuenta que sean, y los quita del servidor para liberar espacio.
    /// El original solo se borra cuando la copia completa ya está en el disco.
    /// </summary>
    public async Task<StashResult> StashAsync(IEnumerable<long> ids, Folder folder, TimeSpan? undo = null, MailProgress? progress = null, CancellationToken ct = default)
    {
        var window = undo ?? UndoWindow;
        var all = Store.Messages(ids).Where(m => m.FolderId != folder.Id).ToList();
        var r = new StashResult { Saved = all.Count(m => m.IsLocal()) };
        r.Ops.AddRange(Store.Relocate(all.Where(m => m.IsLocal()).Select(m => m.Id), folder, window));
        var remote = all.Where(m => !m.IsLocal()).ToList();
        List<LocalMail> batch = [];
        long size = 0;
        void Save()
        {
            if (batch.Count == 0) return;
            var now = batch; var bytes = size;
            batch = []; size = 0;
            // Mientras dura la descarga no se borra nada; el plazo para deshacer cuenta desde el final.
            r.Ops.AddRange(Store.Stash(now, folder, TimeSpan.FromMinutes(30)));
            r.Saved += now.Count; r.Bytes += bytes;
        }
        try
        {
            for (var i = 0; i < remote.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(i, remote.Count);
                var m = remote[i];
                try
                {
                    var raw = await BodyAsync(m);
                    if (!IsWhole(raw, m)) throw new MailException(MailErrorKind.NotFound, $"el contenido completo de «{m.Subject}»");
                    batch.Add(new LocalMail(raw, m.Flags, m.Date, m)); size += raw.Length;
                }
                catch (MailException e) when (e.Kind is MailErrorKind.NotFound or MailErrorKind.Server) { r.Failed++; r.Failure = e.Message; continue; } // este no; los demás sí
                if (batch.Count >= 25 || size > 20_000_000) Save();
            }
            Save();
        }
        catch (Exception e) when (e is OperationCanceledException or MailException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            try { Save(); } catch (Exception again) when (again is MailException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { }
            if (e is not OperationCanceledException) r.Failure = e.Message;
        }
        progress?.Invoke(remote.Count, remote.Count);
        Store.Release(r.Ops, window);
        FlushSoon(all.Select(m => m.AccountId).Distinct(), window);
        return r;
    }

    /// <summary>Una copia equivocada costaría el original: tiene que ser el mismo mensaje.</summary>
    internal static bool IsWhole(byte[] raw, MessageSummary m)
    {
        if (raw.Length == 0) return false;
        if (m.MessageId.Length == 0) return true;
        var end = raw.AsSpan().IndexOf("\r\n\r\n"u8);
        if (end < 0) end = raw.AsSpan().IndexOf("\n\n"u8);
        static string Bare(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
        return Bare(Encoding.Latin1.GetString(raw, 0, end < 0 ? raw.Length : end)).Contains(Bare(m.MessageId), StringComparison.Ordinal);
    }

    /// <summary>Devuelve a una cuenta mensajes del almacén. Cada uno se quita de aquí cuando el servidor confirma que lo tiene.</summary>
    public async Task<int> UploadAsync(IEnumerable<long> ids, Folder folder, MailProgress? progress = null, CancellationToken ct = default)
    {
        var list = Store.Messages(ids).Where(m => m.IsLocal()).ToList();
        var done = 0;
        try
        {
            foreach (var m in list)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(done, list.Count);
                var raw = Store.Body(m.Id) ?? throw new MailException(MailErrorKind.NotFound, $"el archivo de «{m.Subject}»");
                await Engine(folder.AccountId).AppendAsync(raw, folder.Path, m.Flags, m.Date);
                Store.RemoveLocal(m.Id);
                done++;
            }
            progress?.Invoke(done, list.Count);
        }
        finally { if (done > 0) _ = OpenAsync(folder.Id); }
        return done;
    }

    private void FlushSoon(IEnumerable<string> accounts, TimeSpan delay)
    {
        foreach (var a in accounts)
            if (a != LocalStore.AccountId) Find(a)?.ScheduleFlush(delay);
            else _ = Task.Run(async () =>
            {
                try { if (delay > TimeSpan.Zero) await Task.Delay(delay + TimeSpan.FromMilliseconds(200), _stop.Token); Store.FlushLocal(); }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { } // se confirmará al volver a abrir
            });
    }
}
