using System.IO;
using System.Text;
using Whisper.net;

namespace Synth.Audio;

/// <summary>One CPU model at a time. The model stays warm briefly between questions.</summary>
public sealed partial class LocalWhisper : IDisposable
{
    private readonly SemaphoreSlim _inference = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Timer _idle;
    private WhisperFactory? _model;
    private (string Path, DateTime Modified) _loaded;
    private int _disposed;

    public LocalWhisper()
    {
        _idle = new Timer(_ =>
        {
            // A busy inference will restart the timer when it finishes.
            if (!_inference.Wait(0)) return;
            try { Unload(); }
            finally { _inference.Release(); }
        }, null, Timeout.Infinite, Timeout.Infinite);
    }

    public Task<string> TranscribeAsync(float[] samples, string modelPath, string language, CancellationToken token) =>
        Task.Run(async () =>
        {
            await _inference.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
                return await TranscribeCoreAsync(samples, modelPath, language, lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                if (_model != null) _idle.Change(TimeSpan.FromSeconds(90), Timeout.InfiniteTimeSpan);
                _inference.Release();
            }
        }, token);

    private async Task<string> TranscribeCoreAsync(float[] samples, string modelPath, string language, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (samples.Length < 4_000 || !HasSignal(samples))
            throw new InvalidOperationException("I didn't hear a question. Check your microphone and speak a little longer.");

        string path = string.IsNullOrWhiteSpace(modelPath) ? DefaultModelPath : Path.GetFullPath(modelPath);
        if (!File.Exists(path))
            throw new FileNotFoundException("Download Whisper or choose a local model in Settings before using the microphone.");

        var code = language switch
        {
            "English" => "en",
            "Hindi" or "Hinglish" => "hi",
            _ => "auto"
        };

        var model = Load(path, code);
        token.ThrowIfCancellationRequested();
        var builder = model.CreateBuilder()
            .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 1, 4))
            .WithTemperature(0f)
            .WithNoContext();

        if (code == "auto") builder.WithLanguageDetection();
        else builder.WithLanguage(code);
        if (language == "Hinglish")
        {
            // Whisper has no separate Hinglish token. Seed Hindi decoding with code-switching.
            builder.WithPrompt("à¤¹à¤® Hindi à¤”à¤° English à¤¦à¥‹à¤¨à¥‹à¤‚ mix à¤•à¤°à¤•à¥‡ à¤¬à¤¾à¤¤ à¤•à¤°à¤¤à¥‡ à¤¹à¥ˆà¤‚à¥¤");
        }

        await using var processor = builder.Build();
        var result = new StringBuilder();
        // Very short questions need at least a second of audio for the native decoder.
        var input = samples;
        if (samples.Length < 16_000)
        {
            input = new float[16_000];
            samples.CopyTo(input, 0);
        }
        try
        {
            await foreach (var segment in processor.ProcessAsync(input, token).ConfigureAwait(false))
            {
                if (segment.NoSpeechProbability > 0.85f || string.IsNullOrWhiteSpace(segment.Text)) continue;
                if (result.Length != 0) result.Append(' ');
                result.Append(segment.Text.Trim());
            }
        }
        finally
        {
            if (input != samples) Array.Clear(input);
        }
        token.ThrowIfCancellationRequested();
        if (result.Length == 0)
            throw new InvalidOperationException("I couldn't make out the question. Try again or select a speech language in Settings.");
        return result.ToString();
    }

    private WhisperFactory Load(string path, string code)
    {
        // Reject empty, incomplete headers and unrelated .bin files before native parsing.
        using var file = File.OpenRead(path);
        using var header = new BinaryReader(file);
        if (file.Length < 8 || header.ReadUInt32() != 0x67676d6c) // GGML magic
            throw new InvalidDataException("Choose a whisper.cpp GGML model (.bin) in Settings.");
        if (header.ReadInt32() < 51_865 && code == "hi")
            throw new InvalidDataException("Hindi and Hinglish need a multilingual Whisper model. Choose one without .en in its name.");

        var key = (path, File.GetLastWriteTimeUtc(path));
        if (_model != null && _loaded == key) return _model;
        Unload();
        try
        {
            _model = WhisperFactory.FromPath(path, new WhisperFactoryOptions { UseGpu = false });
            _loaded = key;
            return _model;
        }
        catch (WhisperModelLoadException ex)
        {
            throw new InvalidDataException("Whisper couldn't load this model. Choose another GGML file or download it again.", ex);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or TypeInitializationException or FileNotFoundException)
        {
            throw new InvalidOperationException(
                "Whisper couldn't load. Install the Microsoft Visual C++ Redistributable 2022 or newer (x64) and keep the runtimes folder beside Bunny AI.", ex);
        }
    }

    private static bool HasSignal(float[] samples)
    {
        // Discard silence and isolated clicks before inference or any vision request.
        const int frame = 320; // 20 ms at 16 kHz
        int activeFrames = 0;
        for (int i = 0; i + frame <= samples.Length; i += frame)
        {
            double energy = 0;
            for (int j = i; j < i + frame; j++) energy += samples[j] * samples[j];
            if (energy >= frame * 0.0015 * 0.0015 && ++activeFrames >= 3) return true;
        }
        return false;
    }

    private void Unload()
    {
        _model?.Dispose();
        _model = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        _ = ReleaseWhenIdleAsync();
    }

    private async Task ReleaseWhenIdleAsync()
    {
        // Never free native state under an in-flight decoder, even at shutdown.
        await _inference.WaitAsync().ConfigureAwait(false);
        try
        {
            _idle.Dispose();
            Unload();
            _shutdown.Dispose();
        }
        finally { _inference.Release(); }
    }
}

