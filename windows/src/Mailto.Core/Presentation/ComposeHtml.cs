using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mailto.Core.Presentation;

/// <summary>Página del editor y conversión entre lo que muestra y lo que se envía.</summary>
public static partial class ComposeHtml
{
    public static bool IsInline(Draft d, DraftAttachment a) => d.BodyHtml.Contains("cid:" + a.Id, StringComparison.Ordinal) || d.QuotedHtml.Contains("cid:" + a.Id, StringComparison.Ordinal);

    [GeneratedRegex(@"data:(image/(?:png|jpeg|gif|webp));base64,([A-Za-z0-9+/=]+)")] private static partial Regex DataImage();
    [GeneratedRegex(@"<script\b[\s\S]*?</script\s*>|\son\w+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase)] private static partial Regex Active();

    /// <summary>Página editable. El guion solo corre con su nonce: nada de lo que se pegue o venga en un borrador puede ejecutarse.</summary>
    /// <param name="webImages">Deja cargar imágenes de internet: solo cuando las trae una firma del usuario.</param>
    public static string Page(Draft d, double fontSize, PageTheme theme, bool webImages = false)
    {
        var nonce = ReaderHtml.Nonce();
        var body = d.BodyHtml;
        foreach (var a in d.Attachments.Where(a => a.MimeType.StartsWith("image/", StringComparison.Ordinal)))
            body = body.Replace("cid:" + a.Id, $"data:{a.MimeType};base64,{Convert.ToBase64String(a.Data)}");
        var quote = "";
        if (d.QuotedHtml.Length > 0)
        {
            var doc = ReaderHtml.Document(d.QuotedHtml, d.Attachments.Select(a => (a.Id, a.MimeType, a.Data)), false, 13, theme.Dark);
            quote = $"<details id='quote'><summary>{(d.Kind == DraftKind.Forward ? "Mensaje reenviado" : "Mensaje original")}</summary><iframe sandbox='allow-same-origin' srcdoc='{HtmlText.Escape(doc).Replace("'", "&#39;")}'></iframe></details>";
        }
        return $$"""
        <!DOCTYPE html><html lang="es"><head><meta charset="utf-8"><title>Mensaje</title>
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-{{nonce}}'; style-src 'unsafe-inline'; img-src data:{{(webImages ? " https:" : "")}}; font-src data:; frame-src 'none'; form-action 'none'; base-uri 'none'">
        <style>:root{ {{theme.Css}};color-scheme:{{(theme.Dark ? "dark" : "light")}}}html,body{height:100%}body{margin:0;background:var(--bg);color:var(--text);font:{{fontSize.ToString(System.Globalization.CultureInfo.InvariantCulture)}}px "Segoe UI",system-ui,sans-serif;display:flex;flex-direction:column}
        #editor{flex:1 0 auto;min-height:140px;padding:14px 18px;outline:0;line-height:1.5;overflow-wrap:anywhere}#editor img{max-width:100%}#editor p{margin:0 0 .6em}
        #mailto-firma{cursor:default;user-select:all}#mailto-firma.papel{background:#fff;color:#1d1d1f;color-scheme:light;border-radius:6px;padding:10px;width:fit-content}
        details{border-top:1px solid var(--line);color:var(--dim);font-size:13px}summary{padding:8px 18px;cursor:pointer}iframe{width:100%;border:0;height:220px;display:block;padding:0 18px;box-sizing:border-box}</style></head>
        <body><div id="editor" contenteditable="true" spellcheck="true" role="textbox" aria-multiline="true" aria-label="Cuerpo del mensaje">{{Active().Replace(body, " ")}}</div>{{quote}}
        <script nonce="{{nonce}}">{{ReaderHtml.Contrast}}{{Script}}</script></body></html>
        """;
    }

    private const string Script = """
    const ed=document.getElementById('editor'),post=m=>window.chrome?.webview?.postMessage(m);
    document.execCommand('defaultParagraphSeparator',false,'div');document.execCommand('styleWithCSS',false,false);
    const state=()=>{const q=c=>{try{return document.queryCommandState(c)}catch{return false}};post({do:'state',bold:q('bold'),italic:q('italic'),underline:q('underline'),strike:q('strikeThrough'),ul:q('insertUnorderedList'),ol:q('insertOrderedList')})};
    let range=null;
    const inside=()=>{const s=getSelection();return s.rangeCount&&ed.contains(s.anchorNode)};
    const keep=()=>{if(inside()){range=getSelection().getRangeAt(0).cloneRange();state()}};
    document.addEventListener('selectionchange',keep);
    // Al pulsar un botón de la app el foco sale de la página: se recupera el punto donde se estaba escribiendo.
    const restore=()=>{const r=range,had=inside();ed.focus();if(r&&!had){const s=getSelection();s.removeAllRanges();s.addRange(r)}};
    // Chromium lleva el cursor al principio de la línea al crear o quitar una lista; se devuelve a su sitio.
    const offset=()=>{const s=getSelection();if(!s.isCollapsed||!inside())return -1;const r=document.createRange();r.setStart(ed,0);r.setEnd(s.anchorNode,s.anchorOffset);return r.toString().length};
    const caret=n=>{const w=document.createTreeWalker(ed,NodeFilter.SHOW_TEXT);for(let t;t=w.nextNode();n-=t.length)if(n<=t.length){getSelection().collapse(t,n);return}};
    const done=()=>{keep();post({do:'changed'})};
    ed.addEventListener('input',()=>post({do:'changed'}));
    // La firma es un bloque entero: se cambia o se borra de una vez, y con colores propios se ve sobre blanco, como al recibirla.
    const firma=()=>document.getElementById('mailto-firma');
    const seal=()=>{const f=firma();if(f){f.contentEditable='false';f.classList.toggle('papel',/color/i.test(f.innerHTML)&&getComputedStyle(document.documentElement).colorScheme==='dark')}};
    const plain=n=>{const c=n.cloneNode(true),f=c.querySelector('#mailto-firma');if(f){f.removeAttribute('contenteditable');f.removeAttribute('class')}return c.innerHTML};
    seal();
    window.mailto={
      signature(h){let f=firma();if(!h){f?.remove()}else{if(!f){f=document.createElement('div');f.id='mailto-firma';if(!ed.lastElementChild||ed.lastElementChild.textContent.trim())ed.insertAdjacentHTML('beforeend','<div><br></div>');ed.append(f)}f.innerHTML=h;seal()}post({do:'changed'})},
      freeSignature(){const f=firma();if(f){f.removeAttribute('id');f.removeAttribute('contenteditable');f.removeAttribute('class');post({do:'changed'})}},
      focusStart(){ed.focus();const s=getSelection(),r=document.createRange();r.setStart(ed,0);r.collapse(true);s.removeAllRanges();s.addRange(r)},
      run(c,v){restore();const n=/List$/.test(c)?offset():-1;document.execCommand(c,false,v??null);if(n>0)caret(n);done()},
      link(u){restore();if(getSelection().isCollapsed)document.execCommand('insertHTML',false,Object.assign(document.createElement('a'),{href:u,textContent:u}).outerHTML);else document.execCommand('createLink',false,u);done()},
      insert(h){restore();document.execCommand('insertHTML',false,clean(h));done()},
      html(){return plain(ed)}
    };
    const cita=document.querySelector('#quote iframe'),verCita=()=>{if(cita?.contentDocument)contraste(cita.contentDocument)};
    cita?.addEventListener('load',verCita);document.getElementById('quote')?.addEventListener('toggle',verCita);
    // Al pegar se conserva la estructura (listas, enlaces, tablas, negritas) y se descarta el resto.
    const ok={A:['href'],B:[],STRONG:[],I:[],EM:[],U:[],S:[],BR:[],P:[],DIV:[],UL:[],OL:[],LI:[],BLOCKQUOTE:[],H1:[],H2:[],H3:[],PRE:[],CODE:[],TABLE:[],TBODY:[],THEAD:[],TR:[],TD:['colspan','rowspan'],TH:['colspan','rowspan'],IMG:['src','alt','width','height'],SPAN:[],FONT:['color','size']};
    function clean(h){const d=new DOMParser().parseFromString(h,'text/html');
      for(const e of [...d.body.querySelectorAll('*')].reverse()){const a=ok[e.tagName];
        if(!a){if(/^(SCRIPT|STYLE|META|LINK|TITLE|IFRAME|OBJECT|SVG|TEMPLATE)$/i.test(e.tagName))e.remove();else e.replaceWith(...e.childNodes);continue}
        for(const t of [...e.attributes])if(!a.includes(t.name))e.removeAttribute(t.name);
        if(e.tagName==='A'&&!/^(https?|mailto):/i.test(e.getAttribute('href')||''))e.replaceWith(...e.childNodes);
        if(e.tagName==='IMG'&&!/^data:image\/(png|jpeg|gif|webp);/i.test(e.getAttribute('src')||''))e.remove()}
      return d.body.innerHTML}
    const image=f=>{const r=new FileReader();r.onload=()=>{restore();document.execCommand('insertHTML',false,`<img src="${r.result}">`);post({do:'changed'})};r.readAsDataURL(f)};
    ed.addEventListener('paste',e=>{const c=e.clipboardData,img=[...c.files].find(f=>/^image\/(png|jpeg|gif|webp)$/.test(f.type)),h=c.getData('text/html');
      if(h){e.preventDefault();document.execCommand('insertHTML',false,clean(h))}else if(img){e.preventDefault();image(img)}});
    ed.addEventListener('drop',e=>{const c=e.dataTransfer,h=c.getData('text/html');if(!c.files.length&&!h)return;e.preventDefault();
      const img=[...c.files].find(f=>/^image\/(png|jpeg|gif|webp)$/.test(f.type));if(img)image(img);else if(h){restore();document.execCommand('insertHTML',false,clean(h));done()}});
    document.addEventListener('dragover',e=>{if([...e.dataTransfer.types].includes('Files'))e.preventDefault()});document.addEventListener('drop',e=>{if(e.dataTransfer.files.length)e.preventDefault()});
    ed.addEventListener('keydown',e=>{if(e.ctrlKey&&e.key==='Enter'){e.preventDefault();post({do:e.shiftKey?'schedule':'send'})}else if(e.ctrlKey&&e.key==='k'){e.preventDefault();post({do:'link'})}else if(e.key==='Escape')post({do:'escape'})});
    ed.addEventListener('click',e=>{if(e.target.closest('a'))e.preventDefault()});
    """;

    public sealed record EditorMessage(string Do, bool Bold = false, bool Italic = false, bool Underline = false, bool Strike = false, bool Ul = false, bool Ol = false);
    public static EditorMessage? ParseMessage(string json) { try { return JsonSerializer.Deserialize<EditorMessage>(json, Json.Options); } catch (JsonException) { return null; } }

    /// <summary>Lleva al borrador lo escrito: las imágenes incrustadas pasan a ser adjuntos con identificador.</summary>
    public static Draft Collect(Draft d, string editorHtml)
    {
        var before = d.BodyHtml;
        var files = d.Attachments.Where(a => !before.Contains("cid:" + a.Id) || d.QuotedHtml.Contains("cid:" + a.Id)).ToList();
        var known = d.Attachments.Where(a => before.Contains("cid:" + a.Id)).ToList();
        var html = DataImage().Replace(Active().Replace(editorHtml, " "), m =>
        {
            byte[] data;
            try { data = Convert.FromBase64String(m.Groups[2].Value); } catch (FormatException) { return ""; }
            // La misma imagen conserva su identificador entre guardados.
            var a = files.Concat(known).FirstOrDefault(x => x.MimeType == m.Groups[1].Value && x.Data.AsSpan().SequenceEqual(data) && !x.Id.Contains(' '))
                ?? new DraftAttachment { Filename = "imagen." + m.Groups[1].Value[6..].Replace("jpeg", "jpg"), MimeType = m.Groups[1].Value, Data = data };
            if (!files.Contains(a)) files.Add(a);
            return "cid:" + a.Id;
        });
        return d with { BodyHtml = html, Attachments = files };
    }
}
