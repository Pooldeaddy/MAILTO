using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mailto.Core;

public enum AuthMethod { Password, OauthGoogle, OauthMicrosoft }
public enum ConnectionSecurity { Tls, StartTLS, None }
public enum FolderRole { Inbox, Drafts, Sent, Archive, Junk, Trash, All, Flagged, Other }
public enum DraftKind { New, Reply, ReplyAll, Forward, Edit }
public enum OutboxState { Queued, Sending, Failed }

[Flags] public enum MessageFlags { None = 0, Seen = 1, Answered = 2, Flagged = 4, Draft = 8, Forwarded = 16 }

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };
    public static string Write<T>(T v) => JsonSerializer.Serialize(v, Options);
    public static T? Read<T>(string s) { try { return JsonSerializer.Deserialize<T>(s, Options); } catch (JsonException) { return default; } }
    public static T Clone<T>(T v) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(v, Options), Options)!;
}

public sealed record ServerConfig
{
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public ConnectionSecurity Security { get; set; }
    /// <summary>Si está vacío se usa la dirección de correo.</summary>
    public string? Username { get; set; }
}

public sealed record Account
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Label { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Email { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
    public string ProviderId { get; set; } = "other";
    public AuthMethod Auth { get; set; }
    public ServerConfig Imap { get; set; } = new();
    public ServerConfig Smtp { get; set; } = new();
    /// <summary>Gmail y Microsoft guardan solos la copia en Enviados.</summary>
    public bool AppendSent { get; set; } = true;
    /// <summary>Solo para trasladar las firmas de las primeras versiones; ahora están en <see cref="SignatureBook"/>.</summary>
    public string Signature { get; set; } = "";
    public bool SignatureOnReplies { get; set; } = true;
    public string ColorHex { get; set; } = "#0A84FF";
    public int InitialSyncCount { get; set; } = 500;
    public int CheckIntervalMinutes { get; set; } = 5;
    public bool IsEnabled { get; set; } = true;
    public bool NotificationsEnabled { get; set; } = true;
    /// <summary>Solo para servidores corporativos con certificado propio; se activa a mano.</summary>
    public bool AllowInvalidCertificate { get; set; }

    [JsonIgnore] public string ImapUser => string.IsNullOrEmpty(Imap.Username) ? Email : Imap.Username;
    [JsonIgnore] public string SmtpUser => string.IsNullOrEmpty(Smtp.Username) ? Email : Smtp.Username;
    [JsonIgnore] public IEnumerable<string> AllAddresses => Aliases.Prepend(Email);
}

public sealed record Folder(long Id, string AccountId, string Path, string Name, string Delimiter, FolderRole Role, bool Selectable,
    uint UidValidity, ulong HighestModSeq, int ServerCount, int Unread, int Total)
{
    public string? ParentPath => Delimiter.Length > 0 && Path.LastIndexOf(Delimiter, StringComparison.Ordinal) is > 0 and var i ? Path[..i] : null;
}

public sealed record RemoteFolder(string Path, string Name, string Delimiter, FolderRole Role, bool Selectable);

public sealed record MailAddress(string Name, string Email)
{
    public MailAddress(string email) : this("", email) { }
    [JsonConstructor] public MailAddress() : this("", "") { }
    public string Name { get; init; } = Name;
    public string Email { get; init; } = Email;
    [JsonIgnore] public string Display => Name.Length == 0 ? Email : Name;
    [JsonIgnore] public string Full => Name.Length == 0 ? Email : $"{Name} <{Email}>";
}

public sealed record MessageSummary
{
    public long Id { get; init; }
    public long FolderId { get; init; }
    public string AccountId { get; init; } = "";
    public uint Uid { get; init; }
    public string MessageId { get; init; } = "";
    public long ThreadId { get; init; }
    public string Subject { get; init; } = "";
    public MailAddress From { get; init; } = new("");
    public IReadOnlyList<MailAddress> To { get; init; } = [];
    public IReadOnlyList<MailAddress> Cc { get; init; } = [];
    public DateTimeOffset Date { get; init; }
    public long Size { get; init; }
    public MessageFlags Flags { get; init; }
    public bool HasAttachments { get; init; }
    public string Snippet { get; init; } = "";
    public bool IsPinned { get; init; }
    public DateTimeOffset? SnoozedUntil { get; init; }
    public string ListUnsubscribe { get; init; } = "";
    public bool HasBody { get; init; }
    public int ThreadCount { get; init; } = 1;
    public int ThreadUnread { get; init; }

    public bool IsUnread => !Flags.HasFlag(MessageFlags.Seen);
    public bool IsFlagged => Flags.HasFlag(MessageFlags.Flagged);
}

/// <summary>Cabeceras recién descargadas del servidor, antes de guardarse.</summary>
public sealed record FetchedMessage
{
    public uint Uid { get; init; }
    public MessageFlags Flags { get; init; }
    public DateTimeOffset Date { get; init; }
    public long Size { get; init; }
    public string Subject { get; init; } = "";
    public MailAddress From { get; init; } = new("");
    public List<MailAddress> To { get; init; } = [];
    public List<MailAddress> Cc { get; init; } = [];
    public string MessageId { get; init; } = "";
    public List<string> References { get; init; } = [];
    public string ListUnsubscribe { get; init; } = "";
    public bool HasAttachments { get; init; }

    /// <param name="received">Cuándo llegó al buzón, si se sabe.</param>
    internal static FetchedMessage Of(ParsedMessage p, uint uid, MessageFlags flags, DateTimeOffset? received, long size)
    {
        static List<MailAddress> List(MimeKit.InternetAddressList l) => [.. l.Mailboxes.Select(a => new MailAddress(a.Name ?? "", a.Address))];
        var m = p.Message;
        var date = m.Headers.Contains(MimeKit.HeaderId.Date) && m.Date.Year >= 1971 ? m.Date : received ?? DateTimeOffset.UtcNow;
        if (received is { } r && date > r.AddDays(1)) date = r;
        return new()
        {
            Uid = uid, Flags = flags, Date = date, Size = size, Subject = m.Subject ?? "", From = List(m.From).FirstOrDefault() ?? new(""), To = List(m.To), Cc = List(m.Cc),
            MessageId = m.MessageId ?? "", References = [.. m.References, .. string.IsNullOrEmpty(m.InReplyTo) ? Array.Empty<string>() : [m.InReplyTo]],
            ListUnsubscribe = m.Headers["List-Unsubscribe"] ?? "", HasAttachments = p.VisibleAttachments.Any(),
        };
    }
}

public sealed record DraftAttachment
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Filename { get; set; } = "";
    public string MimeType { get; set; } = "application/octet-stream";
    public byte[] Data { get; set; } = [];
}

