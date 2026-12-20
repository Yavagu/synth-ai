using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Synth.Services;

internal sealed record SynthRelease(Version Version, string Tag, Uri Page, Uri Installer, string Sha256);

internal sealed class Updates : IDisposable
{
    private const string Repo = "Yavagu/synth-ai";
    private static readonly Uri Api = new($"https://api.github.com/repos/{Repo}/releases?per_page=100");
    private readonly HttpClient _http;
    public static bool Installed => File.Exists(Path.Combine(AppContext.BaseDirectory, "synth-installed.marker"));
    public static Version Current
    {
        get
        {
            var v = typeof(Updates).Assembly.GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public Updates(HttpMessageHandler? handler = null)
    {
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Synth-Updater/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    internal static Version? ParseVersion(string? tag)
    {
        if (tag == null) return null;
        var value = tag.StartsWith('v') ? tag[1..] : tag;
        var parts = value.Split('.');
        if (parts.Length != 3 || parts.Any(p => p.Length == 0 || p.Length > 1 && p[0] == '0' ||
            p.Any(c => c < '0' || c > '9'))) return null;
        return Version.TryParse(value, out var result) ? result : null;
    }

    internal static SynthRelease? ParseRelease(JsonElement release)
    {
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        var version = ParseVersion(tag);
        if (version == null) return null;
        string name = $"synth-{version}-full-installer.exe";
        string expectedUrl = $"https://github.com/{Repo}/releases/download/{Uri.EscapeDataString(tag)}/{name}";
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name) continue;
            var url = asset.GetProperty("browser_download_url").GetString();
            if (!string.Equals(url, expectedUrl, StringComparison.OrdinalIgnoreCase)) continue;
            var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
            // Keep the release visible even when GitHub has not provided a digest.
            var hash = digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                && digest[7..].All(Uri.IsHexDigit) ? digest[7..] : "";
            return new SynthRelease(version, tag,
                new Uri($"https://github.com/{Repo}/releases/tag/{Uri.EscapeDataString(tag)}"),
                new Uri(expectedUrl), hash);
        }
        return null;
    }

    public async Task<SynthRelease?> FindAsync(CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        SynthRelease? newest = null;
        // Do not mistake GitHub's "latest release" ordering for version ordering.
        for (int page = 1; page <= 10; page++)
        {
            using var response = await _http.GetAsync($"{Api}&page={page}", timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            int count = 0;
            foreach (var item in json.RootElement.EnumerateArray())
            {
                count++;
                var release = ParseRelease(item);
                if (release != null && release.Version > Current &&
                    (newest == null || release.Version > newest.Version)) newest = release;
            }
            if (count < 100) return newest;
        }
        throw new InvalidOperationException("Too many releases to check safely. Open the GitHub releases page.");
    }

    public async Task<string> DownloadAsync(SynthRelease release, CancellationToken cancellation,
        IProgress<double?>? progress = null)
    {
        if (release.Sha256.Length != 64)
            throw new InvalidOperationException("GitHub did not provide a SHA-256 digest for this installer. Try again later.");
        string folder = Path.Combine(Preferences.Home, "updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"synth-{release.Version}-full-installer.exe");
        try
        {
            using var response = await _http.GetAsync(release.Installer, HttpCompletionOption.ResponseHeadersRead, cancellation);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > 2_000_000_000)
                throw new InvalidDataException("The update is unexpectedly large.");
            long? expectedLength = response.Content.Headers.ContentLength is > 0
                ? response.Content.Headers.ContentLength : null;
            progress?.Report(expectedLength.HasValue ? 0 : null);
            await using var input = await response.Content.ReadAsStreamAsync(cancellation);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            long total = 0;
            int count;
            var clock = Stopwatch.StartNew();
            while ((count = await input.ReadAsync(buffer, cancellation)) > 0)
            {
                total += count;
                if (total > 2_000_000_000) throw new InvalidDataException("The update is unexpectedly large.");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), cancellation);
                if (clock.ElapsedMilliseconds >= 100)
                {
                    progress?.Report(expectedLength.HasValue ? Math.Min(0.99, (double)total / expectedLength.Value) : null);
                    clock.Restart();
                }
            }
            var actual = Convert.ToHexString(hash.GetHashAndReset());
            if (!string.Equals(actual, release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The update did not match GitHub's SHA-256 digest.");
            progress?.Report(1);
            return path;
        }
        catch
        {
            try { File.Delete(path); Directory.Delete(folder); } catch { }
            throw;
        }
    }

    public static void LaunchInstaller(string path)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = true };
        start.ArgumentList.Add("/VERYSILENT");
        start.ArgumentList.Add("/SUPPRESSMSGBOXES");
        start.ArgumentList.Add("/NORESTART");
        start.ArgumentList.Add("/SYNTHWAITPID=" + Environment.ProcessId);
        start.ArgumentList.Add("/SYNTHRESTART=1");
        start.ArgumentList.Add("/DIR=" + AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the update installer.");
    }

    public void Dispose() => _http.Dispose();
}
