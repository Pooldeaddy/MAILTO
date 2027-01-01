using System.Runtime.InteropServices;
using Mailto.Core.Presentation;
using Microsoft.Windows.AppNotifications;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace Mailto.App;

/// <summary>
/// Sonidos de aviso. Windows solo admite sonidos propios en las notificaciones de apps empaquetadas:
/// aquí la notificación va en silencio y el sonido lo pone Mailto, sin saltarse el modo No molestar.
/// </summary>
internal static partial class Sounds
{
    public static readonly string[] Bundled = ["Arpa", "Campana", "Cristal", "Gota", "Horizonte", "Madera", "Marimba", "Pulso"];
    public static readonly string[] Formats = [".wav", ".mp3", ".m4a", ".wma", ".flac"];
    private static string Folder => Path.Combine(App.DataFolder, "Sonidos");

    /// <summary>Los que ha añadido el usuario. Llevan extensión, que los distingue de los incluidos.</summary>
    public static List<string> Own() => Directory.Exists(Folder) ? [.. Directory.EnumerateFiles(Folder).Select(f => Path.GetFileName(f)).Where(f => Formats.Contains(Path.GetExtension(f).ToLowerInvariant())).Order()] : [];

    public static string Title(string id) => id switch { Preferences.SystemSound => "El de Windows", Preferences.NoSound => "Sin sonido", _ => Path.GetFileNameWithoutExtension(id) };

    /// <summary>Nulo si es el del sistema, ninguno o un archivo que ya no existe.</summary>
    public static string? FilePath(string id)
    {
        if (id is Preferences.SystemSound or Preferences.NoSound) return null;
        var p = Bundled.Contains(id) ? Path.Combine(AppContext.BaseDirectory, "Sonidos", id + ".wav") : Path.Combine(Folder, Path.GetFileName(id));
        return File.Exists(p) ? p : null;
    }

    public static async Task<string> AddAsync(string source)
    {
        var f = await StorageFile.GetFileFromPathAsync(source);
        if ((await f.Properties.GetMusicPropertiesAsync()).Duration > TimeSpan.FromSeconds(30)) throw new InvalidOperationException("El sonido debe durar menos de 30 segundos.");
        Directory.CreateDirectory(Folder);
        string name = Path.GetFileNameWithoutExtension(source), ext = Path.GetExtension(source).ToLowerInvariant(), id = name + ext;
        for (var n = 2; File.Exists(Path.Combine(Folder, id)); n++) id = $"{name} {n}{ext}";
        File.Copy(source, Path.Combine(Folder, id));
        return id;
    }
    public static void Remove(string id) { try { File.Delete(Path.Combine(Folder, Path.GetFileName(id))); } catch (IOException e) { App.Log(e); } }

    private static MediaPlayer? _player;
    public static void Play(string id)
    {
        if (FilePath(id) is not { } path) return;
        try
        {
            _player?.Pause();
            // Los WAV no dependen de los códecs, que faltan en las ediciones N de Windows.
            if (Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)) { PlaySound(path, 0, 0x20003); return; }
            PlaySound(null, 0, 0);
            if (_player is null)
            {
                _player = new() { AudioCategory = MediaPlayerAudioCategory.Alerts };
                // Sin esto, el aviso aparecería como una canción en los controles multimedia.
                _player.CommandManager.IsEnabled = false;
            }
            _player.Source = MediaSource.CreateFromUri(new(path));
            _player.Play();
        }
        catch (Exception e) { App.Log(e); }
    }

    /// <summary>Falso con las notificaciones apagadas, No molestar, una presentación o un juego a pantalla completa.</summary>
    public static bool MayPlay()
    {
        try
        {
            if (AppNotificationManager.Default.Setting != AppNotificationSetting.Enabled) return false;
            if (SHQueryUserNotificationState(out var s) == 0 && s != 5) return false;
            if (Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent("Windows.UI.Notifications.ToastNotificationManagerForUser", "NotificationMode")
                && Windows.UI.Notifications.ToastNotificationManager.GetDefault().NotificationMode != Windows.UI.Notifications.ToastNotificationMode.Unrestricted) return false;
        }
        catch (Exception e) { App.Log(e); }
        return true;
    }

    [LibraryImport("winmm.dll", EntryPoint = "PlaySoundW", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PlaySound(string? file, nint module, uint flags);
    [LibraryImport("shell32.dll")] private static partial int SHQueryUserNotificationState(out int state);
}
