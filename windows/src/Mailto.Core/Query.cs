using System.Globalization;
using MailKit.Search;

namespace Mailto.Core;

// Condiciones (reglas y buzones inteligentes)

public enum ConditionField { From, Recipients, Subject, Body, Unread, Flagged, Attachment, Newsletter, LargerThanMB, OlderThanDays, NewerThanDays }
public enum ConditionOp { Contains, NotContains, Equals, BeginsWith, EndsWith }
public enum RuleActionKind { Move, MarkRead, Flag, Pin, Archive, Trash, Mute }
public enum SortKey { Date, Sender, Recipient, Subject, Size, Unread, Flagged, Attachments, Account }
public enum QuickFilter { Unread, Flagged, Attachments, People, Newsletters, Today }

public static class Titles
{
    public static string Title(this ConditionField f) => f switch
    {
        ConditionField.From => "Remitente", ConditionField.Recipients => "Destinatarios", ConditionField.Subject => "Asunto",
        ConditionField.Body => "Contenido", ConditionField.Unread => "No leído", ConditionField.Flagged => "Destacado",
        ConditionField.Attachment => "Tiene adjuntos", ConditionField.Newsletter => "Es un boletín",
        ConditionField.LargerThanMB => "Ocupa más de (MB)", ConditionField.OlderThanDays => "Más antiguo que (días)", _ => "De los últimos (días)",
    };
    public static bool IsText(this ConditionField f) => f <= ConditionField.Body;
    public static bool IsNumber(this ConditionField f) => f >= ConditionField.LargerThanMB;
    public static string Title(this ConditionOp o) => o switch
    {
        ConditionOp.Contains => "contiene", ConditionOp.NotContains => "no contiene", ConditionOp.Equals => "es igual a",
        ConditionOp.BeginsWith => "empieza por", _ => "termina en",
    };
    public static string Title(this RuleActionKind k) => k switch
    {
        RuleActionKind.Move => "Mover a la carpeta", RuleActionKind.MarkRead => "Marcar como leído", RuleActionKind.Flag => "Destacar",
        RuleActionKind.Pin => "Fijar arriba", RuleActionKind.Archive => "Archivar", RuleActionKind.Trash => "Mover a la papelera", _ => "No notificar",
    };
    public static string Title(this SortKey k) => k switch
    {
        SortKey.Date => "Fecha", SortKey.Sender => "Remitente", SortKey.Recipient => "Destinatario", SortKey.Subject => "Asunto",
        SortKey.Size => "Tamaño", SortKey.Unread => "No leídos", SortKey.Flagged => "Destacados", SortKey.Attachments => "Adjuntos", _ => "Cuenta",
    };
    /// <summary>Sentido natural: lo reciente, grande o pendiente primero; los nombres de la A a la Z.</summary>
    public static bool DefaultAscending(this SortKey k) => k is SortKey.Sender or SortKey.Recipient or SortKey.Subject or SortKey.Account;
    public static string Title(this QuickFilter f) => f switch
    {
        QuickFilter.Unread => "No leídos", QuickFilter.Flagged => "Destacados", QuickFilter.Attachments => "Con adjuntos",
        QuickFilter.People => "Personas", QuickFilter.Newsletters => "Boletines", _ => "Hoy",
    };

    internal static string Column(this SortKey k) => k switch
    {
        SortKey.Date => "date", SortKey.Sender => "sender_sort", SortKey.Recipient => "fold(to_text)", SortKey.Subject => "subject_sort",
        SortKey.Size => "size", SortKey.Unread => "(tu > 0)", SortKey.Flagged => "(flags & 4 != 0)", SortKey.Attachments => "has_attachments", _ => "account_id",
    };

    internal static string Sql(this QuickFilter f, List<object?> args)
    {
        switch (f)
        {
            case QuickFilter.Unread: return "m.flags & 1 = 0";
            case QuickFilter.Flagged: return "m.flags & 4 != 0";
            case QuickFilter.Attachments: return "m.has_attachments = 1";
            case QuickFilter.People: return "m.list_unsub = '' AND fold(m.from_email) NOT LIKE '%no%reply%'";
            case QuickFilter.Newsletters: return "m.list_unsub != ''";
            default: args.Add(new DateTimeOffset(DateTime.Today)); return "m.date >= ?";
        }
    }
}

