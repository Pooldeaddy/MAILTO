using System.Globalization;
using System.Text;

namespace Mailto.Core;

/// <summary>
/// Formato mbox (variante «rd»), el que abren Thunderbird, Mail y casi cualquier programa de correo.
/// Cada mensaje sale byte a byte como llegó; leído, destacado y respondido van en cabeceras aparte, que se quitan al importar.
/// </summary>
public static class Mbox
{
    private const string Marker = "X-Mailto-Status";

    public static void Write(Stream s, byte[] raw, MessageFlags flags, DateTimeOffset date)
    {
        var eol = raw.AsSpan(0, Math.Min(raw.Length, 2000)).IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n";
        // «Status» y «X-Status» los entienden otros programas; la primera señala que las tres son añadidas.
        s.Write(Encoding.ASCII.GetBytes($"From MAILTO {date.UtcDateTime.ToString("ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture)}{eol}{Marker}: 1{eol}Status: {(flags.HasFlag(MessageFlags.Seen) ? "RO" : "O")}{eol}" +
            $"X-Status: {(flags.HasFlag(MessageFlags.Answered) ? "A" : "")}{(flags.HasFlag(MessageFlags.Flagged) ? "F" : "")}{eol}"));
        for (var at = 0; at < raw.Length;)
        {
            var n = raw.AsSpan(at).IndexOf((byte)10);
            var line = raw.AsSpan(at, n < 0 ? raw.Length - at : n + 1);
            if (IsFrom(line, quoted: true)) s.WriteByte((byte)'>');
            s.Write(line);
            at += line.Length;
        }
        if (raw.Length == 0 || raw[^1] != 10) s.Write(Encoding.ASCII.GetBytes(eol));
        s.Write(Encoding.ASCII.GetBytes(eol));
    }

    /// <summary>«From » precedido de los «&gt;» que sean.</summary>
    private static bool IsFrom(ReadOnlySpan<byte> l, bool quoted) => (quoted ? l.TrimStart((byte)'>') : l).StartsWith("From "u8);

    /// <summary>Recorre un archivo sin cargarlo entero en memoria.</summary>
    /// <param name="advanced">Bytes leídos, después de cada mensaje.</param>
    public static IEnumerable<LocalMail> Read(Stream s, Action<long>? advanced = null)
    {
        MemoryStream? current = null;
        var blank = true;
        long read = 0;
        foreach (var l in Lines(s))
        {
            read += l.Length;
            if (blank && IsFrom(l, quoted: false))
            {
                if (current is not null && Decode(current.ToArray()) is { } m) { advanced?.Invoke(read); yield return m; }
                current = new MemoryStream();
            }
            else if (current is not null)
            {
                var skip = l[0] == '>' && IsFrom(l, quoted: true) ? 1 : 0;
                current.Write(l, skip, l.Length - skip);
            }
            blank = l is [10] or [13, 10];
        }
        if (current is not null && Decode(current.ToArray()) is { } last) yield return last;
        advanced?.Invoke(read);
    }

    private static IEnumerable<byte[]> Lines(Stream s)
    {
        var buffer = new byte[1 << 16];
        var line = new MemoryStream();
        int n;
        while ((n = s.Read(buffer)) > 0)
            for (var at = 0; at < n;)
            {
                var i = Array.IndexOf(buffer, (byte)10, at, n - at);
                line.Write(buffer, at, (i < 0 ? n : i + 1) - at);
                if (i < 0) break;
                yield return line.ToArray();
                line.SetLength(0);
                at = i + 1;
            }
        if (line.Length > 0) yield return line.ToArray();
    }

    private static LocalMail? Decode(byte[] raw)
    {
        // La línea en blanco que separa del siguiente no es del mensaje.
        if (raw.AsSpan().EndsWith("\r\n\r\n"u8)) raw = raw[..^2]; else if (raw.AsSpan().EndsWith("\n\n"u8)) raw = raw[..^1];
        if (raw.Length == 0) return null;
        string? status = null, more = null;
        var mine = false;
        var after = 0;
        for (int at = 0, n = 0; at < raw.Length; n++)
        {
            var i = Array.IndexOf(raw, (byte)10, at);
            var end = i < 0 ? raw.Length : i + 1;
            var l = Encoding.Latin1.GetString(raw, at, end - at).TrimEnd('\r', '\n');
            if (l.Length == 0) break;
            if (n == 0) mine = l.StartsWith(Marker + ":", StringComparison.OrdinalIgnoreCase);
            if (status is null && l.StartsWith("Status:", StringComparison.OrdinalIgnoreCase)) status = l[7..];
            if (more is null && l.StartsWith("X-Status:", StringComparison.OrdinalIgnoreCase)) more = l[9..];
            at = end;
            if (n == 2 && mine) { after = at; break; }
        }
        var f = MessageFlags.None;
        // Sin esa cabecera viene de otro programa: que un archivo antiguo no aparezca como cientos de mensajes por leer.
        if (status is null || status.Contains('R')) f |= MessageFlags.Seen;
        if (more?.Contains('A') == true) f |= MessageFlags.Answered;
        if (more?.Contains('F') == true) f |= MessageFlags.Flagged;
        return new LocalMail(after > 0 ? raw[after..] : raw, f);
    }

    internal static bool LooksLikeMbox(string path)
    {
        try { using var s = File.OpenRead(path); var b = new byte[5]; return s.ReadAtLeast(b, 5, throwOnEndOfStream: false) == 5 && b.AsSpan().SequenceEqual("From "u8); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>Un archivo que se puede importar y la carpeta local a la que irá.</summary>
public sealed record ImportSource(string Path, IReadOnlyList<string> Folder);
public sealed record BackupResult(int Messages = 0, int Folders = 0, int Repeated = 0, int Failed = 0);

public static class LocalBackup
{
    private static string Clean(string name) => name.Replace('/', '-').Trim().TrimStart('#') is { Length: > 0 } n ? n : "Importados";

    // Los mismos en todos los sistemas, para que una copia hecha en un Mac se pueda abrir en Windows y al revés.
    private static string FileName(string name)
    {
        var n = string.Concat(name.Select(c => "\\/:*?\"<>|".Contains(c) || c < ' ' ? '-' : c)).Trim('.', ' ');
        // Windows reserva estos nombres, también con extensión.
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"^(con|prn|aux|nul|com\d|lpt\d)(\..*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) n = "_" + n;
        return n.Length == 0 ? "Carpeta" : n;
    }

    /// <summary>Qué hay que importar en lo elegido: archivos .mbox y .eml, y carpetas de esta app, de Mail («X.mbox/mbox») o de Thunderbird («X», «X.sbd/»).</summary>
    public static List<ImportSource> Sources(IEnumerable<string> paths)
    {
        static IEnumerable<ImportSource> Scan(string p, string[] parents, bool top)
        {
            var ext = Path.GetExtension(p).ToLowerInvariant();
            var name = Clean(ext is ".mbox" or ".sbd" ? Path.GetFileNameWithoutExtension(p) : Path.GetFileName(p));
            if (File.Exists(p))
            {
                if (ext == ".eml") return [new(p, parents.Length == 0 ? ["Importados"] : parents)];
                return ext == ".mbox" || Mbox.LooksLikeMbox(p) ? [new(p, [.. parents, name])] : [];
            }
            if (!Directory.Exists(p)) return [];
            var inner = Path.Combine(p, "mbox");
            if (ext == ".mbox" && File.Exists(inner)) return [new(inner, [.. parents, name])];
            var list = Directory.GetFileSystemEntries(p).Where(x => !Path.GetFileName(x).StartsWith('.')).Order(StringComparer.Ordinal).ToList();
            // La carpeta de una copia de seguridad es solo el envoltorio; una con mensajes sueltos sí da nombre a la suya.
            var wrapper = top && !list.Any(x => x.EndsWith(".eml", StringComparison.OrdinalIgnoreCase));
            return list.SelectMany(x => Scan(x, wrapper ? parents : [.. parents, name], false));
        }
        return [.. paths.SelectMany(p => Scan(Path.TrimEndingDirectorySeparator(p), [], true))];
    }

    /// <summary>Escribe un archivo .mbox por carpeta, con las subcarpetas en directorios. Devuelve dónde ha quedado.</summary>
    public static (string Path, BackupResult Result) Export(IEnumerable<Folder> folders, MailStore store, string directory, string name, MailProgress? progress = null, CancellationToken ct = default)
    {
        // Nunca encima de una copia anterior.
        var root = Path.Combine(directory, FileName(name));
        for (var n = 2; Directory.Exists(root) || File.Exists(root); n++) root = Path.Combine(directory, $"{FileName(name)} ({n})");
        Directory.CreateDirectory(root);
        var list = folders.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        int total = list.Sum(f => f.Total), done = 0, saved = 0, failed = 0;
        Dictionary<string, string> places = [];
        try
        {
            foreach (var f in list)
            {
                var parent = f.ParentPath is { } pp && places.TryGetValue(pp, out var at) ? at : root;
                var plain = f.Role == FolderRole.Trash ? "Papelera" : FileName(f.Name);
                var file = plain;
                for (var k = 2; File.Exists(Path.Combine(parent, file + ".mbox")); k++) file = $"{plain} ({k})";
                places[f.Path] = Path.Combine(parent, file);
                Directory.CreateDirectory(parent);
                using var s = new FileStream(Path.Combine(parent, file + ".mbox"), FileMode.CreateNew);
                foreach (var id in store.Ids(f.Id))
                {
                    ct.ThrowIfCancellationRequested();
                    if (done++ % 20 == 0) progress?.Invoke(done, total);
                    if (store.Message(id) is not { } m || store.Body(id) is not { } raw) { failed++; continue; }
                    Mbox.Write(s, raw, m.Flags, m.Date);
                    saved++;
                }
                s.Flush(flushToDisk: true);
            }
        }
        catch
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } // una copia a medias parecería una copia buena
            throw;
        }
        progress?.Invoke(total, total);
        return (root, new(saved, list.Count, 0, failed));
    }

    /// <summary>Añade lo importado a las carpetas locales. Lo que ya estaba en la misma carpeta no se repite.</summary>
    public static BackupResult Import(IReadOnlyList<ImportSource> list, MailStore store, MailProgress? progress = null, CancellationToken ct = default)
    {
        long total = list.Sum(s => new FileInfo(s.Path).Length), before = 0;
        int added = 0, repeated = 0;
        HashSet<long> touched = [];
        foreach (var src in list)
        {
            ct.ThrowIfCancellationRequested();
            var folder = src.Folder is ["Papelera"] ? store.Folder(LocalStore.AccountId, FolderRole.Trash)! : store.LocalFolder(src.Folder);
            touched.Add(folder.Id);
            var known = store.MessageIds(folder.Id);
            List<LocalMail> batch = [];
            long size = 0;
            void Save() { store.AddLocal(batch, folder); added += batch.Count; batch = []; size = 0; }
            using var s = File.OpenRead(src.Path);
            var single = src.Path.EndsWith(".eml", StringComparison.OrdinalIgnoreCase);
            foreach (var m in single ? [new LocalMail(File.ReadAllBytes(src.Path), MessageFlags.Seen)] : Mbox.Read(s, n => progress?.Invoke((int)((before + n) >> 10), (int)(total >> 10))))
            {
                ct.ThrowIfCancellationRequested();
                var id = ParsedMessage.Parse(m.Raw).Message.MessageId ?? "";
                if (id.Length > 0 && !known.Add(id)) { repeated++; continue; }
                batch.Add(m); size += m.Raw.Length;
                if (size > 8_000_000 || batch.Count >= 200) Save();
            }
            Save();
            before += s.Length;
            progress?.Invoke((int)(before >> 10), (int)(total >> 10));
        }
        return new(added, touched.Count, repeated);
    }
}
