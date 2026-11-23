using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using NAudio;
using NAudio.Wave;
using Windows.Media.Core;
using Windows.Media.SpeechSynthesis;

namespace Synth.Audio;

public readonly record struct SpeechProgress(int SpokenNonWs, int TotalNonWs);

/// <summary>Windows' installed voices, synthesized and played in bounded in-memory chunks.</summary>
public sealed class SpeechOutput : IDisposable
{
    private static readonly MarkdownPipeline SpeechMarkdown = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseAutoLinks()
        .UsePipeTables()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .Build();
    private readonly Lock _sync = new();
    private CancellationTokenSource? _playing;
    private bool _disposed;

    private static string VoiceLabel(VoiceInformation voice) => $"{voice.DisplayName} ({voice.Language})";

    public static string[] GetVoices()
    {
        try { return SpeechSynthesizer.AllVoices.Select(VoiceLabel).Distinct().Order().ToArray(); }
        catch (COMException) { return []; } // Speech components may be unavailable on Windows N.
        catch (TypeLoadException) { return []; }
    }

    public Task SpeakAsync(string text, string voice, CancellationToken token) =>
        SpeakAsync(text, voice, null, token);

    public async Task SpeakAsync(string text, string voice, IProgress<SpeechProgress>? progress, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _playing?.Cancel();
            _playing = request;
        }
        try
        {
            await Task.Run(() => SpeakCoreAsync(text, voice, progress, request.Token), request.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MmException or COMException or TypeLoadException)
        {
            request.Token.ThrowIfCancellationRequested();
            throw new InvalidOperationException(
                "Can't play speech. Check your speakers and install a voice in Windows speech settings.", ex);
        }
        finally
        {
            lock (_sync)
            {
                if (_playing == request) _playing = null;
            }
        }
    }

