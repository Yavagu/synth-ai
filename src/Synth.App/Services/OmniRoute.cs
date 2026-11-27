using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Synth.Services;

internal sealed class OmniRoute : IDisposable
{
    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public static Uri Root(string endpoint)
    {
        if (!Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0 || uri.Host.Length == 0)
            throw new ArgumentException("Use an HTTPS base URL or a local HTTP URL, without credentials or query parameters.");
        var path = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        const string suffix = "/chat/completions";
        if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) path = path[..^suffix.Length];
        if (uri.AbsolutePath.Trim('/') == "") path += "/v1";
        return new Uri(path + "/");
    }

    private static HttpRequestMessage Request(Preferences settings, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(Root(settings.Endpoint), path));
        string key;
        try { key = settings.ReadSecret(); }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException)
        { throw new InvalidOperationException("Re-enter your OmniRoute API key in Settings."); }
        if (key.Length != 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    private static void CheckStatus(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var hint = (int)response.StatusCode switch
        {
            401 or 403 => "Check your API key and model access.",
            400 or 422 => "Check the model ID, image support and conversation length.",
            404 => "Check the API base URL and model ID.",
            413 => "Try a smaller image or lower screenshot quality.",
            429 => "Rate limit reached. Try again later.",
            >= 300 and < 400 => "Use the final URL directly. Redirects are disabled.",
            _ => "Check that the route and its provider are available."
        };
        throw new InvalidOperationException($"OmniRoute returned HTTP {(int)response.StatusCode}. {hint}");
    }

    public async Task<string[]> ModelsAsync(Preferences settings, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = Request(settings, HttpMethod.Get, "models");
        using var response = await _client.SendAsync(request, timeout.Token).ConfigureAwait(false);
        CheckStatus(response);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
        if (!json.RootElement.TryGetProperty("data", out var models) || models.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Expected a list of models at /models.");
        return models.EnumerateArray().Select(x => x.TryGetProperty("id", out var id) ? id.GetString() : null)
            .OfType<string>().Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static object[] Messages(Preferences settings, IEnumerable<Turn> context, string question, byte[]? jpeg)
    {
        List<object> messages = [];
        if (!string.IsNullOrWhiteSpace(settings.Prompt))
            messages.Add(new { role = "system", content = settings.Prompt });
        messages.Add(new { role = "system", content = Preferences.LanguagePrompt });

        // Never forward historical images or text from a different gateway.
        int budget = 24000;
        foreach (var turn in context.Reverse().Take(8)
                     .TakeWhile(t => t.Endpoint == settings.Endpoint && (budget -= t.Question.Length + t.Answer.Length) >= 0)
                     .Reverse())
        {
            messages.Add(new { role = "user", content = turn.Question });
            messages.Add(new { role = "assistant", content = turn.Answer });
        }
        if (jpeg is null) messages.Add(new { role = "user", content = question });
        else messages.Add(new
        {
            role = "user",
            content = new object[]
            {
                new { type = "text", text = question },
                new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg) } }
            }
        });
        return [.. messages];
    }

    public async Task<string> AskAsync(Preferences settings, Turn[] context, string question, byte[]? jpeg,
        IProgress<string> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        var messages = await Task.Run(() => Messages(settings, context, question, jpeg), ct).ConfigureAwait(false);
        using var request = Request(settings, HttpMethod.Post, "chat/completions");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Content = JsonContent.Create(new { model = settings.Model, messages, stream = true });
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        CheckStatus(response);
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var answer = new StringBuilder();
        var finished = false;
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            Append(json.RootElement, answer);
            finished = true;
        }
        else
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            long next = 0;
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data == "[DONE]") { finished = true; break; }
                if (data.Length == 0) continue;
                using var json = JsonDocument.Parse(data);
                var previous = answer.Length;
                finished |= Append(json.RootElement, answer);
                if (answer.Length > 250_000) throw new InvalidDataException("The answer exceeded the display limit.");
                if (answer.Length != previous && Environment.TickCount64 >= next)
                {
                    progress.Report(answer.ToString());
                    next = Environment.TickCount64 + 55;
                }
            }
        }
        if (!finished) throw new IOException("The response stream ended early. The partial answer was not copied.");
        if (string.IsNullOrWhiteSpace(answer.ToString())) throw new InvalidDataException("No answer received. Check your model and route.");
        return answer.ToString().Trim();
    }

    private static bool Append(JsonElement root, StringBuilder output)
    {
        if (root.TryGetProperty("error", out _))
            throw new InvalidOperationException("OmniRoute reported a provider error. Check the route and vision support.");
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) return false;
        var choice = choices[0];
        if (choice.TryGetProperty("delta", out var message) || choice.TryGetProperty("message", out message))
        {
            if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("content", out var content))
            {
                if (content.ValueKind == JsonValueKind.String) output.Append(content.GetString());
                else if (content.ValueKind == JsonValueKind.Array)
                    foreach (var part in content.EnumerateArray())
                        if (part.TryGetProperty("text", out var text)) output.Append(text.GetString());
            }
        }
        if (!choice.TryGetProperty("finish_reason", out var reason) || reason.ValueKind != JsonValueKind.String) return false;
        if (reason.GetString() == "length") throw new InvalidDataException("The model reached its output limit. Try a shorter question.");
        if (reason.GetString() == "content_filter") throw new InvalidDataException("The provider filtered this response.");
        return true;
    }

    public void Dispose() => _client.Dispose();
}

