namespace Mailto.Core.Presentation;

/// <summary>Carpeta identificada por cuenta y ruta: a diferencia del número de fila, sobrevive a una resincronización.</summary>
public static class FolderKey
{
    public static string Of(Folder f) => f.AccountId + "|" + f.Path;

    /// <summary>Clave tras cambiar de nombre una carpeta; alcanza también a sus subcarpetas.</summary>
    public static string Renamed(string key, string from, string to, string delimiter) =>
        key == from ? to : delimiter.Length > 0 && key.StartsWith(from + delimiter, StringComparison.Ordinal) ? to + key[from.Length..] : key;
}

public sealed record MoveEntry
{
    public string Folder { get; set; } = "";
    public int Times { get; set; }
    public DateTimeOffset Last { get; set; }
}

/// <summary>Recuerda a qué carpetas se mueven los mensajes para ofrecerlas directamente a partir de la segunda vez.</summary>
public static class MoveHistory
{
    private static readonly TimeSpan Life = TimeSpan.FromDays(30);

    public static void Record(this List<MoveEntry> list, string folder, DateTimeOffset now)
    {
        // Una costumbre de hace meses no cuenta: se empieza de nuevo.
        var old = list.FirstOrDefault(e => e.Folder == folder && now - e.Last < Life);
        list.RemoveAll(e => e.Folder == folder);
        list.Insert(0, new() { Folder = folder, Times = (old?.Times ?? 0) + 1, Last = now });
        if (list.Count > 60) list.RemoveRange(60, list.Count - 60);
    }

    /// <summary>Al deshacer, ese movimiento deja de contar.</summary>
    public static void TakeBack(this List<MoveEntry> list, string folder)
    {
        if (list.FirstOrDefault(e => e.Folder == folder) is { } e && --e.Times < 1) list.Remove(e);
    }

    /// <summary>Las más recientes de entre las que se han usado dos veces o más.</summary>
    public static List<string> Suggestions(this List<MoveEntry> list, DateTimeOffset now, Func<string, bool> valid, int limit = 3) =>
        [.. list.Where(e => e.Times >= 2 && now - e.Last < Life && valid(e.Folder)).OrderByDescending(e => e.Last).Select(e => e.Folder).Take(limit)];
}
