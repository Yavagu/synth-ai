using System.IO;
using System.IO.Pipes;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using Synth.Core;
using Synth.UI;

namespace Synth;

public partial class App : Application
{
    private Mutex? _mutex;
    private MainWindow? _window;
    private CancellationTokenSource? _pipeCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        if (args is ["--restart-from", var pidText] && int.TryParse(pidText, out var pid))
        {
            try
            {
                using var previous = Process.GetProcessById(pid);
                if (!previous.WaitForExit(15000))
                {
                    MessageBox.Show("Synth could not restart because the previous instance did not exit.",
                        "Synth", MessageBoxButton.OK, MessageBoxImage.Error);
                    Shutdown();
                    return;
                }
            }
            catch (ArgumentException) { } // The previous process has already exited.
        }

        if (args is ["voice"] or ["voice", "start" or "stop" or "toggle" or "end"])
        {
            var action = args.Length == 1 ? "toggle" : args[1] == "end" ? "stop" : args[1];
            Environment.ExitCode = SendCommand(action).GetAwaiter().GetResult();
            Shutdown();
            return;
        }

        bool login = args.Contains("--login");
        bool debug = args.Contains("--debug");
        bool setup = args.Contains("--setup");

        _mutex = new Mutex(true, @"Local\" + Protocol.Instance, out bool first);
        if (!first)
        {
            SendCommand(setup ? "setup" : "show").GetAwaiter().GetResult();
            Shutdown();
            return;
        }

        var window = _window = new MainWindow();
        MainWindow = window;
        _pipeCts = new CancellationTokenSource();
        _ = ListenAsync(cmd => window.HandleCommand(cmd), _pipeCts.Token);
        window.Start(login, debug, setup);
    }

    private static async Task<int> SendCommand(string action)
    {
        using var timeout = new CancellationTokenSource(3000);
        using var client = new NamedPipeClientStream(".", Protocol.CommandPipe, PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        try
        {
            await client.ConnectAsync(timeout.Token);
            await Protocol.Write(client, action, timeout.Token);
            return JsonSerializer.Deserialize<int>(await Protocol.Read(client, timeout.Token));
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException)
        {
            return 1;
        }
    }

    private async Task ListenAsync(Func<string, int> execute, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(Protocol.CommandPipe, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
                request.CancelAfter(2000);
                var command = JsonSerializer.Deserialize<string>(await Protocol.Read(pipe, request.Token));
                int result = await Dispatcher.InvokeAsync(() => execute(command ?? ""));
                await Protocol.Write(pipe, result, request.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidDataException)
            {
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pipeCts?.Cancel();
        _pipeCts?.Dispose();
        _window?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}