public sealed record Condition
{
    public ConditionField Field { get; set; } = ConditionField.From;
    public ConditionOp Op { get; set; } = ConditionOp.Contains;
    public string Value { get; set; } = "";
    /// <summary>Para los campos de sí o no.</summary>
    public bool IsTrue { get; set; } = true;

    internal string? Sql(List<object?> args)
    {
        string Flag(string s) => IsTrue ? $"({s})" : $"NOT ({s})";
        if (Field.IsNumber())
        {
            if (!double.TryParse(Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n) || n is < 0 or > 1e6) return null;
            if (Field == ConditionField.LargerThanMB) { args.Add(n * 1_048_576); return "m.size > ?"; }
            args.Add(DateTimeOffset.UtcNow.AddDays(-Math.Min(n, 36500)));
            return Field == ConditionField.OlderThanDays ? "m.date < ?" : "m.date >= ?";
        }
        switch (Field)
        {
            case ConditionField.Unread: return Flag("m.flags & 1 = 0");
            case ConditionField.Flagged: return Flag("m.flags & 4 != 0");
            case ConditionField.Attachment: return Flag("m.has_attachments = 1");
            case ConditionField.Newsletter: return Flag("m.list_unsub != ''");
        }
        var v = Text.Fold(Value.Trim());
        if (v.Length == 0) return null;
        var esc = v.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        var pattern = Op switch { ConditionOp.Equals => esc, ConditionOp.BeginsWith => esc + "%", ConditionOp.EndsWith => "%" + esc, _ => $"%{esc}%" };
        string[] columns = Field switch
        {
            ConditionField.From => ["m.from_email", "m.from_name"],
            ConditionField.Recipients => ["m.to_text"],
            ConditionField.Body => ["(SELECT f.body FROM messages_fts f WHERE f.rowid = m.id)"],
            _ => ["m.subject"],
        };
        var positive = string.Join(" OR ", columns.Select(c => { args.Add(pattern); return $"ifnull(fold({c}),'') LIKE ? ESCAPE '\\'"; }));
        return Op == ConditionOp.NotContains ? $"NOT ({positive})" : $"({positive})";
    }

    internal static string? Combine(IEnumerable<Condition> list, bool matchAll, List<object?> args)
    {
        var parts = new List<string>();
        foreach (var c in list) if (c.Sql(args) is { } s) parts.Add(s);
        return parts.Count == 0 ? null : "(" + string.Join(matchAll ? " AND " : " OR ", parts) + ")";
    }
}

public sealed record RuleAction
{
    public RuleActionKind Kind { get; set; } = RuleActionKind.MarkRead;
    /// <summary>Ruta de la carpeta en <c>Move</c>.</summary>
    public string FolderPath { get; set; } = "";
}

public sealed record MailRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "Regla nueva";
    public bool IsEnabled { get; set; } = true;
    /// <summary>null: todas las cuentas.</summary>
    public string? AccountId { get; set; }
    public bool MatchAll { get; set; } = true;
    public List<Condition> Conditions { get; set; } = [new()];
    public List<RuleAction> Actions { get; set; } = [new()];
    public bool StopProcessing { get; set; }
}

public sealed record SmartMailbox
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "Buzón inteligente";
    public bool MatchAll { get; set; } = true;
    public List<Condition> Conditions { get; set; } = [new()];
}

// Consulta de la lista

public abstract record Scope
{
    public sealed record InFolder(long Id) : Scope;
    public sealed record Role(FolderRole Value) : Scope;
    public sealed record Flagged : Scope;
    public sealed record Snoozed : Scope;
    public sealed record Everything : Scope;
    public sealed record Smart(SmartMailbox Box) : Scope;
}

public sealed record MessageQuery(Scope Scope)
{
    public string Search { get; init; } = "";
    public IReadOnlySet<QuickFilter> Filters { get; init; } = new HashSet<QuickFilter>();
    public SortKey Sort { get; init; } = SortKey.Date;
    public bool Ascending { get; init; }
    public bool UnreadFirst { get; init; }
    public bool Threaded { get; init; } = true;
    public int Limit { get; init; } = 300;
}

