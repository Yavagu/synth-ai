using System.Text.Json;
using System.Net;
using System.Security.Cryptography;
using Synth.Services;

static void Check(bool value, string message)
{
    if (!value) throw new Exception(message);
}

Check(Updates.ParseVersion("v1.0.4") == new Version(1, 0, 4), "Stable tag not parsed.");
Check(Updates.ParseVersion("3.1.7") > Updates.ParseVersion("2.0.6"), "Version comparison is not numeric.");
foreach (var invalid in new[] { "v1.0", "v1.0.0-beta", "v01.0.0", "v1.0.0.0", "v-1.0.0", "" })
    Check(Updates.ParseVersion(invalid) == null, $"Accepted invalid tag {invalid}.");

string Release(string tag, string name, string url, string digest, bool prerelease = false) =>
    JsonSerializer.Serialize(new
    {
        draft = false, prerelease, tag_name = tag,
        assets = new[] { new { name, browser_download_url = url, digest } }
    });
const string goodUrl = "https://github.com/Yavagu/synth-ai/releases/download/v1.2.3/synth-1.2.3-full-installer.exe";
const string goodName = "synth-1.2.3-full-installer.exe";
string digest = "sha256:" + new string('a', 64);
using var valid = JsonDocument.Parse(Release("v1.2.3", goodName, goodUrl, digest));
var found = Updates.ParseRelease(valid.RootElement);
Check(found?.Version == new Version(1, 2, 3) && found.Sha256 == new string('a', 64), "Valid release rejected.");
using var badUrl = JsonDocument.Parse(Release("v1.2.3", goodName, "https://example.com/installer.exe", digest));
Check(Updates.ParseRelease(badUrl.RootElement) == null, "Untrusted installer URL accepted.");
using var pre = JsonDocument.Parse(Release("v1.2.3", goodName, goodUrl, digest, true));
Check(Updates.ParseRelease(pre.RootElement) == null, "Prerelease accepted.");
using var noDigest = JsonDocument.Parse(Release("v1.2.3", goodName, goodUrl, "not-a-digest"));
Check(Updates.ParseRelease(noDigest.RootElement)?.Sha256 == "", "Invalid digest accepted.");

byte[] payload = Enumerable.Range(0, 200000).Select(i => (byte)(i % 251)).ToArray();
var release = new SynthRelease(new Version(9, 9, 9), "v9.9.9",
    new Uri("https://github.com/Yavagu/synth-ai/releases/tag/v9.9.9"),
    new Uri("https://github.com/Yavagu/synth-ai/releases/download/v9.9.9/synth-9.9.9-full-installer.exe"),
    Convert.ToHexString(SHA256.HashData(payload)));
foreach (bool knownLength in new[] { true, false })
{
    using var updates = new Updates(new FakeHandler(payload, knownLength));
    var progress = new ProgressCapture();
    string file = await updates.DownloadAsync(release, CancellationToken.None, progress);
    Check(File.ReadAllBytes(file).SequenceEqual(payload), "Downloaded payload changed.");
    Check(progress.Values.Count >= 2 && progress.Values[0] == (knownLength ? 0 : null),
        "Initial progress did not match content-length availability.");
    if (knownLength)
        Check(progress.Values.Any(value => value > 0 && value < 1), "No intermediate download progress was reported.");
    else
        Check(progress.Values.Take(progress.Values.Count - 1).All(value => value == null),
            "Unknown-length download should remain indeterminate until verification.");
    Check(progress.Values[^1] == 1, "Verified download did not report completion.");
    File.Delete(file);
    Directory.Delete(Path.GetDirectoryName(file)!);
}
using (var updates = new Updates(new FakeHandler(payload, true)))
{
    var progress = new ProgressCapture();
    try
    {
        await updates.DownloadAsync(release with { Sha256 = new string('0', 64) }, CancellationToken.None, progress);
        throw new Exception("A corrupt update was accepted.");
    }
    catch (InvalidDataException)
    {
        Check(!progress.Values.Contains(1), "A failed digest check reported completion.");
    }
}
Console.WriteLine("Update parsing and download progress tests passed.");

sealed class ProgressCapture : IProgress<double?>
{
    public List<double?> Values { get; } = [];
    public void Report(double? value) => Values.Add(value);
}

sealed class FakeHandler(byte[] payload, bool knownLength) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new TestContent(payload, knownLength)
        });
}

sealed class TestContent(byte[] payload, bool knownLength) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        stream.WriteAsync(payload).AsTask();
    protected override bool TryComputeLength(out long length) { length = payload.Length; return knownLength; }
    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new SlowStream(payload));
}

sealed class SlowStream(byte[] payload) : MemoryStream(payload)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(110, cancellationToken);
        return await base.ReadAsync(buffer, cancellationToken);
    }
}

namespace Synth.Services
{
    internal static class Preferences
    {
        public static string Home { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Temp", "opencode", "synth-update-tests-" + Guid.NewGuid().ToString("N"));
    }
}
