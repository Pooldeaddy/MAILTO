using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mailto.Core.Presentation;

public enum ReadingLayout { Right, Bottom, Hidden }
public enum ListStyleKind { Rows, Table }
public enum Density { Compact, Normal, Roomy }
public enum AppTheme { System, Light, Dark }
public enum GroupBy { None, Date, Sender, Account }
public enum MarkReadMode { Immediately, Delayed, Manual }
public enum RemoteImages { Ask, Always }
public enum BadgeMode { Inbox, None }
public enum MessageAction { None, Archive, Delete, ToggleRead, Flag, Pin, Snooze, Junk }
public enum ListColumn { Flag, Sender, Subject, Attachment, Date, Size, Account }

public static class PresentationTitles
{
    public static string Title(this ReadingLayout v) => v switch { ReadingLayout.Right => "A la derecha", ReadingLayout.Bottom => "Debajo", _ => "Oculto" };
    public static string Title(this ListStyleKind v) => v == ListStyleKind.Rows ? "Tarjetas" : "Columnas";
    public static string Title(this Density v) => v switch { Density.Compact => "Compacta", Density.Normal => "Normal", _ => "Amplia" };
    public static string Title(this AppTheme v) => v switch { AppTheme.System => "Sistema", AppTheme.Light => "Claro", _ => "Oscuro" };
    public static string Title(this GroupBy v) => v switch { GroupBy.None => "Sin agrupar", GroupBy.Date => "Por fecha", GroupBy.Sender => "Por remitente", _ => "Por cuenta" };
    public static string Title(this MarkReadMode v) => v switch { MarkReadMode.Immediately => "Al abrirlo", MarkReadMode.Delayed => "Tras unos segundos", _ => "Solo a mano" };
    public static string Title(this RemoteImages v) => v == RemoteImages.Ask ? "Bloquear y preguntar" : "Cargar siempre";
    public static string Title(this BadgeMode v) => v == BadgeMode.Inbox ? "No leídos en bandejas" : "Ninguno";
    public static string Title(this MessageAction v) => v switch
    {
        MessageAction.None => "Ninguna", MessageAction.Archive => "Archivar", MessageAction.Delete => "Eliminar", MessageAction.ToggleRead => "Leído / no leído",
        MessageAction.Flag => "Destacar", MessageAction.Pin => "Fijar", MessageAction.Snooze => "Posponer a mañana", _ => "Correo no deseado",
    };
    public static string Title(this ListColumn v) => v switch
    {
        ListColumn.Flag => "Destacado", ListColumn.Sender => "Remitente", ListColumn.Subject => "Asunto", ListColumn.Attachment => "Adjuntos", ListColumn.Date => "Fecha", ListColumn.Size => "Tamaño", _ => "Cuenta",
    };
    public static SortKey Key(this ListColumn v) => v switch
    {
        ListColumn.Flag => SortKey.Flagged, ListColumn.Sender => SortKey.Sender, ListColumn.Subject => SortKey.Subject, ListColumn.Attachment => SortKey.Attachments, ListColumn.Date => SortKey.Date, ListColumn.Size => SortKey.Size, _ => SortKey.Account,
    };
    public static string Title(this FolderRole r) => r switch
    {
        FolderRole.Inbox => "Bandeja de entrada", FolderRole.Drafts => "Borradores", FolderRole.Sent => "Enviados", FolderRole.Archive => "Archivo", FolderRole.Junk => "No deseado",
        FolderRole.Trash => "Papelera", FolderRole.All => "Todos", FolderRole.Flagged => "Destacados", _ => "Carpeta",
    };
}

public sealed record SortSettings
{
    public SortKey Key { get; set; } = SortKey.Date;
    public bool Ascending { get; set; }
    public GroupBy Group { get; set; } = GroupBy.Date;
    public bool Threaded { get; set; } = true;
    public bool UnreadFirst { get; set; }
}

public sealed record Template
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "Plantilla";
    public string Subject { get; set; } = "";
    public string Html { get; set; } = "";
}

public sealed class Preferences
{
    /// <summary>La presentación del primer arranque ya se ha visto.</summary>
    public bool WelcomeSeen { get; set; }
    public AppTheme Theme { get; set; } = AppTheme.System;
    public string AccentHex { get; set; } = "";

