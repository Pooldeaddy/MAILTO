using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Mailto.Core;

/// <summary>Ficha de la agenda.</summary>
public sealed class ContactCard
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Given { get; set; } = "";
    public string Family { get; set; } = "";
    public string Company { get; set; } = "";
    public string Job { get; set; } = "";
    public List<string> Emails { get; set; } = [];
    public List<string> Phones { get; set; } = [];
    public string Notes { get; set; } = "";
    /// <summary>Líneas de vCard que la app no edita (dirección, cumpleaños, foto…): se guardan para devolverlas al exportar.</summary>
    public List<string> Extra { get; set; } = [];

    [JsonIgnore] public string FullName => string.Join(" ", new[] { Given, Family }.Where(s => s.Length > 0));
    [JsonIgnore] public string Title => new[] { FullName, Company, Emails.FirstOrDefault() ?? "", Phones.FirstOrDefault() ?? "" }.FirstOrDefault(s => s.Length > 0) ?? "Sin nombre";
    [JsonIgnore] public bool IsEmpty => FullName.Length == 0 && Company.Length == 0 && Emails.All(e => e.Length == 0) && Phones.All(p => p.Length == 0);
    [JsonIgnore] public IEnumerable<MailAddress> Addresses => Emails.Select(e => new MailAddress(FullName.Length > 0 ? FullName : Company, e));
    [JsonIgnore] public string SortKey => Text.Fold(string.Join(" ", new[] { Family, Given, Company, Emails.FirstOrDefault() ?? "" }.Where(s => s.Length > 0)));

    public bool Matches(string text)
    {
        var all = Text.Fold(string.Join(" ", [FullName, Company, Job, Notes, .. Emails, .. Phones]));
        return Text.Fold(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).All(all.Contains);
    }

    internal IEnumerable<string> EmailKeys => Emails.Select(e => e.ToLowerInvariant());
    /// <summary>Los últimos nueve dígitos: con y sin prefijo internacional son el mismo teléfono.</summary>
    internal static string PhoneKey(string p) { var d = string.Concat(p.Where(char.IsAsciiDigit)); return d.Length > 9 ? d[^9..] : d; }
    internal IEnumerable<string> PhoneKeys => Phones.Select(PhoneKey).Where(k => k.Length >= 6);

    /// <summary>Copia sin espacios sobrantes, vacíos ni repetidos.</summary>
    public ContactCard Cleaned() => new()
    {
        Id = Id, Given = Given.Trim(), Family = Family.Trim(), Company = Company.Trim(), Job = Job.Trim(), Notes = Notes.Trim(), Extra = [.. Extra],
        Emails = [.. Emails.Select(e => e.Trim()).Where(e => e.Length > 0).DistinctBy(e => e.ToLowerInvariant())],
        Phones = [.. Phones.Select(p => p.Trim()).Where(p => p.Length > 0).DistinctBy(p => string.Concat(p.Where(c => char.IsAsciiDigit(c) || c == '+')))],
    };

    /// <summary>Completa lo que falta con lo de la otra ficha, sin pisar nada.</summary>
    internal ContactCard Merged(ContactCard o)
    {
        var c = Cleaned();
        if (c.FullName.Length == 0) (c.Given, c.Family) = (o.Given, o.Family);
        if (c.Company.Length == 0) c.Company = o.Company;
        if (c.Job.Length == 0) c.Job = o.Job;
        if (c.Notes.Length == 0) c.Notes = o.Notes;
        HashSet<string> mails = [.. EmailKeys], tels = [.. PhoneKeys];
        c.Emails.AddRange(o.Emails.Where(e => !mails.Contains(e.ToLowerInvariant())));
        c.Phones.AddRange(o.Phones.Where(p => !tels.Contains(PhoneKey(p))));
        static string Kind(string l) => l[..Math.Max(0, l.IndexOfAny([';', ':']))];
        var kinds = c.Extra.Select(Kind).ToHashSet();
        c.Extra.AddRange(o.Extra.Where(l => !kinds.Contains(Kind(l))));
        return c.Cleaned();
    }

    public bool Same(ContactCard o) => Json.Write(this) == Json.Write(o);
}

