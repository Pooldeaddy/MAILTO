using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Text;
using MimeKit.Utils;

namespace Mailto.Core;

public sealed record MessageAttachment(string Filename, string MimeType, byte[] Data, string? ContentId, bool IsInline);

/// <summary>Mensaje completo ya interpretado.</summary>
public sealed class ParsedMessage
{
    public MimeMessage Message { get; }
    public string? Html { get; }
    public string? PlainPart { get; }
    public List<MessageAttachment> Attachments { get; } = [];
    public IEnumerable<MessageAttachment> VisibleAttachments => Attachments.Where(a => !a.IsInline);

    private ParsedMessage(MimeMessage m)
    {
        Message = m;
        Html = m.HtmlBody;
        PlainPart = m.TextBody;
        foreach (var e in m.BodyParts)
        {
            var isBody = e is TextPart t && !e.IsAttachment && string.IsNullOrEmpty(t.FileName) && (t.IsHtml || t.IsPlain);
            if (isBody) continue;
            if (e is MimePart { Content: not null } p)
            {
                using var s = new MemoryStream();
                p.Content.DecodeTo(s);
                var cid = p.ContentId;
                var inline = !string.IsNullOrEmpty(cid) && Html?.Contains("cid:" + cid, StringComparison.OrdinalIgnoreCase) == true;
                Attachments.Add(new(SafeFilename(p.FileName ?? DefaultName(p.ContentType)), p.ContentType.MimeType, s.ToArray(), cid, inline));
            }
            else if (e is MessagePart { Message: not null } mp)
            {
                using var s = new MemoryStream();
                mp.Message.WriteTo(s);
                Attachments.Add(new(SafeFilename((string.IsNullOrWhiteSpace(mp.Message.Subject) ? "mensaje" : mp.Message.Subject) + ".eml"), "message/rfc822", s.ToArray(), null, false));
            }
        }
    }

    private static string DefaultName(ContentType t) => MimeTypes.TryGetExtension(t.MimeType, out var ext) ? "adjunto" + ext : "adjunto";

    /// <summary>Nunca falla: un mensaje defectuoso se muestra como texto.</summary>
    public static ParsedMessage Parse(byte[] raw)
    {
        try { return new ParsedMessage(MimeMessage.Load(new MemoryStream(raw))); }
        catch (Exception e) when (e is FormatException or IOException or NotSupportedException)
        {
            return new ParsedMessage(new MimeMessage { Body = new TextPart("plain") { Text = Encoding.UTF8.GetString(raw) } });
        }
    }

    public string PlainText => PlainPart is { Length: > 0 } t && !string.IsNullOrWhiteSpace(t) ? t : Html is null ? "" : HtmlText.PlainText(Html);

    /// <summary>Nombre apto para guardar en disco en Windows: sin rutas, caracteres reservados ni trucos de dirección del texto.</summary>
    public static string SafeFilename(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069') continue;
            sb.Append("/\\:*?\"<>|".Contains(c) ? '_' : c);
        }
        var s = sb.ToString().Trim().Trim('.').Trim();
        if (s.Length > 150) { var ext = Path.GetExtension(s); if (ext.Length > 20) ext = ""; s = s[..(150 - ext.Length)] + ext; }
        if (Regex.IsMatch(s, @"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase)) s = "_" + s;
        return s.Length == 0 ? "adjunto" : s;
    }
}

public static class MimeBuilder
{
    /// <param name="includeBcc">Solo para borradores; nunca al enviar.</param>
    public static MimeMessage Build(Draft d, string displayName, bool includeBcc = false)
    {
        var domain = Autoconfig.Domain(d.FromAddress);
        var m = new MimeMessage { Subject = d.Subject.Replace("\r", "").Replace("\n", " "), Date = DateTimeOffset.Now, MessageId = MimeUtils.GenerateMessageId(domain.Length == 0 ? "localhost" : domain) };
        m.From.Add(new MailboxAddress(displayName, d.FromAddress));
        static IEnumerable<InternetAddress> Convert(IEnumerable<MailAddress> l) => l.Select(a => new MailboxAddress(a.Name, a.Email));
        m.To.AddRange(Convert(d.To));
        m.Cc.AddRange(Convert(d.Cc));
        if (includeBcc) m.Bcc.AddRange(Convert(d.Bcc));
        if (!string.IsNullOrEmpty(d.InReplyTo)) m.InReplyTo = d.InReplyTo;
        foreach (var r in d.References.TakeLast(20)) m.References.Add(r);
        if (d.HighPriority) { m.XPriority = XMessagePriority.Highest; m.Importance = MessageImportance.High; }
        if (d.RequestReceipt) m.Headers.Add("Disposition-Notification-To", d.FromAddress);
        m.Headers.Add(HeaderId.UserAgent, "Mailto");

        var html = d.BodyHtml;
        if (d.IncludeQuote && d.QuotedHtml.Length > 0) html += ComposeFactory.QuoteMarker + d.QuotedHtml + "</div>";
        var b = new BodyBuilder
        {
            TextBody = HtmlText.PlainText(html),
            HtmlBody = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>{html}</body></html>",
        };
        foreach (var a in d.Attachments)
        {
            var type = ContentType.TryParse(a.MimeType, out var t) ? t : new ContentType("application", "octet-stream");
            // Un multipart o message/rfc822 no admite base64: viaja como fichero.
            if (type.MediaType is "multipart" or "message") type = new ContentType("application", "octet-stream");
            var inline = html.Contains("cid:" + a.Id, StringComparison.Ordinal);
            var part = new MimePart(type)
            {
                Content = new MimeContent(new MemoryStream(a.Data)), ContentTransferEncoding = ContentEncoding.Base64,
                ContentDisposition = new ContentDisposition(inline ? ContentDisposition.Inline : ContentDisposition.Attachment), FileName = ParsedMessage.SafeFilename(a.Filename),
            };
            if (inline) { part.ContentId = a.Id; b.LinkedResources.Add(part); } else b.Attachments.Add(part);
        }
        m.Body = b.ToMessageBody();
        m.Prepare(EncodingConstraint.SevenBit);
        return m;
    }

