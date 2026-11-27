using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Synth.Core;

namespace Synth.Browser;

internal sealed record AppChat(string? Url, string LocalChatId, int MessageCount);

// Only normal ChatGPT conversation links are retained; never persist arbitrary URLs.
internal static class AppChatStore
{
    public const int MessageLimit = 15;
    private static readonly string FilePath = Path.Combine(Preferences.Home, "app-chats.json");

    public static bool IsConversationUrl(string? value) =>
        value != null && Regex.IsMatch(value, @"\Ahttps://chatgpt\.com/c/[a-zA-Z0-9-]{1,128}\z",
            RegexOptions.CultureInvariant);

    private static Dictionary<string, AppChat> Load()
    {
        if (!File.Exists(FilePath)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(FilePath));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The app chat list is invalid.");
            var data = new Dictionary<string, AppChat>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in document.RootElement.EnumerateObject())
            {
                // Older versions stored only a URL. Preserve it and start tracking
                // its message count from the upgrade, without guessing past turns.
                var chat = item.Value.ValueKind == JsonValueKind.String
                    ? new AppChat(item.Value.GetString(), Guid.NewGuid().ToString("N"), 0)
                    : item.Value.Deserialize<AppChat>() ?? throw new InvalidDataException("An app chat is invalid.");
                if (!IsConversationUrl(chat.Url) || !Guid.TryParseExact(chat.LocalChatId, "N", out _) ||
                    chat.MessageCount < 0)
                    throw new InvalidDataException("A saved app chat is invalid.");
                data.Add(item.Name, chat);
            }
            return data;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Could not read the saved app chats.", ex);
        }
    }

    public static AppChat Get(string app)
    {
        var chats = Load();
        return chats.TryGetValue(app, out var chat) && chat.MessageCount < MessageLimit
            ? chat : new AppChat(null, Guid.NewGuid().ToString("N"), 0);
    }

    public static (string App, AppChat Chat)? ForLocalChat(string localChatId)
    {
        foreach (var (app, chat) in Load())
            if (chat.LocalChatId == localChatId)
                return (app, chat.MessageCount < MessageLimit
                    ? chat : new AppChat(null, Guid.NewGuid().ToString("N"), 0));
        return null;
    }

    public static void Save(string app, AppChat chat)
    {
        if (!IsConversationUrl(chat.Url) || !Guid.TryParseExact(chat.LocalChatId, "N", out _) ||
            chat.MessageCount is < 1 or > MessageLimit)
            throw new InvalidDataException("ChatGPT did not provide valid conversation details.");
        Directory.CreateDirectory(Preferences.Home);
        var chats = Load();
        chats[app] = chat;
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(chats, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, FilePath, true);
    }
}
