using System.Globalization;

namespace Mailto.Core.Presentation;

public static class Formatting
{
    private static readonly string[] AvatarColors = ["#4C7BD9", "#B4527F", "#3F9A73", "#C0693A", "#7A5FC0", "#3A93A8", "#A8873A", "#B5524F", "#5B8F3E", "#6B7A90"];

    public static string Initials(MailAddress a)
    {
        var words = a.Display.Split([' ', '.', '_', '-', '@'], StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetterOrDigit(w[0])).ToList();
        if (words.Count == 0) return "?";
        var s = StringInfo.GetNextTextElement(words[0]);
        if (a.Name.Length > 0 && words.Count > 1) s += StringInfo.GetNextTextElement(words[1]);
        return s.ToUpper(CultureInfo.CurrentCulture);
    }

    /// <summary>Estable entre sesiones; <c>string.GetHashCode</c> no lo es.</summary>
    public static string AvatarColor(MailAddress a)
    {
        var h = 2166136261u;
        foreach (var c in a.Email.ToLowerInvariant()) h = (h ^ c) * 16777619;
        return AvatarColors[h % (uint)AvatarColors.Length];
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1000 => $"{bytes} B", < 1_000_000 => $"{bytes / 1000.0:0} kB", < 1_000_000_000 => $"{bytes / 1e6:0.#} MB", _ => $"{bytes / 1e9:0.##} GB",
    };

    public static string ListDate(DateTimeOffset date, DateTime now, bool full)
    {
        var d = date.LocalDateTime;
        if (full) return d.ToString("g");
        if (d.Date == now.Date) return d.ToString("t");
        if (d.Date == now.Date.AddDays(-1)) return "Ayer";
        if (d.Date > now.Date.AddDays(-7) && d.Date < now.Date) return Capital(d.ToString("dddd"));
        return d.Year == now.Year ? d.ToString("d MMM") : d.ToString("d");
    }

    public static string LongDate(DateTimeOffset date) => date.LocalDateTime.ToString("d MMM yyyy, H:mm");
    internal static string Capital(string s) => s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..];

    /// <summary>Clave y título del grupo de fecha.</summary>
    public static (string Key, string Title) DateBucket(DateTimeOffset date, DateTime now)
    {
        DateTime d = date.LocalDateTime.Date, today = now.Date;
        if (d > today) return ("future", "Próximos");
        if (d == today) return ("today", "Hoy");
        if (d == today.AddDays(-1)) return ("yesterday", "Ayer");
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        if (d >= monday) return ("week", "Esta semana");
        if (d >= monday.AddDays(-7)) return ("lastweek", "Semana pasada");
        var t = Capital(d.ToString("MMMM yyyy"));
        return (d.ToString("yyyy-MM"), t);
    }
}

public enum SnoozeOption { LaterToday, Tonight, Tomorrow, Weekend, NextWeek }

public static class Snoozing
{
    public static string Title(this SnoozeOption o) => o switch
    {
        SnoozeOption.LaterToday => "Dentro de 3 horas", SnoozeOption.Tonight => "Esta tarde, 20:00", SnoozeOption.Tomorrow => "Mañana, 8:00",
        SnoozeOption.Weekend => "El sábado, 9:00", _ => "El lunes, 8:00",
    };

    public static DateTimeOffset Date(this SnoozeOption o, DateTime now)
    {
        DateTime Next(DayOfWeek? day, int hour)
        {
            var d = now.Date.AddHours(hour);
            while (d <= now || (day is { } w && d.DayOfWeek != w)) d = d.AddDays(1);
            return d;
        }
        return new DateTimeOffset(o switch
        {
            SnoozeOption.LaterToday => now.AddHours(3), SnoozeOption.Tonight => Next(null, 20), SnoozeOption.Tomorrow => now.Date.AddDays(1).AddHours(8),
            SnoozeOption.Weekend => Next(DayOfWeek.Saturday, 9), _ => Next(DayOfWeek.Monday, 8),
        });
    }

    /// <summary>«Esta tarde» deja de ofrecerse cuando ya ha pasado.</summary>
    public static IEnumerable<SnoozeOption> Available(DateTime now) => Enum.GetValues<SnoozeOption>().Where(o => o != SnoozeOption.Tonight || now.Hour < 20);
}
