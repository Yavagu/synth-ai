namespace Synth.Core;

public enum ShortcutAction
{
    Dictate,
    AskNoScreenshot,
    AskWithScreenshot,
    ScreenshotSelect,
    ToggleModeDock,
    Cancel
}

public enum ShortcutPreset
{
    Standard,
    Minimal,
    Classic
}

public sealed record ShortcutDefinition(
    ShortcutAction Action,
    string Label,
    string Description,
    bool GlobalChord,
    bool IncludesImage = false);

public sealed record ShortcutConflict(
    string Gesture,
    ShortcutAction[] Actions,
    string Message,
    bool IsWarning = false);

public sealed record ParsedShortcut(uint Modifiers, int VirtualKey, string Canonical)
{
    public const uint Alt = 1;
    public const uint Control = 2;
    public const uint Shift = 4;
    public const uint Windows = 8;
}

public static class ShortcutCatalog
{
    public const string DefaultDictate = "Ctrl+Alt+Space";
    public const string DefaultAsk = "Ctrl+Alt+A";
    public const string DefaultAskWithScreenshot = "Ctrl+Alt+Shift+A";
    public const string DefaultScreenshot = "Ctrl+Alt+S";
    public const string DefaultModeDock = "Ctrl+Alt+M";
    public const string DefaultCancel = "Esc";
    public const string LegacyAskWithScreenshot = "Ctrl+Shift+Space";

    public const int DefaultHoldThresholdMs = 250;
    public const int MinHoldThresholdMs = 120;
    public const int MaxHoldThresholdMs = 600;

    public static readonly ShortcutDefinition[] Definitions =
    [
        new(ShortcutAction.Dictate, "Dictation", "Dictate text into the focused app", true, false),
        new(ShortcutAction.AskNoScreenshot, "Ask AI (voice only)", "Ask AI without capturing a screenshot", true, false),
        new(ShortcutAction.AskWithScreenshot, "Ask AI + window screenshot", "Ask AI with the active window screenshot", true, true),
        new(ShortcutAction.ScreenshotSelect, "Screenshot & ask", "Select an area on screen and ask AI", true, true),
        new(ShortcutAction.ToggleModeDock, "Toggle Mode Dock", "Show or hide the Voiceline mode dock", true, false),
        new(ShortcutAction.Cancel, "Cancel", "Dismiss the active overlay or cancel recording", false, false)
    ];

    public static Preferences ApplyPreset(Preferences current, ShortcutPreset preset) => preset switch
    {
        ShortcutPreset.Minimal => current with
        {
            ShortcutPreset = ShortcutPreset.Minimal,
            DictateHotkey = DefaultDictate,
            AskHotkey = DefaultAsk,
            AskWithScreenshotHotkey = DefaultAskWithScreenshot,
            ScreenshotHotkey = DefaultScreenshot,
            ModeDockHotkey = "",
            CancelHotkey = DefaultCancel,
            EnableSingleKeyDictation = false,
            HoldThresholdMs = DefaultHoldThresholdMs,
            ShortcutSchemaVersion = Preferences.CurrentShortcutSchemaVersion
        },
        ShortcutPreset.Classic => current with
        {
            ShortcutPreset = ShortcutPreset.Classic,
            DictateHotkey = DefaultDictate,
            AskHotkey = DefaultAsk,
            AskWithScreenshotHotkey = LegacyAskWithScreenshot,
            Hotkey = LegacyAskWithScreenshot,
            ScreenshotHotkey = DefaultScreenshot,
            ModeDockHotkey = DefaultModeDock,
            CancelHotkey = DefaultCancel,
            EnableSingleKeyDictation = true,
            HoldThresholdMs = 300,
            ShortcutSchemaVersion = Preferences.CurrentShortcutSchemaVersion
        },
        _ => current with
        {
            ShortcutPreset = ShortcutPreset.Standard,
            DictateHotkey = DefaultDictate,
            AskHotkey = DefaultAsk,
            AskWithScreenshotHotkey = DefaultAskWithScreenshot,
            Hotkey = DefaultAskWithScreenshot,
            ScreenshotHotkey = DefaultScreenshot,
            ModeDockHotkey = DefaultModeDock,
            CancelHotkey = DefaultCancel,
            EnableSingleKeyDictation = false,
            HoldThresholdMs = DefaultHoldThresholdMs,
            ShortcutSchemaVersion = Preferences.CurrentShortcutSchemaVersion
        }
    };

