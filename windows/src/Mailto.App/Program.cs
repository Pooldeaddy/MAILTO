using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Mailto.App;

public static partial class Program
{
    private const string Name = "Mailto.MosaicoSoluciones";
    public static bool IsDemo { get; private set; }
    public static string? FirstUrl { get; private set; }

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AllowSetForegroundWindow(int pid);

    [STAThread]
    private static void Main(string[] args)
    {
        IsDemo = args.Contains("--demo");
        FirstUrl = args.FirstOrDefault(a => a.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));
        // La demostración es independiente: puede convivir con la app real.
        using var single = new Mutex(true, @"Local\" + Name, out var first);
        if (!first && !IsDemo) { Forward(FirstUrl ?? ""); return; }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(start =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
    }

    /// <summary>Entrega el enlace a la ventana que ya está abierta.</summary>
    private static void Forward(string url)
    {
        try
        {
            AllowSetForegroundWindow(-1);
            using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
            using var w = new StreamWriter(pipe);
            w.Write(url);
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { }
    }

    /// <summary>Escucha los enlaces de otras instancias. Solo admite procesos del mismo usuario.</summary>
    public static async Task ListenAsync(Action<string> received, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
            try
            {
                await using var pipe = new NamedPipeServerStream(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct);
                using var r = new StreamReader(pipe);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(3000);
                var text = await r.ReadToEndAsync(limit.Token);
                if (text.Length < 32_000) received(text);
            }
            catch (IOException) { await Task.Delay(500, ct).ContinueWith(_ => { }, TaskScheduler.Default); }
            catch (OperationCanceledException) { }
    }
}