public sealed record ImportSummary(int Added, int Updated, int Unchanged)
{
    public string Text
    {
        get
        {
            List<string> p = [];
            if (Added > 0) p.Add(Added == 1 ? "1 contacto añadido" : $"{Added} contactos añadidos");
            if (Updated > 0) p.Add(Updated == 1 ? "1 completado con datos nuevos" : $"{Updated} completados con datos nuevos");
            if (Unchanged > 0) p.Add(Unchanged == 1 ? "1 ya estaba" : $"{Unchanged} ya estaban");
            return p.Count == 0 ? "No había contactos en el archivo." : string.Join(", ", p) + ".";
        }
    }
}

public static class Agenda
{
    /// <summary>Une lo importado con lo que hay: coincide quien comparte dirección o, a falta de ella, nombre y teléfono. Devuelve solo las fichas que cambian.</summary>
    public static (List<ContactCard> Changed, ImportSummary Summary) Merge(IEnumerable<ContactCard> incoming, IReadOnlyList<ContactCard> existing)
    {
        var all = existing.ToList();
        Dictionary<string, int> byMail = [];
        Dictionary<string, List<int>> byName = [];
        void Index(int i)
        {
            foreach (var k in all[i].EmailKeys) byMail[k] = i;
            var n = Text.Fold(all[i].FullName);
            if (n.Length == 0) return;
            if (!byName.TryGetValue(n, out var l)) byName[n] = l = [];
            if (!l.Contains(i)) l.Add(i);
        }
        for (var i = 0; i < all.Count; i++) Index(i);
        SortedSet<int> touched = [];
        var unchanged = 0;
        foreach (var raw in incoming)
        {
            var c = raw.Cleaned();
            if (c.IsEmpty) continue;
            var known = c.EmailKeys.Select(k => byMail.GetValueOrDefault(k, -1)).FirstOrDefault(i => i >= 0, -1);
            if (known < 0 && byName.TryGetValue(Text.Fold(c.FullName), out var same))
                known = same.FirstOrDefault(i => all[i].PhoneKeys.Intersect(c.PhoneKeys).Any() || (all[i].Emails.Count == 0 && all[i].Phones.Count == 0) || (c.Emails.Count == 0 && c.Phones.Count == 0), -1);
            if (known >= 0)
            {
                var m = all[known].Merged(c);
                if (m.Same(all[known])) { unchanged++; continue; }
                all[known] = m; touched.Add(known); Index(known);
            }
            else { all.Add(c); touched.Add(all.Count - 1); Index(all.Count - 1); }
        }
        var added = touched.Count(i => i >= existing.Count);
        return ([.. touched.Select(i => all[i])], new(added, touched.Count - added, unchanged));
    }