    public static string GetBinding(Preferences prefs, ShortcutAction action) => action switch
    {
        ShortcutAction.Dictate => prefs.DictateHotkey,
        ShortcutAction.AskNoScreenshot => prefs.AskHotkey,
        ShortcutAction.AskWithScreenshot => prefs.AskWithScreenshotHotkey,
        ShortcutAction.ScreenshotSelect => prefs.ScreenshotHotkey,
        ShortcutAction.ToggleModeDock => prefs.ModeDockHotkey,
        ShortcutAction.Cancel => prefs.CancelHotkey,
        _ => ""
    };

    public static Preferences WithBinding(Preferences prefs, ShortcutAction action, string gesture) => action switch
    {
        ShortcutAction.Dictate => prefs with { DictateHotkey = gesture },
        ShortcutAction.AskNoScreenshot => prefs with { AskHotkey = gesture },
        ShortcutAction.AskWithScreenshot => prefs with { AskWithScreenshotHotkey = gesture, Hotkey = string.IsNullOrWhiteSpace(gesture) ? prefs.Hotkey : gesture },
        ShortcutAction.ScreenshotSelect => prefs with { ScreenshotHotkey = gesture },
        ShortcutAction.ToggleModeDock => prefs with { ModeDockHotkey = gesture },
        ShortcutAction.Cancel => prefs with { CancelHotkey = gesture },
        _ => prefs
    };

    public static bool TryParse(string? gesture, out ParsedShortcut parsed, out string error)
    {
        parsed = new ParsedShortcut(0, 0, "");
        error = "Enter a valid shortcut, for example Ctrl+Alt+Space or Esc.";
        if (string.IsNullOrWhiteSpace(gesture))
        {
            error = "Shortcut cannot be empty.";
            return false;
        }

        uint modifiers = 0;
        int vk = 0;
        string keyLabel = "";

        foreach (string raw in gesture.Split('+', StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0) return false;
            string upper = raw.ToUpperInvariant();
            uint mod = upper switch
            {
                "CTRL" or "CONTROL" => ParsedShortcut.Control,
                "ALT" => ParsedShortcut.Alt,
                "SHIFT" => ParsedShortcut.Shift,
                "WIN" or "WINDOWS" or "META" => ParsedShortcut.Windows,
                _ => 0u
            };
            if (mod != 0)
            {
                if ((modifiers & mod) != 0)
                {
                    error = $"Duplicate modifier in \"{gesture}\".";
                    return false;
                }
                modifiers |= mod;
                continue;
            }

            if (vk != 0)
            {
                error = $"Only one non-modifier key is allowed in \"{gesture}\".";
                return false;
            }

            if (!TryMapKey(upper, out vk, out keyLabel))
            {
                error = $"Unrecognized key \"{raw}\" in \"{gesture}\".";
                return false;
            }
        }

        if (vk == 0)
        {
            error = "Include a key after the modifiers, for example Ctrl+Alt+A.";
            return false;
        }

        var parts = new List<string>(4);
        if ((modifiers & ParsedShortcut.Control) != 0) parts.Add("Ctrl");
        if ((modifiers & ParsedShortcut.Alt) != 0) parts.Add("Alt");
        if ((modifiers & ParsedShortcut.Shift) != 0) parts.Add("Shift");
        if ((modifiers & ParsedShortcut.Windows) != 0) parts.Add("Win");
        parts.Add(keyLabel);

        parsed = new ParsedShortcut(modifiers, vk, string.Join('+', parts));
        error = "";
        return true;
    }

    public static string Normalize(string? gesture, string fallback = "")
    {
        if (string.IsNullOrWhiteSpace(gesture)) return fallback;
        return TryParse(gesture, out var parsed, out _) ? parsed.Canonical : gesture.Trim();
    }

    public static bool MayConflictWithAltGr(string? gesture)
    {
        if (!TryParse(gesture, out var parsed, out _)) return false;
        if ((parsed.Modifiers & (ParsedShortcut.Control | ParsedShortcut.Alt)) != (ParsedShortcut.Control | ParsedShortcut.Alt))
            return false;
        if ((parsed.Modifiers & ParsedShortcut.Windows) != 0)
            return false;
        // On many international keyboard layouts AltGr maps to Ctrl+Alt and produces characters for printable keys.
        int vk = parsed.VirtualKey;
        return vk is (>= 'A' and <= 'Z') or (>= '0' and <= '9');
    }

