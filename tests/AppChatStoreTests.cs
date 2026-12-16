using System.Text.Json;
using Synth.Browser;
using Synth.Core;

namespace Synth.Core
{
    internal static class Preferences
    {
        public static string Home { get; } = Path.Combine(Path.GetTempPath(), "synth-app-chat-test-" + Guid.NewGuid().ToString("N"));
    }
}

internal static class AppChatStoreTests
{
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception(description);
    }

    private static void Main()
    {
        Directory.CreateDirectory(Preferences.Home);
        try
        {
            var file = Path.Combine(Preferences.Home, "app-chats.json");
            var url = "https://chatgpt.com/c/old-123";
            File.WriteAllText(file, JsonSerializer.Serialize(new Dictionary<string, string> { ["legacy.exe"] = url }));
            var legacy = AppChatStore.Get("legacy.exe");
            Check(legacy.Url == url && legacy.MessageCount == 0, "Legacy URLs must be preserved.");
            AppChatStore.Save("legacy.exe", legacy with { MessageCount = 1 });
            Check(AppChatStore.Get("legacy.exe").LocalChatId == legacy.LocalChatId, "Local ID must persist.");

            var first = AppChatStore.Get("one.exe");
            var second = AppChatStore.Get("two.exe");
            Check(first.LocalChatId != second.LocalChatId, "Different apps need different local chats.");
            var active = first with { Url = "https://chatgpt.com/c/one", MessageCount = 1 };
            AppChatStore.Save("one.exe", active);
            Check(AppChatStore.Get("one.exe") == active, "Saved chat must be reused.");
            Check(AppChatStore.ForLocalChat(active.LocalChatId)?.App == "one.exe", "Typed follow-ups must find their app.");

            AppChatStore.Save("one.exe", active with { MessageCount = 15 });
            var rotated = AppChatStore.Get("one.exe");
            Check(rotated.Url == null && rotated.MessageCount == 0 && rotated.LocalChatId != active.LocalChatId,
                "The sixteenth message must start a new chat.");
            Check(AppChatStore.Get("legacy.exe").Url == url, "Rotation must not affect another app.");
            Check(!AppChatStore.IsConversationUrl("https://evil.example/c/one"), "Only ChatGPT URLs are allowed.");
            Console.WriteLine("App chat store tests passed.");
        }
        finally { Directory.Delete(Preferences.Home, true); }
    }
}