    /// <summary>Reconoce vCard y CSV por su contenido, no por la extensión.</summary>
    public static List<ContactCard> Parse(byte[] data)
    {
        var text = Decode(data);
        return text.Contains("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase) ? VCard.Parse(text) : ContactCsv.Parse(text);
    }

    static Agenda() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    internal static Encoding Windows1252 => Encoding.GetEncoding(1252);

    internal static string Decode(byte[] d)
    {
        if (d is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(d, 2, d.Length - 2);
        if (d is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(d, 2, d.Length - 2);
        var skip = d is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;
        // Excel en Windows guarda los CSV en la codificación antigua.
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(d, skip, d.Length - skip); } catch (DecoderFallbackException) { return Windows1252.GetString(d); }
    }
}

public static class VCard
{
    private static readonly HashSet<string> Kept = ["ADR", "BDAY", "URL", "NICKNAME", "CATEGORIES", "PHOTO"];

    public static List<ContactCard> Parse(string text)
    {
        List<ContactCard> list = [];
        ContactCard? c = null;
        string formatted = "", version = "";
        foreach (var line in Unfold(text))
        {
            if (Split(line) is not var (name, args, raw)) continue;
            var value = args.Any(a => a is "QUOTED-PRINTABLE" or "ENCODING=QUOTED-PRINTABLE") ? Quoted(raw, args.Any(a => a.Contains("8859") || a.Contains("1252"))) : raw;
            if (name == "BEGIN") { c = new(); formatted = version = ""; continue; }
            if (c is null) continue;
            switch (name)
            {
                case "END":
                    if (c.FullName.Length == 0 && formatted != c.Company) c.Given = formatted;
                    c = c.Cleaned();
                    if (!c.IsEmpty) list.Add(c);
                    c = null;
                    break;
                case "VERSION": version = value; break;
                case "N": var n = Fields(value); c.Family = n[0]; c.Given = string.Join(" ", n.Skip(1).Take(2).Where(s => s.Length > 0)); break;
                case "FN": formatted = Unescape(value); break;
                case "ORG": c.Company = string.Join(", ", Fields(value).Where(s => s.Length > 0)); break;
                case "TITLE": c.Job = Unescape(value); break;
                case "EMAIL": c.Emails.Add(Without(Unescape(value), "mailto:")); break;
                case "TEL": c.Phones.Add(Without(Unescape(value), "tel:")); break;
                case "NOTE": c.Notes = Unescape(value); break;
                default:
                    // Las fotos de la versión 4 van de otra forma y no valdrían en el archivo exportado.
                    if (!Kept.Contains(name) || (name == "PHOTO" && version != "3.0") || value != raw) break;
                    var head = line[..line.IndexOfAny([';', ':'])];
                    c.Extra.Add(head.Contains('.') ? line[(line.IndexOf('.') + 1)..] : line);
                    break;
            }
        }
        return list;
    }

    /// <summary>Versión 3.0, la que entienden todos: Contactos de Apple, Google, Outlook y los teléfonos.</summary>
    public static string Write(IEnumerable<ContactCard> cards)
    {
        var sb = new StringBuilder();
        foreach (var c in cards)
        {
            List<string> l = ["BEGIN:VCARD", "VERSION:3.0", "PRODID:-//Mailto//ES", $"N:{Escape(c.Family)};{Escape(c.Given)};;;", "FN:" + Escape(c.Title)];
            if (c.Company.Length > 0) l.Add("ORG:" + Escape(c.Company));
            if (c.Job.Length > 0) l.Add("TITLE:" + Escape(c.Job));
            l.AddRange([.. c.Emails.Select(e => "EMAIL;TYPE=INTERNET:" + Escape(e)), .. c.Phones.Select(p => "TEL;TYPE=VOICE:" + Escape(p))]);
            if (c.Notes.Length > 0) l.Add("NOTE:" + Escape(c.Notes));
            l.AddRange([.. c.Extra, "END:VCARD"]);
            foreach (var x in l) sb.Append(Fold(x)).Append("\r\n");
        }
        return sb.ToString();
    }

    private static string Without(string s, string prefix) => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? s[prefix.Length..] : s;

    private static List<string> Unfold(string text)
    {
        List<StringBuilder> list = [];
        var soft = false;
        foreach (var l in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (soft) { var b = list[^1]; b.Length--; b.Append(l); }
            else if (l.Length > 0 && l[0] is ' ' or '\t' && list.Count > 0) list[^1].Append(l, 1, l.Length - 1);
            else list.Add(new(l));
            // En la versión 2.1, un «=» al final continúa en la línea siguiente.
            var now = list[^1];
            soft = now.Length > 0 && now[^1] == '=' && now.ToString().Contains("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase);
        }
        return [.. list.Select(b => b.ToString()).Where(s => s.Length > 0)];
    }

    private static (string, List<string>, string)? Split(string l)
    {
        var quoted = false;
        for (var i = 0; i < l.Length; i++)
        {
            if (l[i] == '"') quoted = !quoted;
            if (l[i] != ':' || quoted) continue;
            var head = l[..i].Split(';').Select(s => s.ToUpperInvariant()).ToList();
            return (head[0][(head[0].LastIndexOf('.') + 1)..], head[1..], l[(i + 1)..]);
        }
        return null;
    }

    private static List<string> Fields(string s)
    {
        List<StringBuilder> o = [new()];
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length) o[^1].Append(s[i]).Append(s[++i]);
            else if (s[i] == ';') o.Add(new());
            else o[^1].Append(s[i]);
        }
        return [.. o.Select(b => Unescape(b.ToString()))];
    }
    private static string Unescape(string s)
    {
        var o = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++) if (s[i] == '\\' && i + 1 < s.Length) { i++; o.Append(s[i] is 'n' or 'N' ? '\n' : s[i]); } else o.Append(s[i]);
        return o.ToString();
    }
    private static string Escape(string s) => s.Replace("\\", "\\\\").ReplaceLineEndings("\\n").Replace(",", "\\,").Replace(";", "\\;");

