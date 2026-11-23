using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace Synth.Audio;

public sealed partial class LocalWhisper
{
    // https://huggingface.co/ggerganov/whisper.cpp/blob/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-base.bin
    private const string ModelUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-base.bin";
    private const string ModelHash = "60ED5BC3DD14EEA856493D334349B405782DDCAF0028D4B5DF4088345FBA2EFE";
    private const long ModelBytes = 147_951_465;

    public static string DefaultModelPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Synth", "Models", "ggml-base.bin");

    /// <summary>Explicit setup only. An interrupted download never replaces a working model.</summary>
    public static async Task DownloadAsync(IProgress<double> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var ct = timeout.Token;
        string temporary = $"{DefaultModelPath}.{Guid.NewGuid():N}.part";
        Directory.CreateDirectory(Path.GetDirectoryName(DefaultModelPath)!);
        try
        {
            progress.Report(0);
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await client.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int lastProgress = 0;
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[65536];
                int count;
                while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                {
                    total += count;
                    if (total > ModelBytes) throw new InvalidDataException("The downloaded Whisper model was larger than expected.");
                    hash.AppendData(buffer, 0, count);
                    await file.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    int percent = (int)(99 * total / ModelBytes);
                    if (percent > lastProgress) progress.Report(lastProgress = percent);
                }
            }
            if (total != ModelBytes || Convert.ToHexString(hash.GetHashAndReset()) != ModelHash)
                throw new InvalidDataException("The Whisper download failed verification. Please try again.");

            ct.ThrowIfCancellationRequested();
            File.Move(temporary, DefaultModelPath, overwrite: true);
            progress.Report(100);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Whisper download timed out. Try again or select a local model.", ex);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

