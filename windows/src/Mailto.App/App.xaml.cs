using System.Reflection;
using Mailto.Core;
using Mailto.Core.Presentation;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Mailto.App;

public partial class App : Application
{
    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private readonly CancellationTokenSource _stop = new();
    public static AppModel Model { get; private set; } = null!;
    public static string DataFolder { get; private set; } = "";
    public static MainWindow Main { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) => { Log(e.Exception); if (Main is not null) { e.Handled = true; Main.ShowError("Error inesperado: " + e.Message); } };
        TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception); e.SetObserved(); };
    }

#if SIN_XAML
    private void InitializeComponent() { }
#endif

    /// <summary>Solo tipos, mensajes y pila: nunca contenido de correos.</summary>
    public static void Log(Exception e)
    {
        try
        {
            var path = Path.Combine(DataFolder.Length > 0 ? DataFolder : Path.GetTempPath(), "errores.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);
            File.AppendAllText(path, $"{DateTime.Now:s} {e}\n\n");
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            DataFolder = Program.IsDemo ? Directory.CreateTempSubdirectory("Mailto-demo-").FullName : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mailto");
            Directory.CreateDirectory(DataFolder);
            var service = new MailService(DataFolder, Program.IsDemo ? new MemorySecrets() : new DpapiSecrets(DataFolder), offline: Program.IsDemo);
            if (Program.IsDemo) DemoData.Fill(service.Store);
            OAuthClients.Load(service, BuiltInClients());
            Model = new AppModel(service, Program.IsDemo, Program.IsDemo ? null : Path.Combine(DataFolder, "preferencias.json"), a => _ui.TryEnqueue(() => a()));
            if (Program.IsDemo) DemoData.Personalize(Model.Prefs);
            Theming.ApplyAccent(Model.Prefs.AccentHex);
            Main = new MainWindow(Model);
            Main.Activate();
            Notifier.Start(Model, id => _ui.TryEnqueue(() => Main.Reveal(id)));
            await Model.StartAsync();
            if (!Program.IsDemo) _ = Program.ListenAsync(url => _ui.TryEnqueue(() => Main.OpenUrl(url)), _stop.Token);
            Main.Started(Program.FirstUrl);
        }
        catch (Exception e)
        {
            // Sin base de datos no hay app: se explica y se cierra, en lugar de quedarse a medias.
            Log(e);
            Native.MessageBox("Mailto no ha podido arrancar.\n\n" + e.Message + "\n\nDetalles en " + Path.Combine(DataFolder, "errores.log"));
            Exit();
        }
    }

    private static Dictionary<AuthMethod, OAuthClient> BuiltInClients()
    {
        var m = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToLookup(a => a.Key, a => a.Value ?? "");
        string V(string k) => m[k].FirstOrDefault() ?? "";
        return new() { [AuthMethod.OauthGoogle] = new(V("GoogleClientId"), V("GoogleClientSecret")), [AuthMethod.OauthMicrosoft] = new(V("MicrosoftClientId")) };
    }

    /// <summary>Cierre ordenado: termina los envíos que estaban a punto de salir y guarda los borradores.</summary>
    public static async Task ShutdownAsync(IEnumerable<Task> pending)
    {
        var app = (App)Current;
        try
        {
            await Task.WhenAny(Task.WhenAll(pending), Task.Delay(TimeSpan.FromSeconds(10)));
            var limit = DateTime.UtcNow.AddSeconds(75);
            while (!Program.IsDemo && DateTime.UtcNow < limit && Model.Store.Outbox().Any(i => i.State == OutboxState.Sending || (i.State == OutboxState.Queued && i.SendAt < DateTimeOffset.UtcNow.AddSeconds(35)))) await Task.Delay(300);
            app._stop.Cancel();
            Notifier.Stop();
            await Task.WhenAny(Model.Service.DisposeAsync().AsTask(), Task.Delay(TimeSpan.FromSeconds(4)));
            if (Program.IsDemo) { Model.Store.Dispose(); Directory.Delete(DataFolder, recursive: true); }
        }
        catch (Exception e) { Log(e); }
        app.Exit();
    }
}
