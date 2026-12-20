using System.Text.Json;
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
Console.WriteLine("Update release parsing tests passed.");

namespace Synth.Services
{
    internal static class Preferences { public static string Home => Path.GetTempPath(); }
}