    private static async Task SpeakCoreAsync(string markdown, string voice, IProgress<SpeechProgress>? progress, CancellationToken token)
    {
        string text = Markdown.ToPlainText(markdown, SpeechMarkdown).Trim();
        if (text.Length == 0) return;

        using var synth = new SpeechSynthesizer();
        synth.Options.IncludeWordBoundaryMetadata = true;
        if (!string.IsNullOrWhiteSpace(voice))
        {
            synth.Voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v => VoiceLabel(v) == voice)
                ?? throw new InvalidOperationException("That Windows voice is unavailable. Choose another in Settings.");
        }
        else if (text.Any(c => c is >= '\u0900' and <= '\u097F') &&
                 SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith("hi-", StringComparison.OrdinalIgnoreCase)) is { } hindi)
        {
            synth.Voice = hindi;
        }

        int totalNonWs = CountNonWhitespace(text);
        int completedNonWs = 0;
        int reportedTotal = 0;

        foreach (string part in Chunks(text))
        {
            token.ThrowIfCancellationRequested();
            // Treat remote model output only as text, never as speech markup.
            using var speech = await synth.SynthesizeTextToStreamAsync(part).AsTask(token).ConfigureAwait(false);
            using var audio = speech.AsStream();
            using var wave = new WaveFileReader(audio);
            var cues = progress is null ? [] : ExtractWordCues(speech, part, wave.TotalTime);
            using var output = new WaveOutEvent { DesiredLatency = 100 };
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (_, args) =>
            {
                if (args.Exception is { } error) finished.TrySetException(error);
                else finished.TrySetResult();
            };
            output.Init(wave);
            token.ThrowIfCancellationRequested();
            output.Play();
            var deadline = wave.TotalTime + TimeSpan.FromSeconds(10);
            var clock = Stopwatch.StartNew();
            try
            {
                if (progress is null || cues.Count == 0)
                {
                    await finished.Task.WaitAsync(deadline, token).ConfigureAwait(false);
                }
                else
                {
                    int cueIndex = 0;
                    bool sawPosition = false;
                    TimeSpan maxPos = TimeSpan.Zero;
                    while (!finished.Task.IsCompleted)
                    {
                        token.ThrowIfCancellationRequested();
                        if (clock.Elapsed >= deadline) throw new TimeoutException();

                        TimeSpan pos = TimeSpan.Zero;
                        try
                        {
                            long bytes = output.GetPosition();
                            int bps = wave.WaveFormat.AverageBytesPerSecond;
                            if (bytes > 0 && bps > 0)
                            {
                                sawPosition = true;
                                pos = TimeSpan.FromSeconds((double)bytes / bps);
                            }
                        }
                        catch (MmException) { }

                        if (!sawPosition && clock.Elapsed > TimeSpan.FromMilliseconds(300))
                            pos = clock.Elapsed - TimeSpan.FromMilliseconds(80);
                        if (pos > maxPos) maxPos = pos;

                        int nextReported = reportedTotal;
                        while (cueIndex < cues.Count && maxPos >= cues[cueIndex].Time)
                        {
                            int candidate = completedNonWs + cues[cueIndex].NonWs;
                            if (candidate > nextReported) nextReported = candidate;
                            cueIndex++;
                        }
                        if (nextReported > reportedTotal)
                        {
                            reportedTotal = nextReported;
                            progress.Report(new SpeechProgress(reportedTotal, totalNonWs));
                        }

                        var remaining = deadline - clock.Elapsed;
                        if (remaining <= TimeSpan.Zero) throw new TimeoutException();
                        var step = remaining < TimeSpan.FromMilliseconds(25) ? remaining : TimeSpan.FromMilliseconds(25);
                        await Task.WhenAny(finished.Task, Task.Delay(step, token)).ConfigureAwait(false);
                    }
                    await finished.Task.ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                output.Stop();
                await finished.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                throw;
            }

            completedNonWs += CountNonWhitespace(part);
            if (progress != null && completedNonWs > reportedTotal)
            {
                reportedTotal = completedNonWs;
                progress.Report(new SpeechProgress(reportedTotal, totalNonWs));
            }
        }
    }

    private static List<(TimeSpan Time, int NonWs)> ExtractWordCues(SpeechSynthesisStream speech, string part, TimeSpan duration)
    {
        List<(TimeSpan Time, int Start, int End)> raw = [];
        foreach (var track in speech.TimedMetadataTracks)
        {
            if (track.Id != "SpeechWord") continue;
            foreach (var cue in track.Cues.OfType<SpeechCue>())
            {
                if (cue.StartPositionInInput is int start && cue.EndPositionInInput is int end &&
                    start >= 0 && end >= start && end < part.Length)
                {
                    raw.Add((cue.StartTime, start, end));
                }
            }
        }

        raw.Sort((a, b) =>
        {
            int cmp = a.Time.CompareTo(b.Time);
            if (cmp != 0) return cmp;
            cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : a.End.CompareTo(b.End);
        });

        List<(TimeSpan Time, int Start, int End)> kept = [];
        int maxEnd = -1;
        foreach (var item in raw)
        {
            if (item.End <= maxEnd) continue;
            maxEnd = item.End;
            kept.Add(item);
        }

        List<(TimeSpan Time, int NonWs)> result = new(kept.Count);
        for (int i = 0; i < kept.Count; i++)
        {
            int revealEnd = kept[i].End + 1;
            int limit = i + 1 < kept.Count && kept[i + 1].Start > kept[i].End ? kept[i + 1].Start : part.Length;
            while (revealEnd < limit && !char.IsWhiteSpace(part[revealEnd])) revealEnd++;
            if (revealEnd < part.Length && char.IsHighSurrogate(part[revealEnd - 1]) && char.IsLowSurrogate(part[revealEnd]))
                revealEnd++;
            result.Add((kept[i].Time, CountNonWhitespace(part.AsSpan(0, revealEnd))));
        }

        if (result.Count > 0) return result;

        // Fallback schedule if a voice does not emit SpeechWord metadata.
        List<int> wordEnds = [];
        for (int i = 0; i < part.Length;)
        {
            while (i < part.Length && char.IsWhiteSpace(part[i])) i++;
            if (i >= part.Length) break;
            while (i < part.Length && !char.IsWhiteSpace(part[i])) i++;
            wordEnds.Add(CountNonWhitespace(part.AsSpan(0, i)));
        }
        if (wordEnds.Count == 0) return result;

        long spanTicks = (long)(duration.Ticks * 0.92);
        for (int i = 0; i < wordEnds.Count; i++)
        {
            long ticks = wordEnds.Count == 1 ? 0 : spanTicks * i / wordEnds.Count;
            result.Add((TimeSpan.FromTicks(ticks), wordEnds[i]));
        }
        return result;
    }

    private static int CountNonWhitespace(ReadOnlySpan<char> span)
    {
        int count = 0;
        foreach (char c in span)
            if (!char.IsWhiteSpace(c)) count++;
        return count;
    }

    private static IEnumerable<string> Chunks(string text)
    {
        const int limit = 600;
        for (int start = 0; start < text.Length;)
        {
            int length = Math.Min(limit, text.Length - start);
            if (text.Length - start > limit)
            {
                int end = text.LastIndexOfAny(['.', '?', '!', '\u0964', '\n'], start + limit - 1, limit);
                if (end <= start) end = text.LastIndexOf(' ', start + limit - 1, limit);
                if (end > start) length = end - start + 1;
                else if (char.IsHighSurrogate(text[start + length - 1])) length--;
            }
            string part = text.Substring(start, length).Trim();
            if (part.Length != 0) yield return part;
            start += length;
        }
    }

    public void Stop()
    {
        lock (_sync) _playing?.Cancel();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _playing?.Cancel();
        }
    }
}

