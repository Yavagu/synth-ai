using System.Runtime.InteropServices;
using NAudio;
using NAudio.Wave;

namespace Synth.Audio;

public sealed class MicrophoneRecorder : IDisposable
{
    private const int SampleRate = 16_000;
    private const int LimitSeconds = 180;
    private Recording? _active;
    private bool _disposed;
    public double Level => _active?.Level ?? 0;

    public static string[] GetDevices() => Devices().Select(d => d.Name).ToArray();

    private static IEnumerable<(int Number, string Name)> Devices()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int count = WaveInEvent.DeviceCount;
        for (int i = 0; i < count; i++)
        {
            string name;
            try { name = WaveInEvent.GetCapabilities(i).ProductName.Trim(); }
            catch (MmException) { continue; } // Unplugged during enumeration.
            if (string.IsNullOrEmpty(name)) name = "Microphone";
            string unique = name;
            for (int suffix = 2; !seen.Add(unique); suffix++)
                unique = $"{name} ({suffix})";
            yield return (i, unique);
        }
    }

    public void Start(string device)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_active is not null)
            throw new InvalidOperationException("The microphone is already recording.");

        // WAVE_MAPPER resolves the current Windows default every time a hold starts.
        int number = -1;
        if (!string.IsNullOrWhiteSpace(device))
        {
            number = Devices().Where(d => d.Name == device).Select(d => d.Number).FirstOrDefault(-1);
            if (number < 0)
                throw new InvalidOperationException("The selected microphone is disconnected. Choose another in Settings.");
        }

        try { _active = new Recording(number); }
        catch (MmException ex)
        {
            throw new InvalidOperationException(
                "Can't open the microphone. Check your input device and allow desktop apps in Windows microphone privacy settings.", ex);
        }
    }

    public Task<float[]> StopAsync() =>
        Interlocked.Exchange(ref _active, null)?.FinishAsync(discard: false) ?? Task.FromResult(Array.Empty<float>());

    public void Dispose()
    {
        _disposed = true;
        // Stop the device immediately. Its last driver callback can finish off the UI thread.
        _ = Interlocked.Exchange(ref _active, null)?.FinishAsync(discard: true);
    }

    private sealed class Recording
    {
        private readonly WaveInEvent _input;
        private readonly List<short[]> _chunks = [];
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Timer _deadline;
        private int _count;
        private bool _expired;
        private bool _closed;
        private int _peak;
        public double Level => Volatile.Read(ref _peak) / 32768.0;

        public Recording(int number)
        {
            _input = new WaveInEvent
            {
                DeviceNumber = number,
                WaveFormat = new WaveFormat(SampleRate, 16, 1),
                BufferMilliseconds = 40,
                NumberOfBuffers = 4
            };
            _input.DataAvailable += OnAudio;
            _input.RecordingStopped += (_, args) =>
            {
                if (args.Exception is { } fault) _stopped.TrySetException(fault);
                else _stopped.TrySetResult();
            };
            try
            {
                _input.StartRecording();
                _deadline = new Timer(_ =>
                {
                    _expired = true;
                    try { _input.StopRecording(); }
                    catch (MmException ex) { _stopped.TrySetException(ex); }
                }, null, TimeSpan.FromSeconds(LimitSeconds), Timeout.InfiniteTimeSpan);
            }
            catch
            {
                _input.Dispose();
                throw;
            }
        }

        private void OnAudio(object? sender, WaveInEventArgs e)
        {
            // Keep the driver callback short. Only the recording thread writes these chunks.
            var samples = MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, e.BytesRecorded));
            int peak = 0;
            foreach (short sample in samples) peak = Math.Max(peak, Math.Abs((int)sample));
            Volatile.Write(ref _peak, peak);
            lock (_chunks)
            {
                if (_closed) return;
                int take = Math.Min(samples.Length, SampleRate * LimitSeconds - _count);
                if (take <= 0) return;
                _chunks.Add(samples[..take].ToArray());
                _count += take;
            }
        }

        public async Task<float[]> FinishAsync(bool discard)
        {
            await _deadline.DisposeAsync().ConfigureAwait(false);
            try
            {
                _input.StopRecording();
                // A very fast tap can stop WinMM before NAudio's recording thread starts.
                if (await Task.WhenAny(_stopped.Task, Task.Delay(250)).ConfigureAwait(false) != _stopped.Task)
                    _input.StopRecording();
                await _stopped.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                if (discard) return [];
                if (_expired) throw new TimeoutException("Recording stopped at the three-minute limit.");

                var result = new float[_count];
                int offset = 0;
                foreach (var chunk in _chunks)
                    foreach (short value in chunk) result[offset++] = value / 32768f;
                return result;
            }
            catch (Exception) when (discard) { return []; }
            finally
            {
                _input.DataAvailable -= OnAudio;
                lock (_chunks)
                {
                    _closed = true;
                    foreach (var chunk in _chunks) Array.Clear(chunk);
                    _chunks.Clear();
                }
                try { _input.Dispose(); }
                catch (MmException) { /* A device removed mid-recording can reject close. */ }
            }
        }
    }
}