    /// <summary>Líneas de 75 bytes como mucho, sin partir un carácter.</summary>
    private static string Fold(string l)
    {
        if (Encoding.UTF8.GetByteCount(l) <= 75) return l;
        var o = new StringBuilder(l.Length + l.Length / 24);
        var n = 0;
        foreach (var r in l.EnumerateRunes())
        {
            if (n + r.Utf8SequenceLength > 73) { o.Append("\r\n "); n = 0; }
            o.Append(r.ToString()); n += r.Utf8SequenceLength;
        }
        return o.ToString();
    }
    private static string Quoted(string s, bool latin)
    {
        var b = Encoding.UTF8.GetBytes(s);
        List<byte> d = [];
        for (var i = 0; i < b.Length; i++)
            if (b[i] == '=' && i + 2 < b.Length && byte.TryParse(b.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var v)) { d.Add(v); i += 2; } else d.Add(b[i]);
        return latin ? Agenda.Windows1252.GetString([.. d]) : Agenda.Decode([.. d]);
    }
}

public static class ContactCsv
{
    private enum Column { None, Given, Family, Full, Company, Job, Email, Phone, Notes }

    public static List<ContactCard> Parse(string text)
    {
        var rows = Read(text);
        if (rows.Count == 0) return [];
        var head = rows[0];
        var columns = head.Select(Kind).ToList();
        var body = rows.Skip(1);
        if (!columns.Any(c => c is Column.Email or Column.Phone or Column.Full or Column.Given))
        {
            // Sin cabecera reconocible: la columna con arrobas es la dirección y la primera de las demás, el nombre.
            var mail = Enumerable.Range(0, head.Count).FirstOrDefault(i => rows.Any(r => r.Count > i && r[i].Contains('@')), -1);
            if (mail < 0) return [];
            columns = [.. head.Select((_, i) => i == mail ? Column.Email : i == (mail == 0 ? 1 : 0) ? Column.Full : Column.None)];
            if (head[mail].Contains('@')) body = rows;
        }
        // «Nombre» a secas es el nombre completo si no hay una columna de apellidos.
        if (!columns.Contains(Column.Family)) columns = [.. columns.Select(c => c == Column.Given ? Column.Full : c)];
        List<ContactCard> list = [];
        foreach (var r in body)
        {
            var c = new ContactCard();
            var full = "";
            for (var i = 0; i < Math.Min(r.Count, columns.Count); i++)
            {
                var v = r[i].Trim();
                if (v.Length == 0) continue;
                switch (columns[i])
                {
                    case Column.Given: c.Given = v; break;
                    case Column.Family: c.Family = v; break;
                    case Column.Full: full = v; break;
                    case Column.Company: if (c.Company.Length == 0) c.Company = v; break;
                    case Column.Job: if (c.Job.Length == 0) c.Job = v; break;
                    // Google junta varios valores en una casilla.
                    case Column.Email: c.Emails.AddRange(v.Split(":::").Where(x => x.Contains('@'))); break;
                    case Column.Phone: c.Phones.AddRange(v.Split(":::")); break;
                    case Column.Notes: c.Notes = v; break;
                }
            }
            if (c.FullName.Length == 0) c.Given = full;
            c = c.Cleaned();
            if (!c.IsEmpty) list.Add(c);
        }
        return list;
    }