/// <summary><c>de:ana asunto:"cierre anual" tiene:adjunto es:noleido despues:2026-01-01 presupuesto</c></summary>
public sealed class SearchExpression
{
    public List<string> From { get; } = [];
    public List<string> To { get; } = [];
    public List<string> Subject { get; } = [];
    public List<string> Words { get; } = [];
    public bool HasAttachment { get; }
    public bool Unread { get; }
    public bool Flagged { get; }
    public DateTime? Before { get; }
    public DateTime? After { get; }

    public SearchExpression(string text)
    {
        foreach (var t in Tokens(text))
        {
            var colon = t.IndexOf(':');
            if (colon <= 0) { Words.Add(t); continue; }
            string key = Text.Fold(t[..colon]), v = t[(colon + 1)..], f = Text.Fold(v);
            if (v.Length == 0) continue;
            switch (key)
            {
                case "de" or "from": From.Add(v); break;
                case "para" or "to": To.Add(v); break;
                case "asunto" or "subject": Subject.Add(v); break;
                case "tiene" when f.StartsWith("adjunto", StringComparison.Ordinal): HasAttachment = true; break;
                case "has" when f.StartsWith("attach", StringComparison.Ordinal): HasAttachment = true; break;
                case "es" when f.StartsWith("noleid", StringComparison.Ordinal): Unread = true; break;
                case "is" when f == "unread": Unread = true; break;
                case "es" when f.StartsWith("destacad", StringComparison.Ordinal): Flagged = true; break;
                case "is" when f is "flagged" or "starred": Flagged = true; break;
                case "antes" or "before": Before = Day(v); break;
                case "despues" or "after": After = Day(v); break;
                default: Words.Add(t); break;
            }
        }
    }

    private static IEnumerable<string> Tokens(string text)
    {
        var cur = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in text)
        {
            if (c is '"' or '“' or '”') quoted = !quoted;
            else if (char.IsWhiteSpace(c) && !quoted) { if (cur.Length > 0) yield return cur.ToString(); cur.Clear(); }
            else cur.Append(c);
        }
        if (cur.Length > 0) yield return cur.ToString();
    }

    private static DateTime? Day(string s) =>
        DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d) ? d : null;

    /// <summary>Consulta FTS5; cada palabra se busca por prefijo.</summary>
    internal string? Fts
    {
        get
        {
            static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"*";
            var parts = From.Select(x => "sender : " + Q(x)).Concat(To.Select(x => "recipients : " + Q(x)))
                .Concat(Subject.Select(x => "subject : " + Q(x))).Concat(Words.Select(Q)).ToList();
            return parts.Count == 0 ? null : string.Join(" AND ", parts);
        }
    }

    internal IEnumerable<string> Sql(List<object?> args)
    {
        var o = new List<string>();
        if (Fts is { } fts) { args.Add(fts); o.Add("m.id IN (SELECT rowid FROM messages_fts WHERE messages_fts MATCH ?)"); }
        if (HasAttachment) o.Add("m.has_attachments = 1");
        if (Unread) o.Add("m.flags & 1 = 0");
        if (Flagged) o.Add("m.flags & 4 != 0");
        if (Before is { } b) { args.Add(new DateTimeOffset(b)); o.Add("m.date < ?"); }
        if (After is { } a) { args.Add(new DateTimeOffset(a)); o.Add("m.date >= ?"); }
        return o;
    }

    /// <summary>Criterios equivalentes para la búsqueda en el servidor.</summary>
    internal SearchQuery Imap
    {
        get
        {
            var all = From.Select(x => (SearchQuery)SearchQuery.FromContains(x)).Concat(To.Select(x => (SearchQuery)SearchQuery.ToContains(x)))
                .Concat(Subject.Select(x => (SearchQuery)SearchQuery.SubjectContains(x))).Concat(Words.Select(x => (SearchQuery)SearchQuery.MessageContains(x))).ToList();
            if (Unread) all.Add(SearchQuery.NotSeen);
            if (Flagged) all.Add(SearchQuery.Flagged);
            if (Before is { } b) all.Add(SearchQuery.SentBefore(b));
            if (After is { } a) all.Add(SearchQuery.SentSince(a));
            return all.Count == 0 ? SearchQuery.All : all.Aggregate((x, y) => x.And(y));
        }
    }
}