    public static List<ShortcutConflict> FindConflicts(Preferences prefs)
    {
        var conflicts = new List<ShortcutConflict>();
        var map = new Dictionary<string, List<ShortcutAction>>(StringComparer.OrdinalIgnoreCase);

        foreach (var def in Definitions)
        {
            var raw = GetBinding(prefs, def.Action);
            if (string.IsNullOrWhiteSpace(raw)) continue;

            if (!TryParse(raw, out var parsed, out var error))
            {
                conflicts.Add(new ShortcutConflict(raw, [def.Action], $"{def.Label}: {error}", IsWarning: false));
                continue;
            }

            if (def.Action != ShortcutAction.Cancel && parsed.Modifiers == 0 && parsed.VirtualKey != 0x1B &&
                !(parsed.VirtualKey is >= 0x70 and <= 0x87))
            {
                conflicts.Add(new ShortcutConflict(parsed.Canonical, [def.Action],
                    $"{def.Label} uses a single key ({parsed.Canonical}) which may interfere with typing.",
                    IsWarning: true));
            }

            if (!map.TryGetValue(parsed.Canonical, out var list))
                map[parsed.Canonical] = list = [];
            list.Add(def.Action);
        }

        foreach (var (canonical, actions) in map)
        {
            if (actions.Count > 1)
            {
                var names = string.Join(" and ", actions.Select(a => Definitions.First(d => d.Action == a).Label));
                conflicts.Add(new ShortcutConflict(canonical, [.. actions],
                    $"Conflict: {canonical} is assigned to both {names}.",
                    IsWarning: false));
            }
        }

        return conflicts;
    }

    public static string FormatKeycaps(string? gesture) =>
        string.IsNullOrWhiteSpace(gesture) ? "Disabled" : gesture.Trim();

    private static bool TryMapKey(string upper, out int vk, out string label)
    {
        vk = 0;
        label = "";

        if (upper.Length == 1)
        {
            char c = upper[0];
            if (c is >= 'A' and <= 'Z')
            {
                vk = c;
                label = upper;
                return true;
            }
            if (c is >= '0' and <= '9')
            {
                vk = c;
                label = upper;
                return true;
            }
        }

        if (upper.Length is 2 or 3 && upper[0] == 'F' && int.TryParse(upper[1..], out int fn) && fn is >= 1 and <= 24)
        {
            vk = 0x70 + (fn - 1);
            label = $"F{fn}";
            return true;
        }

        (vk, label) = upper switch
        {
            "SPACE" or "SPACEBAR" => (0x20, "Space"),
            "ESC" or "ESCAPE" => (0x1B, "Esc"),
            "ENTER" or "RETURN" => (0x0D, "Enter"),
            "TAB" => (0x09, "Tab"),
            "BACK" or "BACKSPACE" => (0x08, "Backspace"),
            "DEL" or "DELETE" => (0x2E, "Delete"),
            "INS" or "INSERT" => (0x2D, "Insert"),
            "HOME" => (0x24, "Home"),
            "END" => (0x23, "End"),
            "PGUP" or "PAGEUP" => (0x21, "PageUp"),
            "PGDN" or "PAGEDOWN" => (0x22, "PageDown"),
            "LEFT" => (0x25, "Left"),
            "UP" => (0x26, "Up"),
            "RIGHT" => (0x27, "Right"),
            "DOWN" => (0x28, "Down"),
            "PLUS" or "OEMPLUS" or "=" => (0xBB, "+"),
            "MINUS" or "OEMMINUS" or "-" => (0xBD, "-"),
            "COMMA" or "OEMCOMMA" or "," => (0xBC, ","),
            "PERIOD" or "OEMPERIOD" or "." => (0xBE, "."),
            "SEMICOLON" or "OEMSEMICOLON" or ";" => (0xBA, ";"),
            "SLASH" or "OEMQUESTION" or "/" => (0xBF, "/"),
            "TILDE" or "OEMTILDE" or "`" => (0xC0, "`"),
            "OEMOPENBRACKETS" or "[" => (0xDB, "["),
            "OEMCLOSEBRACKETS" or "]" => (0xDD, "]"),
            "OEMPIPE" or "\\" => (0xDC, "\\"),
            "OEMQUOTES" or "'" => (0xDE, "'"),
            "PAUSE" => (0x13, "Pause"),
            "PRINTSCREEN" or "PRTSC" or "SNAPSHOT" => (0x2C, "PrintScreen"),
            _ => (0, "")
        };

        return vk != 0;
    }
}
