using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Synth.Core;

namespace Synth.Browser;

internal enum View { Hidden, Visible, Setup, Voice }
internal sealed record PipeSettings(
    [property: JsonPropertyName("mode")] int Mode,
    [property: JsonPropertyName("revision")] int Revision,
    [property: JsonPropertyName("instructions")] string Instructions);
internal sealed record Reply(string Id, bool Ok, string? Error, string? Text, bool Active, int Activity,
    bool Visible, bool Focused, string? Microphone, bool CloseSession, bool NewChat, bool FreshChat,
    string? DocumentKey, bool Done, string? VoiceState, bool CanPause, string? Url);
internal sealed class BrowserSession : IDisposable
{
    ChromeProcess? process;
    NamedPipeServerStream? pipe;
    CancellationTokenSource? pipeLifetime;
    Task? connecting, reader;
    readonly SemaphoreSlim writeLock = new(1, 1);
    readonly ConcurrentDictionary<string, TaskCompletionSource<Reply>> pending = new();
    View view;
    Provider provider;
    public string Step { get; private set; } = "Startup";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string ExtensionPath => Path.Combine(AppContext.BaseDirectory, "extension");
    public bool Connected => process?.Alive == true && pipe?.IsConnected == true;
    public int BrowserProcessId => process?.ProcessId ?? 0;
    public bool Ready { get; private set; }
    public bool DictationReady => view is View.Visible or View.Hidden && Connected && Ready;