    /// <summary>Las cabeceras de Outlook, que también reconocen Google y los demás. Con marca de UTF-8, para que Excel lea los acentos.</summary>
    public static string Write(IReadOnlyCollection<ContactCard> cards)
    {
        int mails = Math.Max(3, cards.Select(c => c.Emails.Count).DefaultIfEmpty().Max()), tels = Math.Max(2, cards.Select(c => c.Phones.Count).DefaultIfEmpty().Max());
        static IEnumerable<string> Pad(List<string> l, int n) => l.Concat(Enumerable.Repeat("", n - l.Count));
        List<IEnumerable<string>> rows = [["First Name", "Last Name", .. Enumerable.Range(1, mails).Select(i => i == 1 ? "E-mail Address" : $"E-mail {i} Address"), "Company", "Job Title", .. Enumerable.Range(1, tels).Select(i => i == 1 ? "Mobile Phone" : $"Phone {i}"), "Notes"]];
        rows.AddRange(cards.Select(c => (IEnumerable<string>)[c.Given, c.Family, .. Pad(c.Emails, mails), c.Company, c.Job, .. Pad(c.Phones, tels), c.Notes]));
        return "\uFEFF" + string.Concat(rows.Select(r => string.Join(",", r.Select(Cell)) + "\r\n"));
    }
    private static string Cell(string s) => s.IndexOfAny([',', ';', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static Column Kind(string title)
    {
        var t = Text.Fold(title).Trim();
        bool Has(params string[] l) => l.Any(t.Contains);
        if (Has("label", "type", "etiqueta", "tipo", "yomi", "phonetic", "display name for", "file as")) return Column.None;
        if (Has("e-mail", "email", "correo")) return Has("display name", "nombre") ? Column.None : Column.Email;
        if (Has("phone", "telefono", "movil", "mobile", "tel.")) return Column.Phone;
        return t switch
        {
            "first name" or "given name" or "nombre" or "nombre de pila" => Column.Given,
            "last name" or "family name" or "surname" or "apellidos" or "apellido" => Column.Family,
            "name" or "full name" or "display name" or "nombre completo" or "nombre para mostrar" or "nombre y apellidos" or "contacto" => Column.Full,
            "company" or "organization" or "organization name" or "organization 1 - name" or "empresa" or "organizacion" or "compania" => Column.Company,
            "job title" or "organization title" or "organization 1 - title" or "cargo" or "puesto" => Column.Job,
            "notes" or "notas" or "observaciones" => Column.Notes,
            _ => Column.None,
        };
    }

    private static List<List<string>> Read(string text)
    {
        var t = text.ReplaceLineEndings("\n").Replace("\uFEFF", "");
        // Excel en español separa con punto y coma.
        var first = t.Split('\n', 2)[0];
        var sep = new[] { ',', ';', '\t' }.MaxBy(s => first.Count(c => c == s));
        List<List<string>> rows = [];
        List<string> row = [];
        var cell = new StringBuilder();
        var quoted = false;
        void EndCell() { row.Add(cell.ToString()); cell.Clear(); }
        void EndRow() { EndCell(); if (row.Any(c => c.Length > 0)) rows.Add(row); row = []; }
        for (var i = 0; i < t.Length; i++)
        {
            var c = t[i];
            if (quoted) { if (c != '"') cell.Append(c); else if (i + 1 < t.Length && t[i + 1] == '"') { cell.Append(c); i++; } else quoted = false; }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == sep) EndCell();
            else if (c == '\n') EndRow();
            else cell.Append(c);
        }
        EndRow();
        return rows;
    }
}
