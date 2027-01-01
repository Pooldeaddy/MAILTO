using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mailto.Core.Presentation;

/// <summary>Colores del tema de Windows que se trasladan a la página.</summary>
public sealed record PageTheme(bool Dark, string Accent)
{
    internal string Css => Dark
        ? $"--bg:#202020;--card:#2b2b2b;--line:#3a3a3a;--text:#f3f3f3;--dim:#a8a8a8;--hover:#ffffff14;--accent:{Accent}"
        : $"--bg:#fafafa;--card:#ffffff;--line:#e4e4e4;--text:#1b1b1b;--dim:#5f5f5f;--hover:#0000000d;--accent:{Accent}";
}

/// <summary>
/// Página de lectura. Lo propio (cabeceras, botones) y lo ajeno (el contenido del correo) van separados: cada mensaje vive en un
/// marco con <c>sandbox</c> sin permiso de scripts y con su propia política de contenido. La página solo ejecuta el guion con su nonce.
/// </summary>
public static partial class ReaderHtml
{
    [GeneratedRegex(@"<(link|base|meta)\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Forbidden();
    [GeneratedRegex(@"bgcolor|background(-\w+)?\s*:|background=", RegexOptions.IgnoreCase)] private static partial Regex OwnColors();
    [GeneratedRegex(@"(src|background|srcset|poster)\s*=\s*[""']?\s*(https?:)?//|url\(\s*[""']?\s*(https?:)?//", RegexOptions.IgnoreCase)] private static partial Regex Remote();
    [GeneratedRegex(@"prefers-color-scheme\s*:\s*dark", RegexOptions.IgnoreCase)] private static partial Regex DarkQuery();

    /// <summary>Define <c>contraste(documento)</c>, que hace legibles los correos con letra pensada para papel blanco (<c>shared/contraste.js</c>).</summary>
    internal static readonly string Contrast = ReadContrast();
    private static string ReadContrast()
    {
        using var r = new StreamReader(typeof(ReaderHtml).Assembly.GetManifestResourceStream("contraste.js")!);
        return r.ReadToEnd();
    }

    public static bool HasRemoteContent(string html) => Remote().IsMatch(html);

    /// <summary>El contenido de un correo no es de fiar: sin scripts, sin formularios y sin nada remoto salvo permiso.</summary>
    public static string MessageDocument(ParsedMessage p, bool allowRemote, double fontSize, bool dark) =>
        Document(p.Html ?? $"<div>{HtmlText.FromPlain(p.PlainPart ?? "")}</div>", p.Attachments.Where(a => a is { IsInline: true, ContentId: not null }).Select(a => (a.ContentId!, a.MimeType, a.Data)), allowRemote, fontSize, dark);

    internal static string Document(string html, IEnumerable<(string Id, string Type, byte[] Data)> images, bool allowRemote, double fontSize, bool dark)
    {
        // <link> puede provocar conexiones (preconnect, dns-prefetch) que la política de contenido no cubre.
        html = Forbidden().Replace(html, "");
        foreach (var (id, type, data) in images)
            if (Regex.IsMatch(type, @"^image/[\w.+-]+$")) html = html.Replace("cid:" + id, $"data:{type};base64,{Convert.ToBase64String(data)}", StringComparison.OrdinalIgnoreCase);
        var remote = allowRemote ? " https: http:" : "";
        var csp = $"default-src 'none'; img-src data:{remote}; style-src 'unsafe-inline'{remote}; font-src data:{remote}; form-action 'none'; frame-src 'none'; base-uri 'none'";
        // Solo se oscurecen los mensajes que no fijan sus propios colores de fondo.
        var own = OwnColors().IsMatch(html);
        var canDark = dark && !own;
        // Los demás van sobre blanco: que no se activen además sus estilos para modo oscuro, pensados para otro fondo.
        if (!canDark) html = DarkQuery().Replace(html, "prefers-color-scheme:none");
        return $$"""
        <!DOCTYPE html><html{{(own ? " data-fondo-propio" : "")}}><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="{{csp}}"><meta name="referrer" content="no-referrer">
        <style>:root{color-scheme:{{(canDark ? "dark" : "light")}}}
        body{font:{{fontSize.ToString(System.Globalization.CultureInfo.InvariantCulture)}}px "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;line-height:1.5;margin:0;padding:{{(canDark || !dark ? "2px 0" : "14px")}};overflow-wrap:break-word;{{(canDark ? "color:#f3f3f3" : dark ? "background:#fff;color:#1b1b1b" : "color:#1b1b1b")}}}
        img{max-width:100%;height:auto}table{max-width:100%}pre{white-space:pre-wrap}
        blockquote{margin:0 0 0 .6em;padding-left:.8em;border-left:2px solid #8886;color:color-mix(in srgb,currentColor 72%,transparent)}blockquote blockquote{color:inherit}a{color:LinkText}</style></head><body>{{html}}</body></html>
        """;
    }

    private static string E(string s) => HtmlText.Escape(s).Replace("'", "&#39;");
    internal static string Nonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    // Iconos de línea propios, para no depender de fuentes del sistema dentro de la página.
    private static string Icon(string path) => $"<svg viewBox='0 0 20 20' width='16' height='16' fill='none' stroke='currentColor' stroke-width='1.5' stroke-linecap='round' stroke-linejoin='round'><path d='{path}'/></svg>";
    private static readonly string Reply = Icon("M8 5 3.5 9.5 8 14M3.5 9.5H12a4.5 4.5 0 0 1 4.5 4.5v1"), Forward = Icon("M12 5l4.5 4.5L12 14M16.500 9.500H8A4.500 4.500 0 0 0 3.500 14v1"),
        More = Icon("M4.500 10h.01M10 10h.01M15.500 10h.01").Replace("stroke-width='1.5'", "stroke-width='2.6'"), Clip = Icon("M14.500 9.500 9.200 14.800a3 3 0 0 1-4.250-4.250l6-6a2 2 0 0 1 2.850 2.850l-5.700 5.700"), Star = "<svg viewBox='0 0 20 20' width='14' height='14' fill='#E8912D'><path d='M10 2.500l2.300 4.800 5.200.700-3.800 3.700.9 5.200L10 14.400l-4.600 2.500.9-5.200L2.500 8l5.200-.7z'/></svg>";

    public static string Page(AppModel model, PageTheme theme) => Page(model.ReaderRoot?.Subject ?? "", model.Reader, model.IsRemoteAllowed, model.Prefs, theme);

    public static string Page(string subject, IReadOnlyList<ReaderItem> items, Func<ReaderItem, bool> remoteAllowed, Preferences prefs, PageTheme theme, bool entrance = false, Func<ReaderItem, bool>? isNew = null)
    {
        var nonce = Nonce();
        var anyRemote = items.Any(remoteAllowed) ? " https: http:" : "";
        var sb = new StringBuilder();
        // Los marcos srcdoc heredan esta política además de la suya; por eso debe admitir lo que admita alguno de ellos.
        sb.Append($"""
        <!DOCTYPE html><html lang="es"><head><meta charset="utf-8"><title>Mailto</title>
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'{anyRemote}; img-src data:{anyRemote}; font-src data:{anyRemote}; frame-src 'none'; form-action 'none'; base-uri 'none'">
        <style>{Css.Replace("/*tema*/", theme.Css).Replace("/*esquema*/", theme.Dark ? "dark" : "light")}</style></head><body{(entrance ? " class='entra'" : "")}><header><h1>{E(subject.Length == 0 ? "(sin asunto)" : subject)}</h1>
        """);
        if (items.Count > 1)
        {
            sb.Append($"<span class='dim'>{items.Count} mensajes</span>");
            if (items.Any(i => !i.IsExpanded)) sb.Append("<button class='link' data-do='expandAll'>Desplegar todos</button>");
        }
        sb.Append("</header><main>");
        foreach (var i in items) Card(sb, i, remoteAllowed(i), prefs, theme, items.Count > 1, isNew?.Invoke(i) == true);
        return sb.Append($"</main><script nonce='{nonce}'>{Contrast}{Script}</script></body></html>").ToString();
    }

    private static void Card(StringBuilder sb, ReaderItem i, bool allowRemote, Preferences prefs, PageTheme theme, bool collapsible, bool isNew)
    {
        var m = i.Message;
        var toggle = collapsible ? $"data-do='toggle' data-id='{m.Id}'" : "";
        sb.Append($"<article{(i.IsExpanded ? isNew ? " class='open nuevo'" : " class='open'" : "")}><div class='head' {toggle}><div class='avatar' style='background:{Formatting.AvatarColor(m.From)}'>{E(Formatting.Initials(m.From))}</div><div class='who'><div class='line'><b>{E(m.From.Display)}</b>");
        if (!i.IsExpanded) { sb.Append($"</div><div class='dim one'>{E(m.Snippet)}</div></div><div class='meta'>{(m.IsFlagged ? Star : "")}<time>{E(Formatting.LongDate(m.Date))}</time></div></div></article>"); return; }
        var summary = "Para " + string.Join(", ", m.To.Select(a => a.Display)) + (m.Cc.Count > 0 ? $" y {m.Cc.Count} en copia" : "");
        // La dirección real siempre a la vista: el nombre lo elige quien escribe.
        sb.Append($"<span class='dim sel'>{E(m.From.Email)}</span></div><details data-stop><summary class='dim one'>{E(summary)}</summary><dl><dt>Para</dt><dd>{E(string.Join(", ", m.To.Select(a => a.Full)))}</dd>");
        if (m.Cc.Count > 0) sb.Append($"<dt>Copia</dt><dd>{E(string.Join(", ", m.Cc.Select(a => a.Full)))}</dd>");
        if (i.Parsed?.Message.ReplyTo.Mailboxes.ToList() is { Count: > 0 } r) sb.Append($"<dt>Responder a</dt><dd>{E(string.Join(", ", r.Select(x => x.Address)))}</dd>");
        sb.Append($"<dt>Tamaño</dt><dd>{Formatting.Size(m.Size)}</dd></dl></details></div><div class='meta'>{(m.IsFlagged ? Star : "")}<time>{E(Formatting.LongDate(m.Date))}</time>");
        foreach (var (act, title, icon) in new[] { ("reply", "Responder", Reply), ("forward", "Reenviar", Forward), ("more", "Más acciones", More) })
            sb.Append($"<button class='icon' data-do='{act}' data-id='{m.Id}' title='{title}' aria-label='{title}'>{icon}</button>");
        sb.Append("</div></div>");
        if (i.Error is { } err) sb.Append($"<div class='bar warn'><span>{E(err)}</span><button data-do='retry' data-id='{m.Id}'>Reintentar</button></div>");
        else if (i.Parsed is not { } p) sb.Append("<div class='loading' role='status' aria-label='Cargando'><i></i></div>");
        else
        {
            if (!allowRemote && p.Html is { } h && HasRemoteContent(h))
                sb.Append($"<div class='bar'><span>Se han bloqueado las imágenes externas para que el remitente no sepa que lo has abierto.</span><button data-do='images' data-id='{m.Id}'>Mostrar</button><button data-do='trust' data-id='{m.Id}'>Siempre de este remitente</button></div>");
            if (Unsubscribe(m) is not null) sb.Append($"<div class='bar'><span>Es un boletín.</span><button data-do='unsubscribe' data-id='{m.Id}'>Darse de baja</button></div>");
            sb.Append($"<iframe sandbox='allow-same-origin' referrerpolicy='no-referrer' title='Contenido del mensaje' srcdoc='{E(MessageDocument(p, allowRemote, prefs.ReaderFontSize, theme.Dark && prefs.DarkMessages))}'></iframe>");
            var files = p.Attachments.Select((a, n) => (a, n)).Where(x => !x.a.IsInline).ToList();
            if (files.Count > 0)
            {
                sb.Append($"<div class='files'><div class='dim'>{(files.Count == 1 ? "1 adjunto" : files.Count + " adjuntos")} <button class='link' data-do='saveAll' data-id='{m.Id}'>Guardar{(files.Count > 1 ? " todos" : "")}…</button></div>");
                foreach (var (a, n) in files) sb.Append($"<button class='file' data-do='file' data-id='{m.Id}' data-n='{n}' title='{E(a.Filename)}'>{Clip}<span><b>{E(a.Filename)}</b><small>{Formatting.Size(a.Data.Length)}</small></span></button>");
                sb.Append("</div>");
            }
        }
        sb.Append("</article>");
    }

    /// <summary>Dirección de baja que indica el remitente: web segura o, en su defecto, un correo.</summary>
    public static string? Unsubscribe(MessageSummary m)
    {
        var all = Regex.Matches(m.ListUnsubscribe, "<([^>]+)>").Select(x => x.Groups[1].Value.Trim()).ToList();
        return all.FirstOrDefault(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault(u => u.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Página vacía con un texto centrado.</summary>
    public static string Empty(string text, PageTheme theme) =>
        $"<!DOCTYPE html><html><head><meta charset='utf-8'><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\"><style>:root{{{theme.Css};color-scheme:{(theme.Dark ? "dark" : "light")}}}body{{background:var(--bg);color:var(--dim);font:14px 'Segoe UI',system-ui,sans-serif;display:grid;place-items:center;height:100vh;margin:0}}</style></head><body>{E(text)}</body></html>";

    private const string Css = """
    :root{/*tema*/;color-scheme:/*esquema*/}*{box-sizing:border-box}
    body{margin:0;padding:18px;background:var(--bg);color:var(--text);font:14px "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif}
    header{display:flex;align-items:baseline;gap:12px;margin:0 2px 14px}h1{font-size:20px;font-weight:600;margin:0;flex:1;overflow-wrap:anywhere}
    article{background:var(--card);border:1px solid var(--line);border-radius:8px;padding:12px 14px;margin-bottom:8px}
    .head{display:flex;gap:10px;align-items:flex-start}.head[data-do]{cursor:pointer}.avatar{width:34px;height:34px;border-radius:50%;display:grid;place-items:center;color:#fff;font-weight:600;font-size:12px;flex:none}
    .who{flex:1;min-width:0}.line{display:flex;gap:8px;align-items:baseline;flex-wrap:wrap}.dim{color:var(--dim)}.one{white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.sel{user-select:text}
    .meta{display:flex;align-items:center;gap:4px;color:var(--dim);white-space:nowrap}time{margin-right:4px}summary{cursor:pointer;list-style:none}
    dl{display:grid;grid-template-columns:auto 1fr;gap:2px 10px;margin:6px 0 0}dt{color:var(--dim)}dd{margin:0;overflow-wrap:anywhere}
    button{font:inherit;color:inherit;background:var(--hover);border:1px solid var(--line);border-radius:5px;padding:4px 10px;cursor:pointer}button:hover{border-color:var(--dim)}button:focus-visible{outline:2px solid var(--accent);outline-offset:1px}
    .icon{background:none;border:0;padding:5px;display:grid}.icon:hover{background:var(--hover)}.link{background:none;border:0;padding:0;color:var(--accent)}.link:hover{text-decoration:underline}
    .bar{display:flex;align-items:center;gap:8px;flex-wrap:wrap;background:var(--hover);border-radius:6px;padding:8px 10px;margin-top:10px}.bar span{flex:1;min-width:200px}.warn{border-left:3px solid #d13438}
    iframe{width:100%;border:0;margin-top:12px;height:60px;display:block;border-radius:6px}
    .files{margin-top:12px;display:flex;flex-wrap:wrap;gap:8px}.files>div{width:100%}.file{display:flex;gap:8px;align-items:center;text-align:left;max-width:260px;padding:7px 10px}.file span{min-width:0}.file b{display:block;font-weight:500;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.file small{color:var(--dim)}
    .loading{padding:24px;display:grid;place-items:center}.loading i{width:20px;height:20px;border-radius:50%;border:2px solid var(--line);border-top-color:var(--accent);opacity:0;animation:g .8s linear infinite,ver .2s .3s forwards}@keyframes g{to{transform:rotate(1turn)}}@keyframes ver{to{opacity:1}}
    /* Sigue el ajuste «Efectos de animación» de Windows. Siempre termina a la vista, aunque la página no llegue a cargar del todo. */
    @media (prefers-reduced-motion:no-preference){.entra header,.entra main,.nuevo>:not(.head){animation:entra .22s cubic-bezier(.2,.8,.2,1)}@keyframes entra{from{opacity:0;transform:translateY(6px)}}.file,button{transition:border-color .12s,background .12s}.icon:active,.file:active{transform:scale(.96)}}
    @media print{body{background:#fff;color:#000;padding:0}article{border:0}.meta button,.bar,.icon{display:none}}
    """;

    private const string Script = """
    const post=m=>window.chrome?.webview?.postMessage(m);
    document.addEventListener('click',e=>{
      const b=e.target.closest('[data-do]');if(!b||(!b.matches('button')&&e.target.closest('[data-stop],.sel')))return;
      const r=b.getBoundingClientRect();post({do:b.dataset.do,id:+b.dataset.id||0,n:+b.dataset.n||0,x:r.left,y:r.bottom});
    });
    const key=e=>{if(!e.altKey&&!e.metaKey&&!/^(INPUT|TEXTAREA)$/.test(e.target.tagName))post({do:'key',key:e.key,ctrl:e.ctrlKey,shift:e.shiftKey,repeat:e.repeat})};document.addEventListener('keydown',key);
    document.addEventListener('contextmenu',e=>{const b=e.target.closest('.file');if(b){e.preventDefault();post({do:'fileMenu',id:+b.dataset.id,n:+b.dataset.n,x:e.clientX,y:e.clientY})}});
    for(const f of document.querySelectorAll('iframe')){
      let hecho;
      const ready=()=>{const d=f.contentDocument;if(!d?.body)return;contraste(d);if(hecho===d)return;hecho=d;
        const fit=()=>{f.style.height=Math.min(60000,Math.ceil(d.body.getBoundingClientRect().height)+(d.documentElement.scrollWidth>d.documentElement.clientWidth?18:0))+'px'};
        fit();new ResizeObserver(fit).observe(d.body);
        const go=e=>{const a=e.target.closest?.('a[href],area[href]');if(!a)return;e.preventDefault();if(e.type==='click'||e.button===1)post({do:'open',url:a.href})};
        d.addEventListener('click',go);d.addEventListener('auxclick',go);d.addEventListener('dragstart',e=>e.preventDefault());
        d.addEventListener('keydown',key);
      };
      f.addEventListener('load',ready);
      // En cuanto está el texto, sin esperar a las imágenes: si no, se vería un instante con los colores sin corregir.
      const pronto=()=>{const d=f.contentDocument;if(d?.URL==='about:srcdoc'&&d.readyState!=='loading')ready();else if(!hecho)requestAnimationFrame(pronto)};pronto();
    }
    """;

    /// <summary>Lo que la página envía a la app.</summary>
    public sealed record PageMessage(string Do, long Id = 0, int N = 0, double X = 0, double Y = 0, string? Url = null, string? Key = null, bool Ctrl = false, bool Shift = false, bool Repeat = false);
    public static PageMessage? ParseMessage(string json) { try { return JsonSerializer.Deserialize<PageMessage>(json, Json.Options); } catch (JsonException) { return null; } }

    public enum LinkKind { Refused, Web, Suspicious, Mail }
    /// <summary>Decide qué hacer con un enlace. Los dominios con caracteres de otros alfabetos son un truco habitual de suplantación.</summary>
    public static LinkKind Classify(string url)
    {
        if (url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return LinkKind.Mail;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return LinkKind.Refused;
        return u.IdnHost.Contains("xn--", StringComparison.Ordinal) || u.UserInfo.Length > 0 ? LinkKind.Suspicious : LinkKind.Web;
    }
}