    public static void Register()
    {
        string host = Path.Combine(AppContext.BaseDirectory, "Synth.NativeHost.exe");
        if (!File.Exists(host) || !File.Exists(Path.Combine(ExtensionPath, "manifest.json")))
            throw new InvalidOperationException("Extract the entire Synth package before running.");
        string file = Path.Combine(Preferences.Home, "host.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            name = Protocol.Host, description = "Synth browser bridge",
            path = host, type = "stdio", allowed_origins = new[] { Protocol.Origin }
        }));
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Google\Chrome\NativeMessagingHosts\" + Protocol.Host);
        key.SetValue("", file);
    }

    public async Task Open(View mode, Provider service, CancellationToken ct, bool temporaryChat = true,
        bool setupExtensions = true)
    {
        if (mode != View.Setup && mode == view && Connected)
        {
            provider = service;
            return;
        }
        await Close();
        ct.ThrowIfCancellationRequested();
        Step = "Register Chrome helper";
        Register();
        view = mode;
        provider = service;
        Ready = false;
        string url = service == Provider.ChatGPT ? "https://chatgpt.com/" : "https://gemini.google.com/app";
        if (service == Provider.ChatGPT && (mode is View.Hidden or View.Visible) && temporaryChat)
            url = "https://chatgpt.com/?temporary-chat=true";
        if (mode == View.Setup && setupExtensions) url = "chrome://extensions/";
        Step = "Launch Chrome";
        process = await ChromeProcess.Launch(mode == View.Hidden, url);
        Step = "Connect extension";
        pipe = new NamedPipeServerStream(Protocol.BrowserPipe(process.Session), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        connecting = pipe.WaitForConnectionAsync();
        if (mode == View.Setup) return;
        try
        {
            for (int i = 0; i < 60 && !connecting.IsCompleted; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!process.Alive) throw new IOException("Dedicated Chrome exited before the extension connected.");
                await Task.WhenAny(connecting, Task.Delay(250, ct));
            }
            await connecting.WaitAsync(TimeSpan.FromSeconds(1), ct);
            pipeLifetime = new();
            reader = ReadLoop(pipe, pipeLifetime.Token);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("Chrome did not connect. Open Account Setup and enable the Synth extension.");
        }
    }

    public async Task ConnectSetupAsync(CancellationToken ct, int seconds = 15)
    {
        if (view != View.Setup || process?.Alive != true || connecting == null || pipe == null)
            throw new InvalidOperationException("The setup browser is closed. Reopen setup and try again.");
        if (pipeLifetime != null && pipe.IsConnected) return;
        try { await connecting.WaitAsync(TimeSpan.FromSeconds(seconds), ct); }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The Synth extension could not connect to its desktop helper. " +
                "Make sure it is enabled in the dedicated Chrome window, reload it, then try again.");
        }
        if (process?.Alive != true || !pipe.IsConnected)
            throw new IOException("The setup browser disconnected. Reopen setup and try again.");
        pipeLifetime = new();
        reader = ReadLoop(pipe, pipeLifetime.Token);
    }

    public void KeepSetupSession()
    {
        if (view == View.Visible && Connected && pipeLifetime != null) return;
        if (view != View.Setup || !Connected || pipeLifetime == null)
            throw new InvalidOperationException("The setup browser is no longer connected.");
        // Keep the sites open so Chrome's visit-scoped microphone permission
        // remains valid. All tabs still belong to Synth's dedicated profile.
        view = View.Visible;
        provider = Provider.ChatGPT;
    }

    async Task ReadLoop(NamedPipeServerStream stream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var body = await Protocol.Read(stream, ct);
                var reply = JsonSerializer.Deserialize<Reply>(body, Json);
                if (reply != null && pending.TryRemove(reply.Id, out var waiter))
                    waiter.TrySetResult(reply);
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or OperationCanceledException or JsonException or InvalidDataException or ObjectDisposedException)
        {
            var failure = ex is OperationCanceledException ? new EndOfStreamException() : ex;
            foreach (var id in pending.Keys)
                if (pending.TryRemove(id, out var waiter))
                    waiter.TrySetException(failure);
        }
    }

    public async Task<Reply> Send(string action, CancellationToken ct, int seconds = 10, string? prompt = null,
        bool clearDraft = false, PipeSettings? aiPipe = null, string? previousDocument = null,
        string channel = "dictation", string? imageBase64 = null, bool temporaryChat = false,
        string? command = null, string? chatUrl = null, Provider? serviceOverride = null)
    {
        Step = action switch
        {
            "ready" => "Page check", "start" => "Start microphone", "stop" => "Transcribe",
            "preparePipe" or "resetPipeTab" or "preparePipeInTab" => "Prepare AI Pipe",
            "ask" or "synthAskStart" or "synthAskPoll" => "Browser AI",
            "readAloud" => "Read aloud", "cancel" => "Cancel", _ => "Voice"
        };
        if (!Connected || pipeLifetime == null) throw new IOException("Chrome disconnected. Use Reset or Account Setup.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var id = Guid.NewGuid().ToString("N");
        var waiter = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = waiter;
        try
        {
            await writeLock.WaitAsync(timeout.Token);
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                await Protocol.Write(pipe!, new { id, action, service = (serviceOverride ?? provider).ToString(), prompt,
                    hidden = view == View.Hidden, clearDraft, aiPipe, previousDocument, channel,
                    imageBase64, temporaryChat, command, chatUrl }, pipeLifetime.Token);
            }
            finally { writeLock.Release(); }
            var reply = await waiter.Task.WaitAsync(timeout.Token);
            if (!reply.Ok) throw new InvalidOperationException(reply.Error ?? "Browser action unavailable.");
            if (action == "ready") Ready = true;
            return reply;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"No reply from the extension within {seconds}s. Try Reset.");
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    public async Task Close()
    {
        Ready = false;
        var old = process;
        process = null;
        var cts = pipeLifetime;
        pipeLifetime = null;
        cts?.Cancel();
        foreach (var id in pending.Keys)
            if (pending.TryRemove(id, out var waiter))
                waiter.TrySetException(new EndOfStreamException());
        pipe?.Dispose();
        pipe = null;
        connecting = null;
        if (reader != null)
        {
            try { await reader; }
            catch { }
            reader = null;
        }
        cts?.Dispose();
        if (old != null) await old.Shutdown();
    }

    public void Dispose()
    {
        pipeLifetime?.Cancel();
        pipeLifetime?.Dispose();
        pipe?.Dispose();
        process?.Dispose();
        writeLock.Dispose();
    }
}