public sealed record Draft
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public DraftKind Kind { get; set; }
    public string AccountId { get; set; } = "";
    public string FromAddress { get; set; } = "";
    public List<MailAddress> To { get; set; } = [];
    public List<MailAddress> Cc { get; set; } = [];
    public List<MailAddress> Bcc { get; set; } = [];
    public string Subject { get; set; } = "";
    /// <summary>Lo que escribe el usuario.</summary>
    public string BodyHtml { get; set; } = "";
    /// <summary>Original citado; se conserva intacto y aparte para no estropear su formato.</summary>
    public string QuotedHtml { get; set; } = "";
    public bool IncludeQuote { get; set; } = true;
    /// <summary>La firma elegida; su contenido ya está dentro de <see cref="BodyHtml"/>.</summary>
    public string? SignatureId { get; set; }
    public List<DraftAttachment> Attachments { get; set; } = [];
    public string? InReplyTo { get; set; }
    public List<string> References { get; set; } = [];
    public long? OriginalMessageRow { get; set; }
    /// <summary>Borrador del servidor al que sustituye.</summary>
    public long? ServerDraftRow { get; set; }
    public bool HighPriority { get; set; }
    public bool RequestReceipt { get; set; }

    [JsonIgnore] public IEnumerable<MailAddress> AllRecipients => To.Concat(Cc).Concat(Bcc);
}

public sealed record OutboxItem(string Id, Draft Draft, DateTimeOffset SendAt, OutboxState State, string? Error);
public sealed record Contact(string Email, string Name, int Uses)
{
    public MailAddress Address => new(Name, Email);
}

public enum MailErrorKind { Connection, Authentication, Server, OAuth, OAuthNotConfigured, InvalidRecipient, NotFound, Storage }

public sealed class MailException(MailErrorKind kind, string detail, Exception? inner = null) : Exception(Describe(kind, detail), inner)
{
    public MailErrorKind Kind { get; } = kind;
    public string Detail { get; } = detail;

    private static string Describe(MailErrorKind k, string d) => k switch
    {
        MailErrorKind.Connection => $"No se pudo conectar: {d}",
        MailErrorKind.Authentication => $"El servidor rechazó el inicio de sesión: {d}",
        MailErrorKind.Server => $"El servidor respondió con un error: {d}",
        MailErrorKind.OAuth => $"No se pudo completar el inicio de sesión: {d}",
        MailErrorKind.OAuthNotConfigured => $"Falta el identificador OAuth de {d}. Añádelo en Configuración › Avanzado.",
        MailErrorKind.Storage => $"Error de almacenamiento: {d}",
        MailErrorKind.InvalidRecipient => $"Destinatario no aceptado: {d}",
        _ => $"No encontrado: {d}",
    };

    /// <summary>Traduce las excepciones de MailKit y de red. Las cancelaciones pasan tal cual.</summary>
    public static Exception From(Exception e) => e switch
    {
        MailException or OperationCanceledException => e,
        MailKit.Security.AuthenticationException a => new MailException(MailErrorKind.Authentication, a.Message, e),
        MailKit.Security.SslHandshakeException => new MailException(MailErrorKind.Connection, "el certificado del servidor no es de confianza o no admite conexiones seguras", e),
        MailKit.CommandException c => new MailException(MailErrorKind.Server, c.Message, e),
        MailKit.FolderNotFoundException or MailKit.MessageNotFoundException => new MailException(MailErrorKind.NotFound, e.Message, e),
        _ => new MailException(MailErrorKind.Connection, e.Message, e),
    };
}
