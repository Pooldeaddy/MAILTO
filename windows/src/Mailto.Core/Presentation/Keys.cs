namespace Mailto.Core.Presentation;

/// <summary>Acciones con una sola tecla en la ventana principal, además de los atajos con Ctrl. Supr elimina e Intro abre, siempre.</summary>
public enum KeyCommand { Compose, Reply, ReplyAll, Forward, Archive, Junk, ToggleRead, Flag, Pin, Snooze, MoveAgain, Undo, Next, Previous, Search, Refresh, Help }

public static class Keys
{
    public static readonly (string Title, KeyCommand[] Commands)[] Groups =
    [
        ("Escribir", [KeyCommand.Compose, KeyCommand.Reply, KeyCommand.ReplyAll, KeyCommand.Forward]),
        ("Mensajes seleccionados", [KeyCommand.Archive, KeyCommand.Junk, KeyCommand.ToggleRead, KeyCommand.Flag, KeyCommand.Pin, KeyCommand.Snooze, KeyCommand.MoveAgain, KeyCommand.Undo]),
        ("Moverse", [KeyCommand.Next, KeyCommand.Previous, KeyCommand.Search, KeyCommand.Refresh, KeyCommand.Help]),
    ];

    public static string Title(this KeyCommand c) => c switch
    {
        KeyCommand.Compose => "Mensaje nuevo", KeyCommand.Reply => "Responder", KeyCommand.ReplyAll => "Responder a todos", KeyCommand.Forward => "Reenviar",
        KeyCommand.Archive => "Archivar", KeyCommand.Junk => "No deseado", KeyCommand.ToggleRead => "Leído / no leído", KeyCommand.Flag => "Destacar", KeyCommand.Pin => "Fijar arriba",
        KeyCommand.Snooze => "Posponer hasta mañana", KeyCommand.MoveAgain => "Mover a la última carpeta usada", KeyCommand.Undo => "Deshacer la última acción",
        KeyCommand.Next => "Mensaje siguiente", KeyCommand.Previous => "Mensaje anterior", KeyCommand.Search => "Buscar", KeyCommand.Refresh => "Recibir correo", _ => "Ver las teclas",
    };
    public static string Standard(this KeyCommand c) => c switch
    {
        KeyCommand.Compose => "n", KeyCommand.Reply => "r", KeyCommand.ReplyAll => "t", KeyCommand.Forward => "f", KeyCommand.Archive => "a", KeyCommand.Junk => "x", KeyCommand.ToggleRead => "l", KeyCommand.Flag => "d",
        KeyCommand.Pin => "p", KeyCommand.Snooze => "o", KeyCommand.MoveAgain => "m", KeyCommand.Undo => "z", KeyCommand.Next => "j", KeyCommand.Previous => "k", KeyCommand.Search => "b", KeyCommand.Refresh => "c", _ => "?",
    };
    /// <summary>Se puede mantener pulsada; las demás actúan una vez por pulsación, para no archivar media bandeja de un descuido.</summary>
    public static bool Repeats(this KeyCommand c) => c is KeyCommand.Next or KeyCommand.Previous;

    /// <summary>La tecla suelta que corresponde a lo recibido, o nada. Mayúsculas solo cuenta para símbolos como «?».</summary>
    public static string? Plain(string? text, bool shift) =>
        text is not [var c] || c <= ' ' || char.IsControl(c) || char.IsSurrogate(c) || (shift && char.IsLetter(c)) ? null : char.ToLowerInvariant(c).ToString();

    public static string KeyFor(this Preferences p, KeyCommand c) => p.Keys.GetValueOrDefault(c.ToString()) ?? c.Standard();
    public static KeyCommand? CommandFor(this Preferences p, string key) => key.Length == 0 ? null : Enum.GetValues<KeyCommand>().Where(c => p.KeyFor(c) == key).Select(c => (KeyCommand?)c).FirstOrDefault();
    /// <summary>Una tecla es de una sola acción: la que la tuviera se queda sin ninguna.</summary>
    public static void SetKey(this Preferences p, KeyCommand c, string key)
    {
        if (key.Length > 0) foreach (var other in Enum.GetValues<KeyCommand>()) if (other != c && p.KeyFor(other) == key) p.Keys[other.ToString()] = "";
        if (key == c.Standard()) p.Keys.Remove(c.ToString()); else p.Keys[c.ToString()] = key;
    }
}
