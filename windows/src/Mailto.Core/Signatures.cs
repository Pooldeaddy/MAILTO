using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mailto.Core;

public sealed record MailSignature
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "";
    /// <summary>Autocontenida: las imágenes van dentro, como <c>data:</c>.</summary>
    public string Html { get; set; } = "";
}

/// <summary>Las firmas del usuario y cuál usa cada cuenta.</summary>
public sealed class SignatureBook
{
    public List<MailSignature> Items { get; set; } = [];
    /// <summary>Cuenta → firma.</summary>
    public Dictionary<string, string> ForNew { get; set; } = [];
    public Dictionary<string, string> ForReplies { get; set; } = [];

    /// <summary>Las primeras versiones guardaban una sola firma dentro de cada cuenta.</summary>
    public static SignatureBook Migrate(IEnumerable<Account> accounts)
    {
        var b = new SignatureBook();
        foreach (var a in accounts.Where(a => a.Signature.Length > 0))
        {
            var s = b.Items.FirstOrDefault(x => x.Html == a.Signature);
            if (s is null) b.Items.Add(s = new() { Name = a.Label, Html = a.Signature });
            b.ForNew[a.Id] = s.Id;
            if (a.SignatureOnReplies) b.ForReplies[a.Id] = s.Id;
        }
        return b;
    }

    public MailSignature? For(string accountId, bool isReply) =>
        (isReply ? ForReplies : ForNew).TryGetValue(accountId, out var id) ? Items.FirstOrDefault(s => s.Id == id && s.Html.Length > 0) : null;

    public void Remove(string id)
    {
        Items.RemoveAll(s => s.Id == id);
        foreach (var uses in new[] { ForNew, ForReplies })
            foreach (var account in uses.Where(x => x.Value == id).Select(x => x.Key).ToList()) uses.Remove(account);
    }
}

/// <summary>La firma dentro del mensaje: un bloque con identificador, el mismo que usa Mailto en el Mac.</summary>
public static partial class SignatureHtml
{
    public const string Opening = "<div id=\"mailto-firma\">";
    [GeneratedRegex(@"<(/?)div\b", RegexOptions.IgnoreCase)] private static partial Regex Div();

    /// <summary>Lo escrito, sin el bloque de la firma.</summary>
    public static string Without(string html)
    {
        var start = html.IndexOf(Opening, StringComparison.Ordinal);
        if (start < 0) return html;
        var depth = 0;
        foreach (Match m in Div().Matches(html[start..]))
        {
            depth += m.Groups[1].Length > 0 ? -1 : 1;
            if (depth > 0) continue;
            var end = html.IndexOf('>', start + m.Index);
            return end < 0 ? html : html[..start] + html[(end + 1)..];
        }
        return html;
    }
}

/// <summary>Página del editor de firmas, común a Mac y Windows (<c>shared/editor-firma.html</c>).</summary>
public static class SignatureEditorPage
{
    public static string Html()
    {
        using var r = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("editor-firma.html")!);
        return r.ReadToEnd().Replace("NONCE", Guid.NewGuid().ToString("N"));
    }

    public sealed record Message(string Do, string Text = "", bool Bold = false, bool Italic = false, bool Underline = false, bool Strike = false, bool Ul = false,
        string Align = "left", int Size = 14, string Font = "", string Color = "", string Link = "", int Image = 0);
    public static Message? Parse(string json) => Json.Read<Message>(json);
}
