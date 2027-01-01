using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Mailto.App;

/// <summary>Notificaciones de Windows. Si el sistema no las admite (por ejemplo, al ejecutar como administrador), la app sigue sin ellas.</summary>
internal static class Notifier
{
    private static bool _on;
    public static bool IsAvailable => _on;

    public static void Start(AppModel model, Action<long> open)
    {
        if (Program.IsDemo) return;
        try
        {
            if (!AppNotificationManager.IsSupported()) return;
            // El controlador va antes de Register: después, los clics abrirían otra instancia.
            AppNotificationManager.Default.NotificationInvoked += (_, a) =>
            {
                if (!a.Arguments.TryGetValue("id", out var s) || !long.TryParse(s, out var id)) return;
                switch (a.Arguments.TryGetValue("do", out var what) ? what : "")
                {
                    case "read": model.SetFlag(id, true, MessageFlags.Seen); break;
                    case "delete": model.Service.Delete([id]); break;
                    default: open(id); break;
                }
            };
            AppNotificationManager.Default.Register();
            _on = true;
        }
        catch (Exception e) { App.Log(e); return; }
        model.Arrived += (list, snoozed) => Show(model, list, snoozed);
    }

    private static void Show(AppModel model, IReadOnlyList<MessageSummary> list, bool snoozed)
    {
        try
        {
            if (list.Count > 3)
            {
                var b = new AppNotificationBuilder().AddArgument("id", list[0].Id.ToString()).AddText(snoozed ? $"{list.Count} mensajes pospuestos" : $"{list.Count} mensajes nuevos").AddText(string.Join(", ", list.Select(m => m.From.Display).Distinct().Take(4)));
                Send(b, model, list[0].AccountId);
                return;
            }
            var heard = new HashSet<string>();
            foreach (var m in list)
            {
                var id = m.Id.ToString();
                var b = new AppNotificationBuilder().AddArgument("id", id).AddText((snoozed ? "Pospuesto · " : "") + m.From.Display).AddText(m.Subject.Length == 0 ? "(sin asunto)" : m.Subject)
                    .AddButton(new AppNotificationButton("Marcar como leído").AddArgument("id", id).AddArgument("do", "read"))
                    .AddButton(new AppNotificationButton("Eliminar").AddArgument("id", id).AddArgument("do", "delete"));
                if (m.Snippet.Length > 0) b.AddText(m.Snippet);
                if (model.Account(m.AccountId) is { } a && model.Accounts.Count > 1) b.SetAttributionText(a.Label);
                // Una tanda de varios mensajes suena una vez por buzón, no tres seguidas.
                Send(b, model, heard.Add(m.AccountId) ? m.AccountId : null);
            }
        }
        catch (Exception e) { App.Log(e); }
    }

    private static void Send(AppNotificationBuilder b, AppModel model, string? soundOf)
    {
        var sound = soundOf is null ? Preferences.NoSound : model.Prefs.SoundFor(soundOf);
        var own = Sounds.FilePath(sound) is not null;
        if (own || sound == Preferences.NoSound) b.MuteAudio();
        AppNotificationManager.Default.Show(b.BuildNotification());
        if (own && Sounds.MayPlay()) Sounds.Play(sound);
    }

    public static void Stop() { if (_on) try { AppNotificationManager.Default.Unregister(); } catch (Exception e) { App.Log(e); } }
}
