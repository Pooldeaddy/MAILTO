namespace Mailto.Core.Presentation;

public sealed record SidebarNode(SidebarItem? Item, string Title, FolderRole Role, int Count, List<SidebarNode> Children)
{
    /// <summary>Encabezado de cuenta, con su color y su estado.</summary>
    public string? AccountId { get; init; }
    public Folder? Folder { get; init; }
    public SmartMailbox? Smart { get; init; }
    /// <summary>La misma carpeta puede salir en varios sitios: su cuenta (vacío), un grupo desplegado o los favoritos.</summary>
    public string Place { get; init; } = "";
    /// <summary>Grupo que recuerda si está desplegado.</summary>
    public string? Group { get; init; }
    public string? ColorHex { get; init; }
    /// <summary>Fila que ejecuta algo en lugar de llevar a una carpeta.</summary>
    public string? Command { get; init; }
}

public static class Sidebar
{
    public const string Favorites = "favoritos", NewLocal = "local-nueva", ImportLocal = "local-importar", ManageLocal = "local-gestionar";

    public static List<SidebarNode> Build(AppModel m)
    {
        var o = new List<SidebarNode>();
        SidebarNode Row(SidebarItem i, string t, int n = 0, FolderRole r = FolderRole.Other) => new(i, t, r, n, []);
        SidebarNode Unified(FolderRole r, string? t = null) => Row(new SidebarItem.Unified(r), t ?? r.Title(),
            r == FolderRole.Drafts ? m.Folders.Where(f => f.Role == r).Sum(f => f.Total) : r == FolderRole.Sent ? 0 : m.Folders.Where(f => f.Role == r).Sum(f => f.Unread), r);
        // Con varias cuentas, se despliega para ver la carpeta de cada una.
        SidebarNode Grouped(FolderRole r, string? t = null) => m.Accounts.Count < 2 ? Unified(r, t) : Unified(r, t) with
        {
            Group = r.ToString(),
            Children = [.. from a in m.Accounts from f in m.Folders.Where(f => f.AccountId == a.Id && f.Role == r).Take(1) select FolderRow(f, a.Label) with { Place = r.ToString(), ColorHex = a.ColorHex }],
        };
        var favorites = m.FavoriteFolders.Select(f => FolderRow(f, AppModel.DisplayName(f) + (m.Accounts.Count > 1 || f.IsLocal() ? " · " + m.OwnerName(f.AccountId) : "")) with { Place = Favorites, ColorHex = m.Account(f.AccountId)?.ColorHex }).ToList();
        if (m.Prefs.ShowUnified)
        {
            var top = new List<SidebarNode> { Grouped(FolderRole.Inbox, m.Accounts.Count > 1 ? "Todas las bandejas" : null), Row(new SidebarItem.Flagged(), "Destacados", 0, FolderRole.Flagged) };
            if (m.SnoozedCount > 0 || m.Selected is SidebarItem.Snoozed) top.Add(Row(new SidebarItem.Snoozed(), "Pospuestos", m.SnoozedCount));
            top.Add(Unified(FolderRole.Drafts));
            top.Add(Grouped(FolderRole.Sent));
            if (m.Outbox.Count > 0 || m.Selected is SidebarItem.Outbox) top.Add(Row(new SidebarItem.Outbox(), "Bandeja de salida", m.Outbox.Count));
            top.Add(Row(new SidebarItem.Everything(), "Todo el correo", 0, FolderRole.All));
            top.AddRange(favorites);
            o.Add(new(null, "Favoritos", FolderRole.Other, 0, top));
        }
        else if (favorites.Count > 0) o.Add(new(null, "Favoritos", FolderRole.Other, 0, favorites));
        if (!m.Prefs.ShowUnified && m.Outbox.Count > 0) o.Add(new(null, "Pendiente", FolderRole.Other, 0, [Row(new SidebarItem.Outbox(), "Bandeja de salida", m.Outbox.Count)]));
        if (m.SmartMailboxes.Count > 0)
            o.Add(new(null, "Inteligentes", FolderRole.Other, 0, [.. m.SmartMailboxes.Select(s => Row(new SidebarItem.Smart(s.Id), s.Name, m.SmartCounts.GetValueOrDefault(s.Id)) with { Smart = s })]));
        foreach (var a in m.Accounts)
            o.Add(new(null, a.Label, FolderRole.Other, 0, Tree(m, [.. m.Folders.Where(f => f.AccountId == a.Id && !m.Prefs.HiddenFolders.Contains(HiddenKey(f)))])) { AccountId = a.Id });
        // La papelera local solo aparece si tiene algo, y al final.
        var local = Tree(m, [.. m.LocalFolders]);
        foreach (var f in m.Folders.Where(f => f.IsLocal() && f.Role == FolderRole.Trash && (f.Total > 0 || m.Selected == new SidebarItem.InFolder(f.Id)))) local.Add(FolderRow(f, "Papelera local"));
        SidebarNode Do(string command, string title) => new(null, title, FolderRole.Other, 0, []) { Command = command };
        if (m.Accounts.Count > 0 || local.Count > 0)
            o.Add(new(null, AppModel.LocalName, FolderRole.Other, 0, m.LocalFolders.Count > 0 ? [.. local, Do(ManageLocal, "Gestionar…")] : [.. local, Do(NewLocal, "Crear una carpeta…"), Do(ImportLocal, "Importar correo…")]) { AccountId = LocalStore.AccountId });
        return o;
    }

    public static string HiddenKey(Folder f) => FolderKey.Of(f);

    private static SidebarNode FolderRow(Folder f, string title) =>
        new(new SidebarItem.InFolder(f.Id), title, f.Role, f.Role == FolderRole.Drafts ? f.Total : f.Role is FolderRole.Sent or FolderRole.Trash ? 0 : f.Unread, []) { Folder = f };

    private static List<SidebarNode> Tree(AppModel m, List<Folder> folders)
    {
        var paths = folders.Select(f => f.Path).ToHashSet();
        var byParent = folders.ToLookup(f => f.ParentPath is { } p && paths.Contains(p) ? p : "");
        List<SidebarNode> Level(string parent) => byParent[parent]
            .OrderBy(f => f.Role == FolderRole.Other ? 1 : 0).ThenBy(f => f.Role).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(f => FolderRow(f, AppModel.DisplayName(f)) with { Item = f.Selectable ? new SidebarItem.InFolder(f.Id) : null, Children = Level(f.Path) })
            .Where(n => n.Item is not null || n.Children.Count > 0).ToList();
        return Level("");
    }

    /// <summary>Carpetas destino para mover: las de la cuenta (o las locales), con la ruta completa para distinguir subcarpetas.</summary>
    public static List<(Folder Folder, string Title)> MoveTargets(AppModel m, string owner)
    {
        return m.Folders.Where(f => f.AccountId == owner && f.Selectable && f.Role is not (FolderRole.All or FolderRole.Flagged or FolderRole.Drafts) && !(f.IsLocal() && f.Role == FolderRole.Trash))
            .OrderBy(f => f.Role == FolderRole.Other ? 1 : 0).ThenBy(f => f.Role).ThenBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase)
            .Select(f => (f, f.Role == FolderRole.Other && f.Delimiter.Length > 0 ? f.Path.Replace(f.Delimiter, " › ") : AppModel.DisplayName(f))).ToList();
    }
}
