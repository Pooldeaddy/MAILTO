using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.Win32;

namespace Mailto.App;

internal static partial class Native
{
    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)] private static partial int MessageBoxW(nint owner, string text, string title, uint type);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint hwnd);
    [LibraryImport("user32.dll", EntryPoint = "LoadImageW", StringMarshalling = StringMarshalling.Utf16)] private static partial nint LoadImage(nint inst, string name, uint type, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool MessageBeep(uint type);
    /// <summary>La tecla no sirve ahora.</summary>
    public static void Beep() => MessageBeep(0);

    /// <summary>Absoluta: al abrir la app desde un enlace, la carpeta actual es otra.</summary>
    public static string IconPath => Path.Combine(AppContext.BaseDirectory, "Assets", "Mailto.ico");

    [LibraryImport("user32.dll")] private static partial uint GetDpiForWindow(nint hwnd);

    /// <summary>Tamaño inicial en unidades de pantalla (AppWindow trabaja en píxeles físicos), sin salirse del área útil.</summary>
    public static void Size(Window w, int width, int height, int minWidth, int minHeight)
    {
        var scale = GetDpiForWindow(Handle(w)) / 96.0;
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(w.AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
        int W = Math.Min((int)(width * scale), area.Width), H = Math.Min((int)(height * scale), area.Height);
        if (w.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p) (p.PreferredMinimumWidth, p.PreferredMinimumHeight) = (Math.Min((int)(minWidth * scale), area.Width), Math.Min((int)(minHeight * scale), area.Height));
        w.AppWindow.MoveAndResize(new(area.X + (area.Width - W) / 2, area.Y + (area.Height - H) / 2, W, H));
    }

    /// <summary>La barra de título la pinta Windows y no sigue por sí sola el tema elegido en la app.</summary>
    public static void TitleTheme(Window w, Mailto.Core.Presentation.AppTheme t) => w.AppWindow.TitleBar.PreferredTheme = t switch
    {
        Mailto.Core.Presentation.AppTheme.Light => Microsoft.UI.Windowing.TitleBarTheme.Light, Mailto.Core.Presentation.AppTheme.Dark => Microsoft.UI.Windowing.TitleBarTheme.Dark, _ => Microsoft.UI.Windowing.TitleBarTheme.UseDefaultAppMode,
    };

    [LibraryImport("dwmapi.dll")] private static partial int DwmSetWindowAttribute(nint hwnd, uint attribute, in int value, int size);
    /// <summary>Animaciones propias de Windows al abrir y cerrar la ventana.</summary>
    public static void SystemTransitions(Window w, bool on) => _ = DwmSetWindowAttribute(Handle(w), 3 /* DWMWA_TRANSITIONS_FORCEDISABLED */, on ? 0 : 1, sizeof(int));

    public static void MessageBox(string text) => _ = MessageBoxW(0, text, "Mailto", 0x10);
    public static nint Handle(Window w) => WinRT.Interop.WindowNative.GetWindowHandle(w);

    public static void BringToFront(Window w)
    {
        if (w.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } p) p.Restore();
        w.Activate();
        SetForegroundWindow(Handle(w));
    }

    // Marca sobre el icono de la barra de tareas

    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit(); void AddTab(nint h); void DeleteTab(nint h); void ActivateTab(nint h); void SetActiveAlt(nint h);
        void MarkFullscreenWindow(nint h, [MarshalAs(UnmanagedType.Bool)] bool f);
        void SetProgressValue(nint h, ulong done, ulong total); void SetProgressState(nint h, int state);
        void RegisterTab(nint tab, nint h); void UnregisterTab(nint tab); void SetTabOrder(nint tab, nint before); void SetTabActive(nint tab, nint h, uint r);
        void ThumbBarAddButtons(nint h, uint n, nint b); void ThumbBarUpdateButtons(nint h, uint n, nint b); void ThumbBarSetImageList(nint h, nint list);
        void SetOverlayIcon(nint h, nint icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
    }
    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")] private class TaskbarList;
    private static ITaskbarList3? _taskbar;
    private static nint _dot;

    public static void SetBadge(Window w, int unread)
    {
        try
        {
            if (_taskbar is null)
            {
                _taskbar = (ITaskbarList3)new TaskbarList();
                _taskbar.HrInit();
                _dot = LoadImage(0, Path.Combine(AppContext.BaseDirectory, "Assets", "Aviso.ico"), 1, 16, 16, 0x10);
            }
            _taskbar.SetOverlayIcon(Handle(w), unread > 0 ? _dot : 0, unread > 0 ? $"{unread} sin leer" : null);
        }
        catch (COMException) { }
    }

    // App de correo del sistema

    private const string ProgId = "Mailto.Url.mailto", Client = @"Software\Clients\Mail\Mailto";

    /// <summary>Da de alta Mailto como candidata para los enlaces <c>mailto:</c>. Windows exige que la elección final la haga el usuario.</summary>
    public static void RegisterAsMailApp()
    {
        var exe = Environment.ProcessPath!;
        using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProgId))
        {
            k.SetValue("", "Enlace de correo");
            k.SetValue("URL Protocol", "");
            using var icon = k.CreateSubKey("DefaultIcon"); icon.SetValue("", $"\"{exe}\",0");
            using var cmd = k.CreateSubKey(@"shell\open\command"); cmd.SetValue("", $"\"{exe}\" \"%1\"");
        }
        using (var k = Registry.CurrentUser.CreateSubKey(Client + @"\Capabilities"))
        {
            k.SetValue("ApplicationName", "Mailto");
            k.SetValue("ApplicationDescription", "Correo electrónico");
            k.SetValue("ApplicationIcon", $"\"{exe}\",0");
            using var u = k.CreateSubKey("URLAssociations"); u.SetValue("mailto", ProgId);
        }
        using var r = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications");
        r.SetValue("Mailto", Client + @"\Capabilities");
    }

    public static bool IsDefaultMailApp
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\mailto\UserChoice");
            return k?.GetValue("ProgId") as string == ProgId;
        }
    }
}
