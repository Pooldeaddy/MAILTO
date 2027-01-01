global using Xunit;
namespace Mailto.Core.Tests;

internal static class T
{
    public static string Dir() => Directory.CreateTempSubdirectory("mailto-").FullName;
    public static byte[] Raw(string s) => System.Text.Encoding.UTF8.GetBytes(s.ReplaceLineEndings("\r\n"));
    public static Account Account(string id = "a") => new() { Id = id, Label = "Prueba", DisplayName = "Yo", Email = "yo@ejemplo.es" };
    public static FetchedMessage Msg(uint uid, string subject, string from = "ana@ejemplo.es", string name = "Ana", double daysAgo = 0, string? id = null,
        string[]? refs = null, MessageFlags flags = 0, long size = 1000, string unsub = "", bool attach = false) => new()
    {
        Uid = uid, Subject = subject, From = new(name, from), Date = DateTimeOffset.UtcNow.AddDays(-daysAgo).AddSeconds(-uid), MessageId = id ?? $"m{uid}@x",
        References = [.. refs ?? []], Flags = flags, Size = size, ListUnsubscribe = unsub, HasAttachments = attach, To = [new("yo@ejemplo.es")],
    };
    public static (MailStore, Folder Inbox, Folder Trash) Store()
    {
        var s = new MailStore(Dir());
        s.Save(Account());
        s.SyncFolderList("a", [new("INBOX", "INBOX", "/", FolderRole.Inbox, true), new("Papelera", "Papelera", "/", FolderRole.Trash, true)]);
        return (s, s.Folder("a", FolderRole.Inbox)!, s.Folder("a", FolderRole.Trash)!);
    }
    public static async Task Eventually(string what, Func<bool> check, double seconds = 15)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end) { if (check()) return; await Task.Delay(150); }
        Assert.Fail("no se cumplió: " + what);
    }
}