    public static byte[] ToBytes(MimeMessage m)
    {
        using var s = new MemoryStream();
        var o = FormatOptions.Default.Clone();
        o.NewLineFormat = NewLineFormat.Dos;
        m.WriteTo(o, s);
        return s.ToArray();
    }
}

public static partial class HtmlText
{
    public static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>Texto legible para extractos, búsqueda y la alternativa text/plain.</summary>
    public static string PlainText(string html)
    {
        var o = new StringBuilder();
        var space = true;
        string? skip = null;
        void NewLine() { while (o.Length > 0 && o[^1] == ' ') o.Length--; o.Append('\n'); space = true; }
        void Add(string s)
        {
            foreach (var c in s)
            {
                if (c is ' ' or '\n' or '\r' or '\t' or '\u00A0') { if (!space) o.Append(' '); space = true; }
                else if (!IsInvisible(c)) { o.Append(c); space = false; }
            }
        }
        var tk = new HtmlTokenizer(new StringReader(html)) { DecodeCharacterReferences = true };
        while (tk.ReadNextToken(out var token))
        {
            if (token is HtmlTagToken tag)
            {
                var name = tag.Name.ToLowerInvariant();
                if (skip is not null) { if (tag.IsEndTag && name == skip) skip = null; continue; }
                if (!tag.IsEndTag && !tag.IsEmptyElement && name is "style" or "script" or "head" or "title") { if (!tag.IsEndTag) skip = name; continue; }
                if (name is "br" or "hr" || (tag.IsEndTag && name is "p" or "div" or "tr" or "h1" or "h2" or "h3" or "h4" or "li" or "ul" or "ol" or "blockquote")) { if (tag.IsEndTag || name is "br" or "hr") NewLine(); }
                else if (!tag.IsEndTag && name == "li") { o.Append("• "); space = true; }
                else if (tag.IsEndTag && name is "td" or "th" && tag.IsEndTag && !space) { o.Append(' '); space = true; }
            }
            else if (skip is null && token is HtmlDataToken { Kind: HtmlTokenKind.Data or HtmlTokenKind.CData } data) Add(data.Data);
        }
        return Blank().Replace(o.ToString(), "\n\n").Trim();
    }

    [GeneratedRegex("\n{3,}")] private static partial Regex Blank();

    /// <summary>Relleno invisible con el que los boletines manipulan el extracto.</summary>
    private static bool IsInvisible(char c) => c is >= '\u200B' and <= '\u200F' or '\u034F' or '\u00AD' or '\uFEFF' or '\u2060' or '\u2007';

    public static string Snippet(string text, int limit = 280)
    {
        var sb = new StringBuilder();
        foreach (var line in text.Split('\n', '\r'))
        {
            if (line.TrimStart().StartsWith('>')) continue;
            foreach (var w in line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(w);
                if (sb.Length > limit) return sb.ToString(0, Math.Min(sb.Length, limit * 2));
            }
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"\b(?:https?://|www\.)[^\s<>""]+[^\s<>"".,;:!?)\]'»”]|\b[\w.+-]+@[\w-]+(?:\.[\w-]+)+", RegexOptions.IgnoreCase)] private static partial Regex Link();