    // Bandeja
    public ReadingLayout Layout { get; set; } = ReadingLayout.Right;
    public ListStyleKind ListStyle { get; set; } = ListStyleKind.Rows;
    public Density Density { get; set; } = Density.Normal;
    public int PreviewLines { get; set; } = 2;
    public bool ShowAvatars { get; set; } = true;
    public bool ShowAccountColor { get; set; } = true;
    public bool ShowSize { get; set; }
    public bool SubjectFirst { get; set; }
    public bool FullDates { get; set; }
    public double ListFontSize { get; set; } = 14;
    public bool ShowFilterBar { get; set; } = true;
    public List<QuickFilter> Filters { get; set; } = [QuickFilter.Unread, QuickFilter.Flagged, QuickFilter.Attachments, QuickFilter.People, QuickFilter.Newsletters];
    public List<ListColumn> Columns { get; set; } = [ListColumn.Flag, ListColumn.Sender, ListColumn.Subject, ListColumn.Attachment, ListColumn.Date, ListColumn.Size];
    public SortSettings Sort { get; set; } = new();
    public bool RememberPerFolder { get; set; } = true;
    public Dictionary<string, SortSettings> FolderSort { get; set; } = [];
    public MessageAction SwipeRight { get; set; } = MessageAction.ToggleRead;
    public MessageAction SwipeLeft { get; set; } = MessageAction.Archive;
    public List<MessageAction> HoverActions { get; set; } = [MessageAction.Flag, MessageAction.Archive, MessageAction.Delete];
    public bool ShowUnified { get; set; } = true;
    public HashSet<string> HiddenFolders { get; set; } = [];
    /// <summary>Carpetas favoritas, en el orden en que se muestran (<see cref="FolderKey"/>).</summary>
    public List<string> Favorites { get; set; } = [];
    /// <summary>Grupos desplegados de la primera sección: «Inbox», «Sent».</summary>
    public HashSet<string> ExpandedGroups { get; set; } = [];
    public List<MoveEntry> Moves { get; set; } = [];
    public const string SystemSound = "", NoSound = "none";
    /// <summary>Sonido general de los avisos.</summary>
    public string Sound { get; set; } = SystemSound;
    /// <summary>Sonido propio de un buzón; si no figura, el general.</summary>
    public Dictionary<string, string> AccountSounds { get; set; } = [];
    public string GeneralSound => NotificationSound ? Sound : NoSound;
    public void SetGeneralSound(string id) { NotificationSound = id != NoSound; if (NotificationSound) Sound = id; }
    public string SoundFor(string accountId) => AccountSounds.GetValueOrDefault(accountId) ?? GeneralSound;
    /// <summary>Un sonido que se quita deja a quien lo usaba con el general o el del sistema.</summary>
    public void ForgetSound(string id)
    {
        foreach (var k in AccountSounds.Where(x => x.Value == id).Select(x => x.Key).ToList()) AccountSounds.Remove(k);
        if (Sound == id) Sound = SystemSound;
    }
    /// <summary>No recordar al salir que hay envíos programados.</summary>
    public bool QuietExit { get; set; }
    /// <summary>Ya se ha explicado qué supone mover correo a una carpeta local.</summary>
    public bool LocalExplained { get; set; }
    /// <summary>Teclas sueltas en la ventana principal; en <c>Keys</c>, solo las que el usuario ha cambiado.</summary>
    public bool SingleKeys { get; set; } = true;
    public Dictionary<string, string> Keys { get; set; } = [];
    public double ListWidth { get; set; } = 400;
    public double ListHeight { get; set; } = 340;

    // Lectura
    public MarkReadMode MarkRead { get; set; } = MarkReadMode.Delayed;
    public double MarkReadDelay { get; set; } = 2;
    public RemoteImages RemoteImages { get; set; } = RemoteImages.Ask;
    public HashSet<string> TrustedSenders { get; set; } = [];
    public double ReaderFontSize { get; set; } = 15;
    public bool DarkMessages { get; set; } = true;
    public bool SelectNextAfterAction { get; set; } = true;

    // Redacción
    public int UndoSendSeconds { get; set; } = 10;
    public double ComposeFontSize { get; set; } = 15;
    public string DefaultAccountId { get; set; } = "";
    public List<Template> Templates { get; set; } = [];
    public bool WarnMissingAttachment { get; set; } = true;

    // Avisos
    public bool Notifications { get; set; } = true;
    public bool NotificationSound { get; set; } = true;
    public BadgeMode Badge { get; set; } = BadgeMode.Inbox;

    /// <summary>
    /// Lee propiedad a propiedad: una opción desconocida o dañada vuelve a su valor inicial sin arrastrar a las demás.
    /// </summary>
    public static Preferences Load(string path)
    {
        var p = new Preferences();
        JsonObject? saved;
        try { saved = JsonNode.Parse(File.ReadAllText(path)) as JsonObject; } catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return p; }
        if (saved is null) return p;
        foreach (var prop in typeof(Preferences).GetProperties().Where(x => x.CanWrite))
            if (saved[JsonNamingPolicy.CamelCase.ConvertName(prop.Name)] is { } node)
                try { if (node.Deserialize(prop.PropertyType, Json.Options) is { } v) prop.SetValue(p, v); } catch (JsonException) { }
        return p;
    }

    public void Save(string path)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Json.Write(this));
        File.Move(tmp, path, overwrite: true);
    }
}