    /// <summary>Texto plano a HTML con enlaces activos y citas marcadas.</summary>
    public static string FromPlain(string text)
    {
        var o = new StringBuilder();
        var level = 0;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.AsSpan();
            var depth = 0;
            while (line.StartsWith(">")) { depth++; line = line[1..]; if (line.StartsWith(" ")) line = line[1..]; }
            for (; level < depth; level++) o.Append("<blockquote>");
            for (; level > depth; level--) o.Append("</blockquote>");
            var s = line.ToString();
            var last = 0;
            foreach (Match m in Link().Matches(s))
            {
                o.Append(Escape(s[last..m.Index]));
                var url = m.Value.Contains("://") ? m.Value : m.Value.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + m.Value : "mailto:" + m.Value;
                o.Append($"<a href=\"{Escape(url)}\">{Escape(m.Value)}</a>");
                last = m.Index + m.Length;
            }
            o.Append(Escape(s[last..])).Append("<br>\n");
        }
        for (; level > 0; level--) o.Append("</blockquote>");
        return o.ToString();
    }

    [GeneratedRegex(@"<(script|title|head(?![a-z]))[^>]*>[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase)] private static partial Regex Dropped();
    [GeneratedRegex(@"<!DOCTYPE[^>]*>|</?(html|body|meta|link|base)(\s[^>]*)?>", RegexOptions.IgnoreCase)] private static partial Regex Wrappers();

    /// <summary>Contenido de &lt;body&gt;, sin scripts, para citar un original dentro de otro mensaje.</summary>
    public static string BodyFragment(string html) => Wrappers().Replace(Dropped().Replace(html, ""), "").Trim();
}

/// <summary>Prepara respuestas, reenvíos y borradores a partir de un mensaje.</summary>
public static class ComposeFactory
{
    /// <summary>Separa lo escrito de la cita para poder recuperarla intacta al reabrir un borrador.</summary>
    internal const string QuoteMarker = "<br><div id=\"mailto-cita\">";

    private static bool HasPrefix(string s, params string[] p) => p.Any(x => s.StartsWith(x, StringComparison.OrdinalIgnoreCase));

    /// <summary>Elige como remitente la dirección propia que recibió el mensaje.</summary>
    private static string FromAddress(MessageSummary m, Account a) =>
        a.AllAddresses.FirstOrDefault(x => m.To.Concat(m.Cc).Any(r => r.Email.Equals(x, StringComparison.OrdinalIgnoreCase))) ?? a.Email;

    /// <summary>Añade la firma bajo una línea en blanco. Sus imágenes pasan a ser adjuntos incrustados, que es como viajan en el correo.</summary>
    private static Draft Sign(Draft d, MailSignature? s) => s is null || s.Html.Length == 0 ? d
        : Presentation.ComposeHtml.Collect(d, $"{d.BodyHtml}<div><br></div>{SignatureHtml.Opening}{s.Html}</div>") with { SignatureId = s.Id };

    public static Draft New(Account a, MailSignature? signature = null) => Sign(new() { AccountId = a.Id, FromAddress = a.Email }, signature);

    private static DraftAttachment Copy(MessageAttachment a, bool keepId) =>
        new() { Id = keepId && a.ContentId is { } c ? c : Guid.NewGuid().ToString(), Filename = a.Filename, MimeType = a.MimeType, Data = a.Data };

    public static Draft Response(DraftKind kind, MessageSummary m, ParsedMessage p, Account a, MailSignature? signature = null)
    {
        var d = Sign(new Draft { AccountId = a.Id, FromAddress = FromAddress(m, a), Kind = kind, OriginalMessageRow = m.Id }, signature);
        var when = m.Date.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);
        var original = p.Html is { } h ? HtmlText.BodyFragment(h) : HtmlText.FromPlain(p.PlainPart ?? "");
        // Las imágenes incrustadas del original viajan con la cita.
        d.Attachments.AddRange(p.Attachments.Where(x => x.IsInline).Select(x => Copy(x, true)));
        static string E(string s) => HtmlText.Escape(s);
        static string Join(IEnumerable<MailAddress> l) => E(string.Join(", ", l.Select(x => x.Full)));
        if (kind == DraftKind.Forward)
        {
            d.Subject = HasPrefix(m.Subject, "fwd:", "fw:", "rv:") ? m.Subject : "Fwd: " + m.Subject;
            d.Attachments.AddRange(p.VisibleAttachments.Select(x => Copy(x, false)));
            var head = $"<b>De:</b> {E(m.From.Full)}<br><b>Fecha:</b> {E(when)}<br><b>Asunto:</b> {E(m.Subject)}<br><b>Para:</b> {Join(m.To)}" + (m.Cc.Count > 0 ? $"<br><b>Cc:</b> {Join(m.Cc)}" : "");
            d.QuotedHtml = $"<div>---------- Mensaje reenviado ----------<br>{head}</div><br>{original}";
            return d;
        }
        d.Subject = HasPrefix(m.Subject, "re:", "aw:") ? m.Subject : "Re: " + m.Subject;
        var mine = a.AllAddresses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var own = mine.Contains(m.From.Email);
        var replyTo = p.Message.ReplyTo.Mailboxes.Select(x => new MailAddress(x.Name ?? "", x.Address)).ToList();
        d.To = own ? [.. m.To] : replyTo.Count > 0 ? replyTo : [m.From];
        if (kind == DraftKind.ReplyAll)
        {
            var seen = mine.Concat(d.To.Select(x => x.Email)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            d.Cc = (own ? m.Cc : m.To.Concat(m.Cc)).Where(x => seen.Add(x.Email)).ToList();
        }
        d.InReplyTo = m.MessageId.Length == 0 ? null : m.MessageId;
        d.References = [.. p.Message.References.Where(r => r != m.MessageId), .. m.MessageId.Length == 0 ? Array.Empty<string>() : [m.MessageId]];
        d.QuotedHtml = $"<div>El {E(when)}, {E(m.From.Full)} escribió:</div><blockquote type=\"cite\" style=\"margin:0 0 0 .8ex;border-left:2px solid #ccc;padding-left:1ex\">{original}</blockquote>";
        return d;
    }

    public static Draft Edit(MessageSummary m, ParsedMessage p, Account a)
    {
        var d = new Draft
        {
            AccountId = a.Id, FromAddress = a.AllAddresses.Contains(m.From.Email, StringComparer.OrdinalIgnoreCase) ? m.From.Email : a.Email, Kind = DraftKind.Edit, ServerDraftRow = m.Id,
            To = [.. m.To], Cc = [.. m.Cc], Bcc = p.Message.Bcc.Mailboxes.Select(x => new MailAddress(x.Name ?? "", x.Address)).ToList(), Subject = m.Subject,
            BodyHtml = p.Html is { } h ? HtmlText.BodyFragment(h) : HtmlText.FromPlain(p.PlainPart ?? ""),
            InReplyTo = p.Message.InReplyTo, References = [.. p.Message.References],
            Attachments = p.Attachments.Select(x => Copy(x, x.IsInline)).ToList(),
        };
        var i = d.BodyHtml.IndexOf(QuoteMarker, StringComparison.Ordinal);
        if (i >= 0)
        {
            var quote = d.BodyHtml[(i + QuoteMarker.Length)..];
            d.QuotedHtml = quote.EndsWith("</div>", StringComparison.Ordinal) ? quote[..^6] : quote;
            d.BodyHtml = d.BodyHtml[..i];
        }
        return d;
    }

    /// <summary><c>mailto:ana@ejemplo.com?subject=Hola&amp;body=…</c> (RFC 6068). Los adjuntos por URL se ignoran a propósito.</summary>
    public static Draft? Mailto(string url, Account a, MailSignature? signature = null)
    {
        if (!url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = url[7..];
        var q = rest.IndexOf('?');
        var d = New(a, signature);
        d.To = ParseAddresses(Uri.UnescapeDataString(q < 0 ? rest : rest[..q]));
        if (q < 0) return d;
        foreach (var pair in rest[(q + 1)..].Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var v = Uri.UnescapeDataString(pair[(eq + 1)..]);
            switch (pair[..eq].ToLowerInvariant())
            {
                case "to": d.To.AddRange(ParseAddresses(v)); break;
                case "cc": d.Cc.AddRange(ParseAddresses(v)); break;
                case "bcc": d.Bcc.AddRange(ParseAddresses(v)); break;
                case "subject": d.Subject = v; break;
                case "body": d.BodyHtml = HtmlText.FromPlain(v) + d.BodyHtml; break;
                case "in-reply-to": d.InReplyTo = MimeUtils.EnumerateReferences(v).FirstOrDefault(); break;
            }
        }
        return d;
    }

    public static List<MailAddress> ParseAddresses(string text) =>
        string.IsNullOrWhiteSpace(text) || !InternetAddressList.TryParse(text.Replace(';', ','), out var l) ? []
            : l.Mailboxes.Where(x => x.Address.Contains('@')).Select(x => new MailAddress(x.Name ?? "", x.Address)).ToList();

    public static bool IsValidAddress(string email) => ParseAddresses(email) is [var one] && one.Email == email.Trim() && Autoconfig.Domain(email).Length > 0;
}
